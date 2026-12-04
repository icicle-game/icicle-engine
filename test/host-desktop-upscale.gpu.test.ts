import {
  type AssetStore,
  AssetsResource,
  createInspectionClient,
  definePlugin,
  memoryAssetSource,
  type Optional,
  type PluginContext,
  Transform,
  tomlText,
} from "@icicle-engine/core";
import {
  createDesktopAppHost,
  probeDesktopUpscalers,
  runDesktopApp,
} from "@icicle-engine/host-desktop";
import { createNodeGpu } from "@icicle-engine/host-node";
import {
  type BakedMesh,
  camera3d,
  encodeBakedMesh,
  MeshRenderer,
  RenderPlugins,
  RenderViews,
} from "@icicle-engine/render";
import { expect, test } from "vitest";
import { createDesktopNativeUpscaler } from "../packages/host-desktop/src/native-upscaler.ts";

const activeAdapter: "hardware" | "software" =
  process.env.ICICLE_GPU === "hardware" ? "hardware" : "software";

function makeQuadMesh(materialRef: string, halfSize = 1.2): BakedMesh {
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

const DesktopSceneAssets = definePlugin({
  name: "game.desktop_upscale_assets",
  register: [
    memoryAssetSource("game.desktopFiles", {
      "quad.mesh": encodeBakedMesh(makeQuadMesh("icicle.material:quad.material")),
      "quad.material": tomlText({
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [0.2, 0.75, 0.95, 1] },
      }),
    }),
  ],
});

test("the desktop App Host drives RenderPlugins with upscaling enabled, selecting an external vendor SDK or WGSL TSR in auto mode", async () => {
  const probe = probeDesktopUpscalers();
  const preferred = probe.upscalers.backends.find(
    (b) =>
      b.kind === probe.upscalers.preferredNative &&
      b.available &&
      b.hardwareMatch &&
      b.libraryName !== "builtin-vulkan-compute",
  );
  const expectedBackend = activeAdapter === "hardware" && preferred ? preferred.kind : "tsr";

  let game: Optional<PluginContext>;
  const desktop = await createDesktopAppHost({
    app: {
      game: definePlugin({
        name: "game",
        requires: [RenderPlugins, DesktopSceneAssets],
        start(ctx) {
          game = ctx;
        },
      }),
      gpu: activeAdapter,
    },
    width: 320,
    height: 180,
    headless: true,
    upscaler: "auto",
  });

  try {
    const { world } = game as unknown as PluginContext;
    const assets = world.resource(AssetsResource) as AssetStore;
    const mesh = assets.load("icicle.mesh:quad.mesh");
    world.spawn(
      ...camera3d({
        clearColor: [0.05, 0.08, 0.14, 1],
      }),
      [Transform, { translation: [0, 0, 4] }],
    );
    world.spawn([MeshRenderer, { mesh }], [Transform, { translation: [0, 0, 0] }]);

    const client = createInspectionClient(desktop.appHost.connect("main"));
    await assets.settled();
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "auto",
      quality: "quality",
      sharpness: 0.2,
    });
    // The Driver passes frames without a Step while the GPU is behind.
    for (let i = 0; i < 300 && desktop.window.presentation.presentedFrames < 6; i++) {
      desktop.frame((i * 1000) / 60);
      await new Promise((r) => setTimeout(r, 10));
    }
    expect(desktop.window.presentation.mode).toBe("headless");
    await client.call("render.ready", {});

    const snap = await client.call("render.graph_snapshot", {});
    expect(snap.passes.some((p) => p.feature === "icicle.upscale")).toBe(true);
    if (expectedBackend === "fsr3") {
      expect(snap.passes.some((p) => p.kind === "external" && p.feature === "icicle.upscale")).toBe(
        true,
      );
    }
    const views = world.resource(RenderViews);
    const activeView = views?.views[0];
    expect(activeView?.upscaling?.backend).toBe(expectedBackend);
    expect(activeView?.renderSize?.[0]).toBeLessThan(320);
    await desktop.window.flush();
    expect(desktop.window.presentation.presentedFrames).toBeGreaterThanOrEqual(6);

    // Screenshot confirms the rendered quad survived upscaling + tonemapping without blank frames.
    const shot = await client.call("render.screenshot", {});
    expect(shot.width).toBe(320);
    expect(shot.height).toBe(180);
    expect(shot.likelyBlank).toBe(false);
    expect(shot.failedPipelines).toBeUndefined();
  } finally {
    await desktop.close();
  }
});

test("runDesktopApp applies upscaleQuality/upscaleSharpness and rejects unavailable explicit native backends", async () => {
  const GamePlugin = definePlugin({
    name: "acme.desktopDriverGame",
    requires: [RenderPlugins, DesktopSceneAssets],
    register: [],
  });

  const okResult = await runDesktopApp({
    app: { game: GamePlugin, gpu: "software" },
    headless: true,
    width: 320,
    height: 180,
    upscaler: "wgsl-fsr",
    upscaleQuality: "performance",
    upscaleSharpness: 0.4,
    maxFrames: 2,
    fixedDt: 1 / 60,
  });
  expect(okResult.ok).toBe(true);
  expect(okResult.upscalerDiagnostic).toMatchObject({
    requested: "wgsl-fsr",
    available: true,
    resolved: "wgsl-fsr",
  });

  await expect(
    runDesktopApp({
      app: { game: GamePlugin, gpu: "software" },
      headless: true,
      upscaler: "metalfx",
      maxFrames: 1,
    }),
  ).rejects.toMatchObject({ kind: "icicle.bad_state", path: "upscaler" });
});

function f32ToF16(val: number): number {
  const buf = new ArrayBuffer(4);
  const f32 = new Float32Array(buf);
  const u32 = new Uint32Array(buf);
  f32[0] = Math.max(-65504, Math.min(65504, val));
  const x = u32[0] ?? 0;
  const sign = (x >> 16) & 0x8000;
  const exp = ((x >> 23) & 0xff) - 112;
  const mant = x & 0x007fffff;
  if (exp <= 0) return sign;
  if (exp >= 31) return sign | 0x7bff;
  return sign | (exp << 10) | (mant >> 13);
}

function f16ToF32(h: number): number {
  const s = (h & 0x8000) << 16;
  const e = (h >> 10) & 0x1f;
  const m = h & 0x03ff;
  const buf = new ArrayBuffer(4);
  const u32 = new Uint32Array(buf);
  const f32 = new Float32Array(buf);
  if (e === 0) {
    u32[0] = s;
    return f32[0] ?? 0;
  }
  u32[0] = s | ((e + 112) << 23) | (m << 13);
  return f32[0] ?? 0;
}

async function readRgba16fTexture(
  device: GPUDevice,
  texture: GPUTexture,
  width: number,
  height: number,
): Promise<Float32Array> {
  const bytesPerRow = (width * 8 + 255) & ~255;
  const buf = device.createBuffer({
    size: bytesPerRow * height,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const enc = device.createCommandEncoder();
  enc.copyTextureToBuffer({ texture }, { buffer: buf, bytesPerRow, rowsPerImage: height }, [
    width,
    height,
  ]);
  device.queue.submit([enc.finish()]);
  await buf.mapAsync(GPUMapMode.READ);
  const mapped = new Uint16Array(buf.getMappedRange());
  const rowU16 = bytesPerRow >>> 1;
  const out = new Float32Array(width * height * 4);
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width * 4; x++) {
      out[y * width * 4 + x] = f16ToF32(mapped[y * rowU16 + x] ?? 0);
    }
  }
  buf.unmap();
  buf.destroy();
  return out;
}

test("executes zero-copy Vulkan Compute fsr3 directly on wgpu-native textures without readback or writeTexture", async () => {
  const probe = probeDesktopUpscalers();
  const fsr3 = probe.upscalers.backends.find((b) => b.kind === "fsr3");
  if (!fsr3?.available) return;

  const gpu = createNodeGpu({ adapter: activeAdapter });
  const adapter = await gpu.requestAdapter();
  if (!adapter) throw new Error("expected a WebGPU adapter");
  const device = await adapter.requestDevice();

  const makeTextures = (rw: number, rh: number, dw: number, dh: number) => {
    const color = device.createTexture({
      size: [rw, rh],
      format: "rgba16float",
      usage:
        GPUTextureUsage.TEXTURE_BINDING |
        GPUTextureUsage.COPY_DST |
        GPUTextureUsage.RENDER_ATTACHMENT,
    });
    const depth = device.createTexture({
      size: [rw, rh],
      format: "depth32float",
      usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.RENDER_ATTACHMENT,
    });
    const motion = device.createTexture({
      size: [rw, rh],
      format: "rg16float",
      usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
    });
    const reactive = device.createTexture({
      size: [rw, rh],
      format: "r8unorm",
      usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
    });
    const output = device.createTexture({
      size: [dw, dh],
      format: "rgba16float",
      usage:
        GPUTextureUsage.STORAGE_BINDING |
        GPUTextureUsage.TEXTURE_BINDING |
        GPUTextureUsage.RENDER_ATTACHMENT |
        GPUTextureUsage.COPY_SRC,
    });
    // Zero-init motion and reactive so no uninitialized reads occur.
    device.queue.writeTexture(
      { texture: motion },
      new Uint16Array(rw * rh * 2),
      { bytesPerRow: rw * 4, rowsPerImage: rh },
      [rw, rh],
    );
    device.queue.writeTexture(
      { texture: reactive },
      new Uint8Array(rw * rh),
      { bytesPerRow: rw, rowsPerImage: rh },
      [rw, rh],
    );
    return { color, depth, motion, reactive, output };
  };

  const writeRgba16f = (
    texture: GPUTexture,
    w: number,
    h: number,
    fn: (x: number, y: number) => [number, number, number, number],
  ) => {
    const data = new Uint16Array(w * h * 4);
    for (let y = 0; y < h; y++) {
      for (let x = 0; x < w; x++) {
        const [r, g, b, a] = fn(x, y);
        const i = (y * w + x) * 4;
        data[i] = f32ToF16(r);
        data[i + 1] = f32ToF16(g);
        data[i + 2] = f32ToF16(b);
        data[i + 3] = f32ToF16(a);
      }
    }
    device.queue.writeTexture({ texture }, data, { bytesPerRow: w * 8, rowsPerImage: h }, [w, h]);
  };

  const upscaler = createDesktopNativeUpscaler({ preference: "fsr3" });
  const rw = 32;
  const rh = 18;
  const dw = 64;
  const dh = 36;
  const t1 = makeTextures(rw, rh, dw, dh);
  const t2 = makeTextures(40, 22, 80, 44);

  const ctx = upscaler.createContext(device, {
    renderSize: [rw, rh],
    displaySize: [dw, dh],
    colorFormat: "rgba16float",
    depthFormat: "depth32float",
    motionFormat: "rg16float",
    quality: "performance",
    hdr: true,
    depthInverted: true,
  });

  try {
    device.pushErrorScope("validation");

    // Frame 1: smooth gradient
    writeRgba16f(t1.color, rw, rh, (x, y) => [x / (rw - 1), y / (rh - 1), 0.5, 1.0]);

    // Spy on queue.writeTexture & encoder.copyTextureToBuffer strictly during ctx.evaluate
    let evalWriteTextureCalls = 0;
    let evalCopyToBufferCalls = 0;
    const origWriteTexture = device.queue.writeTexture.bind(device.queue);
    const origCreateEncoder = device.createCommandEncoder.bind(device);

    const evaluateWithSpy = (
      textures: ReturnType<typeof makeTextures>,
      rSize: readonly [number, number],
      dSize: readonly [number, number],
      jitterPx: readonly [number, number],
      resetHistory: boolean,
      sharpness: number,
    ) => {
      device.queue.writeTexture = ((...args: Parameters<GPUQueue["writeTexture"]>) => {
        evalWriteTextureCalls += 1;
        return origWriteTexture(...args);
      }) as GPUQueue["writeTexture"];
      device.createCommandEncoder = ((...args: Parameters<GPUDevice["createCommandEncoder"]>) => {
        const enc = origCreateEncoder(...args);
        const origCopy = enc.copyTextureToBuffer.bind(enc);
        enc.copyTextureToBuffer = ((
          ...cArgs: Parameters<GPUCommandEncoder["copyTextureToBuffer"]>
        ) => {
          evalCopyToBufferCalls += 1;
          return origCopy(...cArgs);
        }) as GPUCommandEncoder["copyTextureToBuffer"];
        return enc;
      }) as GPUDevice["createCommandEncoder"];
      try {
        return ctx.evaluate({
          color: textures.color,
          depth: textures.depth,
          motionVectors: textures.motion,
          reactiveMask: textures.reactive,
          output: textures.output,
          renderSize: rSize,
          displaySize: dSize,
          jitterPx,
          motionVectorScale: [1, 1],
          deltaTimeMs: 16.6667,
          preExposure: 1,
          exposureScale: 1,
          resetHistory,
          cameraNear: 0.1,
          cameraFar: 1000,
          cameraFovY: Math.PI / 4,
          sharpness,
        });
      } finally {
        device.queue.writeTexture = origWriteTexture;
        device.createCommandEncoder = origCreateEncoder;
      }
    };

    expect(evaluateWithSpy(t1, [rw, rh], [dw, dh], [0, 0], true, 0.2)).toBe(true);
    const out1 = await readRgba16fTexture(device, t1.output, dw, dh);
    const mid = (Math.floor(dh / 2) * dw + Math.floor(dw / 2)) * 4;
    expect(out1[mid]).toBeGreaterThan(0.4);
    expect(out1[mid]).toBeLessThan(0.6);
    expect(out1[mid + 1]).toBeGreaterThan(0.4);
    expect(out1[mid + 1]).toBeLessThan(0.6);
    expect(out1[mid + 2]).toBeCloseTo(0.5, 2);
    expect(out1[mid + 3]).toBeCloseTo(1.0, 2);

    // Frame 2: uniform bright color with jitter and resetHistory=false -> neighborhood AABB clamps stale history
    writeRgba16f(t1.color, rw, rh, () => [0.8, 0.8, 0.8, 1.0]);
    expect(evaluateWithSpy(t1, [rw, rh], [dw, dh], [0.125, -0.125], false, 0.2)).toBe(true);
    const out2 = await readRgba16fTexture(device, t1.output, dw, dh);
    expect(out2[mid]).toBeCloseTo(0.8, 2);
    expect(out2[mid + 1]).toBeCloseTo(0.8, 2);
    expect(out2[mid + 2]).toBeCloseTo(0.8, 2);

    // Frame 3: dynamic resize (40x22 -> 80x44)
    writeRgba16f(t2.color, 40, 22, () => [0.25, 0.25, 0.25, 1.0]);
    expect(evaluateWithSpy(t2, [40, 22], [80, 44], [0, 0], true, 0)).toBe(true);
    const out3 = await readRgba16fTexture(device, t2.output, 80, 44);
    expect(out3[0]).toBeCloseTo(0.25, 2);
    expect(out3[3]).toBeCloseTo(1.0, 2);

    // Zero CPU readback / upload occurred inside native upscaler evaluation.
    expect(evalWriteTextureCalls).toBe(0);
    expect(evalCopyToBufferCalls).toBe(0);
    expect(await device.popErrorScope()).toBeNull();
  } finally {
    ctx.destroy();
    for (const tex of [
      t1.color,
      t1.depth,
      t1.motion,
      t1.reactive,
      t1.output,
      t2.color,
      t2.depth,
      t2.motion,
      t2.reactive,
      t2.output,
    ]) {
      tex.destroy();
    }
    device.destroy();
  }
});
