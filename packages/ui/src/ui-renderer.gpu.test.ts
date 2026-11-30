import {
  createApp,
  createHostInputQueue,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  memoryAssetSource,
  type Optional,
  type PresentationTarget,
  RedrawRequest,
  serveInspection,
  Transform,
  tomlText,
} from "@icicle-engine/core";
import {
  type BakedMesh,
  camera3d,
  encodeBakedMesh,
  MeshRenderer,
  Renderer,
  RenderPlugins,
} from "@icicle-engine/render";
import { describe, expect, onTestFinished, test, vi } from "vitest";
import type { UiImage } from "./ui-image.ts";
import { UiPlugin, UiRuntime, uiHudCamera, uiWorldCamera } from "./ui-plugin.ts";
import { type UiNode, UiTree } from "./ui-tree.ts";

function makeTexturedQuadMesh(materialRef: string, halfW = 1.0, halfH = 1.0): BakedMesh {
  const attributes = new Uint32Array(12);
  const uv = new Float32Array(attributes.buffer);
  const uvs = [0, 1, 1, 1, 1, 0, 0, 0];
  for (let i = 0; i < 4; i++) {
    uv[i * 3] = uvs[i * 2] as number;
    uv[i * 3 + 1] = uvs[i * 2 + 1] as number;
    attributes[i * 3 + 2] = 0xffffffff;
  }
  return {
    bounds: new Float32Array([-halfW, -halfH, -0.01, halfW, halfH, 0.01]),
    sections: [{ material: materialRef, firstCluster: 0, clusterCount: 1 }],
    clusters: new Uint32Array([0, 0, 4, 2]),
    clusterBounds: new Float32Array([0, 0, 0, Math.hypot(halfW, halfH), 0, 0, 1, 0.1]),
    clusterVertices: new Uint32Array([0, 1, 2, 3]),
    clusterTriangles: new Uint8Array([0, 1, 2, 0, 2, 3]),
    positions: new Float32Array([
      -halfW,
      -halfH,
      0,
      halfW,
      -halfH,
      0,
      halfW,
      halfH,
      0,
      -halfW,
      halfH,
      0,
    ]),
    normals: new Float32Array(Array.from({ length: 4 }, () => [0, 0, 1, 1, 0, 0, 1]).flat()),
    attributes,
  };
}

const WorldUiAssetsPlugin = definePlugin({
  name: "acme.uiAssets",
  register: [
    memoryAssetSource("acme.uiFiles", {
      "panel.mesh": encodeBakedMesh(
        makeTexturedQuadMesh("icicle.material:panel.material.toml", 1.2, 0.9),
      ),
      "occluder.mesh": encodeBakedMesh(
        makeTexturedQuadMesh("icicle.material:occluder.material.toml", 0.55, 0.55),
      ),
      "panel.material.toml": tomlText({
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [1, 1, 1, 1], baseColorTexture: "icicle.image:0" },
      }),
      "occluder.material.toml": tomlText({
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [0.05, 0.9, 0.1, 1] },
      }),
    }),
  ],
});

function pixelAt(
  data: Uint8Array,
  width: number,
  x: number,
  y: number,
): [number, number, number, number] {
  const i = (y * width + x) * 4;
  return [data[i] as number, data[i + 1] as number, data[i + 2] as number, data[i + 3] as number];
}

describe("GPU UI renderer (2D native HUD, Scissor clipping, glyphs, and 3D world-space UI)", () => {
  test("2D HUD overlays crisply at native displaySize on top of half-resolution upscaled 3D scene with Scissor clipping and ASCII glyphs", async () => {
    const width = 128;
    const height = 96;
    const images = new Map<
      string,
      { readonly width: number; readonly height: number; readonly data: Uint8Array }
    >();
    const hostInput = createHostInputQueue();
    const host: Host = {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      input: hostInput,
      async writeImage(path, image) {
        images.set(path, {
          width: image.width,
          height: image.height,
          data: new Uint8Array(image.data),
        });
      },
    };

    const app = createApp({
      plugins: [InspectionPlugin, RenderPlugins, UiPlugin, WorldUiAssetsPlugin],
      host,
      configure: { "icicle.render": { width, height } },
    });
    await app.start();

    const occMesh = app.assets.load("icicle.mesh:occluder.mesh");
    app.world.spawn(...camera3d({ clearColor: [0.04, 0.06, 0.12, 1] }), [
      Transform,
      { translation: [0, 0, 4] },
    ]);
    app.world.spawn([MeshRenderer, { mesh: occMesh }], [Transform, { translation: [0, 0, 0] }]);
    app.world.spawn(...uiHudCamera(), [Transform, {}]);

    // Build a HUD with:
    // 1. A sharp bright-red 1px-aligned panel at top-left (x=4..36, y=4..28) with rounded border
    // 2. A clipped container (x=48..76, y=4..28) whose yellow child overflows right to x=110
    // 3. White ASCII text "HI" at (8, 52)
    const hudRoot: UiNode = {
      key: "hud",
      style: { width: "100%", height: "100%" },
      children: [
        {
          key: "badge",
          style: {
            position: "absolute",
            left: 4,
            top: 4,
            width: 32,
            height: 24,
            background: [0.95, 0.1, 0.1, 1],
            border: { width: 2, color: [1, 1, 1, 1] },
            radius: 4,
          },
        },
        {
          key: "clipWrap",
          style: {
            position: "absolute",
            left: 48,
            top: 4,
            width: 28,
            height: 24,
            overflow: "clip",
          },
          children: [
            {
              key: "overflowChild",
              style: {
                position: "absolute",
                left: 0,
                top: 0,
                width: 64,
                height: 24,
                background: [0.95, 0.85, 0.05, 1],
              },
            },
          ],
        },
        {
          key: "title",
          text: { content: "HI", style: { family: "ui", size: 16, lineHeight: 22 } },
          style: {
            position: "absolute",
            left: 8,
            top: 52,
            color: [1, 1, 1, 1],
          },
        },
      ],
    };

    const uiRuntime = app.world.resource(UiRuntime) as UiRuntime;
    const renderer = app.world.resource(Renderer) as Renderer;
    const separateTex = renderer.session.createTexture({
      label: "test.separateUi",
      size: [width, height],
      format: "rgba8unorm",
      usage: GPUTextureUsage.COPY_DST | GPUTextureUsage.COPY_SRC | GPUTextureUsage.TEXTURE_BINDING,
    });
    uiRuntime.setWindowUi("main", new UiTree(hudRoot, width, height), {
      separateOutput: separateTex,
      publishOverlay: true,
    });

    const client = createInspectionClient(serveInspection(app));
    await app.assets.settled();
    // Enable 0.5x upscaling on the 3D view while HUD remains full native displaySize.
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "wgsl-fsr1",
      renderScale: 0.5,
      sharpness: 0,
    });

    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);

    const shot = await client.call("render.screenshot", { path: "hud-upscaled.png" });
    expect(shot.likelyBlank).toBe(false);
    expect(shot.width).toBe(width);
    expect(shot.height).toBe(height);

    const data = images.get("hud-upscaled.png")?.data as Uint8Array;
    // 1. Inside red badge (x=20, y=16): bright red.
    const badgePx = pixelAt(data, width, 20, 16);
    expect(badgePx[0]).toBeGreaterThan(210);
    expect(badgePx[1]).toBeLessThan(60);
    expect(badgePx[2]).toBeLessThan(60);

    // 2. Inside clipped yellow child (x=60, y=16): bright yellow.
    const insideClip = pixelAt(data, width, 60, 16);
    expect(insideClip[0]).toBeGreaterThan(210);
    expect(insideClip[1]).toBeGreaterThan(180);
    expect(insideClip[2]).toBeLessThan(60);

    // 3. Outside clipWrap to the right (x=92, y=16): strictly clipped (dark 3D background, NOT yellow!).
    const outsideClip = pixelAt(data, width, 92, 16);
    expect(outsideClip[0]).toBeLessThan(90);
    expect(outsideClip[1]).toBeLessThan(90);

    // 4. ASCII glyph region ("HI" at x=8..40, y=52..72) has bright white glyph pixels.
    let brightGlyphPixels = 0;
    for (let y = 52; y < 70; y++) {
      for (let x = 8; x < 36; x++) {
        const [r, g, b] = pixelAt(data, width, x, y);
        if (r > 200 && g > 200 && b > 200) brightGlyphPixels++;
      }
    }
    expect(brightGlyphPixels).toBeGreaterThan(20);

    // 5. Verify separate UI offscreen texture also received the UI content cleanly.
    const bytesPerRow = Math.ceil((width * 4) / 256) * 256;
    const readback = renderer.session.device.createBuffer({
      size: bytesPerRow * height,
      usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
    });
    const enc = renderer.session.device.createCommandEncoder();
    enc.copyTextureToBuffer({ texture: separateTex }, { buffer: readback, bytesPerRow }, [
      width,
      height,
    ]);
    renderer.session.device.queue.submit([enc.finish()]);
    await readback.mapAsync(GPUMapMode.READ);
    const sepBytes = new Uint8Array(readback.getMappedRange());
    const sepBadge = sepBytes[16 * bytesPerRow + 20 * 4] as number;
    const sepEmptyAlpha = sepBytes[85 * bytesPerRow + 110 * 4 + 3] as number;
    expect(sepBadge).toBeGreaterThan(210);
    expect(sepEmptyAlpha).toBe(0);
    readback.unmap();
    readback.destroy();
    separateTex.destroy();

    await app.dispose();
  });

  test("3D world-space UI renders into icicle.image:0, maps onto 3D quad, and respects 3D depth occlusion", async () => {
    const width = 96;
    const height = 96;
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
      async writeImage(path, image) {
        images.set(path, {
          width: image.width,
          height: image.height,
          data: new Uint8Array(image.data),
        });
      },
    };

    const app = createApp({
      plugins: [InspectionPlugin, RenderPlugins, UiPlugin, WorldUiAssetsPlugin],
      host,
      configure: { "icicle.render": { width, height } },
    });
    await app.start();

    const panelMesh = app.assets.load("icicle.mesh:panel.mesh");
    const occMesh = app.assets.load("icicle.mesh:occluder.mesh");

    // Offscreen 3D UI Camera -> icicle.image:0 (128x96)
    app.world.spawn(...uiWorldCamera(0, 128, 96), [Transform, {}]);
    // Main 3D Camera looking at z=0 from z=3.2
    app.world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
      Transform,
      { translation: [0, 0, 3.2] },
    ]);
    // 3D UI quad at z = 0 sampling icicle.image:0
    app.world.spawn([MeshRenderer, { mesh: panelMesh }], [Transform, { translation: [0, 0, 0] }]);
    // Closer green 3D occluder on the right half (x = +0.55, z = +0.8) blocking right portion of UI panel
    app.world.spawn(
      [MeshRenderer, { mesh: occMesh }],
      [Transform, { translation: [0.55, 0, 0.8] }],
    );

    // World-space UI panel: solid vivid magenta background + cyan stripe on the left.
    const worldUiRoot: UiNode = {
      key: "worldRoot",
      style: {
        width: "100%",
        height: "100%",
        background: [0.9, 0.1, 0.85, 1],
      },
      children: [
        {
          key: "leftBar",
          style: {
            position: "absolute",
            left: 8,
            top: 8,
            width: 48,
            height: 80,
            background: [0.05, 0.85, 0.95, 1],
          },
        },
      ],
    };

    const uiRuntime = app.world.resource(UiRuntime) as UiRuntime;
    uiRuntime.setImageUi(0, new UiTree(worldUiRoot, 128, 96));

    const client = createInspectionClient(serveInspection(app));
    await app.assets.settled();
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);

    const shot = await client.call("render.screenshot", { path: "world-3d-ui.png" });
    expect(shot.likelyBlank).toBe(false);
    const data = images.get("world-3d-ui.png")?.data as Uint8Array;

    // Left region of the 3D quad shows the cyan UI bar (low R, high G & B).
    const leftPx = pixelAt(data, width, 30, 48);
    expect(leftPx[0]).toBeLessThan(80);
    expect(leftPx[1]).toBeGreaterThan(170);
    expect(leftPx[2]).toBeGreaterThan(180);

    // Center-left region shows the magenta UI background (high R & B, low G).
    const midPx = pixelAt(data, width, 46, 48);
    expect(midPx[0]).toBeGreaterThan(170);
    expect(midPx[1]).toBeLessThan(80);
    expect(midPx[2]).toBeGreaterThan(160);

    // Right region is occluded by the closer green 3D occluder (high G, low R & B).
    const occPx = pixelAt(data, width, 66, 48);
    expect(occPx[0]).toBeLessThan(90);
    expect(occPx[1]).toBeGreaterThan(180);
    expect(occPx[2]).toBeLessThan(90);

    await app.dispose();
  });

  test("renders nine-slice textured panels and processes Host.input button clicks during Step", async () => {
    const width = 64;
    const height = 64;
    const images = new Map<
      string,
      { readonly width: number; readonly height: number; readonly data: Uint8Array }
    >();
    const hostInput = createHostInputQueue();
    const host: Host = {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      input: hostInput,
      async writeImage(path, image) {
        images.set(path, {
          width: image.width,
          height: image.height,
          data: new Uint8Array(image.data),
        });
      },
    };

    const app = createApp({
      plugins: [InspectionPlugin, RenderPlugins, UiPlugin],
      host,
      configure: { "icicle.render": { width, height } },
    });
    await app.start();

    app.world.spawn(...uiHudCamera({ clear: "color", clearColor: [0, 0, 0, 1] }), [Transform, {}]);

    // Build a 12x12 nine-slice texture: 4px blue border, 4x4 white center.
    const renderer = app.world.resource(Renderer) as Renderer;
    const nineTex = renderer.session.device.createTexture({
      label: "test.nineSlice",
      size: [12, 12],
      format: "rgba8unorm",
      usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
    });
    const texData = new Uint8Array(12 * 12 * 4);
    for (let y = 0; y < 12; y++) {
      for (let x = 0; x < 12; x++) {
        const border = x < 4 || x >= 8 || y < 4 || y >= 8;
        const i = (y * 12 + x) * 4;
        texData[i] = border ? 20 : 240;
        texData[i + 1] = border ? 40 : 240;
        texData[i + 2] = border ? 240 : 240;
        texData[i + 3] = 255;
      }
    }
    renderer.session.device.queue.writeTexture(
      { texture: nineTex },
      texData,
      { bytesPerRow: 12 * 4, rowsPerImage: 12 },
      [12, 12],
    );

    let clicked = false;
    const btn = (): UiNode => ({
      key: "toggleBtn",
      role: "button",
      style: {
        position: "absolute",
        left: 8,
        top: 8,
        width: 48,
        height: 16,
        background: clicked ? [0.1, 0.85, 0.2, 1] : [0.8, 0.2, 0.2, 1],
      },
      onClick: () => {
        clicked = true;
        tree.invalidate();
      },
    });
    const root = (): UiNode => ({
      key: "root",
      style: { width: "100%", height: "100%" },
      children: [
        btn(),
        {
          key: "panel9",
          image: {
            source: { texture: nineTex },
            nineSlice: { left: 4, top: 4, right: 4, bottom: 4, texWidth: 12, texHeight: 12 },
          },
          style: { position: "absolute", left: 8, top: 32, width: 48, height: 24 },
        },
      ],
    });

    const tree = new UiTree(root, width, height);
    const uiRuntime = app.world.resource(UiRuntime) as UiRuntime;
    uiRuntime.setWindowUi("main", tree);

    const client = createInspectionClient(serveInspection(app));
    app.step(1 / 60);
    await client.call("render.ready", {});

    // Click the button via Host.input queue -> UiPlugin's First-schedule system drains and flips color to green.
    hostInput.push(
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: 24,
        y: 16,
        button: 0,
        buttons: 1,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: 24,
        y: 16,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
    );
    app.step(1 / 60);
    expect(clicked).toBe(true);
    // The button's new color comes in as a transition.
    for (let i = 0; i < 30; i++) app.step(1 / 60);

    const shot = await client.call("render.screenshot", { path: "nine-slice.png" });
    expect(shot.likelyBlank).toBe(false);
    const data = images.get("nine-slice.png")?.data as Uint8Array;

    // Button turned green after click.
    const btnPx = pixelAt(data, width, 24, 16);
    expect(btnPx[1]).toBeGreaterThan(180);
    expect(btnPx[0]).toBeLessThan(80);

    // Nine-slice panel: corner border pixel (10, 34) is blue; stretched center (32, 44) is bright white.
    const cornerPx = pixelAt(data, width, 10, 34);
    expect(cornerPx[2]).toBeGreaterThan(200);
    expect(cornerPx[0]).toBeLessThan(80);
    const centerPx = pixelAt(data, width, 32, 44);
    expect(centerPx[0]).toBeGreaterThan(200);
    expect(centerPx[1]).toBeGreaterThan(200);
    expect(centerPx[2]).toBeGreaterThan(200);

    nineTex.destroy();
    await app.dispose();
  });

  test("renders UI cleanly onto a bgra8unorm target with an rgba8unorm separateOutput without format mismatch", async () => {
    const width = 64;
    const height = 64;
    let targetTex: Optional<GPUTexture>;
    const presented: PresentationTarget = {
      canvas: { width, height } as HTMLCanvasElement,
      configure(cfg) {
        targetTex?.destroy();
        targetTex = cfg.device.createTexture({
          label: "test.bgraTarget",
          size: [width, height],
          format: "bgra8unorm",
          usage:
            GPUTextureUsage.RENDER_ATTACHMENT |
            GPUTextureUsage.COPY_SRC |
            GPUTextureUsage.TEXTURE_BINDING,
        });
      },
      unconfigure() {
        targetTex?.destroy();
        targetTex = undefined;
      },
      getCurrentTexture() {
        return targetTex as GPUTexture;
      },
    };

    const host: Host = {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      presentationTargets: new Map([["main", presented]]),
    };

    const app = createApp({
      plugins: [InspectionPlugin, RenderPlugins, UiPlugin],
      host,
      configure: { "icicle.render": { width, height } },
    });
    await app.start();

    app.world.spawn(...uiHudCamera({ clear: "color", clearColor: [0, 0, 0, 1] }), [Transform, {}]);

    const renderer = app.world.resource(Renderer) as Renderer;
    const separateTex = renderer.session.createTexture({
      label: "test.separateRgba",
      size: [width, height],
      format: "rgba8unorm",
      usage: GPUTextureUsage.COPY_DST | GPUTextureUsage.COPY_SRC | GPUTextureUsage.TEXTURE_BINDING,
    });
    const uiRuntime = app.world.resource(UiRuntime) as UiRuntime;
    uiRuntime.setWindowUi(
      "main",
      new UiTree(
        {
          key: "root",
          style: { width: "100%", height: "100%" },
          children: [
            {
              key: "redBox",
              style: {
                position: "absolute",
                left: 8,
                top: 8,
                width: 48,
                height: 48,
                background: [0.95, 0.1, 0.15, 1],
              },
            },
          ],
        },
        width,
        height,
      ),
      { separateOutput: separateTex, publishOverlay: true },
    );

    const client = createInspectionClient(serveInspection(app));
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);

    // Read back the rgba8unorm separateOutput texture and confirm red channel is bright, blue is low.
    const bytesPerRow = Math.ceil((width * 4) / 256) * 256;
    const readback = renderer.session.device.createBuffer({
      size: bytesPerRow * height,
      usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
    });
    const enc = renderer.session.device.createCommandEncoder();
    enc.copyTextureToBuffer({ texture: separateTex }, { buffer: readback, bytesPerRow }, [
      width,
      height,
    ]);
    renderer.session.device.queue.submit([enc.finish()]);
    await readback.mapAsync(GPUMapMode.READ);
    const bytes = new Uint8Array(readback.getMappedRange());
    const off = 32 * bytesPerRow + 32 * 4;
    expect(bytes[off] as number).toBeGreaterThan(210);
    expect(bytes[off + 1] as number).toBeLessThan(60);
    expect(bytes[off + 2] as number).toBeLessThan(80);
    expect(bytes[off + 3] as number).toBe(255);
    readback.unmap();
    readback.destroy();

    separateTex.destroy();
    targetTex?.destroy();
    await app.dispose();
  });

  test("UiRuntime.registerWorldSurface automatically forwards Host.input pointer and wheel events to 3D world-space UI via raycastUiQuad", async () => {
    const width = 96;
    const height = 96;
    const hostInput = createHostInputQueue();
    const host: Host = {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      input: hostInput,
    };

    const app = createApp({
      plugins: [InspectionPlugin, RenderPlugins, UiPlugin, WorldUiAssetsPlugin],
      host,
      configure: { "icicle.render": { width, height } },
    });
    await app.start();

    const panelMesh = app.assets.load("icicle.mesh:panel.mesh");
    app.world.spawn(...uiWorldCamera(0, 128, 96), [Transform, {}]);
    app.world.spawn(...camera3d({ clearColor: [0.02, 0.02, 0.05, 1] }), [
      Transform,
      { translation: [0, 0, 3.2] },
    ]);
    const panelEntity = app.world.spawn(
      [MeshRenderer, { mesh: panelMesh }],
      [Transform, { translation: [0, 0, 0] }],
    );

    let clicks = 0;
    let wheelDy = 0;
    const worldTree = new UiTree(
      {
        key: "worldRoot",
        style: { width: "100%", height: "100%", background: [0.2, 0.2, 0.3, 1] },
        children: [
          {
            key: "worldBtn",
            role: "button",
            style: { position: "absolute", left: 24, top: 18, width: 80, height: 60 },
            onClick: () => {
              clicks++;
            },
            onWheel: (ev) => {
              wheelDy += ev.dy;
            },
          },
        ],
      },
      128,
      96,
    );

    const uiRuntime = app.world.resource(UiRuntime) as UiRuntime;
    uiRuntime.setImageUi(0, worldTree);
    uiRuntime.registerWorldSurface("panel-0", {
      image: 0,
      entity: panelEntity,
      width: 2.4,
      height: 1.8,
    });

    const client = createInspectionClient(serveInspection(app));
    await app.assets.settled();
    app.step(1 / 60);
    await client.call("render.ready", {});

    // Click and scroll at window center (48, 48) -> casts ray along -Z onto panel center -> hits worldBtn!
    hostInput.push(
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: 48,
        y: 48,
        button: 0,
        buttons: 1,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: 48,
        y: 48,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
      {
        kind: "wheel",
        window: "main",
        x: 48,
        y: 48,
        dx: 0,
        dy: -120,
        modifiers: 0,
      },
    );
    app.step(1 / 60);
    expect(clicks).toBe(1);
    expect(wheelDy).toBe(-120);

    // Unregistering stops forwarding events.
    expect(uiRuntime.unregisterWorldSurface("panel-0")).toBe(true);
    expect(uiRuntime.unregisterWorldSurface("panel-0")).toBe(false);
    hostInput.push(
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: 48,
        y: 48,
        button: 0,
        buttons: 1,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: 48,
        y: 48,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
    );
    app.step(1 / 60);
    expect(clicks).toBe(1);

    await app.dispose();
  });

  test("renders frosted-glass backdropBlur over 3D scene and SDF vectorPaths", async () => {
    const width = 128;
    const height = 96;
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
      async writeImage(path, image) {
        images.set(path, {
          width: image.width,
          height: image.height,
          data: new Uint8Array(image.data),
        });
      },
    };

    const app = createApp({
      plugins: [InspectionPlugin, RenderPlugins, UiPlugin, WorldUiAssetsPlugin],
      host,
      configure: { "icicle.render": { width, height } },
    });
    await app.start();

    const occMesh = app.assets.load("icicle.mesh:occluder.mesh");
    app.world.spawn(...camera3d({ clearColor: [0.02, 0.04, 0.1, 1] }), [
      Transform,
      { translation: [0, 0, 2.2] },
    ]);
    // Bright green 3D quad centered on screen behind our frosted-glass panel
    app.world.spawn([MeshRenderer, { mesh: occMesh }], [Transform, { translation: [-0.35, 0, 0] }]);
    app.world.spawn(...uiHudCamera(), [Transform, {}]);

    const uiRuntime = app.world.resource(UiRuntime) as UiRuntime;
    uiRuntime.setWindowUi(
      "main",
      new UiTree(
        {
          key: "root",
          style: { width: "100%", height: "100%" },
          children: [
            {
              key: "frosted",
              style: {
                position: "absolute",
                left: 8,
                top: 16,
                width: 52,
                height: 64,
                radius: 10,
                background: [0.08, 0.1, 0.14, 0.55],
                border: { width: 1, color: [1, 1, 1, 0.2] },
                backdropBlur: 12,
              },
            },
            {
              key: "vec",
              style: { position: "absolute", left: 72, top: 70, width: 48, height: 16 },
              vectorPaths: [
                {
                  points: [
                    [2, 8],
                    [46, 8],
                  ],
                  width: 3,
                  color: [1, 0.35, 0.2, 1],
                },
              ],
            },
          ],
        },
        width,
        height,
      ),
    );

    const client = createInspectionClient(serveInspection(app));
    await app.assets.settled();
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);

    const shot = await client.call("render.screenshot", { path: "glass-sphere.png" });
    expect(shot.likelyBlank).toBe(false);
    const data = images.get("glass-sphere.png")?.data as Uint8Array;

    // 1. Frosted panel over bright green 3D occluder shows diffused green bleeding through dark glass.
    const glassPx = pixelAt(data, width, 40, 48);
    expect(glassPx[1]).toBeGreaterThan(glassPx[0] + 15);
    expect(glassPx[1]).toBeGreaterThan(55);

    // 3. Vector line stroke at y=78 is crisp orange-red.
    const linePx = pixelAt(data, width, 96, 78);
    expect(linePx[0]).toBeGreaterThan(200);
    expect(linePx[2]).toBeLessThan(90);

    await app.dispose();
  });

  test("global UiTree.scale renders HiDPI UI at exact scaled physical coordinates and isolates HUD from 0.5x 3D upscaling", async () => {
    const width = 120;
    const height = 90;
    const images = new Map<
      string,
      { readonly width: number; readonly height: number; readonly data: Uint8Array }
    >();
    const hostInput = createHostInputQueue();
    const host: Host = {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
      input: hostInput,
      async writeImage(path, image) {
        images.set(path, {
          width: image.width,
          height: image.height,
          data: new Uint8Array(image.data),
        });
      },
    };

    const app = createApp({
      plugins: [InspectionPlugin, RenderPlugins, UiPlugin, WorldUiAssetsPlugin],
      host,
      configure: { "icicle.render": { width, height } },
    });
    await app.start();

    const occMesh = app.assets.load("icicle.mesh:occluder.mesh");
    app.world.spawn(...camera3d({ clearColor: [0.02, 0.03, 0.08, 1] }), [
      Transform,
      { translation: [0, 0, 4] },
    ]);
    app.world.spawn([MeshRenderer, { mesh: occMesh }], [Transform, { translation: [0, 0, 0] }]);
    app.world.spawn(...uiHudCamera(), [Transform, {}]);

    // Logical button at (10, 10, w=20, h=12) at 1.5x UI scale -> physical rect (15..45, 15..33)!
    let clicked = false;
    const tree = new UiTree(
      {
        key: "root",
        style: { width: "100%", height: "100%" },
        children: [
          {
            key: "scaledBtn",
            role: "button",
            text: { content: "A", style: { family: "ui", size: 10, lineHeight: 14 } },
            style: {
              position: "absolute",
              left: 10,
              top: 10,
              width: 20,
              height: 12,
              background: [0.95, 0.2, 0.25, 1],
              color: [1, 1, 1, 1],
            },
            onClick: () => {
              clicked = true;
            },
          },
        ],
      },
      Math.round(width / 1.5),
      Math.round(height / 1.5),
      1.5,
    );

    const uiRuntime = app.world.resource(UiRuntime) as UiRuntime;
    uiRuntime.setWindowUi("main", tree);

    const client = createInspectionClient(serveInspection(app));
    await app.assets.settled();
    // Aggressively drop 3D renderScale to 0.5x; HUD must remain crisp native display resolution.
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "wgsl-fsr1",
      renderScale: 0.5,
      sharpness: 0,
    });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);

    // Click at physical (38, 28) -> outside unscaled (10..30, 10..22), INSIDE 1.5x scaled (15..45, 15..33)!
    hostInput.push(
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: 38,
        y: 28,
        button: 0,
        buttons: 1,
        modifiers: 0,
      },
      {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: 38,
        y: 28,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
    );
    app.step(1 / 60);
    expect(clicked).toBe(true);

    const shot = await client.call("render.screenshot", { path: "scaled-ui-isolated.png" });
    expect(shot.likelyBlank).toBe(false);
    const data = images.get("scaled-ui-isolated.png")?.data as Uint8Array;

    // Physical pixel (38, 28) inside 1.5x button is vivid red; physical pixel (48, 28) just outside is dark!
    const insideScaled = pixelAt(data, width, 38, 28);
    const outsideScaled = pixelAt(data, width, 48, 28);
    expect(insideScaled[0]).toBeGreaterThan(200);
    expect(insideScaled[1]).toBeLessThan(80);
    expect(outsideScaled[0]).toBeLessThan(90);

    await app.dispose();
  });

  test("translucent hairline border over opaque fill composites border-over-fill with zero background bleed-through", async () => {
    const width = 128;
    const height = 96;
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
      async writeImage(path, img) {
        images.set(path, {
          width: img.width,
          height: img.height,
          data: new Uint8Array(img.data),
        });
      },
    };
    const app = createApp({
      plugins: [RenderPlugins, InspectionPlugin, UiPlugin],
      host,
      configure: { "icicle.render": { width, height } },
    });
    await app.start();
    app.world.spawn(...uiHudCamera(), [Transform, {}]);

    const root: UiNode = {
      key: "root",
      style: {
        position: "relative",
        width,
        height,
        background: [1, 0, 0, 1],
      },
      children: [
        {
          key: "opaque-modal",
          style: {
            position: "absolute",
            left: 20,
            top: 20,
            width: 80,
            height: 50,
            radius: 0,
            background: [0.1, 0.12, 0.16, 1],
            border: { width: 3, color: [1, 1, 1, 0.085] },
          },
        },
      ],
    };
    const uiRuntime = app.world.resource(UiRuntime) as UiRuntime;
    uiRuntime.setWindowUi("main", new UiTree(root, width, height));

    const client = createInspectionClient(serveInspection(app));
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);
    await client.call("render.screenshot", { path: "hairline-border.png" });
    const data = images.get("hairline-border.png")?.data as Uint8Array;

    // Outside box (10, 40) is vivid red; deep inside the 3px translucent white border ring (21, 40)
    // red must NOT bleed through — it composites 8.5% white over dark slate [0.1, 0.12, 0.16] (~R=45, B=59)!
    const outside = pixelAt(data, width, 10, 40);
    const borderPx = pixelAt(data, width, 21, 40);
    const interiorPx = pixelAt(data, width, 50, 40);
    expect(outside[0]).toBeGreaterThan(220);
    expect(borderPx[0]).toBeLessThan(65);
    expect(borderPx[0]).toBeGreaterThan(interiorPx[0]);
    expect(borderPx[2]).toBeGreaterThan(borderPx[0]);

    await app.dispose();
  });
});

/**
 * Draws `image` in a node of `width` x `height` at the top left of an 8x8 white HUD, at scale 1,
 * and returns the HUD's pixels. `shown` is the Window Texture the Host lends as game/main.
 */
async function drawImage(
  image: (device: GPUDevice) => UiImage,
  width: number,
  height: number,
  shown?: (device: GPUDevice) => GPUTexture,
): Promise<Uint8Array> {
  let windowTexture: Optional<GPUTexture>;
  const images = new Map<string, Uint8Array>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    windowTextures: {
      get: (app, window) => (app === "game" && window === "main" ? windowTexture : undefined),
    },
    async writeImage(path, image) {
      images.set(path, new Uint8Array(image.data));
    },
  };
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, UiPlugin],
    host,
    configure: { "icicle.render": { width: 8, height: 8 } },
  });
  await app.start();
  const { device } = (app.world.resource(Renderer) as Renderer).session;
  windowTexture = shown?.(device);
  app.world.spawn(...uiHudCamera(), [Transform, {}]);
  const root: UiNode = {
    key: "root",
    style: { width: "100%", height: "100%", background: [1, 1, 1, 1] },
    children: [{ key: "image", image: image(device), style: { width, height } }],
  };
  (app.world.resource(UiRuntime) as UiRuntime).setWindowUi("main", new UiTree(root, 8, 8));
  const client = createInspectionClient(serveInspection(app));
  app.step(1 / 60);
  await client.call("render.ready", {});
  app.step(1 / 60);
  const { path } = await client.call("render.screenshot", {});
  await app.dispose();
  return images.get(path) as Uint8Array;
}

test("an image node shows a Window Texture opaque, whatever alpha it holds", async () => {
  const shot = await drawImage(
    () => ({ source: { windowTexture: { app: "game", window: "main" } } }),
    8,
    8,
    (device) => {
      const texture = device.createTexture({
        size: [1, 1],
        format: "rgba8unorm",
        usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
      });
      device.queue.writeTexture({ texture }, new Uint8Array([128, 0, 0, 128]), {}, [1, 1]);
      return texture;
    },
  );
  // Blended over white at half alpha it would be 191 or 255 in red, not the texel's 128.
  expect(pixelAt(shot, 8, 4, 4)).toEqual([128, 0, 0, 255]);
});

describe("image sampling on the GPU", () => {
  // Uploaded pixels: one black texel, one white.
  const halves = { width: 2, height: 1, data: new Uint8Array([0, 0, 0, 255, 255, 255, 255, 255]) };
  const row = (shot: Uint8Array, n: number) =>
    Array.from({ length: n }, (_, x) => pixelAt(shot, 8, x, 0)[0]);

  test("uploaded pixels stretched under auto blend neighbouring texels, under nearest repeat them", async () => {
    const linear = await drawImage(
      () => ({ source: { pixels: halves, cacheKey: "halves" } }),
      4,
      1,
    );
    const [a, b, c, d] = row(linear, 4) as [number, number, number, number];
    expect([a, d]).toEqual([0, 255]);
    expect(Math.abs(b - 64)).toBeLessThanOrEqual(1);
    expect(Math.abs(c - 191)).toBeLessThanOrEqual(1);
    const nearest = await drawImage(
      () => ({ source: { pixels: halves, cacheKey: "halves" }, sampling: "nearest" }),
      4,
      1,
    );
    expect(row(nearest, 4)).toEqual([0, 0, 255, 255]);
  });
});

test("a hover transition paints in-between colors on Steps and asks for Redraws only until it settles", async () => {
  const size = 32;
  const images = new Map<string, Uint8Array>();
  const hostInput = createHostInputQueue();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    input: hostInput,
    async writeImage(path, image) {
      images.set(path, new Uint8Array(image.data));
    },
  };
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, UiPlugin],
    host,
    configure: { "icicle.render": { width: size, height: size } },
  });
  await app.start();
  let redraws = 0;
  app.world.insertResource(RedrawRequest, { request: () => redraws++ });
  app.world.spawn(...uiHudCamera({ clear: "color", clearColor: [0, 0, 0, 1] }), [Transform, {}]);
  const tree = new UiTree(
    {
      style: { width: "100%", height: "100%" },
      children: [
        {
          key: "btn",
          role: "button",
          style: { width: "100%", height: "100%", background: [1, 0, 0, 1] },
          variants: { hover: { background: [0, 0, 1, 1] } },
        },
      ],
    },
    size,
    size,
  );
  (app.world.resource(UiRuntime) as UiRuntime).setWindowUi("main", tree);
  const client = createInspectionClient(serveInspection(app));
  const shot = async () => {
    const { path } = await client.call("render.screenshot", {});
    return pixelAt(images.get(path) as Uint8Array, size, 16, 16);
  };
  app.step(1 / 60);
  await client.call("render.ready", {});
  app.step(1 / 60);
  expect(await shot()).toEqual([255, 0, 0, 255]);
  const idle = redraws;

  hostInput.push({
    kind: "pointer",
    window: "main",
    phase: "move",
    pointerId: 1,
    x: 16,
    y: 16,
    button: 0,
    buttons: 0,
    modifiers: 0,
  });
  app.step(1 / 60);
  app.step(1 / 60);
  const [r = 0, , b = 0] = await shot();
  expect(r).toBeGreaterThan(20);
  expect(r).toBeLessThan(235);
  expect(b).toBeGreaterThan(20);
  expect(b).toBeLessThan(235);
  expect(redraws).toBeGreaterThan(idle + 1);

  for (let i = 0; i < 30; i++) app.step(1 / 60);
  expect(await shot()).toEqual([0, 0, 255, 255]);
  const settled = redraws;
  app.step(1 / 60);
  app.step(1 / 60);
  expect(redraws).toBe(settled);
  await app.dispose();
});

test("a View that is gone releases its UI buffers, and the Views still drawn keep theirs", async () => {
  const app = createApp({
    plugins: [InspectionPlugin, RenderPlugins, UiPlugin],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu: navigator.gpu,
    },
    configure: { "icicle.render": { width: 8, height: 8 } },
  });
  await app.start();
  onTestFinished(() => app.dispose());
  const { device } = (app.world.resource(Renderer) as Renderer).session;
  const alive = new Set<GPUBuffer>();
  const createBuffer = device.createBuffer.bind(device);
  vi.spyOn(device, "createBuffer").mockImplementation((descriptor) => {
    const buffer = createBuffer(descriptor);
    if (descriptor.label?.startsWith("icicle.ui.")) {
      alive.add(buffer);
      const destroy = buffer.destroy.bind(buffer);
      vi.spyOn(buffer, "destroy").mockImplementation(() => {
        alive.delete(buffer);
        return destroy();
      });
    }
    return buffer;
  });
  const tree = () =>
    new UiTree({ key: "root", style: { width: "100%", background: [1, 1, 1, 1] } }, 8, 8);
  const runtime = app.world.resource(UiRuntime) as UiRuntime;
  runtime.setWindowUi("main", tree());
  runtime.setImageUi(0, tree());
  app.world.spawn(...uiHudCamera(), [Transform, {}]);
  app.step(0);
  const hud = [...alive];
  expect(hud).toHaveLength(4);
  const panel = app.world.spawn(...uiWorldCamera(0, 8, 8), [Transform, {}]);
  app.step(0);
  app.step(0);
  expect(alive.size).toBe(8);

  app.world.despawn(panel);
  app.step(0);
  app.step(0);
  expect([...alive]).toEqual(hud);

  // The View is drawn on, with no UI in it.
  runtime.removeWindowUi("main");
  app.step(0);
  app.step(0);
  expect(alive.size).toBe(0);
});
