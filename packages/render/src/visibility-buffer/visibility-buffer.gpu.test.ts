import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  Transform,
  tomlText,
} from "@icicle-engine/core";
import { createGpuSession, createRenderGraph } from "@icicle-engine/gpu";
import { expect, test } from "vitest";
import { type CameraView, camera3d, projectionMatrix } from "../extract/camera.ts";
import { MeshRenderer } from "../extract/mesh-renderer.ts";
import { RenderPlugins } from "../extract/render-plugins.ts";
import { defaultLighting } from "../extract/scene-lighting.ts";
import { compositeFeature } from "../features/composite.ts";
import { createForwardPlus, forwardPlusPath } from "../forward-plus/forward-plus.ts";
import {
  pbrShadingModel,
  toonShadingModel,
  unlitShadingModel,
} from "../forward-plus/shading-models.ts";
import { readMaterial } from "../materials/material.ts";
import { defineShadingModel, type ShadingModel } from "../materials/shading-model.ts";
import { encodeBakedMesh } from "../pools/baked-mesh.ts";
import { GeometryPool, type MeshData } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { decode } from "../test/decode.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";
import { barycentricsLibrary } from "./barycentrics.wesl.ts";
import { createVisibilityBuffer, visibilityBufferPath } from "./visibility-buffer.ts";

function quadMesh(size = 1, z = 0, lodLevel = 0): MeshData {
  const s = size;
  const positions = new Float32Array([-s, -s, z, s, -s, z, s, s, z, -s, s, z]);
  const normals = new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat());
  const attributes = new Uint32Array(12);
  const uv = new Float32Array(attributes.buffer);
  const uvs = [0, 1, 1, 1, 1, 0, 0, 0];
  for (let i = 0; i < 4; i++) {
    uv[i * 3] = uvs[i * 2] as number;
    uv[i * 3 + 1] = uvs[i * 2 + 1] as number;
    attributes[i * 3 + 2] = 0xffffffff;
  }
  const clusterLod = new Uint32Array(12);
  const lodF = new Float32Array(clusterLod.buffer);
  lodF.set([0, 0, z, s * 1.5, 0, 0, z, s * 1.5, 0, -1], 0);
  clusterLod[10] = (lodLevel & 0xff) | 0x300;
  return {
    bounds: new Float32Array([-s, -s, z - 0.01, s, s, z + 0.01]),
    sections: [{ firstCluster: 0, clusterCount: 1, leafClusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 4, 2]),
    clusterBounds: new Float32Array([0, 0, z, s * 1.5, 0, 0, 1, 0.1]),
    clusterLod,
    clusterVertices: new Uint32Array([0, 1, 2, 3]),
    clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
    positions,
    normals,
    attributes,
  };
}

function makeCamera(
  target: GPUTexture,
  path: typeof forwardPlusPath,
  size: number,
  z = 4,
): CameraView {
  return {
    id: "main",
    camera: 1,
    window: "main",
    order: 0,
    path,
    target,
    viewport: [0, 0, size, size],
    clearColor: [0.05, 0.05, 0.08, 1],
    layers: 1,
    projection: projectionMatrix(
      {
        kind: "perspective",
        fovY: Math.PI / 3,
        near: 0.1,
        far: 100,
        scaling: "fixedHeight",
        pixelsPerUnit: 100,
        height: 10,
        matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
      },
      size,
      size,
    ),
    transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, z],
  };
}

async function readRgba(device: GPUDevice, texture: GPUTexture): Promise<Uint8Array> {
  const bytesPerRow = Math.ceil((texture.width * 4) / 256) * 256;
  const buf = device.createBuffer({
    size: bytesPerRow * texture.height,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const enc = device.createCommandEncoder();
  enc.copyTextureToBuffer({ texture }, { buffer: buf, bytesPerRow }, [
    texture.width,
    texture.height,
  ]);
  device.queue.submit([enc.finish()]);
  await buf.mapAsync(GPUMapMode.READ);
  const mapped = new Uint8Array(buf.getMappedRange());
  const out = new Uint8Array(texture.width * texture.height * 4);
  for (let y = 0; y < texture.height; y++) {
    out.set(
      mapped.subarray(y * bytesPerRow, y * bytesPerRow + texture.width * 4),
      y * texture.width * 4,
    );
  }
  buf.unmap();
  buf.destroy();
  return out;
}

test("homogeneous analytic barycentrics match perspective-correct finite differences even when a vertex is behind the near plane", async () => {
  const session = await createGpuSession(navigator.gpu);
  // Two triangles: (0) tilted perspective triangle; (1) near-plane-crossing triangle (p0.w < 0).
  const out = await decode(
    session,
    [barycentricsLibrary],
    /* wgsl */ `
import icicle_barycentrics::calc_bary_deriv;

@group(0) @binding(0) var<storage, read_write> out: array<f32>;

@compute @workgroup_size(1) fn main(@builtin(workgroup_id) id: vec3u) {
  let vp = vec2f(100.0, 100.0);
  let ndc = vec2f(0.1, -0.2);
  let eps_x = vec2f(1e-3, 0.0);
  let eps_y = vec2f(0.0, 1e-3);
  var p0: vec4f;
  var p1: vec4f;
  var p2: vec4f;
  if (id.x == 0u) {
    p0 = vec4f(-1.2, -0.8, 0.5, 1.0);
    p1 = vec4f( 2.4, -1.6, 0.3, 2.0);
    p2 = vec4f(-1.5,  3.6, 0.2, 3.0);
  } else {
    // Vertex 0 has w = -0.5 (behind the camera!), yet pixel ndc = (0.1, -0.2) lies in front.
    p0 = vec4f( 0.5,  0.5, 1.5, -0.5);
    p1 = vec4f( 2.0, -2.0, 0.4,  2.0);
    p2 = vec4f(-2.0,  2.0, 0.4,  2.0);
  }
  let b = calc_bary_deriv(p0, p1, p2, ndc, vp);
  let bx_p = calc_bary_deriv(p0, p1, p2, ndc + eps_x, vp).lambda;
  let bx_m = calc_bary_deriv(p0, p1, p2, ndc - eps_x, vp).lambda;
  let by_p = calc_bary_deriv(p0, p1, p2, ndc + eps_y, vp).lambda;
  let by_m = calc_bary_deriv(p0, p1, p2, ndc - eps_y, vp).lambda;
  // Convert d/d(ndc) to d/d(pixel): dndc.x/dpx = 2/W, dndc.y/dpy = -2/H.
  let fd_x = (bx_p - bx_m) / (2.0 * eps_x.x) * (2.0 / vp.x);
  let fd_y = (by_p - by_m) / (2.0 * eps_y.y) * (-2.0 / vp.y);
  let o = id.x * 10u;
  out[o + 0u] = b.lambda.x + b.lambda.y + b.lambda.z;
  out[o + 1u] = select(0.0, 1.0, b.front_facing);
  out[o + 2u] = max(abs(b.ddx.x - fd_x.x), max(abs(b.ddx.y - fd_x.y), abs(b.ddx.z - fd_x.z)));
  out[o + 3u] = max(abs(b.ddy.x - fd_y.x), max(abs(b.ddy.y - fd_y.y), abs(b.ddy.z - fd_y.z)));
  // Check exact NDC reconstruction from homogeneous interpolation.
  let interp = p0 * b.lambda.x + p1 * b.lambda.y + p2 * b.lambda.z;
  let recon = interp.xy / interp.w;
  out[o + 4u] = length(recon - ndc);
}
`,
    [],
    2,
    20,
  );
  session.device.destroy();

  for (const t of [0, 1]) {
    const o = t * 10;
    expect(Math.abs((out[o] as number) - 1)).toBeLessThan(1e-5);
    expect(out[o + 2]).toBeLessThan(1e-4);
    expect(out[o + 3]).toBeLessThan(1e-4);
    expect(out[o + 4]).toBeLessThan(1e-5);
  }
  expect(out[1]).toBe(1); // CCW triangle 0 is front-facing.
});

test.each(["T1", "T0"] as const)(
  "icicle.visibilityBuffer matches icicle.forwardPlus across PBR, Toon+Outline, and Unlit at %s",
  async (tier) => {
    const session = await createGpuSession(navigator.gpu, { tier });
    const { device } = session;
    const size = 64;
    const fpTarget = device.createTexture({
      size: [size, size],
      format: "rgba8unorm",
      usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
    });
    const vbTarget = device.createTexture({
      size: [size, size],
      format: "rgba8unorm",
      usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
    });

    const geometry = new GeometryPool(session);
    const instances = new InstancePool();
    const textures = new TextureTable();
    const pages = new TexturePages(session, {
      renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
      bindGroup: 1,
    });
    const models = [pbrShadingModel, toonShadingModel, unlitShadingModel];
    const viewsObj = { views: [] as CameraView[] };

    const fp = createForwardPlus({
      session,
      models,
      geometry,
      instances,
      textures,
      pages,
      views: viewsObj,
      frame: { lighting: defaultLighting, time: 0 },
    });
    const vb = createVisibilityBuffer({
      session,
      models,
      geometry,
      instances,
      textures,
      pages,
      materials: fp.materials,
      views: viewsObj,
      frame: { lighting: defaultLighting, time: 0 },
    });

    const pbrMat = fp.materials.add(
      readMaterial(
        {
          shadingModel: "icicle.pbr@1",
          params: { baseColorFactor: [0.85, 0.25, 0.2, 1], roughnessFactor: 0.4 },
        },
        models,
      ),
    );
    const toonMat = fp.materials.add(
      readMaterial(
        {
          shadingModel: "icicle.toon@1",
          params: {
            baseColorFactor: [0.2, 0.7, 0.9, 1],
            shadeColorFactor: [0.08, 0.2, 0.4],
            outlineWidthMode: "worldCoordinates",
            outlineWidthFactor: 0.08,
            outlineColorFactor: [0.05, 0.05, 0.05],
          },
        },
        models,
      ),
    );
    const unlitMat = fp.materials.add(
      readMaterial(
        {
          shadingModel: "icicle.unlit@1",
          params: { baseColorFactor: [0.9, 0.85, 0.15, 1] },
        },
        models,
      ),
    );

    const mesh = geometry.add(quadMesh(0.7, 0));
    const place = (entity: number, x: number, y: number, z: number, material: number) => {
      const slot = instances.allocate(entity, 1);
      instances.write(slot, {
        world: [1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z],
        bounds: mesh.bounds,
        firstCluster: mesh.sections[0]?.firstCluster ?? 0,
        clusterCount: 1,
        leafClusterCount: 1,
        material,
        flags: 0,
        deformVertexBase: mesh.vertexBase,
        staticVertexBase: mesh.staticVertexBase,
        instanceData: 0,
      });
    };
    place(1, -1.1, 0.75, 0.0, pbrMat);
    place(2, 1.1, 0.75, 0.05, toonMat);
    place(3, 0, -0.85, 0.1, unlitMat);

    const stubs = [
      compositeFeature(session),
      { id: "icicle.motion_vectors", setup() {} },
      { id: "icicle.sky", setup() {} },
      { id: "icicle.upscale", setup() {} },
      { id: "icicle.view_mode", setup() {} },
      { id: "icicle.grid", setup() {} },
      { id: "icicle.highlight", setup() {} },
      { id: "icicle.debug_draw", setup() {} },
    ];
    const fpGraph = createRenderGraph(session, { features: [...fp.features, ...stubs] });
    const vbGraph = createRenderGraph(session, { features: [...vb.features, ...stubs] });

    const fpView = makeCamera(fpTarget, forwardPlusPath, size, 4.5);
    const vbView = makeCamera(vbTarget, visibilityBufferPath, size, 4.5);

    viewsObj.views = [fpView];
    fpGraph.render([fpView]);
    await fp.ready();
    device.pushErrorScope("validation");
    fpGraph.render([fpView]);
    expect(await device.popErrorScope()).toBeNull();

    viewsObj.views = [vbView];
    vbGraph.render([vbView]);
    await vb.ready();
    device.pushErrorScope("validation");
    vbGraph.render([vbView]);
    expect(await device.popErrorScope()).toBeNull();

    const fpPixels = await readRgba(device, fpTarget);
    const vbPixels = await readRgba(device, vbTarget);
    let maxDiff = 0;
    let nonBgCount = 0;
    for (let i = 0; i < fpPixels.length; i += 4) {
      if (
        (fpPixels[i] as number) > 40 ||
        (fpPixels[i + 1] as number) > 40 ||
        (fpPixels[i + 2] as number) > 40
      ) {
        nonBgCount++;
      }
      for (let c = 0; c < 4; c++) {
        const d = Math.abs((fpPixels[i + c] as number) - (vbPixels[i + c] as number));
        if (d > maxDiff) maxDiff = d;
      }
    }
    expect(nonBgCount).toBeGreaterThan(200);
    expect(maxDiff).toBeLessThanOrEqual(4);
    device.destroy();
  },
);

test("VisibilityBufferPlugin integrates with RenderPlugins, render.pick, and clusters/lod/triangles View Modes", async () => {
  const meshBytes = encodeBakedMesh({
    ...quadMesh(1.5, 0, 2),
    sections: [
      {
        material: "icicle.material:mat.material",
        firstCluster: 0,
        clusterCount: 1,
        leafClusterCount: 1,
      },
    ],
  });
  const matBytes = new TextEncoder().encode(
    tomlText({
      shadingModel: "icicle.pbr@1",
      params: { baseColorFactor: [0.8, 0.3, 0.2, 1] },
    }),
  );
  const Scene = definePlugin({
    name: "vis.test",
    register: [
      memoryAssetSource("vis.files", {
        "quad.mesh": meshBytes,
        "mat.material": matBytes,
      }),
    ],
  });

  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      writeImage: async () => {},
    },
    configure: { "icicle.render": { width: 64, height: 64 } },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const cam = app.world.spawn(...camera3d({ path: "icicle.visibilityBuffer" }), [
    Transform,
    { translation: [0, 0, 4] },
  ]);
  expect(cam).toBeGreaterThanOrEqual(0);
  const meshHandle = app.assets.load("icicle.mesh:quad.mesh");
  const box = app.world.spawn([MeshRenderer, { mesh: meshHandle }], [Transform]);

  // Step until mesh & material are resident and pipelines are ready.
  await app.assets.settled();
  app.step(1 / 60);
  await client.call("render.ready", {});
  app.step(1 / 60);

  // Pick at center hits the box Entity.
  const picked = await client.call("render.pick", { x: 32, y: 32 });
  expect(picked).toMatchObject({ entity: box });

  // Verify clusters, lod, and triangles View Modes all render distinct non-blank frames.
  const hashes = new Map<string, string>();
  for (const mode of ["lit", "clusters", "lod", "triangles"] as const) {
    await client.call("render.set_view_mode", { mode });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);
    const shot = await client.call("render.screenshot", { inline: "preview" });
    expect(shot.likelyBlank).toBe(false);
    hashes.set(mode, shot.pixelHash);
  }
  // Triangles mode colors the 2 triangles differently from single-cluster clusters mode and LOD 2 yellow lod mode.
  expect(hashes.get("clusters")).not.toBe(hashes.get("triangles"));
  expect(hashes.get("lod")).not.toBe(hashes.get("lit"));

  await app.dispose();
});

function twoClusterMesh(): MeshData {
  // Two stacked non-overlapping quads: cluster 0 below y=0, cluster 1 above y=0 (2 triangles each).
  const positions = new Float32Array([
    -0.65, -0.75, 0, 0.65, -0.75, 0, 0.65, -0.05, 0, -0.65, -0.05, 0, -0.65, 0.05, 0, 0.65, 0.05, 0,
    0.65, 0.75, 0, -0.65, 0.75, 0,
  ]);
  const normals = new Float32Array(Array.from({ length: 8 }, () => [0, 0, 1, 1, 0, 0, 1]).flat());
  const attributes = new Uint32Array(24);
  const uv = new Float32Array(attributes.buffer);
  const quadUvs = [0, 1, 1, 1, 1, 0, 0, 0];
  for (let i = 0; i < 8; i++) {
    uv[i * 3] = quadUvs[(i % 4) * 2] as number;
    uv[i * 3 + 1] = quadUvs[(i % 4) * 2 + 1] as number;
    attributes[i * 3 + 2] = 0xffffffff;
  }
  const clusterLod = new Uint32Array(24);
  const lodF = new Float32Array(clusterLod.buffer);
  lodF.set([0, -0.4, 0, 1.0, 0, -0.4, 0, 1.0, 0, -1], 0);
  clusterLod[10] = 0x300;
  lodF.set([0, 0.4, 0, 1.0, 0, 0.4, 0, 1.0, 0, -1], 12);
  clusterLod[22] = 0x300;
  return {
    bounds: new Float32Array([-0.65, -0.75, -0.01, 0.65, 0.75, 0.01]),
    sections: [{ firstCluster: 0, clusterCount: 2, leafClusterCount: 2 }],
    clusters: new Uint32Array([0, 0, 4, 2, 4, 6, 4, 2]),
    clusterBounds: new Float32Array([0, -0.4, 0, 1.0, 0, 0, 1, 0.1, 0, 0.4, 0, 1.0, 0, 0, 1, 0.1]),
    clusterLod,
    clusterVertices: new Uint32Array([0, 1, 2, 3, 4, 5, 6, 7]),
    clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3, 0, 1, 2, 0, 2, 3]),
    positions,
    normals,
    attributes,
  };
}

test("triangles View Mode produces stable per-triangle colors across stationary frames and visible-cluster index shifts", async () => {
  const size = 64;
  const written = new Map<string, Uint8Array>();
  const meshBytes = encodeBakedMesh({
    ...twoClusterMesh(),
    sections: [
      {
        material: "icicle.material:mat.material",
        firstCluster: 0,
        clusterCount: 2,
        leafClusterCount: 2,
      },
    ],
  });
  const matBytes = new TextEncoder().encode(
    tomlText({
      shadingModel: "icicle.pbr@1",
      params: { baseColorFactor: [0.8, 0.3, 0.2, 1] },
    }),
  );
  const Scene = definePlugin({
    name: "vis.triangles",
    register: [
      memoryAssetSource("vis.triangles.files", {
        "two-cluster.mesh": meshBytes,
        "mat.material": matBytes,
      }),
    ],
  });

  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      async writeImage(path, image) {
        written.set(path, new Uint8Array(image.data));
      },
    },
    configure: { "icicle.render": { width: size, height: size } },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  app.world.spawn(...camera3d({ path: "icicle.visibilityBuffer" }), [
    Transform,
    { translation: [0, 0, 5] },
  ]);
  const meshHandle = app.assets.load("icicle.mesh:two-cluster.mesh");
  // Spawn decoy first so culling it shifts visible-cluster indices of the stationary instances.
  const decoy = app.world.spawn(
    [MeshRenderer, { mesh: meshHandle }],
    [Transform, { translation: [0, 1.65, 0] }],
  );
  app.world.spawn([MeshRenderer, { mesh: meshHandle }], [Transform, { translation: [-1, 0, 0] }]);
  app.world.spawn([MeshRenderer, { mesh: meshHandle }], [Transform, { translation: [1, 0, 0] }]);

  await app.assets.settled();
  await client.call("render.set_view_mode", { mode: "triangles" });
  app.step(1 / 60);
  await client.call("render.ready", {});
  app.step(1 / 60);

  const capture = async (name: string) => {
    const shot = await client.call("render.screenshot", { name });
    expect(shot.likelyBlank).toBe(false);
    return { hash: shot.pixelHash, pixels: written.get(shot.path) as Uint8Array };
  };

  // Stationary multi-frame stability: consecutive frames must produce identical pixel hashes.
  const first = await capture("frame-0");
  for (let frame = 1; frame <= 3; frame++) {
    app.step(1 / 60);
    const next = await capture(`frame-${frame}`);
    expect(next.hash).toBe(first.hash);
  }

  const rgbAt = (pixels: Uint8Array, x: number, y: number): string => {
    const o = (y * size + x) * 4;
    return `${pixels[o]},${pixels[o + 1]},${pixels[o + 2]}`;
  };

  // Sample all 4 triangles (2 clusters x 2 triangles) on left and right instances.
  const leftSamples: readonly (readonly [number, number])[] = [
    [10, 23], // cluster 1, tri 1
    [24, 29], // cluster 1, tri 0
    [10, 35], // cluster 0, tri 1
    [24, 41], // cluster 0, tri 0
  ];
  const rightSamples: readonly (readonly [number, number])[] = [
    [40, 23],
    [54, 29],
    [40, 35],
    [54, 41],
  ];
  const leftColors = leftSamples.map(([x, y]) => rgbAt(first.pixels, x, y));
  const rightColors = rightSamples.map(([x, y]) => rgbAt(first.pixels, x, y));

  for (const c of [...leftColors, ...rightColors]) {
    expect(c).not.toBe("0,0,0");
  }
  // All 4 triangles of an instance have distinct colors, and the second instance gets distinct colors.
  expect(new Set(leftColors).size).toBe(4);
  expect(new Set(rightColors).size).toBe(4);
  for (let i = 0; i < 4; i++) {
    expect(leftColors[i]).not.toBe(rightColors[i]);
  }

  // Move decoy outside the frustum to shift visible-cluster indices; stationary instances must keep exact colors.
  app.world.insert(decoy, Transform, { translation: [100, 0, 0] });
  app.step(1 / 60);
  app.step(1 / 60);
  const afterShift = await capture("after-shift");

  const leftAfter = leftSamples.map(([x, y]) => rgbAt(afterShift.pixels, x, y));
  const rightAfter = rightSamples.map(([x, y]) => rgbAt(afterShift.pixels, x, y));
  expect(leftAfter).toEqual(leftColors);
  expect(rightAfter).toEqual(rightColors);

  // Entire lower band containing both stationary instances must remain bit-for-bit unchanged.
  const bandStart = 20 * size * 4;
  expect(afterShift.pixels.subarray(bandStart)).toEqual(first.pixels.subarray(bandStart));

  await app.dispose();
});

test("icicle.visibilityBuffer supports alpha-masked cutouts and Two-Pass HZB occlusion/disocclusion", async () => {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const size = 64;
  const target = device.createTexture({
    size: [size, size],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });

  const geometry = new GeometryPool(session);
  const instances = new InstancePool();
  const textures = new TextureTable();
  const pages = new TexturePages(session, {
    renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
    bindGroup: 1,
  });
  const models = [pbrShadingModel, unlitShadingModel];
  const viewsObj = { views: [] as CameraView[] };

  const vb = createVisibilityBuffer({
    session,
    models,
    geometry,
    instances,
    textures,
    pages,
    views: viewsObj,
    frame: { lighting: defaultLighting, time: 0 },
  });

  // Alpha-masked material with alpha < alphaCutoff is discarded by visRaster, leaving background.
  const transparentCutout = vb.materials.add(
    readMaterial(
      {
        shadingModel: "icicle.pbr@1",
        renderState: { alphaMode: "mask", alphaCutoff: 0.5 },
        params: { baseColorFactor: [1, 0, 0, 0.2] },
      },
      models,
    ),
  );
  const opaqueWallMat = vb.materials.add(
    readMaterial(
      {
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [0.1, 0.8, 0.2, 1] },
      },
      models,
    ),
  );
  const hiddenMat = vb.materials.add(
    readMaterial(
      {
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [0.1, 0.2, 0.95, 1] },
      },
      models,
    ),
  );

  const wallMesh = geometry.add(quadMesh(2.0, 0));
  const targetMesh = geometry.add(quadMesh(0.5, 0));
  const cutoutSlot = instances.allocate(1, 1);
  instances.write(cutoutSlot, {
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 2.0],
    bounds: targetMesh.bounds,
    firstCluster: targetMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    leafClusterCount: 1,
    material: transparentCutout,
    flags: 0,
    deformVertexBase: targetMesh.vertexBase,
    staticVertexBase: targetMesh.staticVertexBase,
    instanceData: 0,
  });
  const wallSlot = instances.allocate(2, 1);
  instances.write(wallSlot, {
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 1.0],
    bounds: wallMesh.bounds,
    firstCluster: wallMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    leafClusterCount: 1,
    material: opaqueWallMat,
    flags: 0,
    deformVertexBase: wallMesh.vertexBase,
    staticVertexBase: wallMesh.staticVertexBase,
    instanceData: 0,
  });
  const behindSlot = instances.allocate(3, 1);
  instances.write(behindSlot, {
    world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, -1.0],
    bounds: targetMesh.bounds,
    firstCluster: targetMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    leafClusterCount: 1,
    material: hiddenMat,
    flags: 0,
    deformVertexBase: targetMesh.vertexBase,
    staticVertexBase: targetMesh.staticVertexBase,
    instanceData: 0,
  });

  const graph = createRenderGraph(session, {
    features: [
      ...vb.features,
      compositeFeature(session),
      { id: "icicle.motion_vectors", setup() {} },
      { id: "icicle.sky", setup() {} },
      { id: "icicle.upscale", setup() {} },
      { id: "icicle.view_mode", setup() {} },
      { id: "icicle.grid", setup() {} },
      { id: "icicle.highlight", setup() {} },
      { id: "icicle.debug_draw", setup() {} },
    ],
  });
  const view = makeCamera(target, visibilityBufferPath, size, 4.5);
  viewsObj.views = [view];

  // Frame 1: warm up pipelines + seed HZB with the green opaque wall (cutout in front is discarded!).
  graph.render([view]);
  await vb.ready();
  instances.advancePrevWorlds();
  graph.render([view]);

  // Frame 2: behindSlot is occluded by wallSlot in prevHzb and midHzb.
  instances.advancePrevWorlds();
  graph.render([view]);
  const occludedStats = await vb.readClusterStats(view.id);
  expect(occludedStats.culledHzb).toBeGreaterThanOrEqual(1);
  // Center pixel is green wall (NOT red cutout, proving alpha_test discarded it).
  const pxWall = await readRgba(device, target);
  const mid = (32 * size + 32) * 4;
  expect(pxWall[mid + 1]).toBeGreaterThan((pxWall[mid] as number) + 80);

  // Frame 3: move wall out of view; behindSlot is occluded in prevHzb, rescued by Pass 2 visRaster!
  instances.write(wallSlot, {
    world: [1, 0, 0, 20, 0, 1, 0, 0, 0, 0, 1, 1.0],
    bounds: wallMesh.bounds,
    firstCluster: wallMesh.sections[0]?.firstCluster ?? 0,
    clusterCount: 1,
    leafClusterCount: 1,
    material: opaqueWallMat,
    flags: 0,
    deformVertexBase: wallMesh.vertexBase,
    staticVertexBase: wallMesh.staticVertexBase,
    instanceData: 0,
  });
  instances.advancePrevWorlds();
  graph.render([view]);
  const rescuedStats = await vb.readClusterStats(view.id);
  expect(rescuedStats.visiblePass2).toBeGreaterThanOrEqual(1);
  const pxBehind = await readRgba(device, target);
  expect(pxBehind[mid + 2]).toBeGreaterThan((pxBehind[mid + 1] as number) + 80);

  device.destroy();
});

const greens = Array.from({ length: 9 }, (_, i) => `green${i}`);
const acmeColors = {
  ...Object.fromEntries(["green", ...greens].map((name) => [name, "vec3f(0.0, 0.6, 0.0)"])),
  blue: "vec3f(0.0, 0.0, 0.6)",
  broken: "oops",
};
const acme = {
  name: "acme",
  edition: "2026_pre",
  modules: Object.fromEntries(
    Object.entries(acmeColors).map(([name, color]) => [
      `./${name}.wesl`,
      `
import acme_${name}_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
struct Surface { color: vec3f }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(${color}); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(s.color, 1.0); }
`,
    ]),
  ),
};
const acmeModel = (name: string, switches: readonly string[] = []) =>
  defineShadingModel({
    id: `acme.${name}`,
    version: 1,
    shader: { library: acme, module: `acme::${name}` },
    schema: {},
    switches: [...switches],
  });
const green = acmeModel("green");
const blue = acmeModel("blue");

/** A quad over the middle of a View, drawn by the Visibility Buffer or by forward+. */
async function quadScene(models: readonly ShadingModel[], path = visibilityBufferPath) {
  const session = await createGpuSession(navigator.gpu);
  const { device } = session;
  const size = 32;
  const target = device.createTexture({
    size: [size, size],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  const ids = device.createBuffer({
    size: 256 * size,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.COPY_SRC,
  });
  const geometry = new GeometryPool(session);
  const instances = new InstancePool();
  const textures = new TextureTable();
  const pages = new TexturePages(session, {
    renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
    bindGroup: 1,
  });
  const create = path === visibilityBufferPath ? createVisibilityBuffer : createForwardPlus;
  const made = create({
    session,
    models,
    geometry,
    instances,
    textures,
    pages,
    views: { views: [] },
    frame: { lighting: defaultLighting, time: 0 },
  });
  const graph = createRenderGraph(session, {
    features: [
      ...made.features,
      compositeFeature(session),
      {
        id: "test.ids",
        after: ["icicle.visResolve", "icicle.opaque"],
        before: ["icicle.tonemap"],
        setup(graph) {
          const id = graph.published("icicle.sceneId");
          const out = graph.importBuffer("ids", ids);
          graph.output(out);
          graph.copyPass(
            "ids",
            { reads: [[id, "copy-src"]], writes: [[out, "copy-dst"]] },
            (encoder, r) =>
              encoder.copyTextureToBuffer(
                { texture: r.texture(id) },
                { buffer: r.buffer(out), bytesPerRow: 256 },
                [size, size],
              ),
          );
        },
      },
    ],
  });
  const view = makeCamera(
    target,
    { ...path, features: [...made.features.map((f) => f.id), "test.ids", "icicle.tonemap"] },
    size,
    3,
  );
  const mesh = geometry.add(quadMesh(0.5));
  return {
    session,
    /** The Material Table slot of a new Material of `model`. */
    material: (model: ShadingModel, switches: Readonly<Record<string, boolean>> = {}) =>
      made.materials.add(readMaterial({ shadingModel: `${model.id}@1`, switches }, [...models])),
    /** The middle's instance slot, which shows a quad of `material`. */
    show(material: number, slot = instances.allocate(instances.length + 1, 1)): number {
      instances.write(slot, {
        world: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0],
        bounds: mesh.bounds,
        firstCluster: mesh.sections[0]?.firstCluster ?? 0,
        clusterCount: 1,
        leafClusterCount: 1,
        material,
        flags: 0,
        deformVertexBase: mesh.vertexBase,
        staticVertexBase: mesh.staticVertexBase,
        instanceData: 0,
      });
      return slot;
    },
    hide: (slot: number) => instances.free(slot + 1),
    ready: made.ready,
    /** Renders a frame and reads its middle and its top left corner back. */
    async render() {
      graph.render([view]);
      instances.advancePrevWorlds();
      const middle = (size / 2) * size + size / 2;
      const pixels = new Uint32Array((await readRgba(device, target)).buffer);
      const id = new Uint32Array(
        await session.readBuffer(ids, 256 * (size / 2) + 4 * (size / 2), 4),
      )[0];
      const color = (pixel: number) =>
        [0, 8, 16].map((shift) => ((pixels[pixel] as number) >> shift) & 0xff);
      return { middle: color(middle), corner: color(0), id };
    },
  };
}

test("a Material whose Shading Model fails to compile shows the error color, as forward+ shows it", async () => {
  const shots = [];
  for (const path of [visibilityBufferPath, forwardPlusPath]) {
    const broken = acmeModel("broken");
    const scene = await quadScene([broken], path);
    const slot = scene.show(scene.material(broken));
    await scene.render();
    await scene.ready();
    shots.push({ slot, ...(await scene.render()) });
    scene.session.dispose();
  }
  const [vis, forward] = shots as [(typeof shots)[0], (typeof shots)[0]];
  expect(vis.middle).toEqual(forward.middle);
  expect(vis.middle).not.toEqual(vis.corner);
  expect(vis.id).toBe(vis.slot + 1);
});

test("a Material whose resolve is still compiling shows the clear color under its own Pick ID, not what the last frame left", async () => {
  const scene = await quadScene([green, blue]);
  const first = scene.show(scene.material(green));
  await scene.render();
  await scene.ready();
  await scene.render();
  const shown = await scene.render();
  expect(shown.middle[1]).toBeGreaterThan(100);
  expect(shown.id).toBe(first + 1);

  const second = scene.show(scene.material(blue));
  scene.hide(first);
  const pending = await scene.render();
  expect(pending.middle).toEqual(pending.corner);
  expect(pending.id).toBe(second + 1);
  await scene.ready();
  const settled = await scene.render();
  expect(settled.middle[2]).toBeGreaterThan(100);

  scene.hide(second);
  expect(await scene.render()).toMatchObject({ middle: pending.corner, id: 0 });
  scene.session.dispose();
});

test("a Material past the 64th Shading Bin is shaded", async () => {
  const switches = ["a", "b", "c"];
  const models = greens.map((name) => acmeModel(name, switches));
  const scene = await quadScene(models);
  const materials = models.flatMap((model) =>
    Array.from({ length: 8 }, (_, on) =>
      scene.material(
        model,
        Object.fromEntries(switches.map((name, i) => [name, ((on >> i) & 1) === 1])),
      ),
    ),
  );
  const slot = scene.show(materials[70] as number);
  await scene.render();
  await scene.ready();
  const { middle, id } = await scene.render();
  expect(middle[1]).toBeGreaterThan(100);
  expect(id).toBe(slot + 1);
  scene.session.dispose();
});
