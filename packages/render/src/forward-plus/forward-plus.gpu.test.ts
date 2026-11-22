import { f32 } from "@icicle-engine/core";
import { type CapabilityTier, createGpuSession, createRenderGraph } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { type CameraView, projectionMatrix } from "../extract/camera.ts";
import { compositeFeature } from "../features/composite.ts";
import { readMaterial } from "../materials/material.ts";
import { defineShadingModel, type ShadingModel } from "../materials/shading-model.ts";
import { GeometryPool, type MeshData } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import { createForwardPlus } from "./forward-plus.ts";
import { pbrShadingModel } from "./shading-models.ts";

/** UV as two f32, then white as unorm8x4, per vertex. */
function attributes(uvs: readonly (readonly [number, number])[]): Uint32Array {
  const words = new Uint32Array(3 * uvs.length);
  uvs.forEach((uv, i) => {
    new Float32Array(words.buffer, 12 * i, 2).set(uv);
    words[3 * i + 2] = 0xffffffff;
  });
  return words;
}

/** A 2 m square in the XY plane facing +Z, one Cluster of two triangles. */
const square: MeshData = {
  bounds: new Float32Array([-1, -1, 0, 1, 1, 0]),
  sections: [{ firstCluster: 0, clusterCount: 1 }],
  clusters: new Uint32Array([0, 0, 4, 2]),
  clusterBounds: new Float32Array(8),
  clusterVertices: new Uint32Array([0, 1, 2, 3]),
  clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
  positions: new Float32Array([-1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0]),
  // Normal +Z, tangent +X.
  normals: new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
  attributes: attributes([
    [0, 1],
    [1, 1],
    [1, 0],
    [0, 0],
  ]),
};

const acme = {
  name: "acme",
  edition: "2026_pre",
  modules: {
    "./flat.wesl": `
import acme_flat_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
struct Surface { color: vec3f }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(vec3f(p.level)); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(s.color, 1.0); }
`,
  },
};

const flat = defineShadingModel({
  id: "acme.flat",
  version: 1,
  shader: { library: acme, module: "acme::flat" },
  schema: { level: f32 },
});

const size = 8;

/** A forward+ scene of squares seen by one camera 3 m away on +Z, rendered into an 8x8 target. */
async function scene(tier: CapabilityTier | undefined, models: ShadingModel[]) {
  const session = await createGpuSession(navigator.gpu, tier ? { tier } : {});
  const geometry = new GeometryPool(session);
  const instances = new InstancePool();
  const pages = new TexturePages(session, {
    renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
    bindGroup: 1,
  });
  const target = session.device.createTexture({
    size: [size, size],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const views: { views: CameraView[] } = { views: [] };
  const forwardPlus = createForwardPlus({
    session,
    models,
    geometry,
    instances,
    textures: new TextureTable(),
    pages,
    views,
  });
  views.views = [
    {
      id: "camera-1",
      camera: 1 as CameraView["camera"],
      path: forwardPlus.path,
      target,
      order: 0,
      viewport: [0, 0, size, size],
      clearColor: [0, 0, 0, 1],
      layers: 1,
      projection: projectionMatrix(
        {
          kind: "perspective",
          fovY: Math.PI / 4,
          near: 0.1,
          far: 100,
          scaling: "pixelsPerUnit",
          pixelsPerUnit: 100,
          height: 10,
          matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
        },
        size,
        size,
      ),
      transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 3],
    },
  ];
  const graph = createRenderGraph(session, {
    features: [
      ...forwardPlus.features,
      compositeFeature(session, views),
      // The Render Path ends in Debug Draw, which RenderPlugin registers; here it draws nothing.
      { id: "icicle.debug_draw", setup() {} },
    ],
  });
  let entities = 0;
  return {
    session,
    forwardPlus,
    graph,
    /** Places a new Mesh of `mesh` at x with the Material in Material Table slot `material`. */
    add(mesh: MeshData, material: number, x = 0) {
      const resident = geometry.add(mesh);
      const slot = instances.allocate(++entities, 1);
      instances.write(slot, {
        world: [1, 0, 0, x, 0, 1, 0, 0, 0, 0, 1, 0],
        bounds: resident.bounds,
        firstCluster: resident.sections[0]?.firstCluster ?? 0,
        clusterCount: 1,
        material,
        flags: 0,
        deformVertexBase: resident.vertexBase,
        staticVertexBase: resident.vertexBase,
        instanceData: 0,
      });
    },
    /** Renders until every pipeline is ready, then reads the target back as RGBA bytes. */
    async render(): Promise<number[]> {
      const { device } = session;
      graph.render(views.views);
      await forwardPlus.ready();
      device.pushErrorScope("validation");
      graph.render(views.views);
      const readback = device.createBuffer({
        size: 256 * size,
        usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
      });
      const encoder = device.createCommandEncoder();
      encoder.copyTextureToBuffer({ texture: target }, { buffer: readback, bytesPerRow: 256 }, [
        size,
        size,
      ]);
      device.queue.submit([encoder.finish()]);
      expect(await device.popErrorScope()).toBeNull();
      await readback.mapAsync(GPUMapMode.READ);
      const bytes = new Uint8Array(readback.getMappedRange());
      const pixels = Array.from({ length: size }, (_, y) =>
        Array.from(bytes.subarray(256 * y, 256 * y + 4 * size)),
      ).flat();
      readback.unmap();
      return pixels;
    },
  };
}

const pixel = (pixels: number[], x: number, y: number) =>
  pixels.slice(4 * (y * size + x), 4 * (y * size + x) + 4);

test.each(["T0", "T1"] as const)(
  "a third-party Shading Model draws through cull, prepass, opaque and tonemap at %s",
  async (tier) => {
    const s = await scene(tier, [flat]);
    s.add(
      square,
      s.forwardPlus.materials.add(
        readMaterial({ shadingModel: "acme.flat@1", params: { level: 0.5 } }, [flat]),
      ),
    );

    const pixels = await s.render();
    s.session.device.destroy();

    // 0.5 through PBR Neutral is 0.46, which sRGB-encodes to 181.
    pixel(pixels, 4, 4).forEach((v, i) => {
      expect(Math.abs(v - ([181, 181, 181, 255][i] as number))).toBeLessThanOrEqual(2);
    });
    expect(pixel(pixels, 0, 0)).toEqual([0, 0, 0, 255]);
  },
);

test("the Graph Snapshot's draws follow Draw Buckets, not Meshes", async () => {
  const s = await scene(undefined, [flat, pbrShadingModel]);
  const flatMaterial = s.forwardPlus.materials.add(
    readMaterial({ shadingModel: "acme.flat@1" }, [flat]),
  );
  const opaqueDraws = async () => {
    await s.render();
    return s.graph.snapshot().passes.find((p) => p.id === "camera-1/opaque")?.draws;
  };
  s.add(square, flatMaterial);
  const oneMesh = await opaqueDraws();
  for (const x of [-2, 2, 4]) s.add(square, flatMaterial, x);
  const fourMeshes = await opaqueDraws();
  s.add(
    square,
    s.forwardPlus.materials.add(readMaterial({ shadingModel: "icicle.pbr@1" }, [pbrShadingModel])),
  );
  const twoBuckets = await opaqueDraws();
  s.session.device.destroy();

  expect([oneMesh, fourMeshes, twoBuckets]).toEqual([1, 1, 2]);
});
