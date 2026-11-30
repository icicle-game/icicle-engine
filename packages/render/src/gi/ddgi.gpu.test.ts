import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  memoryAssetSource,
  type Optional,
  type Plugin,
  serveInspection,
  Transform,
  tomlText,
} from "@icicle-engine/core";
import { expect, test } from "vitest";
import { Camera, camera3d, Projection } from "../extract/camera.ts";
import { GiRuntime, GlobalIllumination } from "../extract/gi-plugin.ts";
import { MeshRenderer } from "../extract/mesh-renderer.ts";
import { defineRenderFeature } from "../extract/render-feature.ts";
import { RenderPlugins } from "../extract/render-plugins.ts";
import { Renderer } from "../extract/renderer.ts";
import { SceneLighting } from "../extract/scene-lighting.ts";
import { ToonPlugin } from "../extract/toon-plugin.ts";
import { RenderViews } from "../extract/views.ts";
import { type BakedMesh, encodeBakedMesh } from "../pools/baked-mesh.ts";

/** Unit cube [-0.5, 0.5]^3 (24 split vertices, 12 triangles, 1 Cluster). */
function unitCubeMesh(materialRef: string): Uint8Array {
  const faces: readonly [readonly [number, number, number][], readonly [number, number, number]][] =
    [
      [
        [
          [-0.5, -0.5, 0.5],
          [0.5, -0.5, 0.5],
          [0.5, 0.5, 0.5],
          [-0.5, 0.5, 0.5],
        ],
        [0, 0, 1],
      ],
      [
        [
          [0.5, -0.5, -0.5],
          [-0.5, -0.5, -0.5],
          [-0.5, 0.5, -0.5],
          [0.5, 0.5, -0.5],
        ],
        [0, 0, -1],
      ],
      [
        [
          [0.5, -0.5, 0.5],
          [0.5, -0.5, -0.5],
          [0.5, 0.5, -0.5],
          [0.5, 0.5, 0.5],
        ],
        [1, 0, 0],
      ],
      [
        [
          [-0.5, -0.5, -0.5],
          [-0.5, -0.5, 0.5],
          [-0.5, 0.5, 0.5],
          [-0.5, 0.5, -0.5],
        ],
        [-1, 0, 0],
      ],
      [
        [
          [-0.5, 0.5, 0.5],
          [0.5, 0.5, 0.5],
          [0.5, 0.5, -0.5],
          [-0.5, 0.5, -0.5],
        ],
        [0, 1, 0],
      ],
      [
        [
          [-0.5, -0.5, -0.5],
          [0.5, -0.5, -0.5],
          [0.5, -0.5, 0.5],
          [-0.5, -0.5, 0.5],
        ],
        [0, -1, 0],
      ],
    ];
  const positions: number[] = [];
  const normals: number[] = [];
  const attributes = new Uint32Array(24 * 3);
  const uvView = new Float32Array(attributes.buffer);
  const clusterVertices = new Uint32Array(24);
  const clusterTriangles: number[] = [];
  const fuvs: readonly [number, number][] = [
    [0, 0],
    [1, 0],
    [1, 1],
    [0, 1],
  ];

  faces.forEach(([pts, n], f) => {
    const base = f * 4;
    for (let i = 0; i < 4; i++) {
      const p = pts[i];
      const uv = fuvs[i];
      if (p) positions.push(p[0], p[1], p[2]);
      normals.push(n[0], n[1], n[2], 1, 0, 0, 1);
      const vi = base + i;
      if (uv) {
        uvView[vi * 3] = uv[0];
        uvView[vi * 3 + 1] = uv[1];
      }
      attributes[vi * 3 + 2] = 0xffffffff;
      clusterVertices[vi] = vi;
    }
    clusterTriangles.push(base, base + 1, base + 2, base, base + 2, base + 3);
  });

  const baked: BakedMesh = {
    bounds: new Float32Array([-0.5, -0.5, -0.5, 0.5, 0.5, 0.5]),
    sections: [{ material: materialRef, firstCluster: 0, clusterCount: 1, leafClusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 24, 12]),
    clusterBounds: new Float32Array([0, 0, 0, Math.sqrt(0.75), 0, 0, 0, 1]),
    clusterVertices,
    clusterTriangles: new Uint8Array(clusterTriangles),
    positions: new Float32Array(positions),
    normals: new Float32Array(normals),
    attributes,
  };
  return encodeBakedMesh(baked);
}

const pbrMat = (
  baseColorFactor: [number, number, number, number],
  emissiveFactor: [number, number, number] = [0, 0, 0],
  roughnessFactor = 0.85,
): string =>
  tomlText({
    shadingModel: "icicle.pbr@2",
    params: { baseColorFactor, metallicFactor: 0, roughnessFactor, emissiveFactor },
  });

const toonMat = (
  baseColorFactor: [number, number, number, number],
  giEqualizationFactor = 0.9,
): string =>
  tomlText({
    shadingModel: "icicle.toon@2",
    params: { baseColorFactor, shadeColorFactor: [0.3, 0.3, 0.3], giEqualizationFactor },
  });

function lookAtQuat(
  eye: readonly [number, number, number],
  target: readonly [number, number, number],
): [number, number, number, number] {
  const fx = target[0] - eye[0];
  const fy = target[1] - eye[1];
  const fz = target[2] - eye[2];
  const fl = Math.hypot(fx, fy, fz) || 1;
  const zx = -fx / fl;
  const zy = -fy / fl;
  const zz = -fz / fl;
  // right = cross(up(0,1,0), z)
  let rx = zz;
  let ry = 0;
  let rz = -zx;
  const rl = Math.hypot(rx, ry, rz) || 1;
  rx /= rl;
  ry /= rl;
  rz /= rl;
  // up = cross(z, right)
  const ux = zy * rz - zz * ry;
  const uy = zz * rx - zx * rz;
  const uz = zx * ry - zy * rx;

  const trace = rx + uy + zz;
  if (trace > 0) {
    const s = 0.5 / Math.sqrt(trace + 1);
    return [(uz - zy) * s, (zx - rz) * s, (ry - ux) * s, 0.25 / s];
  }
  if (rx > uy && rx > zz) {
    const s = 2 * Math.sqrt(1 + rx - uy - zz);
    return [0.25 * s, (ux + ry) / s, (zx + rz) / s, (uz - zy) / s];
  }
  if (uy > zz) {
    const s = 2 * Math.sqrt(1 + uy - rx - zz);
    return [(ux + ry) / s, 0.25 * s, (zy + uz) / s, (zx - rz) / s];
  }
  const s = 2 * Math.sqrt(1 + zz - rx - uy);
  return [(zx + rz) / s, (zy + uz) / s, 0.25 * s, (ry - ux) / s];
}

function meanRegionRgb(
  pixels: Uint8Array,
  width: number,
  x0: number,
  y0: number,
  x1: number,
  y1: number,
): [number, number, number] {
  let r = 0;
  let g = 0;
  let b = 0;
  let n = 0;
  for (let y = y0; y < y1; y++) {
    for (let x = x0; x < x1; x++) {
      const i = (y * width + x) * 4;
      r += pixels[i] ?? 0;
      g += pixels[i + 1] ?? 0;
      b += pixels[i + 2] ?? 0;
      n++;
    }
  }
  return [r / Math.max(n, 1), g / Math.max(n, 1), b / Math.max(n, 1)];
}

/** A Plugin that copies each frame's probes out, and `states`, which reads the last frame's. */
function probeReader() {
  let staging: Optional<GPUBuffer>;
  const feature = defineRenderFeature({
    id: "test.probes",
    create: ({ session, world }) => ({
      id: "test.probes",
      scope: "frame",
      after: ["icicle.gi"],
      setup(graph) {
        const probes = graph.tryPublished("icicle.ddgiProbes");
        const size = 16 * (world.resource(GiRuntime)?.ddgi?.stats().totalProbes ?? 0);
        if (!probes) return;
        staging ??= session.createBuffer({
          label: "test.probes",
          size,
          usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
        });
        const out = graph.importBuffer("test.probes", staging);
        graph.copyPass(
          "test.probes",
          { reads: [[probes, "copy-src"]], writes: [[out, "copy-dst"]] },
          (encoder, r) => encoder.copyBufferToBuffer(r.buffer(probes), r.buffer(out), size),
        );
        graph.output(out);
      },
    }),
  });
  return {
    plugin: definePlugin({ name: "test.probes", register: [feature] }),
    async states(): Promise<Float32Array> {
      if (!staging) throw new Error("No frame published probes");
      await staging.mapAsync(GPUMapMode.READ);
      const states = new Float32Array(staging.getMappedRange().slice(0));
      staging.unmap();
      return states;
    },
  };
}

async function createGiTestApp(
  files: Record<string, Uint8Array | string>,
  size: [number, number] = [64, 64],
  plugins: readonly Plugin[] = [],
) {
  const filesPlugin = definePlugin({
    name: "test.giFiles",
    register: [memoryAssetSource("test.giFiles", files)],
  });
  const app = createApp({
    plugins: [RenderPlugins, ToonPlugin, InspectionPlugin, filesPlugin, ...plugins],
    workers: 1,
    configure: { "icicle.render": { width: size[0], height: size[1] } },
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      async writeImage() {},
    },
  });
  await app.start();
  return app;
}

async function renderFrames(app: ReturnType<typeof createApp>, count: number): Promise<Uint8Array> {
  const renderer = app.world.resource(Renderer);
  const views = app.world.resource(RenderViews);
  if (!renderer || !views) throw new Error("Renderer not initialized");
  for (let i = 0; i < count; i++) {
    app.step(1 / 60);
    await renderer.session.pipelines.ready();
  }
  const tex = views.targets.windows.get("main");
  if (!tex) throw new Error("Main window target missing");
  return renderer.session.readTexture(tex);
}

test("DDGI produces red/green color bleeding, responds to dynamic emitters, matches across forwardPlus and visibilityBuffer, and supports Toon, View Modes and gi.stats", async () => {
  const files: Record<string, Uint8Array | string> = {
    "cube.mesh": unitCubeMesh("icicle.material:white.material.toml"),
    "white.material.toml": pbrMat([0.9, 0.9, 0.9, 1]),
    "red.material.toml": pbrMat([0.9, 0.05, 0.05, 1], [1.8, 0.02, 0.02]),
    "green.material.toml": pbrMat([0.05, 0.9, 0.05, 1], [0.02, 1.8, 0.02]),
    "blue.material.toml": pbrMat([0.05, 0.1, 0.9, 1], [0.02, 0.05, 3.0]),
    "toon.material.toml": toonMat([0.9, 0.9, 0.9, 1], 0.9),
  };

  const app = await createGiTestApp(files, [64, 64]);
  try {
    const mesh = app.assets.load("icicle.mesh:cube.mesh");
    const white = app.assets.load("icicle.material:white.material.toml");
    const red = app.assets.load("icicle.material:red.material.toml");
    const green = app.assets.load("icicle.material:green.material.toml");
    const blue = app.assets.load("icicle.material:blue.material.toml");
    const toon = app.assets.load("icicle.material:toon.material.toml");
    await app.assets.settled();

    // Dim sky/ground and sun so indirect bounce from colored walls dominates.
    app.world.insertResource(SceneLighting, {
      sunDirection: [0, 1, 0],
      sunColor: [0.05, 0.05, 0.05],
      sky: [0.01, 0.01, 0.01],
      ground: [0.01, 0.01, 0.01],
    });

    const spawnBox = (
      pos: [number, number, number],
      scale: [number, number, number],
      material: number,
    ) => {
      const e = app.world.spawn();
      app.world.insert(e, Transform, { translation: pos, scale });
      app.world.insert(e, MeshRenderer, { mesh, material });
      return e;
    };

    // White back wall facing +Z at z = -0.5, white floor at y = -1.5 (all inside the test cascade).
    spawnBox([0, 0, -0.75], [5.5, 3.5, 0.5], white);
    spawnBox([0, -1.5, 0.5], [5.5, 0.5, 5], white);
    // Red left wall at x = -2.2, Green right wall at x = +2.2.
    spawnBox([-2.2, 0, 0.5], [0.5, 3.5, 4], red);
    spawnBox([2.2, 0, 0.5], [0.5, 3.5, 4], green);
    // Toon character box in the middle-bottom.
    spawnBox([0, -0.75, 0.2], [0.7, 0.7, 0.7], toon);
    // Dynamic blue emitter initially parked far away.
    const dynamicEmitter = spawnBox([0, 12, 0], [1.5, 1.5, 1.5], blue);

    // Camera looking at the white back wall from (0, 0.1, 2.8).
    const cam = app.world.spawn(
      ...camera3d(),
      [Projection, { fovY: Math.PI / 3, near: 0.1, far: 100 }],
      [
        Transform,
        {
          translation: [0, 0.1, 2.8],
          rotation: lookAtQuat([0, 0.1, 2.8], [0, 0, -0.5]),
        },
      ],
    );
    const client = createInspectionClient(serveInspection(app));

    // Enable Real-Time GI on fast "test" preset.
    app.world.insertResource(GlobalIllumination, {
      ...app.world.resource(GlobalIllumination),
      enabled: true,
      preset: "test",
      hysteresis: 0.2,
      giIntensity: 1.0,
      debugProbeRadius: 0.18,
    });

    // Step 5 frames so DDGI pipelines compile and converge.
    const fpPixels = await renderFrames(app, 5);
    const leftRgb = meanRegionRgb(fpPixels, 64, 12, 22, 22, 38);
    const rightRgb = meanRegionRgb(fpPixels, 64, 42, 22, 52, 38);
    // Left side near red wall receives strong red color bleeding; right side near green wall receives strong green bleeding.
    expect(leftRgb[0]).toBeGreaterThan(leftRgb[1] * 1.35);
    expect(rightRgb[1]).toBeGreaterThan(rightRgb[0] * 1.35);

    // Check gi.stats Inspection Method reports live active state.
    const stats = await client.call("gi.stats", {});
    expect(stats.enabled).toBe(true);
    expect(stats.preset).toBe("test");
    expect(stats.totalProbes).toBe(256);
    expect(stats.raysPerProbe).toBe(32);
    expect(stats.sdfResolution).toBe(32);
    expect(stats.meshSdf.descriptorsUsed).toBeGreaterThanOrEqual(1);

    // Verify all three GI debug View Modes render non-blank frames cleanly.
    const views = app.world.resource(RenderViews);
    const mainViewId = views?.views[0]?.id ?? "";
    expect(mainViewId.length).toBeGreaterThan(0);

    for (const mode of ["giIrradiance", "giProbes", "globalSdf"] as const) {
      await client.call("render.set_view_mode", { mode });
      const modePixels = await renderFrames(app, 2);
      const uniqueColors = new Set<number>();
      for (let i = 0; i < modePixels.length; i += 16) {
        uniqueColors.add(
          ((modePixels[i] ?? 0) << 16) | ((modePixels[i + 1] ?? 0) << 8) | (modePixels[i + 2] ?? 0),
        );
      }
      expect(uniqueColors.size).toBeGreaterThan(2);
    }

    // Verify giIrradiance mode also shows distinct red-vs-green indirect bleeding.
    await client.call("render.set_view_mode", { mode: "giIrradiance" });
    const irradPixels = await renderFrames(app, 2);
    const irradLeft = meanRegionRgb(irradPixels, 64, 12, 22, 22, 38);
    const irradRight = meanRegionRgb(irradPixels, 64, 42, 22, 52, 38);
    expect(irradLeft[0]).toBeGreaterThan(irradLeft[1] * 1.3);
    expect(irradRight[1]).toBeGreaterThan(irradRight[0] * 1.3);

    // Switch back to lit and test Visibility Buffer parity!
    await client.call("render.set_view_mode", { mode: "lit" });
    const camData = app.world.get(cam, Camera);
    if (camData) app.world.insert(cam, Camera, { ...camData, path: "icicle.visibilityBuffer" });
    const vbPixels = await renderFrames(app, 3);
    const vbLeft = meanRegionRgb(vbPixels, 64, 12, 22, 22, 38);
    const vbRight = meanRegionRgb(vbPixels, 64, 42, 22, 52, 38);
    expect(vbLeft[0]).toBeGreaterThan(vbLeft[1] * 1.35);
    expect(vbRight[1]).toBeGreaterThan(vbRight[0] * 1.35);

    // Dynamic response: move the bright blue emitter right next to the center of the white back wall.
    const beforeCenter = meanRegionRgb(vbPixels, 64, 28, 12, 36, 22);
    app.world.insert(dynamicEmitter, Transform, {
      translation: [0, 0.9, 0.3],
      scale: [1.4, 0.8, 0.6],
    });
    const afterBlue = await renderFrames(app, 4);
    const afterCenter = meanRegionRgb(afterBlue, 64, 28, 12, 36, 22);
    expect(afterCenter[2]).toBeGreaterThan(beforeCenter[2] + 15);
  } finally {
    await app.dispose();
  }
});

test("Chebyshev visibility prevents light leaking through a thin opaque wall and probe relocation pushes probes out of geometry", async () => {
  const files: Record<string, Uint8Array | string> = {
    "cube.mesh": unitCubeMesh("icicle.material:white.material.toml"),
    "white.material.toml": pbrMat([0.9, 0.9, 0.9, 1]),
    "dark.material.toml": pbrMat([0.08, 0.08, 0.08, 1]),
    "bright.material.toml": pbrMat([1, 1, 1, 1], [15.0, 15.0, 15.0]),
  };

  const probes = probeReader();
  const app = await createGiTestApp(files, [48, 48], [probes.plugin]);
  try {
    const mesh = app.assets.load("icicle.mesh:cube.mesh");
    const white = app.assets.load("icicle.material:white.material.toml");
    const dark = app.assets.load("icicle.material:dark.material.toml");
    const bright = app.assets.load("icicle.material:bright.material.toml");
    await app.assets.settled();

    app.world.insertResource(SceneLighting, {
      sunDirection: [0, 1, 0],
      sunColor: [0, 0, 0],
      sky: [0, 0, 0],
      ground: [0, 0, 0],
    });

    const spawnBox = (
      pos: [number, number, number],
      scale: [number, number, number],
      material: number,
    ) => {
      const e = app.world.spawn();
      app.world.insert(e, Transform, { translation: pos, scale });
      app.world.insert(e, MeshRenderer, { mesh, material });
      return e;
    };

    // Enclosed dark room on x in [0, 4], y in [-2, 2], z in [-2, 2]:
    // Thin dividing wall at x = 0 separating the blazing bright chamber (x < 0) from the dark room (x > 0).
    spawnBox([0, 0, 0], [0.4, 5, 5], dark);
    // Remaining walls sealing the dark chamber completely.
    spawnBox([4, 0, 0], [0.5, 5, 5], white); // far wall observed by camera
    spawnBox([2, 2.2, 0], [5, 0.5, 5], dark); // ceiling
    spawnBox([2, -2.2, 0], [5, 0.5, 5], dark); // floor
    spawnBox([2, 0, -2.2], [5, 5, 0.5], dark); // back
    spawnBox([2, 0, 2.2], [5, 5, 0.5], dark); // front

    // Blazing bright emitter right on the other side of the thin wall (x = -1.2).
    spawnBox([-1.2, 0, 0], [1.0, 3.0, 3.0], bright);

    // Solid block at (-3, 0, 0) overlapping probes to verify relocation & inactive classification.
    spawnBox([-3.0, 0, 0], [2.4, 2.4, 2.4], dark);

    // Camera inside the dark room looking at the white inner wall at x = 4.
    const cam = app.world.spawn(
      ...camera3d(),
      [Projection, { fovY: Math.PI / 3, near: 0.1, far: 50 }],
      [
        Transform,
        {
          translation: [1.5, 0, 0],
          rotation: lookAtQuat([1.5, 0, 0], [3.8, 0, 0]),
        },
      ],
    );

    // White wall on the bright side (x = -2.2) so we can verify the bright side IS illuminated.
    spawnBox([-2.2, 0, 0], [0.4, 5, 5], white);

    app.world.insertResource(GlobalIllumination, {
      ...app.world.resource(GlobalIllumination),
      enabled: true,
      preset: "test",
      hysteresis: 0.2,
      relocationEnabled: true,
    });

    const client = createInspectionClient(serveInspection(app));
    const darkPixels = await renderFrames(app, 5);
    expect(await client.call("render.pick", { x: 24, y: 24 })).not.toBeNull();
    const darkMean = meanRegionRgb(darkPixels, 48, 14, 14, 34, 34);
    // Enclosed dark room stays dark despite the 15.0 HDR emitter across the thin wall.
    expect(darkMean[0]).toBeLessThan(35);
    expect(darkMean[1]).toBeLessThan(35);
    expect(darkMean[2]).toBeLessThan(35);

    // Move camera into the bright chamber facing the white wall at x = -2.2 to confirm GI is active there.
    app.world.insert(cam, Transform, {
      translation: [-0.5, 0, 0],
      rotation: lookAtQuat([-0.5, 0, 0], [-2.2, 0, 0]),
    });
    const brightPixels = await renderFrames(app, 3);
    const brightMean = meanRegionRgb(brightPixels, 48, 14, 14, 34, 34);
    expect(brightMean[0]).toBeGreaterThan(darkMean[0] + 60);

    // Read back DDGI probe state buffer to verify relocation offsets stay clamped <= 0.45 spacing and probes relocated.
    const states = await probes.states();

    let relocatedCount = 0;
    let inactiveWithFallback = 0;
    let maxAbsOffset = 0;
    for (let i = 0; i < states.length; i += 4) {
      const ox = states[i] ?? 0;
      const oy = states[i + 1] ?? 0;
      const oz = states[i + 2] ?? 0;
      const w = states[i + 3] ?? 0;
      const isActive = w < 0.5 || (w > 1.5 && w < 2.5);
      if (!isActive) {
        if (w >= 0.5 && w < 1.5) inactiveWithFallback++;
        continue;
      }
      const maxAxis = Math.max(Math.abs(ox), Math.abs(oy), Math.abs(oz));
      if (maxAxis > maxAbsOffset) maxAbsOffset = maxAxis;
      if (maxAxis > 0.01) relocatedCount++;
    }
    expect(relocatedCount).toBeGreaterThan(0);
    expect(inactiveWithFallback).toBeGreaterThan(0);
    expect(maxAbsOffset).toBeLessThanOrEqual(0.451);
  } finally {
    await app.dispose();
  }
});

test("DDGI rendering is deterministic across repeated headless runs", async () => {
  const files: Record<string, Uint8Array | string> = {
    "cube.mesh": unitCubeMesh("icicle.material:white.material.toml"),
    "white.material.toml": pbrMat([0.85, 0.85, 0.85, 1]),
    "amber.material.toml": pbrMat([0.9, 0.5, 0.1, 1], [4.0, 2.0, 0.2]),
  };
  const runOnce = async (): Promise<Uint8Array> => {
    const app = await createGiTestApp(files, [32, 32]);
    try {
      const mesh = app.assets.load("icicle.mesh:cube.mesh");
      const white = app.assets.load("icicle.material:white.material.toml");
      const amber = app.assets.load("icicle.material:amber.material.toml");
      await app.assets.settled();

      const e1 = app.world.spawn();
      app.world.insert(e1, Transform, { translation: [0, 0, -2], scale: [4, 4, 0.5] });
      app.world.insert(e1, MeshRenderer, { mesh, material: white });
      const e2 = app.world.spawn();
      app.world.insert(e2, Transform, { translation: [-1.5, 0, -0.5], scale: [0.5, 3, 3] });
      app.world.insert(e2, MeshRenderer, { mesh, material: amber });

      app.world.spawn(
        ...camera3d(),
        [Projection, { fovY: Math.PI / 3, near: 0.1, far: 50 }],
        [Transform, { translation: [0, 0, 2.5] }],
      );

      app.world.insertResource(GlobalIllumination, {
        ...app.world.resource(GlobalIllumination),
        enabled: true,
        preset: "test",
        hysteresis: 0.5,
      });
      return await renderFrames(app, 4);
    } finally {
      await app.dispose();
    }
  };

  const first = await runOnce();
  const second = await runOnce();
  expect(first).toEqual(second);
});

/** An App lit only by an emissive box's GI, with none of its pipelines compiled yet. */
async function emissiveBoxApp() {
  const app = await createGiTestApp(
    {
      "cube.mesh": unitCubeMesh("icicle.material:white.material.toml"),
      "white.material.toml": pbrMat([0.85, 0.85, 0.85, 1]),
      "amber.material.toml": pbrMat([0.9, 0.5, 0.1, 1], [4.0, 2.0, 0.2]),
    },
    [32, 32],
  );
  const mesh = app.assets.load("icicle.mesh:cube.mesh");
  const white = app.assets.load("icicle.material:white.material.toml");
  const amber = app.assets.load("icicle.material:amber.material.toml");
  await app.assets.settled();
  app.world.spawn(
    [Transform, { translation: [0, 0, -2], scale: [4, 4, 0.5] }],
    [MeshRenderer, { mesh, material: white }],
  );
  app.world.spawn(
    [Transform, { translation: [1.2, 0.5, -0.8], scale: [0.8, 0.8, 0.8] }],
    [MeshRenderer, { mesh, material: amber }],
  );
  app.world.spawn(...camera3d(), [Transform, { translation: [0, 0, 4] }]);
  app.world.insertResource(GlobalIllumination, {
    ...app.world.resource(GlobalIllumination),
    enabled: true,
    preset: "test",
  });
  return { app, client: createInspectionClient(serveInspection(app)) };
}

test("captures and picks leave GI as the Step left it", async () => {
  const plain = await emissiveBoxApp();
  const captured = await emissiveBoxApp();
  for (let i = 0; i < 4; i++) {
    const shown = await renderFrames(plain.app, 1);
    expect(await renderFrames(captured.app, 1)).toEqual(shown);
    const { frameIndex } = await captured.client.call("gi.stats", {});
    await captured.client.call("render.screenshot", {});
    await captured.client.call("render.pick", { x: 16, y: 16 });
    expect((await captured.client.call("gi.stats", {})).frameIndex).toBe(frameIndex);
    captured.app.redraw();
  }
  await plain.app.dispose();
  await captured.app.dispose();
});

test("GI starts from scratch at the first frame its pipelines have compiled for, however many came before", async () => {
  const [early, late] = [await emissiveBoxApp(), await emissiveBoxApp()];
  const images = [];
  for (const [{ app }, pending] of [
    [early, 1],
    [late, 9],
  ] as const) {
    for (let i = 0; i < pending; i++) app.step(1 / 60);
    await app.world.resource(Renderer)?.session.pipelines.ready();
    images.push([await renderFrames(app, 1), await renderFrames(app, 2)]);
  }
  expect(images[1]).toEqual(images[0]);
  await early.app.dispose();
  await late.app.dispose();
});

test("sunlit non-emissive red wall bounces indirect red light onto an unlit white wall and GI rebuilds cleanly after GPU device loss", async () => {
  const files: Record<string, Uint8Array | string> = {
    "cube.mesh": unitCubeMesh("icicle.material:white.material.toml"),
    "white.material.toml": pbrMat([0.9, 0.9, 0.9, 1]),
    "redDiffuse.material.toml": pbrMat([0.95, 0.04, 0.04, 1]),
  };
  const app = await createGiTestApp(files, [48, 48]);
  try {
    const mesh = app.assets.load("icicle.mesh:cube.mesh");
    const white = app.assets.load("icicle.material:white.material.toml");
    const redDiffuse = app.assets.load("icicle.material:redDiffuse.material.toml");
    await app.assets.settled();

    // Strong sun shining down and from +X over the short white wall directly onto the non-emissive red wall.
    app.world.insertResource(SceneLighting, {
      sunDirection: [0.55, 0.8, 0.2],
      sunColor: [10.0, 10.0, 10.0],
      sky: [0.01, 0.01, 0.01],
      ground: [0.01, 0.01, 0.01],
    });

    // Non-emissive red wall facing +X (directly sunlit from above-right).
    const redWall = app.world.spawn();
    app.world.insert(redWall, Transform, { translation: [-1.6, 0, 0], scale: [0.5, 3.0, 4.0] });
    app.world.insert(redWall, MeshRenderer, { mesh, material: redDiffuse });

    // White wall facing -X at x = +1.4 (facing away from sun, receiving ONLY indirect bounce from red wall!).
    const whiteWall = app.world.spawn();
    app.world.insert(whiteWall, Transform, { translation: [1.4, -0.2, 0], scale: [0.5, 2.2, 4.0] });
    app.world.insert(whiteWall, MeshRenderer, { mesh, material: white });

    // Camera between the walls looking toward the white wall (+X).
    app.world.spawn(
      ...camera3d(),
      [Projection, { fovY: Math.PI / 3, near: 0.1, far: 50 }],
      [
        Transform,
        {
          translation: [-0.8, 0, 0],
          rotation: lookAtQuat([-0.8, 0, 0], [1.4, 0, 0]),
        },
      ],
    );

    const client = createInspectionClient(serveInspection(app));
    app.world.insertResource(GlobalIllumination, {
      ...app.world.resource(GlobalIllumination),
      enabled: true,
      preset: "test",
      hysteresis: 0.2,
    });

    const beforeLoss = await renderFrames(app, 5);
    const bounceRgb = meanRegionRgb(beforeLoss, 48, 14, 14, 34, 34);
    expect(await client.call("render.pick", { x: 24, y: 24 })).not.toBeNull();
    expect(bounceRgb[0]).toBeGreaterThan(bounceRgb[1] * 1.4);
    expect(bounceRgb[0]).toBeGreaterThan(25);

    // Trigger GPU device loss and verify GiRuntime + MeshSdfPool rebuild cleanly on generation 2.
    const lostRenderer = app.world.resource(Renderer);
    expect(lostRenderer).toBeDefined();
    if (!lostRenderer) return;
    lostRenderer.session.device.destroy();
    await lostRenderer.session.device.lost;

    // Until the test times out: how soon another device comes depends on the machine's load.
    for (;;) {
      app.step(1 / 60);
      const snap = await client.call("render.graph_snapshot", {}).catch(() => undefined);
      if (snap && snap.generation >= 2) break;
      await new Promise((resolve) => setTimeout(resolve, 10));
    }

    const afterLoss = await renderFrames(app, 5);
    const recoveredRgb = meanRegionRgb(afterLoss, 48, 14, 14, 34, 34);
    expect(recoveredRgb[0]).toBeGreaterThan(recoveredRgb[1] * 1.4);
    expect(recoveredRgb[0]).toBeGreaterThan(25);
    const stats = await client.call("gi.stats", {});
    expect(stats.enabled).toBe(true);
    expect(stats.meshSdf.descriptorsUsed).toBeGreaterThanOrEqual(1);

    // Under a black Scene Lighting the probes gather nothing, and the bounce fades out.
    const black = [0, 0, 0] as const;
    app.world.insertResource(SceneLighting, {
      sunDirection: [0.55, 0.8, 0.2],
      sunColor: black,
      sky: black,
      ground: black,
    });
    const unlit = await renderFrames(app, 16);
    expect(Math.max(...meanRegionRgb(unlit, 48, 14, 14, 34, 34))).toBeLessThan(5);
  } finally {
    await app.dispose();
  }
});

// Over 50 frames of a preset players use: 18 s of CPU on a CPU adapter, over a minute on a busy machine.
test("DDGI converges without divergence at high giIntensity, keeps relocated probes stationary, avoids dark corners, and renders giProbes cleanly", {
  timeout: 180_000,
}, async () => {
  const files: Record<string, Uint8Array | string> = {
    "cube.mesh": unitCubeMesh("icicle.material:neutral.material.toml"),
    "neutral.material.toml": pbrMat([0.88, 0.88, 0.88, 1]),
    "red.material.toml": pbrMat([0.92, 0.12, 0.1, 1]),
    "green.material.toml": pbrMat([0.12, 0.85, 0.15, 1]),
    "strip.material.toml": pbrMat([1.0, 0.95, 0.85, 1], [6.0, 5.0, 3.5]),
  };

  const probes = probeReader();
  const app = await createGiTestApp(files, [64, 48], [probes.plugin]);
  try {
    const mesh = app.assets.load("icicle.mesh:cube.mesh");
    const neutral = app.assets.load("icicle.material:neutral.material.toml");
    const red = app.assets.load("icicle.material:red.material.toml");
    const green = app.assets.load("icicle.material:green.material.toml");
    const strip = app.assets.load("icicle.material:strip.material.toml");
    await app.assets.settled();

    app.world.insertResource(SceneLighting, {
      sunDirection: [0.3, 0.9, 0.25],
      sunColor: [4.0, 3.8, 3.4],
      sky: [0.25, 0.45, 0.9],
      ground: [0.05, 0.05, 0.05],
    });

    const spawnBox = (
      pos: [number, number, number],
      scale: [number, number, number],
      material: number,
    ) => {
      const e = app.world.spawn();
      app.world.insert(e, Transform, { translation: pos, scale });
      app.world.insert(e, MeshRenderer, { mesh, material });
      return e;
    };

    // Cornell-style room with thin walls and skylight opening.
    spawnBox([0, -0.1, 0], [6.4, 0.2, 6.4], neutral); // floor
    spawnBox([0, 4.1, -2.0], [6.4, 0.2, 2.4], neutral); // ceiling-back
    spawnBox([0, 4.1, 2.0], [6.4, 0.2, 2.4], neutral); // ceiling-front
    spawnBox([0, 2.0, -3.1], [6.4, 4.2, 0.2], neutral); // back wall
    spawnBox([-3.1, 2.0, 0], [0.2, 4.2, 6.4], red); // left wall
    spawnBox([3.1, 2.0, 0], [0.2, 4.2, 6.4], green); // right wall
    spawnBox([-2.85, 3.4, -0.5], [0.2, 0.2, 3.2], strip); // emissive strip

    app.world.spawn(
      ...camera3d(),
      [Projection, { fovY: 0.85, near: 0.1, far: 100 }],
      [
        Transform,
        {
          translation: [0, 2.1, 5.0],
          rotation: lookAtQuat([0, 2.1, 5.0], [0, 1.8, -3.0]),
        },
      ],
    );

    // Deliberately set giIntensity = 2.0 (> 1.0) + bounceIntensity = 0.9 to test energy conservation.
    app.world.insertResource(GlobalIllumination, {
      ...app.world.resource(GlobalIllumination),
      enabled: true,
      preset: "low",
      giIntensity: 2.0,
      hysteresis: 0.95,
      normalBias: 0.04,
      viewBias: 0.1,
      bounceIntensity: 0.9,
      relocationEnabled: true,
      debugProbeRadius: 0.16,
    });

    const client = createInspectionClient(serveInspection(app));

    const renderer = app.world.resource(Renderer);
    if (!renderer) throw new Error("Renderer missing");

    // Warm up to steady state.
    const f15 = await renderFrames(app, 15);
    const probesA = await probes.states();
    const f50 = await renderFrames(app, 35);
    const probesB = await probes.states();
    const f51 = await renderFrames(app, 1);

    // 1) Relocated probes must remain 100% stationary in a static scene (zero oscillation).
    let maxProbeDelta = 0;
    for (let i = 0; i < probesA.length; i++) {
      const d = Math.abs((probesB[i] ?? 0) - (probesA[i] ?? 0));
      if (d > maxProbeDelta) maxProbeDelta = d;
    }
    expect(maxProbeDelta).toBe(0);

    // 2) Energy conservation: mean brightness at frame 50 stays bounded and does not blow up vs frame 15.
    const lumaMean = (px: Uint8Array) => {
      let s = 0;
      for (let i = 0; i < px.length; i += 4) {
        s += 0.2126 * (px[i] ?? 0) + 0.7152 * (px[i + 1] ?? 0) + 0.0722 * (px[i + 2] ?? 0);
      }
      return s / (px.length / 4);
    };
    const l15 = lumaMean(f15);
    const l50 = lumaMean(f50);
    expect(l50).toBeLessThan(240);
    expect(l50).toBeLessThan(l15 * 1.55 + 15);

    // 3) Frame-to-frame stability at steady state: no abrupt cliff flickering.
    let maxPixDiff = 0;
    let sumPixDiff = 0;
    for (let i = 0; i < f50.length; i += 4) {
      const dr = Math.abs((f51[i] ?? 0) - (f50[i] ?? 0));
      const dg = Math.abs((f51[i + 1] ?? 0) - (f50[i + 1] ?? 0));
      const db = Math.abs((f51[i + 2] ?? 0) - (f50[i + 2] ?? 0));
      const m = Math.max(dr, dg, db);
      if (m > maxPixDiff) maxPixDiff = m;
      sumPixDiff += (dr + dg + db) / 3;
    }
    const meanPixDiff = sumPixDiff / (f50.length / 4);
    expect(maxPixDiff).toBeLessThanOrEqual(5);
    expect(meanPixDiff).toBeLessThan(0.6);

    // 4) Corner & interior giIrradiance check: no pure-black corner hole or blue hemi spill.
    await client.call("render.set_view_mode", { mode: "giIrradiance" });
    const irrad = await renderFrames(app, 2);
    const cornerLeft = meanRegionRgb(irrad, 64, 18, 6, 26, 14);
    const cornerRight = meanRegionRgb(irrad, 64, 38, 6, 46, 14);
    expect(cornerLeft[0] + cornerLeft[1] + cornerLeft[2]).toBeGreaterThan(60);
    expect(cornerRight[0] + cornerRight[1] + cornerRight[2]).toBeGreaterThan(60);
    // Neither corner should fall back to strong blue sky hemisphere (B >> R & G).
    expect(cornerLeft[2]).toBeLessThan(Math.max(cornerLeft[0], cornerLeft[1]) + 25);
    expect(cornerRight[2]).toBeLessThan(Math.max(cornerRight[0], cornerRight[1]) + 25);

    // 5) giProbes debug View Mode must compile cleanly (zero failedPipelines) and draw probe spheres distinct from lit.
    await client.call("render.set_view_mode", { mode: "lit" });
    const litRef = await renderFrames(app, 1);
    await client.call("render.set_view_mode", { mode: "giProbes" });
    const probesImg = await renderFrames(app, 2);
    const failedPipelines = renderer.session.pipelines
      .entries()
      .filter(([, entry]) => entry.status === "failed")
      .map(([key, entry]) => ({ key, diagnostics: entry.diagnostics }));
    expect(failedPipelines).toEqual([]);
    let diffPixels = 0;
    for (let i = 0; i < litRef.length; i += 4) {
      const m = Math.max(
        Math.abs((probesImg[i] ?? 0) - (litRef[i] ?? 0)),
        Math.abs((probesImg[i + 1] ?? 0) - (litRef[i + 1] ?? 0)),
        Math.abs((probesImg[i + 2] ?? 0) - (litRef[i + 2] ?? 0)),
      );
      if (m > 12) diffPixels++;
    }
    expect(diffPixels).toBeGreaterThan(25);
  } finally {
    await app.dispose();
  }
});

test("the giProbes View Mode draws without validation errors in a View that covers part of its target", async () => {
  const app = await createGiTestApp(
    {
      "cube.mesh": unitCubeMesh("icicle.material:white.material.toml"),
      "white.material.toml": pbrMat([0.9, 0.9, 0.9, 1]),
    },
    [64, 64],
  );
  try {
    const mesh = app.assets.load("icicle.mesh:cube.mesh");
    await app.assets.settled();
    app.world.spawn([Transform, {}], [MeshRenderer, { mesh }]);
    app.world.spawn(...camera3d({ viewport: [0.5, 0.25, 0.5, 0.5] }), [
      Transform,
      { translation: [0, 0, 4] },
    ]);
    app.world.insertResource(GlobalIllumination, {
      ...app.world.resource(GlobalIllumination),
      enabled: true,
      preset: "test",
      debugProbeRadius: 0.3,
    });
    const lit = await renderFrames(app, 3);
    const client = createInspectionClient(serveInspection(app));
    await client.call("render.set_view_mode", { mode: "giProbes" });
    const device = app.world.resource(Renderer)?.session.device as GPUDevice;
    device.pushErrorScope("validation");
    const probes = await renderFrames(app, 2);
    expect(await device.popErrorScope()).toBeNull();
    expect(probes).not.toEqual(lit);
  } finally {
    await app.dispose();
  }
});

/** Linear light a pixel of a `pbrNeutral` sRGB target shows, below where that tonemap compresses. */
function sceneLight(srgb: number): number {
  const c = srgb / 255;
  const v = c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
  return v < 0.04 ? Math.sqrt(v / 6.25) : v + 0.04;
}

test("inside a closed room that glows, walls gather what their own light and albedo add up to", async () => {
  const app = await createGiTestApp({
    "cube.mesh": unitCubeMesh("icicle.material:glow.material.toml"),
    "glow.material.toml": pbrMat([0.5, 0.5, 0.5, 1], [0.25, 0.25, 0.25]),
  });
  try {
    const mesh = app.assets.load("icicle.mesh:cube.mesh");
    const material = app.assets.load("icicle.material:glow.material.toml");
    await app.assets.settled();
    app.world.insertResource(SceneLighting, {
      sunDirection: [0, 1, 0],
      sunColor: [4, 4, 4],
      sky: [3, 3, 3],
      ground: [3, 3, 3],
    });
    for (const [translation, scale] of [
      [
        [0, 0, -2.5],
        [6, 4, 0.4],
      ],
      [
        [0, 0, 2.5],
        [6, 4, 0.4],
      ],
      [
        [-2.8, 0, 0],
        [0.4, 4, 5],
      ],
      [
        [2.8, 0, 0],
        [0.4, 4, 5],
      ],
      [
        [0, -1.8, 0],
        [6, 0.4, 5.4],
      ],
      [
        [0, 1.8, 0],
        [6, 0.4, 5.4],
      ],
    ] as [[number, number, number], [number, number, number]][]) {
      app.world.spawn([Transform, { translation, scale }], [MeshRenderer, { mesh, material }]);
    }
    app.world.spawn(
      ...camera3d(),
      [Projection, { fovY: Math.PI / 3, near: 0.1, far: 100 }],
      [Transform, { translation: [0, 0, 2] }],
    );
    app.world.insertResource(GlobalIllumination, {
      ...app.world.resource(GlobalIllumination),
      enabled: true,
      preset: "test",
    });
    const client = createInspectionClient(serveInspection(app));
    await client.call("render.set_view_mode", { mode: "giIrradiance" });
    const pixels = await renderFrames(app, 40);
    const center = meanRegionRgb(pixels, 64, 24, 24, 40, 40).map(sceneLight);
    // Emissive 0.25 reflected forever at albedo 0.5; none of the bright sky or sun outside.
    for (const light of center) {
      expect(light).toBeGreaterThan(0.43);
      expect(light).toBeLessThan(0.55);
    }
  } finally {
    await app.dispose();
  }
});

test("history fades to what hysteresis says, except where a probe's light changes outright", async () => {
  const app = await createGiTestApp({
    "cube.mesh": unitCubeMesh("icicle.material:white.material.toml"),
    "white.material.toml": pbrMat([0.5, 0.5, 0.5, 1]),
  });
  try {
    const mesh = app.assets.load("icicle.mesh:cube.mesh");
    const material = app.assets.load("icicle.material:white.material.toml");
    await app.assets.settled();
    const light = (sky: number) =>
      app.world.insertResource(SceneLighting, {
        sunDirection: [0, 1, 0],
        sunColor: [0, 0, 0],
        sky: [sky, sky, sky],
        ground: [sky, sky, sky],
      });
    light(0.4);
    app.world.spawn(
      [Transform, { translation: [0, -1.5, 0], scale: [12, 0.5, 12] }],
      [MeshRenderer, { mesh, material }],
    );
    app.world.spawn(
      ...camera3d(),
      [Projection, { fovY: Math.PI / 3, near: 0.1, far: 100 }],
      [Transform, { translation: [0, 2, 0.1], rotation: lookAtQuat([0, 2, 0.1], [0, -1.5, 0]) }],
    );
    app.world.insertResource(GlobalIllumination, {
      ...app.world.resource(GlobalIllumination),
      enabled: true,
      preset: "test",
      hysteresis: 0.8,
    });
    const client = createInspectionClient(serveInspection(app));
    await client.call("render.set_view_mode", { mode: "giIrradiance" });
    const floor = async (frames: number) =>
      sceneLight(meanRegionRgb(await renderFrames(app, frames), 64, 24, 24, 40, 40)[1]);
    expect(await floor(20)).toBeCloseTo(0.4, 1);
    // A quarter brighter: 0.8^10 of the old light is left after ten frames.
    light(0.5);
    expect(await floor(10)).toBeGreaterThan(0.48);
    // Nearly out: a history of 50 frames does not hold on to it.
    app.world.insertResource(GlobalIllumination, {
      ...app.world.resource(GlobalIllumination),
      hysteresis: 0.98,
    });
    await floor(60);
    light(0.05);
    expect(await floor(12)).toBeLessThan(0.14);
  } finally {
    await app.dispose();
  }
});
