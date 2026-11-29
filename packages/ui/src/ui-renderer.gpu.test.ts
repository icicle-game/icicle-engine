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
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import {
  type BakedMesh,
  camera3d,
  encodeBakedMesh,
  MeshRenderer,
  Renderer,
  RenderPlugins,
} from "@icicle-engine/render";
import { describe, expect, test } from "vitest";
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
        makeTexturedQuadMesh("icicle.material:panel.imaterial", 1.2, 0.9),
      ),
      "occluder.mesh": encodeBakedMesh(
        makeTexturedQuadMesh("icicle.material:occluder.imaterial", 0.55, 0.55),
      ),
      "panel.imaterial": JSON.stringify({
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [1, 1, 1, 1], baseColorTexture: "icicle.image:0" },
      }),
      "occluder.imaterial": JSON.stringify({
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
      id: "hud",
      kind: "box",
      style: { width: "100%", height: "100%" },
      children: [
        {
          id: "badge",
          kind: "box",
          style: {
            position: "absolute",
            left: 4,
            top: 4,
            width: 32,
            height: 24,
            backgroundColor: [0.95, 0.1, 0.1, 1],
            borderColor: [1, 1, 1, 1],
            borderWidth: 2,
            borderRadius: 4,
          },
        },
        {
          id: "clipWrap",
          kind: "box",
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
              id: "overflowChild",
              kind: "box",
              style: {
                position: "absolute",
                left: 0,
                top: 0,
                width: 64,
                height: 24,
                backgroundColor: [0.95, 0.85, 0.05, 1],
              },
            },
          ],
        },
        {
          id: "title",
          kind: "text",
          text: "HI",
          style: {
            position: "absolute",
            left: 8,
            top: 52,
            fontSize: 16,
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
      id: "worldRoot",
      kind: "box",
      style: {
        width: "100%",
        height: "100%",
        backgroundColor: [0.9, 0.1, 0.85, 1],
      },
      children: [
        {
          id: "leftBar",
          kind: "box",
          style: {
            position: "absolute",
            left: 8,
            top: 8,
            width: 48,
            height: 80,
            backgroundColor: [0.05, 0.85, 0.95, 1],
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
    const btn: UiNode = {
      id: "toggleBtn",
      kind: "button",
      style: {
        position: "absolute",
        left: 8,
        top: 8,
        width: 48,
        height: 16,
        backgroundColor: [0.8, 0.2, 0.2, 1],
      },
      onClick: () => {
        clicked = true;
        btn.style = { ...btn.style, backgroundColor: [0.1, 0.85, 0.2, 1] };
      },
    };
    const root: UiNode = {
      id: "root",
      kind: "box",
      style: { width: "100%", height: "100%" },
      children: [
        btn,
        {
          id: "panel9",
          kind: "image",
          texture: nineTex,
          style: {
            position: "absolute",
            left: 8,
            top: 32,
            width: 48,
            height: 24,
            nineSlice: { left: 4, top: 4, right: 4, bottom: 4, texWidth: 12, texHeight: 12 },
          },
        },
      ],
    };

    const uiRuntime = app.world.resource(UiRuntime) as UiRuntime;
    uiRuntime.setWindowUi("main", new UiTree(root, width, height));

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
          id: "root",
          kind: "box",
          style: { width: "100%", height: "100%" },
          children: [
            {
              id: "redBox",
              kind: "box",
              style: {
                position: "absolute",
                left: 8,
                top: 8,
                width: 48,
                height: 48,
                backgroundColor: [0.95, 0.1, 0.15, 1],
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
        id: "worldRoot",
        kind: "box",
        style: { width: "100%", height: "100%", backgroundColor: [0.2, 0.2, 0.3, 1] },
        children: [
          {
            id: "worldBtn",
            kind: "button",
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

  test("renders frosted-glass backdropBlur over 3D scene, analytical 3D materialSphere, and SDF vectorPaths", async () => {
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
          id: "root",
          kind: "box",
          style: { width: "100%", height: "100%" },
          children: [
            {
              id: "frosted",
              kind: "box",
              style: {
                position: "absolute",
                left: 8,
                top: 16,
                width: 52,
                height: 64,
                borderRadius: 10,
                backgroundColor: [0.08, 0.1, 0.14, 0.55],
                borderColor: [1, 1, 1, 0.2],
                borderWidth: 1,
                backdropBlur: 1,
              },
            },
            {
              id: "sphere",
              kind: "box",
              style: {
                position: "absolute",
                left: 72,
                top: 16,
                width: 48,
                height: 48,
                backgroundColor: [0.25, 0.65, 0.98, 1],
                materialSphere: { metallic: 0.3, roughness: 0.25, shadingModel: 0 },
              },
            },
            {
              id: "vec",
              kind: "box",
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
            {
              id: "tri",
              kind: "box",
              style: { position: "absolute", left: 8, top: 82, width: 48, height: 12 },
              vectorTriangles: [
                {
                  points: [
                    [24, 1],
                    [42, 11],
                    [6, 11],
                  ],
                  color: [1, 0.85, 0.15, 1],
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

    // 2. Analytical 3D sphere: upper-left key highlight is significantly brighter than lower-right shadow,
    // and corner outside the circular silhouette stays dark background.
    const litPx = pixelAt(data, width, 88, 32);
    const shadowPx = pixelAt(data, width, 108, 52);
    const cornerPx = pixelAt(data, width, 73, 17);
    expect(litPx[2]).toBeGreaterThan(180);
    expect(litPx[0] + litPx[1] + litPx[2]).toBeGreaterThan(
      shadowPx[0] + shadowPx[1] + shadowPx[2] + 90,
    );
    expect(cornerPx[2]).toBeLessThan(110);

    // 3. Vector line stroke at y=78 is crisp orange-red.
    const linePx = pixelAt(data, width, 96, 78);
    expect(linePx[0]).toBeGreaterThan(200);
    expect(linePx[2]).toBeLessThan(90);

    // 4. SDF filled vector triangle: interior (32, 90) is bright gold; bounding-box corner (10, 83) stays dark!
    const triIn = pixelAt(data, width, 32, 90);
    const triOut = pixelAt(data, width, 10, 83);
    expect(triIn[0]).toBeGreaterThan(200);
    expect(triIn[1]).toBeGreaterThan(170);
    expect(triIn[2]).toBeLessThan(80);
    expect(triOut[0]).toBeLessThan(80);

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
        id: "root",
        kind: "box",
        style: { width: "100%", height: "100%" },
        children: [
          {
            id: "scaledBtn",
            kind: "button",
            text: "A",
            style: {
              position: "absolute",
              left: 10,
              top: 10,
              width: 20,
              height: 12,
              backgroundColor: [0.95, 0.2, 0.25, 1],
              color: [1, 1, 1, 1],
              fontSize: 10,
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
      id: "root",
      kind: "box",
      style: {
        position: "relative",
        width,
        height,
        backgroundColor: [1, 0, 0, 1],
      },
      children: [
        {
          id: "opaque-modal",
          kind: "box",
          style: {
            position: "absolute",
            left: 20,
            top: 20,
            width: 80,
            height: 50,
            borderRadius: 0,
            backgroundColor: [0.1, 0.12, 0.16, 1],
            borderColor: [1, 1, 1, 0.085],
            borderWidth: 3,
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

test("an image node blends the Window Texture it shows as premultiplied", async () => {
  let shown: Optional<GPUTexture>;
  const images = new Map<string, Uint8Array>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    windowTextures: {
      get: (app, window) => (app === "game" && window === "main" ? shown : undefined),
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
  shown = device.createTexture({
    size: [1, 1],
    format: "rgba8unorm",
    usage: GPUTextureUsage.TEXTURE_BINDING | GPUTextureUsage.COPY_DST,
  });
  // Red at half coverage, premultiplied.
  device.queue.writeTexture({ texture: shown }, new Uint8Array([128, 0, 0, 128]), {}, [1, 1]);
  app.world.spawn(...uiHudCamera(), [Transform, {}]);
  const root: UiNode = {
    id: "root",
    kind: "box",
    style: { width: "100%", height: "100%", backgroundColor: [1, 1, 1, 1] },
    children: [
      {
        id: "viewport",
        kind: "image",
        windowTexture: { app: "game", window: "main" },
        style: { width: "100%", height: "100%" },
      },
    ],
  };
  (app.world.resource(UiRuntime) as UiRuntime).setWindowUi("main", new UiTree(root, 8, 8));
  const client = createInspectionClient(serveInspection(app));
  app.step(1 / 60);
  await client.call("render.ready", {});
  app.step(1 / 60);
  const { path } = await client.call("render.screenshot", {});
  const [r, g, b] = pixelAt(images.get(path) as Uint8Array, 8, 4, 4);
  // Premultiplied red over white: full red, half green and blue. Taken as straight it would be 191.
  expect(r).toBeGreaterThanOrEqual(254);
  expect(Math.abs(g - 128)).toBeLessThanOrEqual(1);
  expect(Math.abs(b - 128)).toBeLessThanOrEqual(1);
  await app.dispose();
});
