import { readFile } from "node:fs/promises";
import { resolve } from "node:path";
import { main as icicleCliMain } from "@icicle-engine/cli";
import {
  createApp,
  createInspectionClient,
  definePlugin,
  type HostInput,
  type HostInputEvent,
  InspectionPlugin,
  memoryAssetSource,
  parseDocument,
  type Scene,
  SceneId,
  serveInspection,
  Time,
  Transform,
  worldHash,
} from "@icicle-engine/core";
import { createDesktopHost } from "@icicle-engine/host-desktop";
import { fileAssetSource, loadGame, nodeHost } from "@icicle-engine/host-node";
import {
  type BakedMesh,
  camera3d,
  encodeBakedMesh,
  MeshRenderer,
  RenderPlugins,
  RenderViews,
  Visibility,
} from "@icicle-engine/render";
import {
  createGpuEditorPlugin,
  createPieEditorSession,
  EDITOR_HUD_CAMERA_SCENE_ID,
  GpuEditorStateResource,
  getActiveViewportTab,
  UiRuntime,
} from "@icicle-engine/ui";
import { expect, test } from "vitest";

const activeAdapter: "hardware" | "software" =
  process.env.ICICLE_GPU === "hardware" ? "hardware" : "software";

function makeBoxMesh(materialRef: string): BakedMesh {
  const s = 0.7;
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

const EditorTestAssets = definePlugin({
  name: "game.gpu_editor_assets",
  register: [
    memoryAssetSource("game.editorFiles", {
      "cube.mesh": encodeBakedMesh(makeBoxMesh("icicle.material:cube.imaterial")),
      "cube.imaterial": JSON.stringify({
        shadingModel: "icicle.unlit@1",
        params: { baseColorFactor: [0.25, 0.72, 0.96, 1] },
      }),
    }),
  ],
});

test("self-hosted GPU Editor docks panels, edits live ECS Transform via Vec3 scrubber, enforces strict no-fallback upscaler errors, and renders cleanly", async () => {
  const queue: HostInputEvent[] = [];
  const input: HostInput = {
    drain: () => queue.splice(0, queue.length),
  };
  const images = new Map<
    string,
    { readonly width: number; readonly height: number; readonly data: Uint8Array }
  >();
  const baseHost = nodeHost({ adapter: activeAdapter });
  const winActions: string[] = [];
  let winMaximized = false;
  let mockNowMs = 50;
  const host = {
    ...baseHost,
    now: () => mockNowMs,
    input,
    windowControls: {
      minimize: (w: string) => winActions.push(`min:${w}`),
      toggleMaximize: (w: string) => {
        winMaximized = !winMaximized;
        winActions.push(`max:${w}:${winMaximized}`);
      },
      isMaximized: () => winMaximized,
      close: (w: string) => winActions.push(`close:${w}`),
      startMove: (w: string) => winActions.push(`move:${w}`),
      startResize: (w: string, edge: string) => winActions.push(`resize:${w}:${edge}`),
    },
    async writeImage(
      path: string,
      image: { readonly width: number; readonly height: number; readonly data: Uint8Array },
    ) {
      images.set(path, {
        width: image.width,
        height: image.height,
        data: new Uint8Array(image.data),
      });
    },
  };

  const session = createPieEditorSession({
    plugins: [InspectionPlugin, RenderPlugins, EditorTestAssets],
    host,
    configure: { "icicle.render": { width: 960, height: 540 } },
    editor: { window: "main", tooltipDelayMs: 0 },
  });

  try {
    await session.start();
    const app = session.editApp;
    const mesh = app.assets.load("icicle.mesh:cube.mesh");
    app.world.spawn([SceneId, "main-camera"], ...camera3d({ clearColor: [0.05, 0.07, 0.11, 1] }), [
      Transform,
      { translation: [0, 0, 4] },
    ]);
    const cube = app.world.spawn(
      [SceneId, "hero-cube"],
      [MeshRenderer, { mesh }],
      [Transform, { translation: [1.0, 0.5, 0.0], scale: [1, 1, 1] }],
    );

    const client = createInspectionClient(serveInspection(app));
    await app.assets.settled();
    await session.tick(1 / 60);
    await session.tick(1 / 60);
    await client.call("render.ready", {});

    const editorState = session.state;
    const ui = app.world.resource(UiRuntime);
    expect(editorState).toBeDefined();
    expect(ui).toBeDefined();
    if (!ui) return;

    const tree = editorState.tree;
    tree.layout();

    const clickNode = async (id: string) => {
      const laid = tree.findLayout(id);
      expect(laid).toBeDefined();
      if (!laid) return;
      // Convert logical UI center back to physical window pixels so clicks test true UI scale mapping!
      const s = tree.scale || 1;
      const cx = (laid.x + laid.width / 2) * s;
      const cy = (laid.y + laid.height / 2) * s;
      queue.push(
        {
          kind: "pointer",
          window: "main",
          phase: "move",
          pointerId: 1,
          x: cx,
          y: cy,
          button: -1,
          buttons: 0,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: cx,
          y: cy,
          button: 0,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: cx,
          y: cy,
          button: 0,
          buttons: 0,
          modifiers: 0,
        },
      );
      await session.tick(1 / 60);
      tree.layout();
    };

    // 0. Editor starts in true Edit Mode (`mode: "edit"`, worldHash strictly invariant across ticks).
    expect(app.mode).toBe("edit");
    expect(editorState.playMode).toBe("edit");
    expect(session.playApp).toBeUndefined();
    const editHashInitial = worldHash(app.world).hash;
    await session.tick(1 / 60);
    expect(worldHash(app.world).hash).toBe(editHashInitial);
    expect(app.world.get(cube, Transform)?.translation[0]).toBeCloseTo(1.0, 4);

    // 1. Select the 3D cube entity inside the GPU Hierarchy TreeView.
    await clickNode(`editor-hierarchy-tree-row-${cube}`);
    expect(editorState.selectedEntity).toBe(cube);
    // Verify Inspector renders real MeshRenderer + Transform Euler Rotation + Visibility + Add Component.
    expect(tree.findLayout("insp-sec-mesh")).toBeDefined();
    expect(tree.findLayout("insp-rot-x")).toBeDefined();
    expect(tree.findLayout("vp-axis-compass")).toBeDefined();

    // Real Visibility checkbox toggles ECS Visibility component on the selected MeshRenderer!
    await clickNode("insp-visible");
    expect(app.world.get(cube, Visibility)?.mode).toBe("hidden");
    await clickNode("insp-visible");
    expect(app.world.get(cube, Visibility)?.mode).toBe("inherited");

    // Hovering English Inspector label ("Position") shows Chinese explanation tooltip clamped inside viewport!
    const posRowLayout = tree.findLayout("insp-pos-label");
    expect(posRowLayout).toBeDefined();
    if (posRowLayout) {
      const s = tree.scale || 1;
      queue.push({
        kind: "pointer",
        window: "main",
        phase: "move",
        pointerId: 1,
        x: (posRowLayout.x + posRowLayout.width / 2) * s,
        y: (posRowLayout.y + posRowLayout.height / 2) * s,
        button: -1,
        buttons: 0,
        modifiers: 0,
      });
      app.redraw();
      tree.layout();
      expect(editorState.activeTooltip?.tooltip.title).toContain("位置");
      expect(editorState.activeTooltip?.tooltip.doc).toBe("Transform.translation");
      const tipLayout = tree.findLayout("editor-tooltip");
      expect(tipLayout).toBeDefined();
      if (tipLayout) {
        expect(tipLayout.x).toBeGreaterThanOrEqual(6);
        expect(tipLayout.x + tipLayout.width).toBeLessThanOrEqual(editorState.width - 6);
        expect(tipLayout.y).toBeGreaterThanOrEqual(6);
        expect(tipLayout.y + tipLayout.height).toBeLessThanOrEqual(editorState.height - 6);
      }

      // Hovering bottom Status Bar flips tooltip strictly above the pointer & inside vertical bounds!
      const statusLayout = tree.findLayout("status-right-txt");
      expect(statusLayout).toBeDefined();
      if (statusLayout) {
        const sy = (statusLayout.y + statusLayout.height / 2) * s;
        queue.push({
          kind: "pointer",
          window: "main",
          phase: "move",
          pointerId: 1,
          x: (statusLayout.x + statusLayout.width / 2) * s,
          y: sy,
          button: -1,
          buttons: 0,
          modifiers: 0,
        });
        app.redraw();
        tree.layout((text, fontSize, family, weight) =>
          ui.atlas.measureText(text, fontSize, family, weight, tree.scale),
        );
        const bottomTip = tree.findLayout("editor-tooltip");
        expect(bottomTip).toBeDefined();
        if (bottomTip) {
          expect(bottomTip.y).toBeGreaterThanOrEqual(6);
          expect(bottomTip.y + bottomTip.height).toBeLessThanOrEqual(editorState.height - 6);
          expect(bottomTip.y + bottomTip.height).toBeLessThanOrEqual(
            statusLayout.y + statusLayout.height / 2,
          );
        }
      }
      // Pressing pointer hides tooltip immediately.
      queue.push({
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: (posRowLayout.x + posRowLayout.width / 2) * s,
        y: (posRowLayout.y + posRowLayout.height / 2) * s,
        button: 0,
        buttons: 1,
        modifiers: 0,
      });
      app.redraw();
      tree.layout();
      expect(editorState.activeTooltip).toBeNull();
      expect(tree.findLayout("editor-tooltip")).toBeUndefined();
      queue.push({
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: (posRowLayout.x + posRowLayout.width / 2) * s,
        y: (posRowLayout.y + posRowLayout.height / 2) * s,
        button: 0,
        buttons: 0,
        modifiers: 0,
      });
      app.redraw();
      tree.layout();
    }

    // Real Add Component button opens live ECS component picker!
    await clickNode("insp-btn-add-comp");
    expect(editorState.openPopover).toBe("add-component");
    expect(tree.findLayout("insp-add-comp-menu")).toBeDefined();
    await clickNode("insp-btn-add-comp");
    expect(editorState.openPopover).toBeNull();

    // Scene View shading mode overlay drives RenderViews.setMode on the 3D Scene camera!
    const preViews = app.world.resource(RenderViews);
    const preView3d = preViews?.views.find((v) => v.window === "main" && v.path.id !== "icicle.ui");
    expect(preView3d).toBeDefined();
    await clickNode("vp-viewmode-btn");
    expect(editorState.viewMode).not.toBe("lit");
    if (preView3d) expect(preViews?.modeOf(preView3d.id)).toBe(editorState.viewMode);
    // Cycle back to lit.
    while (editorState.viewMode !== "lit") {
      await clickNode("vp-viewmode-btn");
    }
    if (preView3d) expect(preViews?.modeOf(preView3d.id)).toBe("lit");

    // Enter Play Mode via toolbar button -> launches isolated Play App -> mutate & spawn in Play World
    // -> Pause & Step -> Stop Play Mode -> disposes Play App and leaves Edit World hash bit-for-bit identical!
    const hashBeforePlay = worldHash(app.world).hash;
    await clickNode("editor-btn-play");
    expect(editorState.playMode).toBe("playing");
    expect(session.playApp).toBeDefined();
    expect(session.playApp).not.toBe(app);
    expect(session.playApp?.mode).toBe("play");

    const playWorld = session.playApp?.world;
    expect(playWorld).toBeDefined();
    if (playWorld) {
      // Spawn a new entity AND mutate the cloned cube inside Play World!
      playWorld.spawn([Transform, { translation: [99, 0, 0] }]);
      const playCube = playWorld.roots().find((e) => playWorld.get(e, SceneId) === "hero-cube");
      expect(playCube).toBeDefined();
      if (playCube !== undefined) {
        playWorld.insert(playCube, Transform, {
          translation: [9.5, 4.2, -3.0],
          rotation: [0, 0, 0, 1],
          scale: [1, 1, 1],
        });
        playWorld.insert(playCube, Visibility, { mode: "hidden" });
      }
      await session.tick(1 / 60);
      tree.layout();
      expect(playWorld.resource(Time).frame).toBeGreaterThanOrEqual(1);

      // Pause and Step in Play Mode through real UI buttons.
      await clickNode("editor-btn-pause");
      expect(editorState.playMode).toBe("paused");
      const frameWhenPaused = playWorld.resource(Time).frame;
      await session.tick(1 / 60);
      expect(playWorld.resource(Time).frame).toBe(frameWhenPaused);
      await clickNode("editor-btn-step");
      expect(playWorld.resource(Time).frame).toBe(frameWhenPaused + 1);

      // Edit -> Undo menu must be disabled during Play Mode so it can never mutate Edit World!
      await clickNode("editor-menubar-menu-edit");
      expect(tree.findLayout("editor-menubar-item-undo")?.node.disabled).toBe(true);
      await clickNode("editor-menubar-menu-edit");
    }

    await clickNode("editor-btn-play");
    expect(editorState.playMode).toBe("edit");
    expect(session.playApp).toBeUndefined();
    expect(session.app).toBe(app);
    expect(editorState.selectedEntity).toBe(cube);
    expect(worldHash(app.world).hash).toBe(hashBeforePlay);
    expect(app.world.get(cube, Transform)?.translation[0]).toBeCloseTo(1.0, 4);
    expect(app.world.get(cube, Visibility)?.mode).toBe("inherited");

    // Step directly from Edit Mode enters PIE paused, advances 1 frame immediately, and F5 exits cleanly back to Edit World!
    await clickNode("editor-btn-step");
    expect(editorState.playMode).toBe("paused");
    expect(session.playApp).toBeDefined();
    expect(session.playApp?.world.resource(Time).frame).toBe(1);
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      code: "F5",
      key: "F5",
      repeat: false,
      modifiers: 0,
    });
    await session.tick(1 / 60);
    tree.layout();
    expect(editorState.playMode).toBe("edit");
    expect(session.playApp).toBeUndefined();
    expect(worldHash(app.world).hash).toBe(hashBeforePlay);

    // 2. Scrub Position.X in the GPU Inspector Vec3Field -> mutates real ECS Transform!
    const posX = tree.findLayout("insp-pos-x");
    expect(posX).toBeDefined();
    if (posX) {
      const sx = posX.x + posX.width / 2;
      const sy = posX.y + posX.height / 2;
      queue.push(
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: sx,
          y: sy,
          button: 0,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "move",
          pointerId: 1,
          x: sx + 40,
          y: sy,
          button: -1,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: sx + 40,
          y: sy,
          button: 0,
          buttons: 0,
          modifiers: 0,
        },
      );
      app.step(1 / 60);
      tree.layout();
    }
    const tx = app.world.get(cube, Transform);
    expect(tx?.translation[0]).toBeGreaterThan(2.5);

    // 2b. Ctrl+Z undoes the Inspector drag back to original translation.x === 1.0!
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      code: "KeyZ",
      key: "z",
      repeat: false,
      modifiers: 2,
    });
    app.step(1 / 60);
    tree.layout();
    expect(app.world.get(cube, Transform)?.translation[0]).toBeCloseTo(1.0, 2);

    // 2c. Drag the live 3D Transform Gizmo X axis handle over the 3D Viewport!
    const gizmoX = tree.findLayout("gizmo-axis-x");
    expect(gizmoX).toBeDefined();
    if (gizmoX) {
      const gx = gizmoX.x + gizmoX.width / 2;
      const gy = gizmoX.y + gizmoX.height / 2;
      queue.push(
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: gx,
          y: gy,
          button: 0,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "move",
          pointerId: 1,
          x: gx + 35,
          y: gy,
          button: -1,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: gx + 35,
          y: gy,
          button: 0,
          buttons: 0,
          modifiers: 0,
        },
      );
      app.step(1 / 60);
      tree.layout();
    }
    expect(app.world.get(cube, Transform)?.translation[0]).toBeGreaterThan(1.15);

    // 3. Switch Bottom Dock tabs (Timeline, VFX Graph) and Right Material tab, and verify
    //    the standalone Profiler tab and left vertical tools capsule are gone in favor of the
    //    unified UE5-style single-row Scene viewport top bar + borderless Stat FPS HUD + bottom-left triad.
    expect(tree.findLayout("dock-tab-bottom-group-profiler")).toBeUndefined();
    expect(tree.findLayout("vp-tools-overlay")).toBeUndefined();

    const vpRect = editorState.viewportRect;
    const vpToolbar = tree.findLayout("vp-scene-toolbar");
    const vpLeft = tree.findLayout("vp-toolbar-left");
    const vpRight = tree.findLayout("vp-toolbar-right");
    const viewModeBtn = tree.findLayout("vp-viewmode-btn");
    const moveToolBtn = tree.findLayout("editor-gizmo-translate");
    const camResetBtn = tree.findLayout("vp-btn-camera-reset");
    const camSpeedEl = tree.findLayout("vp-cam-speed");
    const fpsBtn = tree.findLayout("vp-btn-fps");
    const fpsHud = tree.findLayout("vp-fps-hud");
    const compassEl = tree.findLayout("vp-axis-compass");

    expect(vpToolbar).toBeDefined();
    expect(vpLeft).toBeDefined();
    expect(vpRight).toBeDefined();
    expect(viewModeBtn).toBeDefined();
    expect(moveToolBtn).toBeDefined();
    expect(camResetBtn).toBeDefined();
    expect(camSpeedEl).toBeDefined();
    expect(fpsBtn).toBeDefined();
    expect(fpsHud).toBeDefined();
    expect(compassEl).toBeDefined();
    if (vpToolbar && vpLeft && vpRight && viewModeBtn && moveToolBtn && fpsHud && compassEl) {
      expect(vpToolbar.height).toBe(25);
      expect(Math.abs(vpToolbar.y - vpRect.y)).toBeLessThanOrEqual(1);
      // View modes and transform tools share ONE single top row with zero horizontal overlap.
      expect(vpLeft.x + vpLeft.width).toBeLessThanOrEqual(vpRight.x);
      expect(
        Math.abs(
          viewModeBtn.y + viewModeBtn.height * 0.5 - (moveToolBtn.y + moveToolBtn.height * 0.5),
        ),
      ).toBeLessThanOrEqual(2);
      // Clicking AND wheeling over blank space in the top toolbar must NOT bleed through to vp-camera-surface.
      const blankX = (vpLeft.x + vpLeft.width + vpRight.x) * 0.5;
      const blankY = vpToolbar.y + vpToolbar.height * 0.5;
      const camPosBeforeToolbar = [...editorState.sceneCamera.position];
      queue.push(
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: blankX,
          y: blankY,
          button: 0,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: blankX,
          y: blankY,
          button: 0,
          buttons: 0,
          modifiers: 0,
        },
        {
          kind: "wheel",
          window: "main",
          x: blankX,
          y: blankY,
          dx: 0,
          dy: -3,
          modifiers: 0,
        },
      );
      await session.tick(1 / 60);
      tree.layout();
      expect(editorState.selectedEntity).toBe(cube);
      expect(editorState.sceneCamera.position).toEqual(camPosBeforeToolbar);

      // Borderless non-interactive UE5 Stat FPS HUD sits in top-right directly below the top toolbar
      // and passes pointer, tooltip, and wheel hit-tests straight through to the 3D scene underneath.
      expect(fpsHud.node.interactive).toBe(false);
      expect(fpsHud.y).toBeGreaterThanOrEqual(vpToolbar.y + vpToolbar.height);
      expect(fpsHud.x).toBeGreaterThan(vpRect.x + vpRect.width * 0.5);
      expect(tree.findLayout("vp-fps-val")?.node.text).toContain("FPS");
      expect(tree.findLayout("vp-fps-ms")?.node.text).toContain("ms");
      const hx = fpsHud.x + fpsHud.width * 0.5;
      const hy = fpsHud.y + fpsHud.height * 0.5;
      expect(tree.hitTest(hx, hy)?.node.id).toBe("vp-camera-surface");
      const tipUnderHud = tree.hitTestTooltip(hx, hy)?.node.id;
      expect(tipUnderHud).not.toBe("vp-fps-hud");
      expect(tipUnderHud).not.toBe("vp-fps-val");
      expect(tipUnderHud).not.toBe("vp-fps-ms");
      const camZBeforeHudWheel = editorState.sceneCamera.position[2];
      queue.push({
        kind: "wheel",
        window: "main",
        x: hx,
        y: hy,
        dx: 0,
        dy: -2,
        modifiers: 0,
      });
      await session.tick(1 / 60);
      tree.layout();
      expect(editorState.sceneCamera.position[2]).not.toBe(camZBeforeHudWheel);

      // 3D Orientation Axis Triad sits in the bottom-left corner of the Scene viewport, clear of HUD & bar.
      expect(compassEl.x).toBeLessThan(vpRect.x + vpRect.width * 0.35);
      expect(compassEl.y).toBeGreaterThan(vpRect.y + vpRect.height * 0.55);
    }

    // Toggle UE5 Stat FPS HUD via top toolbar FPS button and Ctrl+Shift+H shortcut.
    expect(editorState.showFps).toBe(true);
    await clickNode("vp-btn-fps");
    expect(editorState.showFps).toBe(false);
    expect(tree.findLayout("vp-fps-hud")).toBeUndefined();
    await clickNode("vp-btn-fps");
    expect(editorState.showFps).toBe(true);
    expect(tree.findLayout("vp-fps-hud")).toBeDefined();

    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      key: "H",
      code: "KeyH",
      repeat: false,
      modifiers: 3,
    });
    await session.tick(1 / 60);
    tree.layout();
    expect(editorState.showFps).toBe(false);
    expect(tree.findLayout("vp-fps-hud")).toBeUndefined();
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      key: "H",
      code: "KeyH",
      repeat: false,
      modifiers: 3,
    });
    await session.tick(1 / 60);
    tree.layout();
    expect(editorState.showFps).toBe(true);
    expect(tree.findLayout("vp-fps-hud")).toBeDefined();

    // Ctrl+Shift+H must NOT fire while typing inside a focused text input (e.g. Hierarchy search).
    await clickNode("hier-search");
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      key: "H",
      code: "KeyH",
      repeat: false,
      modifiers: 3,
    });
    await session.tick(1 / 60);
    tree.layout();
    expect(editorState.showFps).toBe(true);
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      key: "Escape",
      code: "Escape",
      repeat: false,
      modifiers: 0,
    });
    await session.tick(1 / 60);
    tree.layout();

    // Top bar Persp pill resets Scene Camera; top bar Spd drag supports 1px step-by-step left/right,
    // Shift fine-scrub (+0.01), and exact [0.25, 3.00] clamping without rounding stalls.
    editorState.sceneCamera.position = [8, 6, -5];
    await clickNode("vp-btn-camera-reset");
    expect(editorState.sceneCamera.position).toEqual([0, 0, 4]);

    editorState.sceneCamera.speed = 1.0;
    editorState.dirty = true;
    await session.tick(1 / 60);
    tree.layout();
    const freshCamSpeed = tree.findLayout("vp-cam-speed");
    expect(freshCamSpeed).toBeDefined();
    if (freshCamSpeed) {
      const sx = freshCamSpeed.x + freshCamSpeed.width * 0.5;
      const sy = freshCamSpeed.y + freshCamSpeed.height * 0.5;
      const dragSpeed = async (steps: readonly number[], modifiers = 0) => {
        let curX = sx;
        queue.push({
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: curX,
          y: sy,
          button: 0,
          buttons: 1,
          modifiers,
        });
        for (const dx of steps) {
          curX += dx;
          queue.push({
            kind: "pointer",
            window: "main",
            phase: "move",
            pointerId: 1,
            x: curX,
            y: sy,
            button: -1,
            buttons: 1,
            modifiers,
          });
          await session.tick(1 / 60);
          tree.layout();
        }
        queue.push({
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: curX,
          y: sy,
          button: 0,
          buttons: 0,
          modifiers: 0,
        });
        await session.tick(1 / 60);
        tree.layout();
      };

      // 1px incremental right drag -> 1.00 -> 1.10 -> 1.20; 1px incremental left -> 1.10 -> 1.00.
      await dragSpeed([1, 1]);
      expect(editorState.sceneCamera.speed).toBeCloseTo(1.2, 2);
      await dragSpeed([-1, -1]);
      expect(editorState.sceneCamera.speed).toBeCloseTo(1.0, 2);

      // Shift fine-scrub (+1px -> +0.01) works cleanly at 2-decimal precision.
      await dragSpeed([1, 1], 1);
      expect(editorState.sceneCamera.speed).toBeCloseTo(1.02, 2);

      // Clamps cleanly to 0.25 (displayed as "0.25") and 3.00 (displayed as "3.00").
      await dragSpeed([-40]);
      expect(editorState.sceneCamera.speed).toBeCloseTo(0.25, 2);
      expect(tree.findLayout("vp-cam-speed-val")?.node.text).toBe("0.25");
      await dragSpeed([60]);
      expect(editorState.sceneCamera.speed).toBeCloseTo(3.0, 2);
      expect(tree.findLayout("vp-cam-speed-val")?.node.text).toBe("3.00");
    }
    editorState.sceneCamera.speed = 1.0;
    editorState.dirty = true;
    await session.tick(1 / 60);
    tree.layout();

    // Narrow high-UI-scale Scene viewport (960x540 @ 150% -> logical 640x360): compact toolbar
    // mode engages automatically so left and right clusters never overlap or collide.
    await clickNode("editor-btn-settings");
    await clickNode("editor-settings-scale-150");
    await clickNode("editor-settings-close");
    const compactLeft = tree.findLayout("vp-toolbar-left");
    const compactRight = tree.findLayout("vp-toolbar-right");
    expect(compactLeft).toBeDefined();
    expect(compactRight).toBeDefined();
    if (compactLeft && compactRight) {
      expect(compactLeft.x + compactLeft.width).toBeLessThanOrEqual(compactRight.x);
    }
    await clickNode("editor-btn-settings");
    await clickNode("editor-settings-scale-100");
    await clickNode("editor-settings-close");

    await clickNode("dock-tab-bottom-group-timeline");
    await clickNode("timeline-btn-key");
    expect(editorState.timeline.tracks.length).toBe(1);

    await clickNode("dock-tab-bottom-group-vfx-graph");
    expect(tree.findLayout("vfx-card-vfx-spawn")).toBeDefined();

    await clickNode("dock-tab-inspector-group-material");
    expect(tree.findLayout("mat-swatch")).toBeDefined();
    // Material Albedo Vec3 fields must fit cleanly inside mat-params-card at 960x540 with zero right overflow.
    const matCard = tree.findLayout("mat-params-card");
    const matAlbedoZ = tree.findLayout("mat-albedo-z");
    expect(matCard).toBeDefined();
    expect(matAlbedoZ).toBeDefined();
    if (matCard && matAlbedoZ) {
      expect(matAlbedoZ.x + matAlbedoZ.width).toBeLessThanOrEqual(matCard.x + matCard.width);
    }

    await clickNode("dock-tab-bottom-group-assets");
    expect(tree.findLayout("proj-split")).toBeDefined();

    // 3b. Open & close Ctrl+K Command Palette + toggle Maximize Scene (Zen)!
    await clickNode("editor-btn-cmd");
    expect(editorState.commandPaletteOpen).toBe(true);
    expect(tree.findLayout("editor-command-palette")).toBeDefined();
    await clickNode("cmd-btn-close");
    expect(editorState.commandPaletteOpen).toBe(false);

    await clickNode("editor-btn-zen");
    expect(editorState.zenMode).toBe(true);
    expect(tree.findLayout("editor-hierarchy-tree")).toBeUndefined();
    await clickNode("editor-btn-zen");
    expect(editorState.zenMode).toBe(false);
    expect(tree.findLayout("editor-hierarchy-tree")).toBeDefined();

    // 4. Verify the 30px Studio Header is decluttered (no inline upscaler/scale/theme clutter, no Theme menu),
    //    capture Editor UI pixels before upscaling, then enable FSR2 Performance (0.5x) inside Settings -> Rendering
    //    and prove that the ENTIRE 30px header, Hierarchy, Project & Inspector remain bit-for-bit identical!
    expect(tree.findLayout("editor-btn-upscale-menu")).toBeUndefined();
    expect(tree.findLayout("editor-btn-scale-menu")).toBeUndefined();
    expect(tree.findLayout("editor-btn-theme")).toBeUndefined();
    expect(tree.findLayout("editor-menubar-menu-theme")).toBeUndefined();
    expect(tree.findLayout("editor-btn-settings")).toBeDefined();

    // Clear any button hover highlight in the top header before capturing the native baseline screenshot.
    queue.push({
      kind: "pointer",
      window: "main",
      phase: "move",
      pointerId: 1,
      x: 480,
      y: 270,
      button: -1,
      buttons: 0,
      modifiers: 0,
    });
    await session.tick(1 / 60);
    app.redraw();
    await client.call("render.screenshot", { path: "editor-native.png" });

    await clickNode("editor-btn-settings");
    expect(editorState.settingsOpen).toBe(true);
    expect(tree.findLayout("editor-settings-modal")).toBeDefined();

    await clickNode("editor-settings-cat-rendering");
    expect(editorState.settingsCategory).toBe("rendering");
    await clickNode("editor-quality-performance");
    await clickNode("editor-upscale-wgsl-fsr");
    expect(editorState.upscaleBackend).toBe("wgsl-fsr");
    expect(editorState.upscaleQuality).toBe("performance");
    expect(editorState.errorBanner).toBeUndefined();

    // Verify 3D Scene View renders inside the docked Scene pane at reduced internal renderSize,
    // while the Editor HUD stays strictly native 960x540 with zero upscaling.
    const views = app.world.resource(RenderViews);
    const view3d = views?.views.find((v) => v.window === "main" && v.path.id !== "icicle.ui");
    const viewUi = views?.views.find((v) => v.window === "main" && v.path.id === "icicle.ui");
    expect(view3d?.upscaling?.backend).toBe("wgsl-fsr");
    expect((view3d?.renderSize?.[0] ?? 960) < (view3d?.viewport[2] ?? 960)).toBe(true);
    expect((view3d?.viewport[0] ?? 0) > 100).toBe(true);
    expect(viewUi?.upscaling).toBeUndefined();
    expect(viewUi?.renderSize).toBeUndefined();
    expect(viewUi?.viewport).toEqual([0, 0, 960, 540]);

    // Close Settings modal, render upscaled frame, and verify ZERO pixel delta across the FULL 30px header,
    // Hierarchy, Inspector, and Project!
    await clickNode("editor-settings-close");
    expect(editorState.settingsOpen).toBe(false);
    app.redraw();
    await client.call("render.screenshot", { path: "editor-fsr2-perf.png" });

    const nativeImg = images.get("editor-native.png");
    const fsrImg = images.get("editor-fsr2-perf.png");
    expect(nativeImg).toBeDefined();
    expect(fsrImg).toBeDefined();
    if (nativeImg && fsrImg) {
      const checkRegionIdentical = (x0: number, y0: number, x1: number, y1: number) => {
        let diffPixels = 0;
        for (let y = y0; y < y1; y++) {
          for (let x = x0; x < x1; x++) {
            const idx = (y * nativeImg.width + x) * 4;
            if (
              nativeImg.data[idx] !== fsrImg.data[idx] ||
              nativeImg.data[idx + 1] !== fsrImg.data[idx + 1] ||
              nativeImg.data[idx + 2] !== fsrImg.data[idx + 2]
            ) {
              diffPixels++;
            }
          }
        }
        return diffPixels;
      };
      // Entire 30px Studio Header, Left Hierarchy, Bottom Project, and Right Inspector must be
      // 100% pixel-identical (0 diffs)!
      expect(checkRegionIdentical(0, 0, 960, 30)).toBe(0);
      expect(checkRegionIdentical(0, 90, 150, 340)).toBe(0);
      expect(checkRegionIdentical(0, 420, 720, 515)).toBe(0);
      expect(checkRegionIdentical(760, 90, 955, 515)).toBe(0);
    }

    // Verify integrated frameless single-row 30px header, titlebar drag/double-click,
    // resize grips, non-overlap guarantees, and native window controls!
    expect(tree.findLayout("editor-menubar")?.height).toBe(30);
    expect(tree.findLayout("editor-topbar")).toBeUndefined();

    // Transport cluster must NEVER overlap Undo/Redo at 960px width.
    const redoRect = tree.findLayout("editor-btn-redo");
    const transportRect = tree.findLayout("tb-center-transport");
    expect(redoRect).toBeDefined();
    expect(transportRect).toBeDefined();
    if (redoRect && transportRect) {
      expect(redoRect.x + redoRect.width).toBeLessThanOrEqual(transportRect.x);
    }

    // Corner resize grip `ne` must NOT overlap `editor-win-close`, and south grip `s` must NOT overlap `status-log-btn`.
    const closeRect = tree.findLayout("editor-win-close");
    const neGrip = tree.findLayout("editor-win-resize-ne");
    const statusLogRect = tree.findLayout("status-log-btn");
    const sGrip = tree.findLayout("editor-win-resize-s");
    expect(closeRect).toBeDefined();
    expect(neGrip).toBeDefined();
    expect(statusLogRect).toBeDefined();
    expect(sGrip).toBeDefined();
    if (closeRect && neGrip) {
      expect(closeRect.x + closeRect.width).toBeLessThanOrEqual(neGrip.x);
    }
    if (statusLogRect && sGrip) {
      expect(statusLogRect.y + statusLogRect.height).toBeLessThanOrEqual(sGrip.y);
    }

    // All 8 resize grips exist while unmaximized.
    for (const edge of ["n", "s", "e", "w", "nw", "ne", "sw", "se"]) {
      expect(tree.findLayout(`editor-win-resize-${edge}`)).toBeDefined();
    }

    // Disabled Redo button must NOT fall through to titlebar drag.
    if (redoRect) {
      queue.push({
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: redoRect.x + redoRect.width / 2,
        y: redoRect.y + redoRect.height / 2,
        button: 0,
        buttons: 1,
        modifiers: 0,
      });
      app.step(1 / 60);
      tree.layout();
      expect(winActions).toEqual([]);
    }

    // First single-click on blank titlebar at early clock (mockNowMs = 50 < 340) must startMove, NOT toggleMaximize!
    const blankHeaderX = transportRect ? transportRect.x + transportRect.width + 24 : 560;
    queue.push({
      kind: "pointer",
      window: "main",
      phase: "down",
      pointerId: 1,
      x: blankHeaderX,
      y: 16,
      button: 0,
      buttons: 1,
      modifiers: 0,
    });
    app.step(1 / 60);
    tree.layout();
    expect(winActions).toEqual(["move:main"]);
    expect(winMaximized).toBe(false);

    // Quick second click within 340ms toggles maximize, updates icon/tooltip, and hides all 8 resize grips!
    mockNowMs += 140;
    queue.push({
      kind: "pointer",
      window: "main",
      phase: "down",
      pointerId: 1,
      x: blankHeaderX,
      y: 16,
      button: 0,
      buttons: 1,
      modifiers: 0,
    });
    app.step(1 / 60);
    tree.layout();
    expect(winMaximized).toBe(true);
    expect(tree.findLayout("editor-win-max")?.node.tooltip?.title).toBe("还原窗口");
    expect(tree.findLayout("editor-ic-win-max")?.node.vectorPaths?.length).toBe(2);
    for (const edge of ["n", "s", "e", "w", "nw", "ne", "sw", "se"]) {
      expect(tree.findLayout(`editor-win-resize-${edge}`)).toBeUndefined();
    }

    // Clicking maximize/restore button restores window, updates icon/tooltip, and restores resize grips!
    await clickNode("editor-win-max");
    expect(winMaximized).toBe(false);
    expect(tree.findLayout("editor-win-max")?.node.tooltip?.title).toBe("最大化窗口");
    expect(tree.findLayout("editor-ic-win-max")?.node.vectorPaths?.length).toBe(1);
    expect(tree.findLayout("editor-win-resize-se")).toBeDefined();

    // Pressing resize grip `se` (without pointer-up, matching OS WM handoff) starts resize and does NOT swallow next clicks!
    const seGrip = tree.findLayout("editor-win-resize-se");
    expect(seGrip).toBeDefined();
    if (seGrip) {
      queue.push({
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: seGrip.x + 2,
        y: seGrip.y + 2,
        button: 0,
        buttons: 1,
        modifiers: 0,
      });
      await session.tick(1 / 60);
      tree.layout();
    }
    await clickNode("editor-win-min");
    await clickNode("editor-win-close");
    expect(winActions).toEqual([
      "move:main",
      "max:main:true",
      "max:main:false",
      "resize:main:se",
      "min:main",
      "close:main",
    ]);

    // Reopen Settings via Ctrl+, shortcut and click unavailable XeSS -> strict red error banner, NO silent fallback!
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      code: "Comma",
      key: ",",
      repeat: false,
      modifiers: 2,
    });
    await session.tick(1 / 60);
    tree.layout();
    expect(editorState.settingsOpen).toBe(true);
    await clickNode("editor-settings-cat-rendering");
    await clickNode("editor-upscale-xess");
    expect(editorState.upscaleBackend).toBe("wgsl-fsr");
    expect(editorState.errorBanner).toContain("xess");
    expect(tree.findLayout("editor-error-banner")).toBeDefined();
    await clickNode("editor-error-banner");
    expect(editorState.errorBanner).toBeUndefined();

    // Pressing Escape dismisses Settings modal cleanly.
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      code: "Escape",
      key: "Escape",
      repeat: false,
      modifiers: 0,
    });
    await session.tick(1 / 60);
    tree.layout();
    expect(editorState.settingsOpen).toBe(false);

    // 4b. Open Settings -> Appearance, scale editor cleanly to 125%, close while scaled, then reset via Ctrl+0!
    await clickNode("editor-btn-settings");
    await clickNode("editor-settings-cat-appearance");
    await clickNode("editor-settings-scale-125");
    expect(editorState.uiScale).toBe(1.25);
    expect(editorState.tree.scale).toBe(1.25);
    expect(editorState.width).toBe(Math.round(960 / 1.25));
    expect(editorState.height).toBe(Math.round(540 / 1.25));
    // Verify physical pointer hit-testing works accurately while scaled at 125% by closing Settings!
    await clickNode("editor-settings-close");
    expect(editorState.settingsOpen).toBe(false);

    // Ctrl+0 resets global UI scale back to 100%.
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      code: "Digit0",
      key: "0",
      repeat: false,
      modifiers: 2,
    });
    await session.tick(1 / 60);
    tree.layout();
    expect(editorState.uiScale).toBe(1);
    expect(editorState.width).toBe(960);

    // 4c. Test Settings entry points (Edit -> Settings..., Window -> Settings..., Command Palette -> Open Settings,
    //     Ctrl+, toggle), shortcut guarding while Settings is open, and every category control end-to-end!
    await clickNode("editor-menubar-menu-edit");
    await clickNode("editor-menubar-item-settings");
    expect(editorState.settingsOpen).toBe(true);

    // Delete shortcut must be ignored while Settings modal is open (never mutates scene behind modal).
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      code: "Delete",
      key: "Delete",
      repeat: false,
      modifiers: 0,
    });
    await session.tick(1 / 60);
    tree.layout();
    expect(app.world.alive(cube)).toBe(true);

    // Ctrl+, toggles Settings closed!
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      code: "Comma",
      key: ",",
      repeat: false,
      modifiers: 2,
    });
    await session.tick(1 / 60);
    tree.layout();
    expect(editorState.settingsOpen).toBe(false);

    // Window -> Settings... opens Settings cleanly.
    await clickNode("editor-menubar-menu-window");
    await clickNode("editor-menubar-item-win-settings");
    expect(editorState.settingsOpen).toBe(true);
    await clickNode("editor-settings-close");
    expect(editorState.settingsOpen).toBe(false);

    // Command Palette -> Open Settings opens Settings cleanly.
    await clickNode("editor-btn-cmd");
    await clickNode("cmd-action-settings");
    expect(editorState.settingsOpen).toBe(true);

    // Appearance controls: built-in themes + Tooltip Delay.
    await clickNode("editor-settings-cat-appearance");
    await clickNode("editor-settings-theme-glacier-light");
    expect(editorState.tokens.theme.id).toBe("glacier-light");
    await clickNode("editor-settings-theme-glacier");
    expect(editorState.tokens.theme.id).toBe("glacier");
    await clickNode("editor-settings-tip-500");
    expect(editorState.tooltipDelayMs).toBe(500);
    await clickNode("editor-settings-tip-0");
    expect(editorState.tooltipDelayMs).toBe(0);

    // Rendering controls: Shading Mode + RCAS Sharpness drag -> propagates to RenderViews!
    await clickNode("editor-settings-cat-rendering");
    await clickNode("editor-settings-viewmode-wireframe");
    expect(editorState.viewMode).toBe("wireframe");
    expect(views?.modeOf(view3d?.id ?? "")).toBe("wireframe");
    await clickNode("editor-settings-viewmode-lit");
    expect(editorState.viewMode).toBe("lit");
    const sharpEl = tree.findLayout("editor-settings-sharpness");
    expect(sharpEl).toBeDefined();
    if (sharpEl) {
      const sx = sharpEl.x + sharpEl.width / 2;
      const sy = sharpEl.y + sharpEl.height / 2;
      queue.push(
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: sx,
          y: sy,
          button: 0,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "move",
          pointerId: 1,
          x: sx + 20,
          y: sy,
          button: -1,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: sx + 20,
          y: sy,
          button: 0,
          buttons: 0,
          modifiers: 0,
        },
      );
      await session.tick(1 / 60);
      tree.layout();
    }
    expect(editorState.upscaleSharpness).toBeGreaterThan(0.25);
    expect(views?.upscalingSetting("main")?.sharpness).toBeCloseTo(editorState.upscaleSharpness, 4);

    // Scene View controls: Show Gizmos, Camera Speed drag, Reset Scene Camera, Focus Game on Play.
    await clickNode("editor-settings-cat-scene");
    expect(editorState.showGizmos).toBe(true);
    await clickNode("editor-settings-gizmos");
    expect(editorState.showGizmos).toBe(false);
    await clickNode("editor-settings-gizmos");
    expect(editorState.showGizmos).toBe(true);

    expect(editorState.showFps).toBe(true);
    // Ctrl+Shift+H is suppressed while Settings modal is open.
    queue.push({
      kind: "key",
      window: "main",
      phase: "down",
      key: "H",
      code: "KeyH",
      repeat: false,
      modifiers: 3,
    });
    await session.tick(1 / 60);
    tree.layout();
    expect(editorState.showFps).toBe(true);
    await clickNode("editor-settings-show-fps");
    expect(editorState.showFps).toBe(false);
    await clickNode("editor-settings-show-fps");
    expect(editorState.showFps).toBe(true);

    const speedEl = tree.findLayout("editor-settings-cam-speed");
    expect(speedEl).toBeDefined();
    if (speedEl) {
      const sx = speedEl.x + speedEl.width / 2;
      const sy = speedEl.y + speedEl.height / 2;
      queue.push(
        {
          kind: "pointer",
          window: "main",
          phase: "down",
          pointerId: 1,
          x: sx,
          y: sy,
          button: 0,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "move",
          pointerId: 1,
          x: sx + 15,
          y: sy,
          button: -1,
          buttons: 1,
          modifiers: 0,
        },
        {
          kind: "pointer",
          window: "main",
          phase: "up",
          pointerId: 1,
          x: sx + 15,
          y: sy,
          button: 0,
          buttons: 0,
          modifiers: 0,
        },
      );
      await session.tick(1 / 60);
      tree.layout();
    }
    expect(editorState.sceneCamera.speed).toBeGreaterThan(1.0);

    editorState.sceneCamera.position = [12, 9, -8];
    await clickNode("editor-settings-reset-cam");
    expect(editorState.sceneCamera.position).toEqual([0, 0, 4]);

    await clickNode("editor-settings-close");

    // With Focus Game on Play disabled, PIE Edit -> Play -> Edit preserves showFps state on Scene tab.
    await clickNode("vp-btn-fps");
    expect(editorState.showFps).toBe(false);
    await clickNode("editor-btn-play");
    expect(editorState.playMode).toBe("playing");
    expect(getActiveViewportTab(editorState.dock)).toBe("viewport");
    expect(editorState.showFps).toBe(false);
    expect(tree.findLayout("vp-fps-hud")).toBeUndefined();
    await clickNode("editor-btn-play");
    expect(editorState.playMode).toBe("edit");
    expect(editorState.showFps).toBe(false);
    await clickNode("vp-btn-fps");
    expect(editorState.showFps).toBe(true);
    expect(tree.findLayout("vp-fps-hud")).toBeDefined();

    // Now enable Focus Game on Play: entering Play auto-switches to Game tab (no gizmos/drag/overlays!)
    // and stopping restores Scene tab.
    await clickNode("editor-btn-settings");
    await clickNode("editor-settings-cat-scene");
    await clickNode("editor-settings-focus-game");
    expect(editorState.focusGameOnPlay).toBe(true);
    await clickNode("editor-settings-close");

    await clickNode("editor-btn-play");
    expect(editorState.playMode).toBe("playing");
    expect(getActiveViewportTab(editorState.dock)).toBe("game");
    expect(tree.findLayout("vp-camera-surface")).toBeUndefined();
    expect(tree.findLayout("gizmo-axis-x")).toBeUndefined();
    expect(tree.findLayout("vp-scene-toolbar")).toBeUndefined();
    expect(tree.findLayout("vp-fps-hud")).toBeUndefined();
    expect(tree.findLayout("vp-axis-compass")).toBeUndefined();
    await clickNode("editor-btn-play");
    expect(editorState.playMode).toBe("edit");
    expect(getActiveViewportTab(editorState.dock)).toBe("viewport");
    expect(tree.findLayout("vp-axis-compass")).toBeDefined();
    expect(tree.findLayout("vp-fps-hud")).toBeDefined();

    // 5. Render final WebGPU frame of the full GPU Editor workbench and verify non-blank output.
    const shot = await client.call("render.screenshot", {});
    expect(shot.likelyBlank).toBe(false);
    expect(shot.failedPipelines).toBeUndefined();
  } finally {
    await session.dispose();
  }
});

test("icicle editor launches a real 3D Project on native GLFW with the self-hosted GPU Editor", async () => {
  let stdout = "";
  let stderr = "";
  const code = await icicleCliMain(
    [
      "editor",
      "examples/virtual-geometry",
      "--headless",
      "--adapter",
      activeAdapter,
      "--frames",
      "2",
      "--dt",
      "1/60",
    ],
    {
      stdout: { write: (text: string) => (stdout += text) },
      stderr: { write: (text: string) => (stderr += text) },
    },
  );
  expect(code, stderr).toBe(0);
  const result = JSON.parse(stdout) as {
    ok: boolean;
    host: string;
    frames: number;
    rendererName: string;
  };
  expect(result.ok).toBe(true);
  expect(result.host).toBe("desktop");
  expect(result.frames).toBe(2);
  expect(result.rendererName).toContain("glfw");
});

test("GPU Editor omits native window controls and resize grips when host has no windowControls", async () => {
  const app = createApp({
    plugins: [RenderPlugins, EditorTestAssets, createGpuEditorPlugin({ window: "main" })],
    host: nodeHost({ adapter: activeAdapter }),
    configure: { "icicle.render": { width: 960, height: 540 } },
  });
  try {
    await app.start();
    app.step(1 / 60);
    const editorState = app.world.resource(GpuEditorStateResource);
    expect(editorState).toBeDefined();
    if (!editorState) return;
    editorState.tree.layout();
    expect(editorState.tree.findLayout("editor-menubar")?.height).toBe(30);
    expect(editorState.tree.findLayout("editor-win-min")).toBeUndefined();
    expect(editorState.tree.findLayout("editor-win-max")).toBeUndefined();
    expect(editorState.tree.findLayout("editor-win-close")).toBeUndefined();
    expect(editorState.tree.findLayout("editor-win-resize-se")).toBeUndefined();
  } finally {
    await app.dispose();
  }
});

test("real desktop GLFW PIE session keeps virtual-geometry at 13 authored entities in Edit Mode, expands to 257 in Play Mode, and restores exact Edit worldHash on Stop", async () => {
  const gamePlugin = await loadGame(resolve("examples/virtual-geometry/src/game.ts"));
  const sceneDoc = parseDocument(
    await readFile(resolve("examples/virtual-geometry/assets/scenes/main.iscene"), "utf8"),
  ) as unknown as Scene;
  const assetsPlugin = definePlugin({
    name: "icicle.files",
    register: [fileAssetSource("icicle.files", resolve("examples/virtual-geometry/assets"))],
  });
  const desktop = createDesktopHost({
    id: "pie-vg-desktop",
    width: 640,
    height: 360,
    decorated: false,
    headless: true,
    adapter: activeAdapter,
  });

  const session = createPieEditorSession({
    plugins: [assetsPlugin, gamePlugin],
    host: desktop.host,
    scene: sceneDoc,
    editor: { window: "main" },
    beforeSwitchTarget: () => desktop.flushPresent(),
  });

  const authoredCount = (w: typeof session.editApp.world) =>
    w.roots().filter((e) => w.get(e, SceneId) !== EDITOR_HUD_CAMERA_SCENE_ID).length;

  try {
    await session.start();
    await session.tick(1 / 60);
    await session.tick(1 / 60);

    // Edit Mode: Startup procedural spawner did NOT run -> exact 13 authored scene entities, worldHash frozen.
    expect(session.editApp.mode).toBe("edit");
    expect(authoredCount(session.editApp.world)).toBe(13);
    const editHash = worldHash(session.editApp.world).hash;
    await session.tick(1 / 60);
    expect(worldHash(session.editApp.world).hash).toBe(editHash);

    // Play Mode: isolated Play App runs Startup (populateCitadelSystem -> 13 + 244 = 257 entities) + OrbitCamera/Spin!
    await session.enterPlay();
    await session.tick(1 / 60);
    await session.tick(1 / 60);
    expect(session.playApp).toBeDefined();
    expect(session.playApp?.mode).toBe("play");
    if (session.playApp) {
      expect(authoredCount(session.playApp.world)).toBe(257);
    }
    expect(worldHash(session.editApp.world).hash).toBe(editHash);

    // Stop: destroys Play App, rebinds GLFW PresentationTarget cleanly, returns untouched 13-entity Edit World!
    await session.exitPlay();
    expect(session.playApp).toBeUndefined();
    expect(authoredCount(session.editApp.world)).toBe(13);
    expect(worldHash(session.editApp.world).hash).toBe(editHash);
    await session.tick(1 / 60);
    await desktop.flushPresent();
    expect(desktop.window.presentedFrames).toBeGreaterThanOrEqual(5);
  } finally {
    await desktop.flushPresent();
    await session.dispose();
    desktop.dispose();
  }
});
