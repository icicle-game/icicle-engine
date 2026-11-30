import {
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  Transform,
  tomlText,
} from "@icicle-engine/core";
import { describe, expect, test } from "vitest";
import { camera3d } from "../extract/camera.ts";
import { MeshRenderer } from "../extract/mesh-renderer.ts";
import { RenderPlugins } from "../extract/render-plugins.ts";
import { type BakedMesh, encodeBakedMesh } from "../pools/baked-mesh.ts";

function makeQuadMesh(materialRef: string, halfSize = 1.0): BakedMesh {
  const s = halfSize;
  return {
    bounds: new Float32Array([-s, -s, -0.01, s, s, 0.01]),
    sections: [{ material: materialRef, firstCluster: 0, clusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 4, 2]),
    clusterBounds: new Float32Array([0, 0, 0, s * 1.5, 0, 0, 1, 0.1]),
    clusterVertices: new Uint32Array([0, 1, 2, 3]),
    clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
    positions: new Float32Array([-s, -s, 0, s, -s, 0, s, s, 0, -s, s, 0]),
    normals: new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
    attributes: new Uint32Array(12),
  };
}

const BenchmarkAssets = definePlugin({
  name: "acme.upscaleBenchmarkAssets",
  register: [
    memoryAssetSource("acme.upscaleBenchFiles", {
      "fg.mesh": encodeBakedMesh(makeQuadMesh("icicle.material:fg.material.toml", 0.7)),
      "bg.mesh": encodeBakedMesh(makeQuadMesh("icicle.material:bg.material.toml", 2.2)),
      "accent.mesh": encodeBakedMesh(makeQuadMesh("icicle.material:accent.material.toml", 0.45)),
      "fg.material.toml": tomlText({
        shadingModel: "icicle.pbr@1",
        params: { emissiveFactor: [0.95, 0.12, 0.08] },
      }),
      "bg.material.toml": tomlText({
        shadingModel: "icicle.pbr@1",
        params: { emissiveFactor: [0.08, 0.32, 0.9] },
      }),
      "accent.material.toml": tomlText({
        shadingModel: "icicle.pbr@1",
        params: { emissiveFactor: [0.15, 0.85, 0.3] },
      }),
    }),
  ],
});

function computePsnr(ref: Uint8Array, testImg: Uint8Array): number {
  let mse = 0;
  let count = 0;
  for (let i = 0; i < ref.length; i += 4) {
    for (let c = 0; c < 3; c++) {
      const diff = (ref[i + c] as number) - (testImg[i + c] as number);
      mse += diff * diff;
      count++;
    }
  }
  mse /= Math.max(1, count);
  if (mse <= 1e-9) return 99;
  return 10 * Math.log10((255 * 255) / mse);
}

async function createBenchScene(width: number, height: number) {
  const images = new Map<string, Uint8Array>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    async writeImage(path, image) {
      images.set(path, new Uint8Array(image.data));
    },
  };
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, BenchmarkAssets],
    host,
    configure: { "icicle.render": { width, height } },
  });
  await app.start();

  const fgMesh = app.assets.load("icicle.mesh:fg.mesh");
  const bgMesh = app.assets.load("icicle.mesh:bg.mesh");
  const accentMesh = app.assets.load("icicle.mesh:accent.mesh");

  app.world.spawn(...camera3d({ clearColor: [0.03, 0.04, 0.07, 1] }), [
    Transform,
    { translation: [0, 0, 5] },
  ]);
  const bg = app.world.spawn(
    [MeshRenderer, { mesh: bgMesh }],
    [Transform, { translation: [0, 0, -2.5] }],
  );
  const fg = app.world.spawn(
    [MeshRenderer, { mesh: fgMesh }],
    [Transform, { translation: [0, 0, 1.5] }],
  );
  const accent = app.world.spawn(
    [MeshRenderer, { mesh: accentMesh }],
    [Transform, { translation: [1.3, 0.4, 0.2] }],
  );

  const client = createInspectionClient(serveInspection(app));
  await app.assets.settled();
  app.step(1 / 60);
  await client.call("render.ready", {});
  return { app, client, images, fg, bg, accent };
}

describe("wgsl-fsr anti-ghosting, shared-memory RCAS, and quality/timing benchmark", () => {
  test("depth-based disocclusion rejects foreground history immediately when an occluder moves away", async () => {
    const { app, client, images, fg } = await createBenchScene(128, 72);

    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "wgsl-fsr",
      quality: "quality",
      sharpness: 0.2,
    });
    app.step(1 / 60);
    await client.call("render.ready", {});
    for (let i = 0; i < 10; i++) app.step(1 / 60);

    // Center pixel is covered by the bright red foreground quad at z = 1.5.
    await client.call("render.screenshot", { path: "before-move.png" });
    const before = images.get("before-move.png");
    expect(before).toBeDefined();
    const center = (36 * 128 + 64) * 4;
    expect((before?.[center] as number) - (before?.[center + 2] as number)).toBeGreaterThan(100);

    // Move foreground quad far to the right, exposing the blue background quad at z = -2.5.
    app.world.insert(fg, Transform, { translation: [4.5, 0, 1.5] });
    app.step(1 / 60);
    await client.call("render.screenshot", { path: "after-move-1.png" });
    const after1 = images.get("after-move-1.png");
    expect(after1).toBeDefined();

    // Within a single frame, the revealed center pixel must switch cleanly to blue (no red ghosting).
    expect((after1?.[center + 2] as number) - (after1?.[center] as number)).toBeGreaterThan(90);
    await app.dispose();
  });

  test("10x10 workgroup shared-memory RCAS handles non-multiple-of-8 dimensions cleanly", async () => {
    const { app, client, images } = await createBenchScene(131, 77);
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "wgsl-fsr1",
      quality: "quality",
      sharpness: 0.6,
    });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);

    const shot = await client.call("render.screenshot", { path: "odd-rcas.png" });
    expect(shot.likelyBlank).toBe(false);
    expect(shot.width).toBe(131);
    expect(shot.height).toBe(77);
    const pixels = images.get("odd-rcas.png");
    expect(pixels?.length).toBe(131 * 77 * 4);
    // Check bottom-right corner pixel (partial final workgroup) is valid and opaque.
    const last = (76 * 131 + 130) * 4;
    expect(pixels?.[last + 3]).toBe(255);
    await app.dispose();
  });

  test("wgsl-fsr quality achieves high PSNR against native reference and records pass timing profiles", async () => {
    const { app, client, images } = await createBenchScene(320, 180);

    // Capture native reference at 320x180.
    app.step(1 / 60);
    await client.call("render.screenshot", { path: "ref-native.png" });
    const ref = images.get("ref-native.png");
    expect(ref).toBeDefined();
    if (!ref) return;

    await client.call("render.set_pass_timing", { enabled: true });

    const results: { mode: string; psnr: number; avgStepMs: number }[] = [];
    for (const cfg of [
      { mode: "wgsl-fsr1/quality", backend: "wgsl-fsr1" as const, quality: "quality" as const },
      { mode: "wgsl-fsr/quality", backend: "wgsl-fsr" as const, quality: "quality" as const },
      { mode: "wgsl-fsr/balanced", backend: "wgsl-fsr" as const, quality: "balanced" as const },
    ]) {
      await client.call("render.set_upscaling", {
        enabled: true,
        backend: cfg.backend,
        quality: cfg.quality,
        sharpness: 0.25,
      });
      app.step(1 / 60);
      await client.call("render.ready", {});

      const t0 = performance.now();
      const steps = 10;
      for (let i = 0; i < steps; i++) app.step(1 / 60);
      const avgStepMs = (performance.now() - t0) / steps;

      await client.call("render.screenshot", { path: `${cfg.mode}.png` });
      const out = images.get(`${cfg.mode}.png`);
      expect(out).toBeDefined();
      if (!out) continue;
      results.push({ mode: cfg.mode, psnr: computePsnr(ref, out), avgStepMs });
    }

    const fsrQuality = results.find((r) => r.mode === "wgsl-fsr/quality");
    const fsr1Quality = results.find((r) => r.mode === "wgsl-fsr1/quality");
    expect(fsrQuality?.psnr ?? 0).toBeGreaterThan(24);
    expect(fsr1Quality?.psnr ?? 0).toBeGreaterThan(20);

    const profiles = await client.call("render.gpu_profiles", {});
    expect(profiles.passTiming).toBe(true);
    await app.dispose();
  });
});
