import {
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  memoryAssetSource,
  type NativeUpscaler,
  type NativeUpscalerConfig,
  type NativeUpscalerDispatchInputs,
  type Optional,
  type PresentationTarget,
  serveInspection,
  Transform,
  tomlText,
} from "@icicle-engine/core";
import { createGpuSession } from "@icicle-engine/gpu";
import { describe, expect, test, vi } from "vitest";
import { camera3d } from "../extract/camera.ts";
import { MeshRenderer } from "../extract/mesh-renderer.ts";
import { RenderPlugins } from "../extract/render-plugins.ts";
import { Renderer } from "../extract/renderer.ts";
import { RenderViews } from "../extract/views.ts";
import { type BakedMesh, encodeBakedMesh } from "../pools/baked-mesh.ts";
import { createWgslFsr1 } from "./wgsl-fsr1.ts";

/** Encodes a front-facing quad mesh referencing `materialRef`. */
function makeQuadMesh(materialRef: string, halfSize = 1.4): BakedMesh {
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

const TestAssetsPlugin = definePlugin({
  name: "acme.upscaleAssets",
  register: [
    memoryAssetSource("acme.upscaleFiles", {
      "red.mesh": encodeBakedMesh(makeQuadMesh("icicle.material:red.material", 1.2)),
      "blue.mesh": encodeBakedMesh(makeQuadMesh("icicle.material:blue.material", 1.2)),
      "red.material": tomlText({
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [0.9, 0.25, 0.15, 1] },
      }),
      "blue.material": tomlText({
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [0.15, 0.45, 0.95, 1] },
      }),
    }),
  ],
});

async function startScene(options?: {
  readonly width?: Optional<number>;
  readonly height?: Optional<number>;
  readonly upscaler?: Optional<NativeUpscaler>;
  readonly presented?: Optional<PresentationTarget>;
}) {
  const width = options?.width ?? 64;
  const height = options?.height ?? 64;
  const images = new Map<
    string,
    { readonly width: number; readonly height: number; readonly data: Uint8Array }
  >();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    ...(options?.upscaler ? { upscaler: options.upscaler } : {}),
    ...(options?.presented ? { presentationTargets: new Map([["main", options.presented]]) } : {}),
    async writeImage(path, image) {
      images.set(path, {
        width: image.width,
        height: image.height,
        data: new Uint8Array(image.data),
      });
    },
  };
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, TestAssetsPlugin],
    host,
    configure: { "icicle.render": { width, height } },
  });
  await app.start();

  const redMesh = app.assets.load("icicle.mesh:red.mesh");
  const blueMesh = app.assets.load("icicle.mesh:blue.mesh");
  const cam = app.world.spawn(...camera3d({ clearColor: [0.04, 0.06, 0.1, 1] }), [
    Transform,
    { translation: [0, 0, 4] },
  ]);
  // Two quads at slightly different positions so edges fall across sub-pixel boundaries.
  const red = app.world.spawn(
    [MeshRenderer, { mesh: redMesh }],
    [Transform, { translation: [-0.8, 0.0, 0], scale: [0.6, 0.8, 1] }],
  );
  const blue = app.world.spawn(
    [MeshRenderer, { mesh: blueMesh }],
    [Transform, { translation: [0.85, 0.05, 0.2], scale: [0.55, 0.75, 1] }],
  );
  const client = createInspectionClient(serveInspection(app));

  await app.assets.settled();
  app.step(1 / 60);
  await client.call("render.ready", {});
  app.step(1 / 60);
  return { app, client, cam, red, blue, images };
}

const nativeUpscaler: Omit<NativeUpscaler, "createContext"> = {
  kind: "xess",
  capabilities: {
    kind: "xess",
    displayName: "Mock Native Upscaler",
    temporal: true,
    supportsDynamicResolution: true,
    supportsReactiveMask: true,
    supportsExposureTexture: false,
    supportsAutoExposure: false,
    supportsSharpness: true,
    preservesAlpha: true,
    requiresCameraParams: true,
  },
  isSupported: () => true,
  queryOptimalResolution: ({ outputWidth, outputHeight }) => ({
    renderWidth: Math.max(1, Math.round(outputWidth * 0.5)),
    renderHeight: Math.max(1, Math.round(outputHeight * 0.5)),
    minRenderWidth: 1,
    minRenderHeight: 1,
    maxRenderWidth: outputWidth,
    maxRenderHeight: outputHeight,
    recommendedMipBias: -1,
    jitterPhaseCount: 16,
  }),
};

function meanAbsDiff(a: Uint8Array, b: Uint8Array): number {
  let sum = 0;
  for (let i = 0; i < a.length; i++) sum += Math.abs((a[i] as number) - (b[i] as number));
  return sum / a.length;
}

describe("upscaling pipeline", () => {
  test("disabled upscaling incurs zero passes and calls PresentationTarget.present() on presented windows", async () => {
    const present = vi.fn();
    let tex: Optional<GPUTexture>;
    const target: PresentationTarget = {
      canvas: { width: 32, height: 32 } as HTMLCanvasElement,
      configure(cfg) {
        tex?.destroy();
        tex = cfg.device.createTexture({
          size: [32, 32],
          format: cfg.format,
          usage: cfg.usage ?? GPUTextureUsage.RENDER_ATTACHMENT,
        });
      },
      unconfigure() {
        tex?.destroy();
        tex = undefined;
      },
      getCurrentTexture() {
        return tex as GPUTexture;
      },
      present,
    };

    const { app, client } = await startScene({ width: 32, height: 32, presented: target });
    expect(present).toHaveBeenCalled();

    const snap = await client.call("render.graph_snapshot", {});
    expect(snap.passes.some((p) => p.feature === "icicle.motion_vectors")).toBe(false);
    expect(snap.passes.some((p) => p.feature === "icicle.upscale")).toBe(false);

    tex?.destroy();
    await app.dispose();
  });

  test("wgsl-fsr1 upscales from half renderScale with optional RCAS sharpening", async () => {
    const { app, client, images } = await startScene({ width: 64, height: 64 });

    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "wgsl-fsr1",
      renderScale: 0.5,
      sharpness: 0,
    });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);

    const soft = await client.call("render.screenshot", { path: "fsr1-soft.png" });
    expect(soft.likelyBlank).toBe(false);
    expect(soft.width).toBe(64);
    expect(soft.height).toBe(64);
    const snap = await client.call("render.graph_snapshot", {});
    expect(snap.passes.some((p) => p.id.includes("upscale.fsr1.easu"))).toBe(true);
    expect(snap.passes.some((p) => p.id.includes("upscale.rcas"))).toBe(false);

    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "wgsl-fsr1",
      renderScale: 0.5,
      sharpness: 0.7,
    });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);

    const sharp = await client.call("render.screenshot", { path: "fsr1-sharp.png" });
    expect(sharp.likelyBlank).toBe(false);
    const sharpSnap = await client.call("render.graph_snapshot", {});
    expect(sharpSnap.passes.some((p) => p.id.includes("upscale.rcas"))).toBe(true);

    const softData = images.get("fsr1-soft.png")?.data;
    const sharpData = images.get("fsr1-sharp.png")?.data;
    expect(softData).toBeDefined();
    expect(sharpData).toBeDefined();
    expect(meanAbsDiff(softData as Uint8Array, sharpData as Uint8Array)).toBeGreaterThan(0.05);

    await app.dispose();
  });

  test("wgsl-fsr converges over multi-frame jitter, stays stable, resets cleanly and preserves history on screenshot", async () => {
    const { app, client, images } = await startScene({ width: 64, height: 64 });

    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "wgsl-fsr",
      renderScale: 0.5,
      sharpness: 0.2,
    });

    // Warm up temporal pipelines.
    app.step(1 / 60);
    await client.call("render.ready", {});

    // Accumulate 8 jittered frames on a static scene.
    for (let i = 0; i < 8; i++) app.step(1 / 60);
    const shotA = await client.call("render.screenshot", { path: "fsr-a.png" });
    expect(shotA.likelyBlank).toBe(false);

    // Calling screenshot must NOT advance jitter phase or mutate temporal history.
    const viewsRes = app.world.resource(RenderViews);
    expect(viewsRes).toBeDefined();
    const jitterBeforeShot = viewsRes?.views[0]?.jitterPx;
    const shotRepeat = await client.call("render.screenshot", { path: "fsr-a-repeat.png" });
    expect(viewsRes?.views[0]?.jitterPx).toEqual(jitterBeforeShot);
    expect(shotRepeat.pixelHash).toBe(shotA.pixelHash);

    // One more real Step on the converged static scene should remain highly stable.
    app.step(1 / 60);
    expect(viewsRes?.views[0]?.jitterPx).not.toEqual(jitterBeforeShot);
    await client.call("render.screenshot", { path: "fsr-b.png" });
    const imgA = images.get("fsr-a.png")?.data as Uint8Array;
    const imgB = images.get("fsr-b.png")?.data as Uint8Array;
    const diff = meanAbsDiff(imgA, imgB);
    expect(diff).toBeLessThan(3.0);

    // Reconfiguring triggers resetHistory cleanly without error or blank frame.
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "wgsl-fsr",
      quality: "quality",
      sharpness: 0,
    });
    expect(viewsRes?.views[0]?.resetHistory).toBe(true);
    app.step(1 / 60);
    const shotReset = await client.call("render.screenshot", { path: "fsr-reset.png" });
    expect(shotReset.likelyBlank).toBe(false);

    await app.dispose();
  });

  test("Host.upscaler uses externalPass with canonical dispatch inputs and falls back to wgsl-fsr when unsupported", async () => {
    let supported = true;
    const createdConfigs: NativeUpscalerConfig[] = [];
    const dispatches: NativeUpscalerDispatchInputs[] = [];
    let deviceRef: Optional<GPUDevice>;

    let clearPipe: Optional<GPUComputePipeline>;
    const mockNative: NativeUpscaler = {
      ...nativeUpscaler,
      isSupported: () => supported,
      createContext(device, config) {
        deviceRef = device;
        createdConfigs.push(config);
        return {
          evaluate(inputs) {
            dispatches.push(inputs);
            clearPipe ??= device.createComputePipeline({
              layout: "auto",
              compute: {
                module: device.createShaderModule({
                  code: /* wgsl */ `
                    @group(0) @binding(0) var dst: texture_storage_2d<rgba16float, write>;
                    @compute @workgroup_size(8, 8)
                    fn main(@builtin(global_invocation_id) id: vec3u) {
                      let d = textureDimensions(dst);
                      if (id.x < d.x && id.y < d.y) {
                        textureStore(dst, id.xy, vec4f(0.1, 0.7, 0.3, 1.0));
                      }
                    }
                  `,
                }),
                entryPoint: "main",
              },
            });
            const enc = device.createCommandEncoder({ label: "mock-native-upscale" });
            const pass = enc.beginComputePass();
            pass.setPipeline(clearPipe);
            pass.setBindGroup(
              0,
              device.createBindGroup({
                layout: clearPipe.getBindGroupLayout(0),
                entries: [{ binding: 0, resource: inputs.output.createView() }],
              }),
            );
            pass.dispatchWorkgroups(
              Math.ceil(inputs.displaySize[0] / 8),
              Math.ceil(inputs.displaySize[1] / 8),
            );
            pass.end();
            device.queue.submit([enc.finish()]);
          },
          destroy: vi.fn(),
        };
      },
    };

    const { app, client } = await startScene({ width: 64, height: 64, upscaler: mockNative });
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "auto",
      quality: "performance",
      sharpness: 0.3,
    });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);

    expect(deviceRef).toBeDefined();
    expect(createdConfigs).toHaveLength(1);
    expect(createdConfigs[0]).toMatchObject({
      renderSize: [32, 32],
      displaySize: [64, 64],
      colorFormat: "rgba16float",
      depthFormat: "depth32float",
      motionFormat: "rg16float",
      hdr: true,
      depthInverted: true,
    });
    expect(dispatches.length).toBeGreaterThanOrEqual(2);
    const last = dispatches.at(-1);
    expect(last).toBeDefined();
    if (!last) return;
    expect(last.renderSize).toEqual([32, 32]);
    expect(last.displaySize).toEqual([64, 64]);
    expect(last.motionVectorScale).toEqual([1, 1]);
    expect(last.cameraNear).toBeCloseTo(0.1, 3);
    expect(last.cameraFar).toBeCloseTo(1000, 1);
    expect(last.cameraFovY).toBeCloseTo(Math.PI / 4, 3);
    expect(last.sharpness).toBeCloseTo(0.3, 4);
    expect(last.reactiveMask).toBeDefined();

    const snap = await client.call("render.graph_snapshot", {});
    expect(snap.passes.some((p) => p.kind === "external" && p.feature === "icicle.upscale")).toBe(
      true,
    );
    await app.dispose();

    // Unsupported native upscaler must fall back to tsr without calling createContext.
    supported = false;
    const prevCreated = createdConfigs.length;
    const fallbackScene = await startScene({ width: 64, height: 64, upscaler: mockNative });
    await fallbackScene.client.call("render.set_upscaling", {
      enabled: true,
      backend: "auto",
      quality: "performance",
    });
    fallbackScene.app.step(1 / 60);
    await fallbackScene.client.call("render.ready", {});
    fallbackScene.app.step(1 / 60);
    expect(createdConfigs.length).toBe(prevCreated);
    const fbSnap = await fallbackScene.client.call("render.graph_snapshot", {});
    expect(fbSnap.passes.some((p) => p.id.includes("upscale.tsr.accumulate"))).toBe(true);
    await fallbackScene.app.dispose();
  });

  test("grid, debug_draw and view_mode (including motionVectors & reactiveMask) align cleanly at renderScale < 1", async () => {
    const { app, client, images } = await startScene({ width: 64, height: 64 });

    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "wgsl-fsr",
      renderScale: 0.5,
    });
    await client.call("render.set_grid", { grid: { plane: "xz", cell: 1, subdivisions: 10 } });
    await client.call("render.debug_draw", {
      layer: "axes",
      shapes: [
        {
          kind: "polyline",
          points: [
            [-2, -1, 0],
            [2, 1, 0],
          ],
          color: [0, 1, 0, 1],
          depthTest: true,
        },
      ],
    });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);

    // Depth view mode must cover the full 64x64 display (the right-hand blue quad extends into x > 32, y > 32).
    await client.call("render.set_view_mode", { mode: "depth" });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);
    await client.call("render.screenshot", { path: "depth-scaled.png" });
    const depthImg = images.get("depth-scaled.png")?.data;
    expect(depthImg).toBeDefined();
    // Sample a pixel in the lower-right quadrant on the blue quad (x=42, y=38) — must be non-black!
    const brOffset = (38 * 64 + 42) * 4;
    expect(depthImg?.[brOffset] as number).toBeGreaterThan(20);

    // MotionVectors and ReactiveMask debug modes must render cleanly without validation errors.
    await client.call("render.set_view_mode", { mode: "motionVectors" });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);
    const mvShot = await client.call("render.screenshot", { path: "mv-scaled.png" });
    expect(mvShot.failedPipelines).toBeUndefined();
    // Neutral zero motion encodes to ~0.5 (128 sRGB / ~188 encoded) in R and G.
    expect(mvShot.meanColor[0] as number).toBeGreaterThan(80);
    expect(mvShot.meanColor[1] as number).toBeGreaterThan(80);

    await client.call("render.set_view_mode", { mode: "reactiveMask" });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);
    const reactShot = await client.call("render.screenshot", { path: "reactive-scaled.png" });
    expect(reactShot.failedPipelines).toBeUndefined();

    await app.dispose();
  });

  test("captures and Redraws under motion show exactly the frame the Step rendered, and change nothing the next Step renders", async () => {
    const plain = await startScene();
    const captured = await startScene();
    for (const { app, client } of [plain, captured]) {
      await client.call("render.set_upscaling", {
        enabled: true,
        backend: "wgsl-fsr",
        renderScale: 0.5,
      });
      app.step(1 / 60);
      await client.call("render.ready", {});
    }
    const shows = ({ app }: typeof plain) => {
      const { session } = app.world.resource(Renderer) as Renderer;
      const target = app.world.resource(RenderViews)?.targets.windows.get("main");
      return session.readTexture(target as GPUTexture);
    };
    for (let i = 0; i < 6; i++) {
      for (const { app, cam, red } of [plain, captured]) {
        app.world.insert(cam, Transform, { translation: [0.15 * i, 0, 4] });
        app.world.insert(red, Transform, { translation: [-0.8, 0.2 * i, 0], scale: [0.6, 0.8, 1] });
        app.step(1 / 60);
      }
      const shown = await shows(plain);
      expect(meanAbsDiff(await shows(captured), shown)).toBe(0);
      await captured.client.call("render.pick", { x: 32, y: 32 });
      await captured.client.call("render.screenshot", { path: "moving.png" });
      expect(meanAbsDiff(captured.images.get("moving.png")?.data as Uint8Array, shown)).toBe(0);
      captured.app.redraw();
      expect(meanAbsDiff(await shows(captured), shown)).toBe(0);
    }
    await plain.app.dispose();
    await captured.app.dispose();
  });

  test("a native upscaler makes way for spatial FSR 1 in a View whose Render Path has no motion vectors, and gets its context back with them", async () => {
    let contexts = 0;
    const upscaler: NativeUpscaler = {
      ...nativeUpscaler,
      createContext: () => {
        contexts++;
        return { evaluate: () => true, destroy: () => void contexts-- };
      },
    };
    const { app, client } = await startScene({ upscaler });
    await client.call("render.set_upscaling", { enabled: true, backend: "auto" });
    const path = await client.call("render.get_path", { id: "icicle.forwardPlus" });
    const { features } = path;
    const upscaling = async (over: readonly string[]) => {
      await client.call("render.set_path", { ...path, features: [...over] });
      app.step(1 / 60);
      const { passes } = await client.call("render.graph_snapshot", {});
      return {
        native: passes.some((p) => p.id.endsWith("upscale.native")),
        fsr1: passes.some((p) => p.id.includes("upscale.fsr1")),
        contexts,
      };
    };
    expect(await upscaling(features)).toEqual({ native: true, fsr1: false, contexts: 1 });
    const without = features.filter((f) => f !== "icicle.motion_vectors");
    expect(await upscaling(without)).toEqual({ native: false, fsr1: true, contexts: 0 });
    expect(await upscaling(features)).toEqual({ native: true, fsr1: false, contexts: 1 });
    await app.dispose();
  });

  test("a native upscaler's context is destroyed when its device is lost, and when the App is disposed", async () => {
    const live = new Set<object>();
    const { app, client } = await startScene({
      upscaler: {
        ...nativeUpscaler,
        createContext: () => {
          const context = { evaluate: () => true, destroy: () => void live.delete(context) };
          live.add(context);
          return context;
        },
      },
    });
    await client.call("render.set_upscaling", { enabled: true, backend: "auto" });
    app.step(1 / 60);
    expect(live.size).toBe(1);
    const lost = app.world.resource(Renderer) as Renderer;
    lost.session.device.destroy();
    await lost.session.device.lost;
    await vi.waitFor(() => {
      const renderer = app.world.resource(Renderer) as Renderer;
      expect(renderer !== lost && !renderer.rebuilding).toBe(true);
    });
    expect(live.size).toBe(0);
    app.step(1 / 60);
    expect(live.size).toBe(1);
    await app.dispose();
    expect(live.size).toBe(0);
  });

  test("a capture leaves the native upscaler's own history alone", async () => {
    const evaluate = vi.fn(() => true);
    const createContext = vi.fn(() => ({ evaluate, destroy() {} }));
    const { app, client } = await startScene({
      upscaler: { ...nativeUpscaler, createContext },
    });
    await client.call("render.set_upscaling", { enabled: true, quality: "performance" });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);
    const evaluated = evaluate.mock.calls.length;
    const shot = await client.call("render.screenshot", {});
    expect(shot.likelyBlank).toBe(false);
    await client.call("render.pick", { x: 32, y: 32 });
    expect(evaluate).toHaveBeenCalledTimes(evaluated);
    app.step(1 / 60);
    expect(evaluate).toHaveBeenCalledTimes(evaluated + 1);
    expect(createContext).toHaveBeenCalledTimes(1);
    await app.dispose();
  });

  test("the fallback dispatch's uniform belongs to the session, which frees it when it is disposed", async () => {
    const { device } = await createGpuSession(navigator.gpu);
    const session = await createGpuSession(device);
    const fsr1 = createWgslFsr1(session);
    const texture = (usage: number) =>
      device.createTexture({ format: "rgba16float", size: [8, 8], usage });
    const input = texture(GPUTextureUsage.TEXTURE_BINDING);
    const output = texture(GPUTextureUsage.STORAGE_BINDING);
    const created = vi.spyOn(device, "createBuffer");
    fsr1.dispatchFallback(input, output, [8, 8], [8, 8]);
    fsr1.dispatchFallback(input, output, [8, 8], [8, 8]);
    expect(created).toHaveBeenCalledTimes(1);
    expect(session.stats().buffers).toBe(1);
    session.dispose();
    expect(session.stats().buffers).toBe(0);
    device.destroy();
  });

  test("falls back safely to WGSL without black frames when native evaluate() returns false or throws, and destroys stale native contexts", async () => {
    let mode: "returnFalse" | "throw" | "ok" = "returnFalse";
    const destroyedCount = { value: 0 };
    const evalCalls = { value: 0 };

    const makeMock = (): NativeUpscaler => ({
      ...nativeUpscaler,
      createContext: () => ({
        evaluate() {
          evalCalls.value++;
          if (mode === "throw") throw new Error("native dispatch failed");
          if (mode === "returnFalse") return false;
          return true;
        },
        destroy() {
          destroyedCount.value++;
        },
      }),
    });

    // 1. evaluate() returning false must NOT produce a black frame on frame 0 and must switch to WGSL FSR afterwards.
    let frame0Tex: Optional<GPUTexture>;
    let frame0Device: Optional<GPUDevice>;
    const frame0Target: PresentationTarget = {
      canvas: { width: 64, height: 64 } as HTMLCanvasElement,
      configure(cfg) {
        frame0Tex?.destroy();
        frame0Device = cfg.device;
        frame0Tex = cfg.device.createTexture({
          size: [64, 64],
          format: cfg.format,
          usage: (cfg.usage ?? GPUTextureUsage.RENDER_ATTACHMENT) | GPUTextureUsage.COPY_SRC,
        });
      },
      unconfigure() {
        frame0Tex?.destroy();
        frame0Tex = undefined;
      },
      getCurrentTexture() {
        return frame0Tex as GPUTexture;
      },
    };
    const { app, client } = await startScene({
      width: 64,
      height: 64,
      upscaler: makeMock(),
      presented: frame0Target,
    });
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "auto",
      quality: "performance",
    });
    app.step(1 / 60);
    expect(destroyedCount.value).toBeGreaterThanOrEqual(1);

    // Read back frame 0 directly from the presented target: dispatchFallback must have written non-black pixels.
    expect(frame0Device).toBeDefined();
    expect(frame0Tex).toBeDefined();
    if (frame0Device && frame0Tex) {
      const readback = frame0Device.createBuffer({
        size: 256 * 64,
        usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
      });
      const enc = frame0Device.createCommandEncoder();
      enc.copyTextureToBuffer(
        { texture: frame0Tex },
        { buffer: readback, bytesPerRow: 256 },
        [64, 64],
      );
      frame0Device.queue.submit([enc.finish()]);
      await readback.mapAsync(GPUMapMode.READ);
      const raw = new Uint8Array(readback.getMappedRange());
      // Top-center background pixel (32, 4) has clearColor [0.04, 0.06, 0.1, 1] -> non-zero blue channel.
      const bgB = raw[4 * 256 + 32 * 4 + 2] as number;
      expect(bgB).toBeGreaterThan(40);
      readback.unmap();
      readback.destroy();
    }

    await client.call("render.ready", {});
    const shotFirst = await client.call("render.screenshot", { path: "native-false-first.png" });
    expect(shotFirst.likelyBlank).toBe(false);
    expect(shotFirst.meanColor[2] as number).toBeGreaterThan(20);

    // Next step switches cleanly to WGSL TSR without retrying the failed native context.
    const callsAfterFallback = evalCalls.value;
    app.step(1 / 60);
    expect(evalCalls.value).toBe(callsAfterFallback);
    const snap = await client.call("render.graph_snapshot", {});
    expect(snap.passes.some((p) => p.id.includes("upscale.tsr.accumulate"))).toBe(true);
    const shotNext = await client.call("render.screenshot", { path: "native-false-next.png" });
    expect(shotNext.likelyBlank).toBe(false);

    // 2. Throwing evaluate() also falls back cleanly when reconfigured.
    mode = "throw";
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "auto",
      quality: "quality",
    });
    app.step(1 / 60);
    await client.call("render.ready", {});
    const shotThrow = await client.call("render.screenshot", { path: "native-throw.png" });
    expect(shotThrow.likelyBlank).toBe(false);

    // 3. Disabling upscaling or removing a view destroys its active native context.
    mode = "ok";
    const beforeDisable = destroyedCount.value;
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "auto",
      quality: "balanced",
    });
    app.step(1 / 60);
    await client.call("render.set_upscaling", { enabled: false });
    app.step(1 / 60);
    expect(destroyedCount.value).toBeGreaterThan(beforeDisable);

    frame0Tex?.destroy();
    await app.dispose();
  });

  test("ground grid coplanar with a y=0 floor stays stable without flicker under wgsl-fsr jitter", async () => {
    const { app, client, cam, red, blue, images } = await startScene({ width: 128, height: 72 });
    // Pitch camera slightly downward looking across the y = 0 ground plane.
    app.world.insert(cam, Transform, {
      translation: [0, 2.2, 5.0],
      rotation: [-0.22, 0, 0, Math.sqrt(1 - 0.22 * 0.22)],
    });
    // Lay the red quad flat on y = 0 (rotated -90 deg around X) so it is exact-coplanar with the xz grid.
    const halfSin = Math.SQRT1_2;
    app.world.insert(red, Transform, {
      translation: [0, 0, 0],
      rotation: [-halfSin, 0, 0, halfSin],
      scale: [6, 6, 1],
    });
    // Place the blue quad standing upright above the floor in front of the grid so it must still occlude it.
    app.world.insert(blue, Transform, {
      translation: [0, 1.0, 1.5],
      rotation: [0, 0, 0, 1],
      scale: [0.9, 0.9, 1],
    });

    await client.call("render.set_grid", { grid: { plane: "xz", cell: 1, subdivisions: 10 } });
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "wgsl-fsr",
      quality: "quality",
      sharpness: 0.35,
    });

    // Warm up pipelines before accumulating temporal history.
    app.step(1 / 60);
    await client.call("render.ready", {});
    for (let i = 0; i < 16; i++) app.step(1 / 60);
    await client.call("render.screenshot", { path: "grid-fsr-a.png" });
    app.step(1 / 60);
    await client.call("render.screenshot", { path: "grid-fsr-b.png" });
    app.step(1 / 60);
    await client.call("render.screenshot", { path: "grid-fsr-c.png" });

    const a = images.get("grid-fsr-a.png")?.data;
    const b = images.get("grid-fsr-b.png")?.data;
    const c = images.get("grid-fsr-c.png")?.data;
    expect(a).toBeDefined();
    expect(b).toBeDefined();
    expect(c).toBeDefined();
    if (!(a && b && c)) return;

    // Temporal history must be seeded cleanly (no alpha drift from uninitialized zero history).
    expect(a[3]).toBe(255);
    expect(b[3]).toBe(255);

    expect(meanAbsDiff(a, b)).toBeLessThan(0.5);
    expect(meanAbsDiff(b, c)).toBeLessThan(0.5);

    // Count pixels that change noticeably between consecutive jitter phases (flickering grid lines jump by > 15).
    const flickeringRatio = (p: Uint8Array, q: Uint8Array): number => {
      let changed = 0;
      const pixels = p.length / 4;
      for (let i = 0; i < p.length; i += 4) {
        const d = Math.max(
          Math.abs((p[i] as number) - (q[i] as number)),
          Math.abs((p[i + 1] as number) - (q[i + 1] as number)),
          Math.abs((p[i + 2] as number) - (q[i + 2] as number)),
        );
        if (d > 15) changed++;
      }
      return changed / pixels;
    };
    expect(flickeringRatio(a, b)).toBeLessThan(0.005);
    expect(flickeringRatio(b, c)).toBeLessThan(0.005);

    // Compare against the same scene with the grid turned off:
    // - On the coplanar y = 0 floor, the grid must be clearly visible (not discarded by depth bias).
    // - Behind the upright occluder quad at the screen center, the grid must remain occluded.
    await client.call("render.set_grid", { grid: null });
    await client.call("render.screenshot", { path: "grid-fsr-off.png" });
    const off = images.get("grid-fsr-off.png")?.data;
    expect(off).toBeDefined();
    if (!off) return;

    // Center pixel hits the upright quad standing in front of the grid: occluded -> matches grid-off.
    const center = (36 * 128 + 64) * 4;
    expect([...a.slice(center, center + 3)]).toEqual([...off.slice(center, center + 3)]);

    // Lower-center pixel hits the Z-axis grid line on the coplanar y = 0 floor: grid must be visible.
    const onFloorAxis = (60 * 128 + 64) * 4;
    const axisBoost =
      Math.abs((a[onFloorAxis] as number) - (off[onFloorAxis] as number)) +
      Math.abs((a[onFloorAxis + 1] as number) - (off[onFloorAxis + 1] as number)) +
      Math.abs((a[onFloorAxis + 2] as number) - (off[onFloorAxis + 2] as number));
    expect(axisBoost).toBeGreaterThan(80);
    await app.dispose();
  });

  test("wgsl tsr accumulates steadily across jitter phases, preserves alpha, handles RCAS and disocclusion, and is the auto default", async () => {
    const { app, client, images, red } = await startScene({ width: 96, height: 64 });
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "auto",
      quality: "performance",
      sharpness: 0.25,
    });
    const info = await client.call("render.view_info", {});
    expect(info.views[0]?.upscaler?.backend).toBe("tsr");

    app.step(1 / 60);
    await client.call("render.ready", {});
    for (let i = 0; i < 6; i++) app.step(1 / 60);

    const snap = await client.call("render.graph_snapshot", {});
    expect(snap.passes.some((p) => p.id.includes("upscale.tsr.accumulate"))).toBe(true);
    expect(snap.passes.some((p) => p.id.includes("rcas"))).toBe(true);

    await client.call("render.screenshot", { path: "tsr-a.png" });
    app.step(1 / 60);
    await client.call("render.screenshot", { path: "tsr-b.png" });
    const a = images.get("tsr-a.png")?.data;
    const b = images.get("tsr-b.png")?.data;
    expect(a).toBeDefined();
    expect(b).toBeDefined();
    if (a && b) {
      expect(a[3]).toBe(255);
      expect(meanAbsDiff(a, b)).toBeLessThan(1.5);
    }

    // Disocclusion: move the left quad away so its former region recovers the background promptly.
    app.world.insert(red, Transform, { translation: [12, 0, 0] });
    app.step(1 / 60);
    const moved = await client.call("render.screenshot", { path: "tsr-moved.png" });
    expect(moved.failedPipelines).toBeUndefined();
    const m = images.get("tsr-moved.png")?.data;
    if (a && m) {
      const sample = (32 * 96 + 34) * 4;
      const bg = (2 * 96 + 2) * 4;
      expect(Math.abs((a[sample + 2] as number) - (a[bg + 2] as number))).toBeGreaterThan(40);
      expect(Math.abs((m[sample] as number) - (m[bg] as number))).toBeLessThan(15);
      expect(Math.abs((m[sample + 1] as number) - (m[bg + 1] as number))).toBeLessThan(15);
      expect(Math.abs((m[sample + 2] as number) - (m[bg + 2] as number))).toBeLessThan(15);
    }

    await app.dispose();
  });
});
