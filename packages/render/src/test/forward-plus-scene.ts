import type { Optional } from "@icicle-engine/core";
import {
  type CapabilityTier,
  createGpuSession,
  createRenderGraph,
  type GpuSession,
  type RenderGraph,
} from "@icicle-engine/gpu";
import { expect } from "vitest";
import { type CameraView, projectionMatrix } from "../extract/camera.ts";
import { defaultLighting, type Lighting } from "../extract/scene-lighting.ts";
import { compositeFeature } from "../features/composite.ts";
import { createForwardPlus, type ForwardPlus } from "../forward-plus/forward-plus.ts";
import type { ShadingModel } from "../materials/shading-model.ts";
import { GeometryPool, type MeshData } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";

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
export const square: MeshData = {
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

/** A unit sphere of 8 rings by 8 segments, counter-clockwise from outside: one closed Cluster. */
export const sphere: MeshData = (() => {
  const positions: number[] = [];
  const uvs: [number, number][] = [];
  const triangles: number[] = [];
  const n = 8;
  for (let r = 0; r <= n; r++) {
    const theta = (Math.PI * r) / n;
    for (let s = 0; s <= n; s++) {
      const phi = (2 * Math.PI * s) / n;
      positions.push(
        Math.sin(theta) * Math.cos(phi),
        Math.cos(theta),
        -Math.sin(theta) * Math.sin(phi),
      );
      uvs.push([s / n, r / n]);
    }
  }
  for (let r = 0; r < n; r++) {
    for (let s = 0; s < n; s++) {
      const a = r * (n + 1) + s;
      const b = a + n + 1;
      triangles.push(a, b, a + 1, a + 1, b, b + 1);
    }
  }
  const vertices = uvs.length;
  return {
    bounds: new Float32Array([-1, -1, -1, 1, 1, 1]),
    sections: [{ firstCluster: 0, clusterCount: 1 }],
    clusters: new Uint32Array([0, 0, vertices, triangles.length / 3]),
    clusterBounds: new Float32Array(8),
    clusterVertices: new Uint32Array(Array.from({ length: vertices }, (_, v) => v)),
    clusterTriangles: new Uint8Array(triangles),
    positions: new Float32Array(positions),
    // The normal is the position; tangents are unused without normal textures.
    normals: new Float32Array(
      Array.from({ length: vertices }, (_, v) => [
        ...positions.slice(3 * v, 3 * v + 3),
        1,
        0,
        0,
        1,
      ]).flat(),
    ),
    attributes: attributes(uvs),
  };
})();

export interface ForwardPlusScene {
  readonly session: GpuSession;
  readonly forwardPlus: ForwardPlus;
  /** What `forwardPlus` draws with: `defaultLighting` at time 0 until changed. */
  readonly frame: { lighting: Lighting; time: number };
  readonly graph: RenderGraph;
  readonly textures: TextureTable;
  readonly pages: TexturePages;
  /**
   * Places a new Mesh of `mesh` with the Material in Material Table slot `material`, at x, or
   * with `at` as its row-major 3x4 world matrix.
   */
  add(mesh: MeshData, material: number, at?: number | readonly number[]): void;
  /** Renders until every pipeline is ready, then reads the target back as RGBA bytes. */
  render(): Promise<number[]>;
  /** The RGBA bytes of pixel (x, y) from the top-left, in what `render` returned. */
  pixel(pixels: number[], x: number, y: number): number[];
}

/**
 * A forward+ scene seen by one camera 3 m away on +Z, looking down -Z with a 45° field of view,
 * rendered into a `size`-pixel square target, with the Render Features in `disable` turned off.
 */
export async function forwardPlusScene(
  gpu: GPU,
  tier: Optional<CapabilityTier>,
  models: ShadingModel[],
  size = 8,
  disable: readonly string[] = [],
): Promise<ForwardPlusScene> {
  const session = await createGpuSession(gpu, tier ? { tier } : {});
  const geometry = new GeometryPool(session);
  const instances = new InstancePool();
  const textures = new TextureTable();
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
  const frame = { lighting: defaultLighting, time: 0 };
  const forwardPlus = createForwardPlus({
    session,
    models,
    geometry,
    instances,
    textures,
    pages,
    views,
    frame,
  });
  views.views = [
    {
      id: "camera-1",
      camera: 1 as CameraView["camera"],
      window: "main",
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
      // The Render Path includes upscaling and overlay features that RenderPlugin registers; here they draw nothing.
      { id: "icicle.motion_vectors", setup() {} },
      { id: "icicle.upscale", setup() {} },
      { id: "icicle.view_mode", setup() {} },
      { id: "icicle.grid", setup() {} },
      { id: "icicle.highlight", setup() {} },
      { id: "icicle.debug_draw", setup() {} },
    ],
    disable,
  });
  let entities = 0;
  return {
    session,
    forwardPlus,
    frame,
    graph,
    textures,
    pages,
    add(mesh, material, at = 0) {
      const resident = geometry.add(mesh);
      const slot = instances.allocate(++entities, 1);
      instances.write(slot, {
        world: typeof at === "number" ? [1, 0, 0, at, 0, 1, 0, 0, 0, 0, 1, 0] : [...at],
        bounds: resident.bounds,
        firstCluster: resident.sections[0]?.firstCluster ?? 0,
        clusterCount: 1,
        material,
        flags: 0,
        deformVertexBase: resident.vertexBase,
        staticVertexBase: resident.staticVertexBase,
        instanceData: 0,
      });
    },
    async render() {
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
    pixel: (pixels, x, y) => pixels.slice(4 * (y * size + x), 4 * (y * size + x) + 4),
  };
}
