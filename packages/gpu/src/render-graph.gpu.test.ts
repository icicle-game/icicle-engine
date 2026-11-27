import { expect, test } from "vitest";
import { createGpuSession } from "./gpu-session.ts";
import { createRenderGraph, type RenderFeature } from "./render-graph.ts";

const shader = /* wgsl */ `
@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let uv = vec2f(f32((v << 1u) & 2u), f32(v & 2u));
  return vec4f(uv * 2.0 - 1.0, 0.0, 1.0);
}

@fragment fn fill() -> @location(0) vec4f {
  return vec4f(0.0, 1.0, 0.0, 1.0);
}

@group(0) @binding(0) var source: texture_2d<f32>;

@fragment fn invert(@builtin(position) p: vec4f) -> @location(0) vec4f {
  return 1.0 - textureLoad(source, vec2u(p.xy), 0);
}
`;

const size = 4;
const bytesPerRow = 256;

test("a two-pass graph renders through a transient into the View target and reads it back", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const module = device.createShaderModule({ code: shader });
  const pipeline = (entryPoint: string, depth: boolean) =>
    device.createRenderPipeline({
      layout: "auto",
      vertex: { module },
      fragment: { module, entryPoint, targets: [{ format: "rgba8unorm" }] },
      ...(depth
        ? {
            depthStencil: {
              format: "depth24plus",
              depthWriteEnabled: true,
              depthCompare: "always",
            },
          }
        : {}),
    });
  const fillPipeline = pipeline("fill", true);
  const invertPipeline = pipeline("invert", false);

  const scene: RenderFeature = {
    id: "test.scene",
    setup(graph, view) {
      const color = graph.createTexture("color", { format: "rgba8unorm" });
      const depth = graph.createTexture("depth", { format: "depth24plus" });
      const unused = graph.createTexture("unused", { format: "rgba8unorm" });
      graph.rasterPass("unused", { color: [unused] }, () => {
        throw new Error("a culled pass ran");
      });
      graph.rasterPass("fill", { color: [color], depth }, (pass) => {
        pass.setPipeline(fillPipeline);
        pass.draw(3);
      });
      graph.rasterPass(
        "invert",
        { color: [view.target], reads: [[color, "sampled"]] },
        (pass, resources) => {
          pass.setPipeline(invertPipeline);
          pass.setBindGroup(
            0,
            device.createBindGroup({
              layout: invertPipeline.getBindGroupLayout(0),
              entries: [{ binding: 0, resource: resources.texture(color).createView() }],
            }),
          );
          pass.draw(3);
        },
      );
    },
  };
  const readbackBuffer = device.createBuffer({
    size: bytesPerRow * size,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const readback: RenderFeature = {
    id: "test.readback",
    after: ["test.scene"],
    setup(graph, view) {
      const pixels = graph.importBuffer("readback", readbackBuffer);
      graph.copyPass(
        "readback",
        { reads: [[view.target, "copy-src"]], writes: [[pixels, "copy-dst"]] },
        (encoder, resources) =>
          encoder.copyTextureToBuffer(
            { texture: resources.texture(view.target) },
            { buffer: resources.buffer(pixels), bytesPerRow },
            [size, size],
          ),
      );
      graph.output(pixels);
    },
  };

  const graph = createRenderGraph(session, { features: [readback, scene] });
  const target = device.createTexture({
    size: [size, size],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const views = [
    { id: "main", path: { id: "test.path", features: ["test.scene", "test.readback"] }, target },
  ];

  device.pushErrorScope("validation");
  graph.render(views);
  graph.render(views);
  expect(await device.popErrorScope()).toBeNull();

  await readbackBuffer.mapAsync(GPUMapMode.READ);
  const row = new Uint8Array(readbackBuffer.getMappedRange(0, size * 4));
  expect([...row]).toEqual(Array.from({ length: size }, () => [255, 0, 255, 0]).flat());
  readbackBuffer.unmap();

  // The second frame reused the pooled color and depth textures.
  expect(session.stats().textures).toBe(2);
  const depth = graph.snapshot().resources.find((r) => r.name === "main/depth");
  expect(depth?.usage).toEqual(["RENDER_ATTACHMENT", "TRANSIENT_ATTACHMENT"]);
  device.destroy();
});

test("a depthReadOnly raster pass can depth-test and sample the same depth32float texture, and mipped r32float textures validate", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const softShader = device.createShaderModule({
    code: /* wgsl */ `
@vertex fn vs(@builtin(vertex_index) v: u32) -> @builtin(position) vec4f {
  let uv = vec2f(f32((v << 1u) & 2u), f32(v & 2u));
  return vec4f(uv * 2.0 - 1.0, 0.5, 1.0);
}
@fragment fn opaque() -> @location(0) vec4f {
  return vec4f(0.0, 0.0, 1.0, 1.0);
}
@group(0) @binding(0) var scene_depth: texture_depth_2d;
@fragment fn soft(@builtin(position) p: vec4f) -> @location(0) vec4f {
  let d = textureLoad(scene_depth, vec2u(p.xy), 0);
  return vec4f(d, 0.0, 0.0, 1.0);
}
`,
  });
  const mipShader = device.createShaderModule({
    code: /* wgsl */ `
@group(0) @binding(0) var dst: texture_storage_2d<r32float, write>;
@compute @workgroup_size(1) fn cs(@builtin(global_invocation_id) id: vec3u) {
  textureStore(dst, id.xy, vec4f(0.5, 0.0, 0.0, 0.0));
}
`,
  });
  const opaquePipeline = device.createRenderPipeline({
    layout: "auto",
    vertex: { module: softShader },
    fragment: { module: softShader, entryPoint: "opaque", targets: [{ format: "rgba8unorm" }] },
    depthStencil: { format: "depth32float", depthWriteEnabled: true, depthCompare: "always" },
  });
  const softPipeline = device.createRenderPipeline({
    layout: "auto",
    vertex: { module: softShader },
    fragment: { module: softShader, entryPoint: "soft", targets: [{ format: "rgba8unorm" }] },
    depthStencil: {
      format: "depth32float",
      depthWriteEnabled: false,
      depthCompare: "greater-equal",
    },
  });
  const mipPipeline = device.createComputePipeline({
    layout: "auto",
    compute: { module: mipShader, entryPoint: "cs" },
  });

  const feature: RenderFeature = {
    id: "test.depthReadOnly",
    setup(graph, view) {
      const depth = graph.createTexture("depth", { format: "depth32float", clear: 0 });
      const { current: pyramid } = graph.history("hzb", {
        format: "r32float",
        size: [size, size],
        mipLevelCount: 3,
      });
      graph.rasterPass("opaque", { color: [view.target], depth }, (pass) => {
        pass.setPipeline(opaquePipeline);
        pass.draw(3);
      });
      graph.rasterPass(
        "soft",
        { color: [view.target], depth, depthReadOnly: true, reads: [[depth, "sampled"]] },
        (pass, resources) => {
          pass.setPipeline(softPipeline);
          pass.setBindGroup(
            0,
            device.createBindGroup({
              layout: softPipeline.getBindGroupLayout(0),
              entries: [{ binding: 0, resource: resources.texture(depth).createView() }],
            }),
          );
          pass.draw(3);
        },
      );
      graph.computePass("mip", { writes: [[pyramid, "storage"]] }, (pass, resources) => {
        pass.setPipeline(mipPipeline);
        const tex = resources.texture(pyramid);
        expect(tex.mipLevelCount).toBe(3);
        for (let m = 0; m < 3; m++) {
          pass.setBindGroup(
            0,
            device.createBindGroup({
              layout: mipPipeline.getBindGroupLayout(0),
              entries: [
                { binding: 0, resource: tex.createView({ baseMipLevel: m, mipLevelCount: 1 }) },
              ],
            }),
          );
          pass.dispatchWorkgroups(Math.max(1, size >> m), Math.max(1, size >> m));
        }
      });
    },
  };

  const readbackBuffer = device.createBuffer({
    size: bytesPerRow * size,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const readback: RenderFeature = {
    id: "test.readback",
    after: ["test.depthReadOnly"],
    setup(graph, view) {
      const pixels = graph.importBuffer("readback", readbackBuffer);
      graph.copyPass(
        "readback",
        { reads: [[view.target, "copy-src"]], writes: [[pixels, "copy-dst"]] },
        (encoder, resources) =>
          encoder.copyTextureToBuffer(
            { texture: resources.texture(view.target) },
            { buffer: resources.buffer(pixels), bytesPerRow },
            [size, size],
          ),
      );
      graph.output(pixels);
    },
  };

  const graph = createRenderGraph(session, { features: [feature, readback] });
  const target = device.createTexture({
    size: [size, size],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  device.pushErrorScope("validation");
  graph.render([
    {
      id: "main",
      path: { id: "test.path", features: ["test.depthReadOnly", "test.readback"] },
      target,
    },
  ]);
  expect(await device.popErrorScope()).toBeNull();

  await readbackBuffer.mapAsync(GPUMapMode.READ);
  const pixel = Array.from(new Uint8Array(readbackBuffer.getMappedRange(0, 4)));
  readbackBuffer.unmap();
  // Sampled depth 0.5 written to R channel (~128).
  expect(pixel[0]).toBeGreaterThanOrEqual(127);
  expect(pixel[0]).toBeLessThanOrEqual(128);
  expect(pixel.slice(1)).toEqual([0, 0, 255]);
  device.destroy();
});
