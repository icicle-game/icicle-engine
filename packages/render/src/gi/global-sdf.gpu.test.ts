import { createGpuSession, createRenderGraph } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { materialPasses } from "../forward-plus/forward-plus.ts";
import {
  icicleLibrary,
  pbrShadingModel,
  unlitShadingModel,
} from "../forward-plus/shading-models.ts";
import { readMaterial } from "../materials/material.ts";
import { MaterialTable } from "../materials/material-table.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { MeshSdfPool } from "../pools/mesh-sdf-pool.ts";
import { ShaderLibraries } from "../shaders/shader-libraries.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import { createGlobalSdf } from "./global-sdf.ts";

function translationMatrix(x: number, y: number, z: number): Float32Array {
  return new Float32Array([1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z]);
}

test("Global SDF builds multi-cascade signed distance & surface cache, traces rays accurately, and tracks dynamic movers", async () => {
  const session = await createGpuSession(navigator.gpu);
  try {
    const pages = new TexturePages(session, {
      renderTargets: { format: "rgba8unorm-srgb", size: 64, layers: 1 },
      bindGroup: 1,
    });
    const textures = new TextureTable(pages.white);
    const materials = new MaterialTable({
      models: [pbrShadingModel, unlitShadingModel],
      passes: materialPasses,
      textures,
    });
    const redMat = materials.add(
      readMaterial(
        {
          shadingModel: "icicle.pbr@2",
          params: { baseColorFactor: [0.9, 0.1, 0.05, 1], roughnessFactor: 0.7 },
        },
        [pbrShadingModel, unlitShadingModel],
      ),
    );
    const glowMat = materials.add(
      readMaterial(
        {
          shadingModel: "icicle.pbr@2",
          params: { baseColorFactor: [0, 0, 0, 1], emissiveFactor: [0.2, 2.0, 0.4] },
        },
        [pbrShadingModel, unlitShadingModel],
      ),
    );

    const meshSdf = new MeshSdfPool(session);
    const boxSdfId = meshSdf.add(null, [-1, -1, -1, 1, 1, 1]);

    const instances = new InstancePool();
    const redSlot = instances.allocate(1, 1);
    instances.write(redSlot, {
      world: translationMatrix(0, 0, 0),
      bounds: [0, 0, 0, Math.sqrt(3)],
      firstCluster: 0,
      clusterCount: 1,
      material: redMat,
      flags: 0,
      deformVertexBase: 0,
      staticVertexBase: 0,
      instanceData: 0,
      sdfId: boxSdfId,
    });
    const glowSlot = instances.allocate(2, 1);
    instances.write(glowSlot, {
      world: translationMatrix(4, 0, 0),
      bounds: [0, 0, 0, Math.sqrt(3)],
      firstCluster: 0,
      clusterCount: 1,
      material: glowMat,
      flags: 0,
      deformVertexBase: 0,
      staticVertexBase: 0,
      instanceData: 0,
      sdfId: boxSdfId,
    });

    const globalSdf = createGlobalSdf({
      session,
      instances,
      meshSdf,
      materials,
      pages,
      textures,
      cascadeCount: 1,
      resolution: 32,
      cascadeRadii: [8],
    });
    await globalSdf.ready();

    // Build a probe compute shader that calls sample_global_sdf, sample_global_sdf_gradient,
    // sample_global_surface, and trace_global_sdf via icicle::global_sdf.
    const libs = new ShaderLibraries();
    libs.register(icicleLibrary);
    libs.register({
      name: "test_global_sdf",
      edition: "2026_pre",
      modules: {
        "./main.wesl": /* wgsl */ `
import icicle::global_sdf::{
  GlobalSdfUniforms,
  sample_global_sdf,
  sample_global_sdf_gradient,
  sample_global_surface,
  trace_global_sdf,
};

@group(0) @binding(0) var<uniform> cfg: GlobalSdfUniforms;
@group(0) @binding(1) var sdf_tex: texture_3d<f32>;
@group(0) @binding(2) var surf_tex: texture_3d<f32>;
@group(0) @binding(3) var sdf_sampler: sampler;
@group(0) @binding(4) var<storage, read_write> out: array<vec4f>;

@compute @workgroup_size(1) fn main() {
  // 0: distance at (0, 0, 2.5) -> 1.5m from cube face at z = 1.0, plus gradient along +Z.
  let d = sample_global_sdf(sdf_tex, sdf_sampler, cfg, vec3f(0.0, 0.0, 2.5));
  let g = sample_global_sdf_gradient(sdf_tex, sdf_sampler, cfg, vec3f(0.0, 0.0, 2.5), 0.25);
  out[0] = vec4f(d, g);

  // 1: ray from (0, 0, 4) toward -Z hits red cube near z = 1 (t ~ 3.0).
  let hit = trace_global_sdf(sdf_tex, sdf_sampler, cfg, vec3f(0.0, 0.0, 4.0), vec3f(0.0, 0.0, -1.0), 0.05, 10.0, 48u);
  let surf = sample_global_surface(surf_tex, sdf_tex, sdf_sampler, cfg, hit.position);
  out[1] = vec4f(select(0.0, 1.0, hit.hit), hit.t, hit.position.z, surf.roughness);
  out[2] = vec4f(surf.albedo, 1.0);

  // 3: ray from (4, 0, 4) toward -Z hits green emissive box near z = 1.
  let hit2 = trace_global_sdf(sdf_tex, sdf_sampler, cfg, vec3f(4.0, 0.0, 4.0), vec3f(0.0, 0.0, -1.0), 0.05, 10.0, 48u);
  let surf2 = sample_global_surface(surf_tex, sdf_tex, sdf_sampler, cfg, hit2.position);
  out[3] = vec4f(select(0.0, 1.0, hit2.hit), surf2.emissive);
}
`,
      },
    });
    const linked = libs.link({
      root: "test_global_sdf::main",
      tier: session.tier,
      features: session.device.features,
    });
    const probePipe = await session.device.createComputePipelineAsync({
      layout: "auto",
      compute: {
        module: session.device.createShaderModule({ code: linked.code }),
        entryPoint: "main",
      },
    });
    const outBuf = session.createBuffer({
      label: "test.globalSdf.out",
      size: 4 * 16,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC,
    });
    const readBuf = session.createBuffer({
      label: "test.globalSdf.read",
      size: 4 * 16,
      usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
    });
    const sampler = session.device.createSampler({
      magFilter: "linear",
      minFilter: "linear",
      addressModeU: "clamp-to-edge",
      addressModeV: "clamp-to-edge",
      addressModeW: "clamp-to-edge",
    });

    const runAndRead = async (): Promise<Float32Array> => {
      const graph = createRenderGraph(session, { features: [globalSdf.feature] });
      graph.render([]);
      const enc = session.device.createCommandEncoder();
      const pass = enc.beginComputePass();
      pass.setPipeline(probePipe);
      pass.setBindGroup(
        0,
        session.device.createBindGroup({
          layout: probePipe.getBindGroupLayout(0),
          entries: [
            { binding: 0, resource: { buffer: globalSdf.uniformBuffer } },
            { binding: 1, resource: globalSdf.sdfTexture.createView() },
            { binding: 2, resource: globalSdf.surfaceTexture.createView() },
            { binding: 3, resource: sampler },
            { binding: 4, resource: { buffer: outBuf } },
          ],
        }),
      );
      pass.dispatchWorkgroups(1);
      pass.end();
      enc.copyBufferToBuffer(outBuf, 0, readBuf, 0, 4 * 16);
      session.device.queue.submit([enc.finish()]);
      await readBuf.mapAsync(GPUMapMode.READ);
      const data = new Float32Array(readBuf.getMappedRange().slice(0));
      readBuf.unmap();
      return data;
    };

    const r1 = await runAndRead();
    // Distance at (0, 0, 2.5) ~ 1.5m, gradient ~ (0, 0, 1).
    expect(r1[0]).toBeCloseTo(1.5, 0);
    expect(r1[3]).toBeGreaterThan(0.9);
    // Ray hit red box near z = 1.0 (t ~ 3.0), red albedo dominant, roughness ~ 0.7.
    expect(r1[4]).toBe(1);
    expect(r1[5]).toBeCloseTo(3.0, 0);
    expect(r1[7]).toBeCloseTo(0.7, 1);
    expect(r1[8]).toBeGreaterThan(0.7);
    expect(r1[9]).toBeLessThan(0.2);
    // Ray hit green emissive box with strong green HDR emissive.
    expect(r1[12]).toBe(1);
    expect(r1[14]).toBeGreaterThan(1.5);

    // Move the red box away from the origin and verify the ray misses on the next frame!
    instances.writeWorld(redSlot, 1, translationMatrix(-6, 0, 0));
    globalSdf.update({ cameraPos: [0, 0, 0], frameIndex: 1 });
    const r2 = await runAndRead();
    expect(r2[4]).toBe(0);

    outBuf.destroy();
    readBuf.destroy();
  } finally {
    session.device.destroy();
  }
});

test("Global SDF samples textured albedo and emissive from TexturePages into the Surface Voxel Cache", async () => {
  const session = await createGpuSession(navigator.gpu);
  try {
    const pages = new TexturePages(session, {
      renderTargets: { format: "rgba8unorm-srgb", size: 64, layers: 1 },
      bindGroup: 1,
    });
    const textures = new TextureTable(pages.white);
    // Solid bright cyan albedo texture (4x4 sRGB) + solid amber emissive texture.
    const solid = (r: number, g: number, b: number, size: number) => {
      const px = new Uint8Array(size * size * 4);
      for (let i = 0; i < size * size; i++) {
        px[i * 4] = r;
        px[i * 4 + 1] = g;
        px[i * 4 + 2] = b;
        px[i * 4 + 3] = 255;
      }
      return px;
    };
    const cyanEntry = pages.add({
      colorSpace: "srgb",
      usage: "atlas",
      sampler: "linear-clamp",
      sourceSize: [4, 4],
      pixelsPerUnit: 100,
      anchor: [0.5, 0.5],
      width: 4,
      height: 4,
      levels: [solid(10, 230, 240, 4)],
    });
    const amberEntry = pages.add({
      colorSpace: "srgb",
      usage: "atlas",
      sampler: "linear-clamp",
      sourceSize: [4, 4],
      pixelsPerUnit: 100,
      anchor: [0.5, 0.5],
      width: 4,
      height: 4,
      levels: [solid(255, 160, 20, 4)],
    });
    textures.place("icicle.texture:cyan.png", cyanEntry);
    textures.place("icicle.texture:amber.png", amberEntry);

    const materials = new MaterialTable({
      models: [pbrShadingModel, unlitShadingModel],
      passes: materialPasses,
      textures,
    });
    const texturedMat = materials.add(
      readMaterial(
        {
          shadingModel: "icicle.pbr@2",
          params: {
            baseColorFactor: [1, 1, 1, 1],
            baseColorTexture: "icicle.texture:cyan.png",
            emissiveFactor: [2, 2, 2],
            emissiveTexture: "icicle.texture:amber.png",
            roughnessFactor: 0.4,
          },
        },
        [pbrShadingModel, unlitShadingModel],
      ),
    );

    const meshSdf = new MeshSdfPool(session);
    const boxSdfId = meshSdf.add(null, [-1, -1, -1, 1, 1, 1]);
    const instances = new InstancePool();
    const slot = instances.allocate(1, 1);
    instances.write(slot, {
      world: translationMatrix(0, 0, 0),
      bounds: [0, 0, 0, Math.sqrt(3)],
      firstCluster: 0,
      clusterCount: 1,
      material: texturedMat,
      flags: 0,
      deformVertexBase: 0,
      staticVertexBase: 0,
      instanceData: 0,
      sdfId: boxSdfId,
    });

    const globalSdf = createGlobalSdf({
      session,
      instances,
      meshSdf,
      materials,
      pages,
      textures,
      cascadeCount: 1,
      resolution: 32,
      cascadeRadii: [4],
    });
    globalSdf.update({ cameraPos: [0, 0, 0], frameIndex: 0 });
    await globalSdf.ready();

    const libs = new ShaderLibraries();
    libs.register(icicleLibrary);
    libs.register({
      name: "probe_tex",
      edition: "2026_pre",
      modules: {
        "./main.wesl": /* wgsl */ `
import icicle::global_sdf::{GlobalSdfUniforms, sample_global_surface};
@group(0) @binding(0) var<uniform> cfg: GlobalSdfUniforms;
@group(0) @binding(1) var sdf_tex: texture_3d<f32>;
@group(0) @binding(2) var surf_tex: texture_3d<f32>;
@group(0) @binding(3) var samp: sampler;
@group(0) @binding(4) var<storage, read_write> out: array<f32, 8>;

@compute @workgroup_size(1) fn main() {
  let s = sample_global_surface(surf_tex, sdf_tex, samp, cfg, vec3f(0.0, 0.0, 0.95));
  out[0] = s.albedo.r;
  out[1] = s.albedo.g;
  out[2] = s.albedo.b;
  out[3] = s.roughness;
  out[4] = s.emissive.r;
  out[5] = s.emissive.g;
  out[6] = s.emissive.b;
  out[7] = 1.0;
}
`,
      },
    });
    const linked = libs.link({
      root: "probe_tex::main",
      tier: session.tier,
      features: session.device.features,
    });
    const probePipe = await session.device.createComputePipelineAsync({
      layout: "auto",
      compute: {
        module: session.device.createShaderModule({ code: linked.code }),
        entryPoint: "main",
      },
    });
    const outBuf = session.createBuffer({
      label: "test.globalSdf.texOut",
      size: 32,
      usage: GPUBufferUsage.STORAGE | GPUBufferUsage.COPY_SRC,
    });
    const readBuf = session.createBuffer({
      label: "test.globalSdf.texRead",
      size: 32,
      usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
    });
    const sampler = session.device.createSampler({
      magFilter: "linear",
      minFilter: "linear",
      addressModeU: "clamp-to-edge",
      addressModeV: "clamp-to-edge",
      addressModeW: "clamp-to-edge",
    });

    const graph = createRenderGraph(session, { features: [globalSdf.feature] });
    graph.render([]);
    const enc = session.device.createCommandEncoder();
    const pass = enc.beginComputePass();
    pass.setPipeline(probePipe);
    pass.setBindGroup(
      0,
      session.device.createBindGroup({
        layout: probePipe.getBindGroupLayout(0),
        entries: [
          { binding: 0, resource: { buffer: globalSdf.uniformBuffer } },
          { binding: 1, resource: globalSdf.sdfTexture.createView() },
          { binding: 2, resource: globalSdf.surfaceTexture.createView() },
          { binding: 3, resource: sampler },
          { binding: 4, resource: { buffer: outBuf } },
        ],
      }),
    );
    pass.dispatchWorkgroups(1);
    pass.end();
    enc.copyBufferToBuffer(outBuf, 0, readBuf, 0, 32);
    session.device.queue.submit([enc.finish()]);
    await readBuf.mapAsync(GPUMapMode.READ);
    const data = new Float32Array(readBuf.getMappedRange().slice(0));
    readBuf.unmap();

    // Cyan albedo texture (low R, high G and B) + roughness 0.4 + warm amber HDR emissive (high R, medium G, low B).
    expect(data[0]).toBeLessThan(0.1);
    expect(data[1]).toBeGreaterThan(0.65);
    expect(data[2]).toBeGreaterThan(0.75);
    expect(data[3]).toBeCloseTo(0.4, 1);
    expect(data[4]).toBeGreaterThan(1.5);
    expect(data[5]).toBeGreaterThan(0.5);
    expect(data[6]).toBeLessThan(0.2);

    outBuf.destroy();
    readBuf.destroy();
  } finally {
    session.device.destroy();
  }
});
