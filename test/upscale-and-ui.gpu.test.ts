import {
  createApp,
  createHostInputQueue,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  Transform,
  tomlText,
} from "@icicle-engine/core";
import {
  type BakedMesh,
  camera3d,
  encodeBakedMesh,
  MeshRenderer,
  RenderPlugins,
} from "@icicle-engine/render";
import {
  type UiNode,
  UiPlugin,
  UiRuntime,
  UiTree,
  uiHudCamera,
  uiWorldCamera,
} from "@icicle-engine/ui";
import { describe, expect, test } from "vitest";

function makeTexturedQuadMesh(materialRef: string, halfW = 1.2, halfH = 0.9): BakedMesh {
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

const IntegrationAssetsPlugin = definePlugin({
  name: "acme.m4IntegrationAssets",
  register: [
    memoryAssetSource("acme.m4Files", {
      "world-panel.mesh": encodeBakedMesh(
        makeTexturedQuadMesh("icicle.material:world-panel.material.toml", 1.1, 0.8),
      ),
      "world-panel.material.toml": tomlText({
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [1, 1, 1, 1], baseColorTexture: "icicle.image:0" },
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

describe("end-to-end upscaling + 2D native HUD + 3D world-space UI", () => {
  test("runs wgsl-fsr at 0.5x renderScale with native-resolution 2D HUD, interactive 3D world-space UI on icicle.image:0, and reactiveMask", async () => {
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
      plugins: [InspectionPlugin, RenderPlugins, UiPlugin, IntegrationAssetsPlugin],
      host,
      configure: { "icicle.render": { width, height } },
    });
    await app.start();

    const panelMesh = app.assets.load("icicle.mesh:world-panel.mesh");
    // 1. Offscreen 3D world-space UI camera rendering into icicle.image:0.
    app.world.spawn(...uiWorldCamera(0, 128, 96), [Transform, {}]);
    // 2. Main 3D camera with temporal upscaling enabled.
    app.world.spawn(...camera3d({ clearColor: [0.03, 0.05, 0.09, 1] }), [
      Transform,
      { translation: [0, 0, 3.2] },
    ]);
    // 3. 3D world-space quad sampling icicle.image:0 (marks reactiveMask = 1 automatically).
    const panelEntity = app.world.spawn(
      [MeshRenderer, { mesh: panelMesh }],
      [Transform, { translation: [0, 0, 0] }],
    );
    // 4. Native-resolution 2D HUD overlay camera.
    app.world.spawn(...uiHudCamera(), [Transform, {}]);

    // 2D native HUD: top-left crisp red badge + "OK" text, leaving screen center open for 3D UI raycast.
    const hudRoot: UiNode = {
      key: "hudRoot",
      style: { width: "100%", height: "100%" },
      children: [
        {
          key: "hudBadge",
          style: {
            position: "absolute",
            left: 4,
            top: 4,
            width: 28,
            height: 18,
            background: [0.95, 0.1, 0.1, 1],
          },
        },
        {
          key: "hudLabel",
          text: { content: "OK", style: { family: "ui", size: 16, lineHeight: 22 } },
          style: {
            position: "absolute",
            left: 4,
            top: 72,
            color: [1, 1, 1, 1],
          },
        },
      ],
    };

    // 3D world-space UI: magenta button covering the panel center, switching to bright cyan on click.
    let worldClicks = 0;
    let worldWheel = 0;
    const worldBtn = (): UiNode => ({
      key: "worldAction",
      role: "button",
      // Without a transition the new color shows the next frame, so a lag is temporal ghosting.
      transition: "none",
      style: {
        position: "absolute",
        left: 16,
        top: 12,
        width: 96,
        height: 72,
        background: worldClicks > 0 ? [0.05, 0.9, 0.95, 1] : [0.92, 0.1, 0.85, 1],
      },
      onClick: () => {
        worldClicks++;
        worldTree.invalidate();
      },
      onWheel: (ev) => {
        worldWheel += ev.dy;
      },
    });
    const worldTree = new UiTree(
      () => ({
        key: "worldRoot",
        style: { width: "100%", height: "100%", background: [0.15, 0.15, 0.25, 1] },
        children: [worldBtn()],
      }),
      128,
      96,
    );

    const uiRuntime = app.world.resource(UiRuntime) as UiRuntime;
    uiRuntime.setWindowUi("main", new UiTree(hudRoot, width, height));
    uiRuntime.setImageUi(0, worldTree);
    uiRuntime.registerWorldSurface("world-panel", {
      image: 0,
      entity: panelEntity,
      width: 2.2,
      height: 1.6,
    });

    const client = createInspectionClient(serveInspection(app));
    await app.assets.settled();
    await client.call("render.set_upscaling", {
      enabled: true,
      backend: "wgsl-fsr",
      renderScale: 0.5,
      sharpness: 0.2,
    });

    app.step(1 / 60);
    await client.call("render.ready", {});
    for (let i = 0; i < 4; i++) app.step(1 / 60);

    // Verify graph passes and view_info metadata.
    const info = await client.call("render.view_info", {});
    const view3d = info.views.find((v) => v.path === "icicle.forwardPlus");
    expect(view3d?.renderSize).toEqual([64, 48]);
    expect(view3d?.size).toEqual([width, height]);
    expect(view3d?.upscaler?.backend).toBe("wgsl-fsr");

    const snap = await client.call("render.graph_snapshot", {});
    expect(snap.passes.some((p) => p.feature === "icicle.motion_vectors")).toBe(true);
    expect(snap.passes.some((p) => p.id.includes("upscale.fsr.accumulate"))).toBe(true);
    expect(snap.passes.some((p) => p.feature === "icicle.ui.render")).toBe(true);

    // Before click: native HUD badge is crisp red, HUD glyphs are bright, 3D world panel center is magenta.
    const beforeShot = await client.call("render.screenshot", { path: "m4-before.png" });
    expect(beforeShot.likelyBlank).toBe(false);
    expect(beforeShot.failedPipelines).toBeUndefined();
    const beforeData = images.get("m4-before.png")?.data as Uint8Array;

    const hudPx = pixelAt(beforeData, width, 16, 12);
    expect(hudPx[0]).toBeGreaterThan(210);
    expect(hudPx[1]).toBeLessThan(60);
    expect(hudPx[2]).toBeLessThan(60);

    const centerBefore = pixelAt(beforeData, width, 64, 48);
    expect(centerBefore[0]).toBeGreaterThan(160);
    expect(centerBefore[1]).toBeLessThan(90);
    expect(centerBefore[2]).toBeGreaterThan(150);

    let brightHudText = 0;
    for (let y = 72; y < 90; y++) {
      for (let x = 4; x < 34; x++) {
        const [r, g, b] = pixelAt(beforeData, width, x, y);
        if (r > 200 && g > 200 && b > 200) brightHudText++;
      }
    }
    expect(brightHudText).toBeGreaterThan(15);

    // Send pointer click + wheel at screen center through Host.input -> automatically raycasted to 3D world UI!
    hostInput.push(
      {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: 64,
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
        x: 64,
        y: 48,
        button: 0,
        buttons: 0,
        modifiers: 0,
      },
      {
        kind: "wheel",
        window: "main",
        x: 64,
        y: 48,
        dx: 0,
        dy: 45,
        modifiers: 0,
      },
    );
    app.step(1 / 60);
    app.step(1 / 60);
    expect(worldClicks).toBe(1);
    expect(worldWheel).toBe(45);

    // After click: 3D world panel center updates to bright cyan (reactiveMask prevents temporal ghosting!).
    const afterShot = await client.call("render.screenshot", { path: "m4-after.png" });
    expect(afterShot.likelyBlank).toBe(false);
    const afterData = images.get("m4-after.png")?.data as Uint8Array;
    const centerAfter = pixelAt(afterData, width, 64, 48);
    expect(centerAfter[0]).toBeLessThan(100);
    expect(centerAfter[1]).toBeGreaterThan(160);
    expect(centerAfter[2]).toBeGreaterThan(170);

    // Switch 3D view to reactiveMask debug mode and verify icicle.image:0 quad writes reactiveMask = 1.
    await client.call("render.set_view_mode", { mode: "reactiveMask" });
    app.step(1 / 60);
    await client.call("render.ready", {});
    app.step(1 / 60);
    const reactiveShot = await client.call("render.screenshot", { path: "m4-reactive.png" });
    expect(reactiveShot.failedPipelines).toBeUndefined();
    const reactiveData = images.get("m4-reactive.png")?.data as Uint8Array;
    const reactiveCenter = pixelAt(reactiveData, width, 64, 48);
    const reactiveBg = pixelAt(reactiveData, width, 120, 88);
    expect(reactiveCenter[0]).toBeGreaterThan(180);
    expect(reactiveBg[0]).toBeLessThan(20);

    await app.dispose();
  });
});
