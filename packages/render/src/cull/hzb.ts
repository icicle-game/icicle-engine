import type { GpuSession } from "@icicle-engine/gpu";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";

export interface HzbDimensions {
  readonly width: number;
  readonly height: number;
  readonly mipLevelCount: number;
}

function prevPow2(n: number): number {
  const v = Math.max(1, Math.floor(n));
  return 1 << Math.floor(Math.log2(v));
}

/**
 * Conservative power-of-two dimensions and full mip count for a Reversed-Z HZB pyramid covering a
 * `width × height` depth target.
 */
export function hzbDimensions(width: number, height: number): HzbDimensions {
  const w = prevPow2(width);
  const h = prevPow2(height);
  const mipLevelCount = Math.floor(Math.log2(Math.max(w, h))) + 1;
  return { width: w, height: h, mipLevelCount };
}

export interface HzbBuilder {
  /** Encodes mip 0 reduction from `srcDepth` and the full 2×2 min() mip chain into `dstHzb`. */
  encode(pass: GPUComputePassEncoder, srcDepth: GPUTexture, dstHzb: GPUTexture): void;
  ready(): Promise<void>;
}

const hzbMip0Shader = /* wgsl */ `
@group(0) @binding(0) var src_depth: texture_depth_2d;
@group(0) @binding(1) var dst_hzb: texture_storage_2d<r32float, write>;

@compute @workgroup_size(8, 8)
fn build_mip0(@builtin(global_invocation_id) id: vec3u) {
  let dst_size = textureDimensions(dst_hzb);
  if (id.x >= dst_size.x || id.y >= dst_size.y) { return; }
  let src_size = textureDimensions(src_depth);
  let x0 = (id.x * src_size.x) / dst_size.x;
  let x1 = min(src_size.x, ((id.x + 1u) * src_size.x + dst_size.x - 1u) / dst_size.x);
  let y0 = (id.y * src_size.y) / dst_size.y;
  let y1 = min(src_size.y, ((id.y + 1u) * src_size.y + dst_size.y - 1u) / dst_size.y);
  var d = 1.0;
  for (var sy = y0; sy < y1; sy++) {
    for (var sx = x0; sx < x1; sx++) {
      d = min(d, textureLoad(src_depth, vec2u(sx, sy), 0));
    }
  }
  textureStore(dst_hzb, id.xy, vec4f(d, 0.0, 0.0, 0.0));
}
`;

const hzbReduceShader = /* wgsl */ `
@group(0) @binding(0) var src_hzb: texture_2d<f32>;
@group(0) @binding(1) var dst_hzb: texture_storage_2d<r32float, write>;

@compute @workgroup_size(8, 8)
fn reduce_mip(@builtin(global_invocation_id) id: vec3u) {
  let dst_size = textureDimensions(dst_hzb);
  if (id.x >= dst_size.x || id.y >= dst_size.y) { return; }
  let src_size = textureDimensions(src_hzb, 0);
  let x0 = min(id.x * 2u, src_size.x - 1u);
  let x1 = min(id.x * 2u + 1u, src_size.x - 1u);
  let y0 = min(id.y * 2u, src_size.y - 1u);
  let y1 = min(id.y * 2u + 1u, src_size.y - 1u);
  let d00 = textureLoad(src_hzb, vec2u(x0, y0), 0).r;
  let d10 = textureLoad(src_hzb, vec2u(x1, y0), 0).r;
  let d01 = textureLoad(src_hzb, vec2u(x0, y1), 0).r;
  let d11 = textureLoad(src_hzb, vec2u(x1, y1), 0).r;
  textureStore(dst_hzb, id.xy, vec4f(min(min(d00, d10), min(d01, d11)), 0.0, 0.0, 0.0));
}
`;

/** Builds conservative Reversed-Z (`min()`) `r32float` HZB pyramids in one compute pass. */
export function createHzbBuilder(session: GpuSession): HzbBuilder {
  const { device, tier } = session;
  const mip0Layout = device.createBindGroupLayout({
    label: "icicle.hzb.mip0",
    entries: [
      { binding: 0, visibility: GPUShaderStage.COMPUTE, texture: { sampleType: "depth" } },
      {
        binding: 1,
        visibility: GPUShaderStage.COMPUTE,
        storageTexture: { access: "write-only", format: "r32float" },
      },
    ],
  });
  const reduceLayout = device.createBindGroupLayout({
    label: "icicle.hzb.reduce",
    entries: [
      {
        binding: 0,
        visibility: GPUShaderStage.COMPUTE,
        texture: { sampleType: "unfilterable-float" },
      },
      {
        binding: 1,
        visibility: GPUShaderStage.COMPUTE,
        storageTexture: { access: "write-only", format: "r32float" },
      },
    ],
  });
  const libraries = new ShaderLibraries();
  libraries.register({
    name: "icicle_hzb",
    edition: "2026_pre",
    modules: {
      "./mip0.wesl": hzbMip0Shader,
      "./reduce.wesl": hzbReduceShader,
    },
  });
  const mip0Pipeline = session.pipelines.compute(`icicle.hzb.mip0/${tier}`, {
    shader: () => libraries.link({ root: "icicle_hzb::mip0", tier, features: device.features }),
    descriptor: {
      label: "icicle.hzb.mip0",
      layout: device.createPipelineLayout({ bindGroupLayouts: [mip0Layout] }),
      compute: { entryPoint: "build_mip0" },
    },
  });
  const reducePipeline = session.pipelines.compute(`icicle.hzb.reduce/${tier}`, {
    shader: () => libraries.link({ root: "icicle_hzb::reduce", tier, features: device.features }),
    descriptor: {
      label: "icicle.hzb.reduce",
      layout: device.createPipelineLayout({ bindGroupLayouts: [reduceLayout] }),
      compute: { entryPoint: "reduce_mip" },
    },
  });

  // Textures have immutable dimensions and mip counts; caching per-texture mip views and bind
  // groups avoids recreating dozens of transient GPU objects on every frame.
  const depthViews = new WeakMap<GPUTexture, GPUTextureView>();
  const hzbCache = new WeakMap<
    GPUTexture,
    {
      readonly mip0View: GPUTextureView;
      readonly mip0Groups: WeakMap<GPUTexture, GPUBindGroup>;
      readonly reduceGroups: readonly GPUBindGroup[];
    }
  >();

  const depthViewOf = (srcDepth: GPUTexture): GPUTextureView => {
    let view = depthViews.get(srcDepth);
    if (!view) {
      view = srcDepth.createView({ baseMipLevel: 0, mipLevelCount: 1 });
      depthViews.set(srcDepth, view);
    }
    return view;
  };

  const entryOf = (dstHzb: GPUTexture) => {
    let entry = hzbCache.get(dstHzb);
    if (!entry) {
      const mips = dstHzb.mipLevelCount;
      const views: GPUTextureView[] = [];
      for (let m = 0; m < mips; m++) {
        views.push(dstHzb.createView({ baseMipLevel: m, mipLevelCount: 1 }));
      }
      const reduceGroups: GPUBindGroup[] = [];
      for (let m = 1; m < mips; m++) {
        reduceGroups.push(
          device.createBindGroup({
            layout: reduceLayout,
            entries: [
              { binding: 0, resource: views[m - 1] as GPUTextureView },
              { binding: 1, resource: views[m] as GPUTextureView },
            ],
          }),
        );
      }
      entry = {
        mip0View: views[0] as GPUTextureView,
        mip0Groups: new WeakMap(),
        reduceGroups,
      };
      hzbCache.set(dstHzb, entry);
    }
    return entry;
  };

  return {
    encode(pass, srcDepth, dstHzb) {
      if (!mip0Pipeline.pipeline || !reducePipeline.pipeline) return;
      const w0 = dstHzb.width;
      const h0 = dstHzb.height;
      const mips = dstHzb.mipLevelCount;
      const cached = entryOf(dstHzb);
      let mip0Group = cached.mip0Groups.get(srcDepth);
      if (!mip0Group) {
        mip0Group = device.createBindGroup({
          layout: mip0Layout,
          entries: [
            { binding: 0, resource: depthViewOf(srcDepth) },
            { binding: 1, resource: cached.mip0View },
          ],
        });
        cached.mip0Groups.set(srcDepth, mip0Group);
      }

      pass.setPipeline(mip0Pipeline.pipeline);
      pass.setBindGroup(0, mip0Group);
      pass.dispatchWorkgroups(Math.ceil(w0 / 8), Math.ceil(h0 / 8));

      if (mips <= 1) return;
      pass.setPipeline(reducePipeline.pipeline);
      for (let m = 1; m < mips; m++) {
        const mw = Math.max(1, w0 >> m);
        const mh = Math.max(1, h0 >> m);
        pass.setBindGroup(0, cached.reduceGroups[m - 1] as GPUBindGroup);
        pass.dispatchWorkgroups(Math.ceil(mw / 8), Math.ceil(mh / 8));
      }
    },
    async ready() {
      await session.pipelines.ready();
    },
  };
}
