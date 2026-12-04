import {
  createApp,
  createInspectionClient,
  InspectionPlugin,
  type NativeUpscaler,
  type Optional,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import { expect, test, vi } from "vitest";
import { camera2d, camera3d } from "../extract/camera.ts";
import { createRenderViews, RenderViews, RenderViewsPlugin } from "../extract/views.ts";

const texture = (width: number, height: number) => ({ width, height }) as GPUTexture;

const overridePose = {
  transform: { translation: [0, 0, 5], rotation: [0, 0, 0, 1] },
  projection: { kind: "perspective" as const, near: 0.1, far: 100 },
};

test("setUpscaling computes renderSize, jitteredProjection and keeps projection unjittered", async () => {
  const app = createApp({ plugins: [RenderViewsPlugin] });
  await app.start();
  const views = createRenderViews({
    windows: new Map([["main", texture(1920, 1080)]]),
    paths: [{ id: "icicle.forwardPlus", features: [] }],
  });
  app.world.insertResource(RenderViews, views);
  app.world.spawn(...camera3d());
  app.step(1 / 60);

  // Disabled by default: no upscaling metadata or jitter.
  const baseView = views.views[0];
  expect(baseView?.upscaling).toBeUndefined();
  expect(baseView?.renderSize).toBeUndefined();
  expect(baseView?.jitterPx).toBeUndefined();
  expect(baseView?.jitteredProjection).toBeUndefined();

  const baseProj = [...(baseView?.projection ?? [])];

  views.setUpscaling("main", { enabled: true, backend: "wgsl-fsr", quality: "performance" });
  const v0 = views.views[0];
  expect(v0?.renderSize).toEqual([960, 540]);
  expect(v0?.upscaling).toMatchObject({
    backend: "wgsl-fsr",
    quality: "performance",
    renderScale: 0.5,
    temporal: true,
  });
  expect(v0?.upscaling?.mipBias).toBeLessThan(0);
  expect(v0?.projection).toEqual(baseProj);
  expect(v0?.jitterPx).toBeDefined();
  expect(v0?.jitteredProjection).toBeDefined();
  expect(v0?.jitteredProjection).not.toEqual(baseProj);
  expect(v0?.resetHistory).toBe(true);

  // Until a frame renders, re-extracting does not advance jitter phase or history.
  const j0 = v0?.jitterPx;
  views.extract(app.world);
  expect(views.views[0]?.jitterPx).toEqual(j0);
  expect(views.views[0]?.resetHistory).toBe(true);

  // A rendered frame's matrices become the next Step's previous ones, and its jitter moves on.
  views.frameRendered(app.world);
  app.step(1 / 60);
  const v1 = views.views[0];
  expect(v1?.resetHistory).toBe(false);
  expect(v1?.prevProjection).toEqual(baseProj);
  expect(v1?.prevTransform).toEqual(v0?.transform);
  expect(v1?.jitterPx).not.toEqual(j0);

  // Changing quality resets temporal history on the next view.
  views.setUpscaling("main", { enabled: true, backend: "wgsl-fsr", quality: "quality" });
  expect(views.views[0]?.renderSize).toEqual([1280, 720]);
  expect(views.views[0]?.resetHistory).toBe(true);

  // Disabling clears upscaling metadata.
  views.setUpscaling("main", { enabled: false });
  expect(views.views[0]?.upscaling).toBeUndefined();
  expect(views.views[0]?.renderSize).toBeUndefined();

  await app.dispose();
});

test("wgsl-fsr1 scales renderSize without jitter and 2D/orthographic cameras stay unscaled", async () => {
  const app = createApp({ plugins: [RenderViewsPlugin] });
  await app.start();
  const views = createRenderViews({
    windows: new Map([["main", texture(800, 600)]]),
    paths: [
      { id: "icicle.forwardPlus", features: [] },
      { id: "icicle.2d", features: [] },
    ],
  });
  app.world.insertResource(RenderViews, views);
  const cam3d = app.world.spawn(...camera3d());
  const cam2d = app.world.spawn(...camera2d({ order: 1 }));
  app.step(1 / 60);

  views.setUpscaling("main", {
    enabled: true,
    backend: "wgsl-fsr1",
    renderScale: 0.5,
    sharpness: 0.4,
  });
  const v3d = views.views.find((v) => v.camera === cam3d);
  const v2d = views.views.find((v) => v.camera === cam2d);
  expect(v3d?.renderSize).toEqual([400, 300]);
  expect(v3d?.upscaling).toMatchObject({
    backend: "wgsl-fsr1",
    renderScale: 0.5,
    sharpness: 0.4,
    temporal: false,
  });
  expect(v3d?.jitterPx).toBeUndefined();
  expect(v3d?.jitteredProjection).toBeUndefined();

  // 2D / orthographic camera is never downscaled or jittered even if targeted directly.
  views.setUpscaling("main", { enabled: true, backend: "wgsl-fsr", renderScale: 0.5 }, cam2d);
  const v2dAfter = views.views.find((v) => v.camera === cam2d);
  expect(v2d?.upscaling).toBeUndefined();
  expect(v2dAfter?.upscaling).toBeUndefined();
  expect(v2dAfter?.renderSize).toBeUndefined();

  await app.dispose();
});

test("auto backend selects a supported native upscaler and falls back to wgsl-fsr when unsupported", async () => {
  let supported = true;
  const nativeUpscaler: NativeUpscaler = {
    kind: "xess",
    capabilities: {
      kind: "xess",
      displayName: "Mock XeSS",
      temporal: true,
      supportsDynamicResolution: true,
      supportsReactiveMask: true,
      supportsExposureTexture: false,
      supportsAutoExposure: false,
      supportsSharpness: true,
      preservesAlpha: false,
      requiresCameraParams: true,
    },
    isSupported: vi.fn(() => supported),
    queryOptimalResolution: ({ outputWidth, outputHeight }) => ({
      renderWidth: Math.round(outputWidth / 1.7),
      renderHeight: Math.round(outputHeight / 1.7),
      minRenderWidth: 1,
      minRenderHeight: 1,
      maxRenderWidth: outputWidth,
      maxRenderHeight: outputHeight,
      recommendedMipBias: -Math.log2(1.7),
      jitterPhaseCount: 24,
    }),
    createContext: vi.fn(),
  };

  const app = createApp({ plugins: [RenderViewsPlugin] });
  await app.start();
  const views = createRenderViews(
    {
      windows: new Map([["main", texture(1700, 850)]]),
      paths: [{ id: "icicle.forwardPlus", features: [] }],
    },
    undefined,
    { upscaler: nativeUpscaler },
  );
  app.world.insertResource(RenderViews, views);
  app.world.spawn(...camera3d());
  app.step(1 / 60);

  views.setUpscaling("main", { enabled: true, backend: "auto", quality: "quality" });
  expect(views.views[0]?.upscaling?.backend).toBe("xess");
  expect(views.views[0]?.renderSize).toEqual([1000, 500]);

  supported = false;
  views.setUpscaling("main", { enabled: true, backend: "auto", quality: "quality" });
  expect(views.views[0]?.upscaling?.backend).toBe("tsr");
  expect(views.views[0]?.renderSize).toEqual([1133, 567]);

  await app.dispose();
});

test("render.set_upscaling and render.view_info expose renderSize and upscaler metadata", async () => {
  const app = createApp({ plugins: [InspectionPlugin, RenderViewsPlugin] });
  await app.start();
  const views = createRenderViews({
    windows: new Map([["main", texture(640, 360)]]),
    paths: [{ id: "icicle.forwardPlus", features: [] }],
  });
  app.world.insertResource(RenderViews, views);
  app.world.spawn(...camera3d());
  app.step(1 / 60);

  const client = createInspectionClient(serveInspection(app));
  await client.call("render.set_upscaling", {
    enabled: true,
    backend: "wgsl-fsr",
    quality: "balanced",
    sharpness: 0.25,
  });

  const info = await client.call("render.view_info", {});
  expect(info.views).toHaveLength(1);
  expect(info.views[0]?.renderSize).toEqual([376, 212]);
  expect(info.views[0]?.upscaler).toEqual({
    backend: "wgsl-fsr",
    quality: "balanced",
    renderScale: 376 / 640,
    sharpness: 0.25,
  });

  // View override toggle resets history.
  views.frameRendered(app.world);
  app.step(1 / 60);
  expect(views.views[0]?.resetHistory).toBe(false);
  views.setOverride("main", overridePose);
  expect(views.views[0]?.resetHistory).toBe(true);

  await app.dispose();
});

/** A RenderViews with temporal upscaling on the main Window; `frame` steps the App and renders. */
async function temporalViews() {
  const app = createApp({ plugins: [RenderViewsPlugin] });
  await app.start();
  const views = createRenderViews({
    windows: new Map([["main", texture(64, 64)]]),
    paths: [{ id: "icicle.forwardPlus", features: [] }],
  });
  app.world.insertResource(RenderViews, views);
  views.setUpscaling("main", { enabled: true, backend: "wgsl-fsr" });
  const frame = () => {
    app.step(1 / 60);
    views.frameRendered(app.world);
    return views.views[0];
  };
  return { app, views, frame };
}

test("Redraws keep the jitter and previous matrices of the frame they redraw, and the next Step follows that frame", async () => {
  const { app, views, frame } = await temporalViews();
  const camera = app.world.spawn(...camera3d(), [Transform, { translation: [1, 0, 0] }]);
  const eye = (transform: Optional<readonly number[]>) => transform?.[3];
  frame();
  app.world.insert(camera, Transform, { translation: [2, 0, 0] });
  const last = frame();
  expect(eye(last?.prevTransform)).toBe(1);

  for (const x of [3, 4]) {
    app.world.insert(camera, Transform, { translation: [x, 0, 0] });
    app.redraw();
    const redrawn = views.views[0];
    expect(eye(redrawn?.transform)).toBe(x);
    expect(eye(redrawn?.prevTransform)).toBe(1);
    expect(redrawn?.jitterPx).toEqual(last?.jitterPx);
    expect(views.redraws(app.world)).toBe(true);
  }

  expect(eye(frame()?.prevTransform)).toBe(2);
  await app.dispose();
});

test("a View that was not in the last rendered frame starts over", async () => {
  const { app, views, frame } = await temporalViews();
  views.setOverride("main", overridePose);
  frame();
  expect(frame()).toMatchObject({ id: "view-override", resetHistory: false });
  views.setOverride("main", null);
  expect(frame()).toBeUndefined();
  views.setOverride("main", overridePose);
  const back = frame();
  expect(back).toMatchObject({ id: "view-override", resetHistory: true });
  expect(back?.prevTransform).toBeUndefined();
  await app.dispose();
});

test("explicit unavailable backend rejects without fallback and preserves previous upscaling", async () => {
  const app = createApp({ plugins: [InspectionPlugin, RenderViewsPlugin] });
  await app.start();
  const views = createRenderViews({
    windows: new Map([["main", texture(640, 360)]]),
    paths: [{ id: "icicle.forwardPlus", features: [] }],
  });
  app.world.insertResource(RenderViews, views);
  app.world.spawn(...camera3d());
  app.step(1 / 60);

  const client = createInspectionClient(serveInspection(app));
  await client.call("render.set_upscaling", {
    enabled: true,
    backend: "wgsl-fsr",
    quality: "quality",
  });
  expect(views.views[0]?.upscaling?.backend).toBe("wgsl-fsr");

  for (const unavailable of ["xess", "dlss", "fsr4", "fsr3", "directsr", "metalfx"] as const) {
    await expect(
      client.call("render.set_upscaling", {
        enabled: true,
        backend: unavailable,
        quality: "quality",
      }),
    ).rejects.toMatchObject({
      kind: "icicle.bad_state",
      path: "backend",
    });
  }

  // Previous valid selection must stay untouched (no silent fallback or reset).
  expect(views.views[0]?.upscaling?.backend).toBe("wgsl-fsr");

  // Auto reports both resolved backend and requestedBackend: "auto" in render.view_info.
  await client.call("render.set_upscaling", {
    enabled: true,
    backend: "auto",
    quality: "quality",
  });
  const autoInfo = await client.call("render.view_info", {});
  expect(autoInfo.views[0]?.upscaler).toMatchObject({
    backend: "tsr",
    requestedBackend: "auto",
    quality: "quality",
  });

  await client.call("render.set_upscaling", {
    enabled: true,
    backend: "tsr",
    quality: "balanced",
  });
  const tsrInfo = await client.call("render.view_info", {});
  expect(tsrInfo.views[0]?.upscaler).toMatchObject({
    backend: "tsr",
    quality: "balanced",
  });

  await app.dispose();
});
