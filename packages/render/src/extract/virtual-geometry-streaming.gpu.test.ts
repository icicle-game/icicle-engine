import {
  AssetsResource,
  bakedAssetSource,
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  serveInspection,
  Transform,
  TransformPlugin,
  tomlText,
  worldHash,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import {
  type BakedMesh,
  type BakedMeshPage,
  encodeBakedMesh,
  encodeMeshPage,
} from "../pools/baked-mesh.ts";
import { AssetResidencyPlugin } from "./asset-residency.ts";
import { camera3d } from "./camera.ts";
import { ForwardPlus, ForwardPlusPlugin } from "./forward-plus-plugin.ts";
import { MeshRenderer } from "./mesh-renderer.ts";
import { RenderPlugin } from "./render-plugin.ts";
import { Renderer } from "./renderer.ts";
import { VisibilityBuffer, VisibilityBufferPlugin } from "./visibility-buffer-plugin.ts";

const redMaterial = tomlText({
  shadingModel: "icicle.unlit@2",
  params: { baseColorFactor: [0.9, 0.2, 0.2, 1] },
});

/**
 * Builds a deterministic 3-page streamed Mesh (Page 0 root -> Page 1 mid -> Page 2 fine)
 * with configurable vertex padding per page to exercise Residency Budget LRU eviction.
 */
function buildThreePageStreamedMesh(
  prefix: string,
  extraVertsPerPage = 0,
): {
  readonly meshBytes: Uint8Array;
  readonly chunks: Readonly<Record<string, Uint8Array>>;
} {
  const makeQuadPage = (z: number, padVerts: number, clusterCount: number): BakedMeshPage => {
    const verts = 4 + padVerts;
    const positions = new Float32Array(verts * 3);
    positions.set([-1, -1, z, 1, -1, z, 1, 1, z, -1, 1, z], 0);
    const normals = new Float32Array(verts * 7);
    for (let v = 0; v < verts; v++) normals[v * 7 + 2] = 1;
    const attributes = new Uint32Array(verts * 3);
    for (let v = 0; v < verts; v++) attributes[v * 3 + 2] = 0xffffffff;
    const clusterVertices = new Uint32Array(clusterCount * 4);
    const clusterTriangles = new Uint8Array(clusterCount * 6);
    const clusterOffsets = new Uint32Array(clusterCount * 4);
    for (let c = 0; c < clusterCount; c++) {
      clusterVertices.set([0, 1, 2, 3], c * 4);
      clusterTriangles.set([0, 1, 2, 0, 2, 3], c * 6);
      clusterOffsets.set([c * 4, c * 6, 4, 2], c * 4);
    }
    return {
      positions,
      normals,
      attributes,
      clusterVertices,
      clusterTriangles,
      clusterOffsets,
    };
  };

  // 3 Clusters: C0 (LOD 2 root, Page 0, childPage=1), C1 (LOD 1 mid, Page 1, childPage=2), C2 (LOD 0 leaf, Page 2).
  const clusterLod = new Uint32Array(36);
  const f32 = new Float32Array(clusterLod.buffer);
  // C0: root, lodError = 0.2
  f32.set([0, 0, 0, 1.5, 0, 0, 0, 1.5, 0.2, -1], 0);
  clusterLod[10] = 2 | 0x200; // level 2, isRoot
  clusterLod[11] = 0 | (1 << 16); // localPage = 0, childPage = 1
  // C1: mid, lodError = 0.05, parentError = 0.2
  f32.set([0, 0, 0, 1.5, 0, 0, 0, 1.5, 0.05, 0.2], 12);
  clusterLod[22] = 1; // level 1
  clusterLod[23] = 1 | (2 << 16); // localPage = 1, childPage = 2
  // C2: leaf, lodError = 0, parentError = 0.05
  f32.set([0, 0, 0, 1.5, 0, 0, 0, 1.5, 0, 0.05], 24);
  clusterLod[34] = 0 | 0x100; // level 0, isLeaf
  clusterLod[35] = 2 | (0xffff << 16); // localPage = 2, childPage = none

  const rootPage = makeQuadPage(0, 0, 1);
  const midPage = makeQuadPage(0.01, extraVertsPerPage, 1);
  const finePage = makeQuadPage(0.02, extraVertsPerPage, 1);

  const chunk1 = `${prefix}/page-1.bin`;
  const chunk2 = `${prefix}/page-2.bin`;
  const mesh: BakedMesh = {
    bounds: new Float32Array([-1, -1, -0.1, 1, 1, 0.1]),
    sections: [
      {
        material: "icicle.material:red.material.toml",
        firstCluster: 0,
        clusterCount: 3,
        leafClusterCount: 1,
      },
    ],
    clusters: new Uint32Array([0, 0, 4, 2, 0, 0, 4, 2, 0, 0, 4, 2]),
    clusterBounds: new Float32Array([
      0, 0, 0, 1.5, 0, 0, 1, 1, 0, 0, 0, 1.5, 0, 0, 1, 1, 0, 0, 0, 1.5, 0, 0, 1, 1,
    ]),
    clusterLod,
    clusterVertices: rootPage.clusterVertices,
    clusterTriangles: rootPage.clusterTriangles,
    positions: rootPage.positions,
    normals: rootPage.normals,
    attributes: rootPage.attributes,
    streaming: {
      pages: [
        { section: 0, clusterOffset: 0, clusterCount: 1, vertexCount: 4, deps: [], chunkId: "" },
        {
          section: 0,
          clusterOffset: 1,
          clusterCount: 1,
          vertexCount: midPage.positions.length / 3,
          deps: [0],
          chunkId: chunk1,
        },
        {
          section: 0,
          clusterOffset: 2,
          clusterCount: 1,
          vertexCount: finePage.positions.length / 3,
          deps: [1],
          chunkId: chunk2,
        },
      ],
    },
  };
  return {
    meshBytes: encodeBakedMesh(mesh),
    chunks: {
      [chunk1]: encodeMeshPage(midPage),
      [chunk2]: encodeMeshPage(finePage),
    },
  };
}

/** Builds an in-memory `bakedAssetSource` serving baked Assets and their indexed streaming chunks. */
function makeBakedSource(
  id: string,
  assets: Readonly<Record<string, Uint8Array | string>>,
  chunks: Readonly<Record<string, Uint8Array>>,
) {
  const blobs = new Map<string, Uint8Array>();
  const assetMap: Record<string, string> = {};
  const chunkMap: Record<string, string> = {};
  const utf8 = new TextEncoder();
  let idx = 0;
  for (const [k, v] of Object.entries(assets)) {
    const file = `a${idx++}.bin`;
    assetMap[k] = file;
    blobs.set(file, typeof v === "string" ? utf8.encode(v) : v);
  }
  for (const [k, v] of Object.entries(chunks)) {
    const file = `c${idx++}.bin`;
    chunkMap[k] = file;
    blobs.set(file, v);
  }
  const format = "icicle.assetManifest@1" as const;
  const manifest = { format, assets: assetMap, chunks: chunkMap, ids: {} };
  return bakedAssetSource(
    id,
    "",
    async (file) => {
      const bytes = blobs.get(file);
      if (!bytes) throw new Error(`Missing baked blob "${file}".`);
      return bytes.slice();
    },
    () => manifest,
  );
}

/** Yields briefly so async GPU mapAsync + chunk read Promises resolve between steps. */
async function flushAsync(): Promise<void> {
  await new Promise((r) => setTimeout(r, 15));
}

test("GPU feedback streams multi-page Mesh chunks on demand, reports render.residency streaming stats, and preserves World Hash", async () => {
  const { meshBytes, chunks } = buildThreePageStreamedMesh("statue");
  const source = makeBakedSource(
    "test.baked",
    { "red.material.toml": redMaterial, "statue.mesh": meshBytes },
    Object.fromEntries(Object.entries(chunks).map(([id, bytes]) => [`statue.mesh#${id}`, bytes])),
  );
  const app = createApp({
    plugins: [
      TransformPlugin,
      [RenderPlugin, { width: 64, height: 64 }],
      AssetResidencyPlugin,
      ForwardPlusPlugin,
      VisibilityBufferPlugin,
      InspectionPlugin,
      definePlugin({
        name: "test.streaming",
        register: [source],
      }),
    ],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      writeImage: async () => {},
    },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  try {
    const assets = app.world.resource(AssetsResource);
    if (!assets) throw new Error("AssetsResource missing");
    const meshHandle = assets.load("icicle.mesh:statue.mesh");
    await assets.settled();

    app.world.spawn(
      [Transform, { translation: [0, 0, 3] }],
      ...camera3d({ path: "icicle.visibilityBuffer" }),
    );
    app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [MeshRenderer, { mesh: meshHandle, material: 0 }],
    );

    // Frame 1: Page 0 mounts immediately and draws with zero holes.
    app.step(0);
    await client.call("render.ready", {});
    const initialReport = await client.call("render.residency", {});
    expect(initialReport.streaming?.pages.total).toBe(3);
    expect(initialReport.streaming?.pages.pinned).toBe(1);
    expect(initialReport.streaming?.pages.resident).toBeGreaterThanOrEqual(1);

    const hashBeforeStreaming = worldHash(app.world);
    const infoBefore = assets.info(meshHandle);

    // Redraw while yielding for async feedback readback + chunk loads (Page 0 -> Page 1 -> Page 2)
    // without advancing simulation so World Hash must stay bit-for-bit identical.
    for (let i = 0; i < 12; i++) {
      await flushAsync();
      app.redraw();
    }

    const streamedReport = await client.call("render.residency", {});
    expect(streamedReport.streaming?.pages.resident).toBe(3);
    expect(streamedReport.streaming?.pages.pinned).toBe(1);
    expect(streamedReport.streaming?.counters.loads).toBe(2);
    expect(streamedReport.streaming?.counters.hits).toBeGreaterThan(0);
    expect(streamedReport.streaming?.bytes.resident).toBeGreaterThan(0);

    // Streaming never mutated World Hash, Asset handle generation/state, or emitted AssetEvents.
    expect(worldHash(app.world).hash).toBe(hashBeforeStreaming.hash);
    expect(assets.info(meshHandle)).toEqual(infoBefore);
    expect(assets.apply()).toEqual([]);

    // Visibility Buffer is drawing the fine LOD 0 leaf cluster from Page 2.
    const vb = app.world.resource(VisibilityBuffer);
    const stats = await vb?.readClusterStats("camera-0");
    expect(stats?.lodDistribution[0]).toBe(1);

    // Confirm screenshot is non-blank and red pixels rendered.
    const shot = await client.call("render.screenshot", {
      name: "streamed-fine",
      inline: "preview",
    });
    expect(shot.likelyBlank).toBe(false);
    expect(shot.meanColor[0]).toBeGreaterThan(shot.meanColor[2] ?? 0);
  } finally {
    await app.dispose();
  }
});

test("tight Residency Budget triggers bottom-up LRU eviction of unused leaf pages while keeping Page 0 pinned", async () => {
  // Two streamed meshes with 1200 extra vertices per non-root page (~78 KB/page).
  // GeometryPool starts at 319,536 B (4096 verts). Budget = 320,000 B (exact starting capacity: 4096 verts total).
  // Mesh A (Page 1 + Page 2 = ~2408 verts) + Mesh B (Page 1 + Page 2 = ~2408 verts) = 4816 > 4096 verts!
  // Moving Mesh A away makes its pages unused so Mesh B can evict Mesh A's leaf pages and stream in cleanly.
  const meshA = buildThreePageStreamedMesh("meshA", 1200);
  const meshB = buildThreePageStreamedMesh("meshB", 1200);
  const source = makeBakedSource(
    "test.baked",
    { "red.material.toml": redMaterial, "a.mesh": meshA.meshBytes, "b.mesh": meshB.meshBytes },
    {
      ...Object.fromEntries(
        Object.entries(meshA.chunks).map(([id, bytes]) => [`a.mesh#${id}`, bytes]),
      ),
      ...Object.fromEntries(
        Object.entries(meshB.chunks).map(([id, bytes]) => [`b.mesh#${id}`, bytes]),
      ),
    },
  );

  const app = createApp({
    plugins: [
      TransformPlugin,
      [RenderPlugin, { width: 64, height: 64 }],
      [AssetResidencyPlugin, { budgets: { geometry: 320_000 } }],
      ForwardPlusPlugin,
      InspectionPlugin,
      definePlugin({
        name: "test.lru",
        register: [source],
      }),
    ],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
    },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  try {
    const assets = app.world.resource(AssetsResource);
    if (!assets) throw new Error("AssetsResource missing");
    const hA = assets.load("icicle.mesh:a.mesh");
    const hB = assets.load("icicle.mesh:b.mesh");
    await assets.settled();

    app.world.spawn(
      [Transform, { translation: [0, 0, 3] }],
      ...camera3d({ path: "icicle.forwardPlus" }),
    );

    const entA = app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [MeshRenderer, { mesh: hA, material: 0 }],
    );
    // Place Mesh B far away initially so only Mesh A streams all 3 pages.
    const entB = app.world.spawn(
      [Transform, { translation: [0, 0, -200] }],
      [MeshRenderer, { mesh: hB, material: 0 }],
    );

    app.step(0);
    await client.call("render.ready", {});
    for (let i = 0; i < 10; i++) {
      await flushAsync();
      app.step(0);
    }
    const reportA = await client.call("render.residency", {});
    expect(reportA.streaming?.pages.pinned).toBe(2);
    expect(reportA.streaming?.pages.resident).toBe(4); // A: 3 pages + B: Page 0

    // Swap positions: move A far away (so A's Pages 1 & 2 go unused) and bring B close (requesting B's Pages 1 & 2).
    app.world.insert(entA, Transform, {
      translation: [0, 0, -200],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    app.world.insert(entB, Transform, {
      translation: [0, 0, 0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });

    for (let i = 0; i < 16; i++) {
      await flushAsync();
      await app.world.resource(Renderer)?.session.device.queue.onSubmittedWorkDone();
      app.step(0);
    }

    const reportB = await client.call("render.residency", {});
    expect(reportB.streaming?.pages.pinned).toBe(2);
    expect(reportB.streaming?.counters.evictions).toBeGreaterThanOrEqual(1);
    expect(reportB.geometry.bytes.capacity).toBeLessThanOrEqual(320_000);
    // Mesh B is now rendering cleanly at fine LOD 0.
    const fp = app.world.resource(ForwardPlus);
    const fpStats = await fp?.readClusterStats("camera-0");
    expect(fpStats?.lodDistribution[0]).toBeGreaterThanOrEqual(1);
  } finally {
    await app.dispose();
  }
});

test("device loss rebuilds GeometryPool and GeometryStreamer cleanly, restoring Page 0 and resuming streaming", async () => {
  const { meshBytes, chunks } = buildThreePageStreamedMesh("rebuild");
  const source = makeBakedSource(
    "test.baked",
    { "red.material.toml": redMaterial, "rebuild.mesh": meshBytes },
    Object.fromEntries(Object.entries(chunks).map(([id, bytes]) => [`rebuild.mesh#${id}`, bytes])),
  );

  const app = createApp({
    plugins: [
      TransformPlugin,
      [RenderPlugin, { width: 64, height: 64 }],
      AssetResidencyPlugin,
      ForwardPlusPlugin,
      InspectionPlugin,
      definePlugin({
        name: "test.deviceloss",
        register: [source],
      }),
    ],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
    },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  try {
    const assets = app.world.resource(AssetsResource);
    if (!assets) throw new Error("AssetsResource missing");
    const meshHandle = assets.load("icicle.mesh:rebuild.mesh");
    await assets.settled();

    app.world.spawn(
      [Transform, { translation: [0, 0, 3] }],
      ...camera3d({ path: "icicle.forwardPlus" }),
    );
    app.world.spawn(
      [Transform, { translation: [0, 0, 0] }],
      [MeshRenderer, { mesh: meshHandle, material: 0 }],
    );

    app.step(0);
    await client.call("render.ready", {});
    for (let i = 0; i < 10; i++) {
      await flushAsync();
      app.step(0);
    }
    expect((await client.call("render.residency", {})).streaming?.pages.resident).toBe(3);

    // Simulate GPU device loss.
    const oldRenderer = app.world.resource(Renderer);
    oldRenderer?.session.device.destroy();

    // Wait for rebuild on new GPU Session generation.
    for (let i = 0; i < 30; i++) {
      await flushAsync();
      const cur = app.world.resource(Renderer);
      if (cur && cur !== oldRenderer && !cur.rebuilding) break;
    }
    const newRenderer = app.world.resource(Renderer);
    expect(newRenderer).not.toBe(oldRenderer);
    expect(newRenderer?.rebuilding).toBe(false);

    // Right after rebuild, only Page 0 is restored (loads counter reset to 0 on new session).
    const rightAfter = await client.call("render.residency", {});
    expect(rightAfter.streaming?.pages.pinned).toBe(1);
    expect(rightAfter.streaming?.pages.resident).toBe(1);
    expect(rightAfter.streaming?.counters.loads).toBe(0);

    // Subsequent frames automatically stream Pages 1 & 2 back in on the new GPU Session.
    app.step(0);
    await client.call("render.ready", {});
    for (let i = 0; i < 12; i++) {
      await flushAsync();
      app.step(0);
    }
    const afterResume = await client.call("render.residency", {});
    expect(afterResume.streaming?.pages.resident).toBe(3);
    expect(afterResume.streaming?.counters.loads).toBe(2);
  } finally {
    await app.dispose();
  }
});
