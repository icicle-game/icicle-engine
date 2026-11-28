import { main as icicleCliMain } from "@icicle-engine/cli";
import {
  createApp,
  createInspectionClient,
  definePlugin,
  type HostInput,
  type HostInputEvent,
  InspectionPlugin,
  memoryAssetSource,
  serveInspection,
  Transform,
} from "@icicle-engine/core";
import { nodeHost } from "@icicle-engine/host-node";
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
  consumeEditorSimulationTick,
  createGpuEditorPlugin,
  GpuEditorStateResource,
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
  const host = {
    ...baseHost,
    input,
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

  const app = createApp({
    plugins: [
      InspectionPlugin,
      RenderPlugins,
      EditorTestAssets,
      createGpuEditorPlugin({ window: "main" }),
    ],
    host,
    configure: { "icicle.render": { width: 960, height: 540 } },
  });

  try {
    await app.start();
    const mesh = app.assets.load("icicle.mesh:cube.mesh");
    app.world.spawn(...camera3d({ clearColor: [0.05, 0.07, 0.11, 1] }), [
      Transform,
      { translation: [0, 0, 4] },
    ]);
    const cube = app.world.spawn(
      [MeshRenderer, { mesh }],
      [Transform, { translation: [1.0, 0.5, 0.0], scale: [1, 1, 1] }],
    );

    const client = createInspectionClient(serveInspection(app));
    await app.assets.settled();
    app.step(1 / 60);
    app.step(1 / 60);
    await client.call("render.ready", {});

    const editorState = app.world.resource(GpuEditorStateResource);
    const ui = app.world.resource(UiRuntime);
    expect(editorState).toBeDefined();
    expect(ui).toBeDefined();
    if (!editorState || !ui) return;

    const tree = editorState.tree;
    tree.layout();

    const clickNode = (id: string) => {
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
      app.step(1 / 60);
      tree.layout();
    };

    // 0. Editor starts in Edit Mode (simulation frozen, camera stationary across redraws),
    //    Play starts live simulation, and stopping restores Edit Mode Transform snapshot!
    expect(editorState.playMode).toBe("edit");
    expect(consumeEditorSimulationTick(app.world)).toBe(false);
    expect(app.redraw()).toBe(true);
    expect(app.world.get(cube, Transform)?.translation[0]).toBeCloseTo(1.0, 4);

    // 1. Select the 3D cube entity inside the GPU Hierarchy TreeView.
    clickNode(`editor-hierarchy-tree-row-${cube}`);
    expect(editorState.selectedEntity).toBe(cube);
    // Verify Inspector renders real MeshRenderer + Transform Euler Rotation + Visibility + Add Component.
    expect(tree.findLayout("insp-sec-mesh")).toBeDefined();
    expect(tree.findLayout("insp-rot-x")).toBeDefined();
    expect(tree.findLayout("vp-axis-compass")).toBeDefined();

    // Real Visibility checkbox toggles ECS Visibility component on the selected MeshRenderer!
    clickNode("insp-visible");
    expect(app.world.get(cube, Visibility)?.mode).toBe("hidden");
    clickNode("insp-visible");
    expect(app.world.get(cube, Visibility)?.mode).toBe("inherited");

    // Real Add Component button opens live ECS component picker!
    clickNode("insp-btn-add-comp");
    expect(editorState.openPopover).toBe("add-component");
    expect(tree.findLayout("insp-add-comp-menu")).toBeDefined();
    clickNode("insp-btn-add-comp");
    expect(editorState.openPopover).toBeNull();

    // Scene View shading mode overlay drives RenderViews.setMode on the 3D Scene camera!
    const preViews = app.world.resource(RenderViews);
    const preView3d = preViews?.views.find((v) => v.window === "main" && v.path.id !== "icicle.ui");
    expect(preView3d).toBeDefined();
    clickNode("vp-viewmode-btn");
    expect(editorState.viewMode).not.toBe("lit");
    if (preView3d) expect(preViews?.modeOf(preView3d.id)).toBe(editorState.viewMode);
    // Cycle back to lit.
    while (editorState.viewMode !== "lit") {
      clickNode("vp-viewmode-btn");
    }
    if (preView3d) expect(preViews?.modeOf(preView3d.id)).toBe("lit");

    // Enter Play Mode -> mutate cube -> Stop Play Mode -> restores Edit Mode Transform!
    clickNode("editor-btn-play");
    expect(editorState.playMode).toBe("playing");
    expect(consumeEditorSimulationTick(app.world)).toBe(true);
    app.world.insert(cube, Transform, {
      translation: [9.5, 4.2, -3.0],
      rotation: [0, 0, 0, 1],
      scale: [1, 1, 1],
    });
    clickNode("editor-btn-play");
    expect(editorState.playMode).toBe("edit");
    expect(consumeEditorSimulationTick(app.world)).toBe(false);
    expect(app.world.get(cube, Transform)?.translation[0]).toBeCloseTo(1.0, 4);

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

    // 3. Switch Unity Bottom Dock tabs (Timeline, VFX Graph, Profiler) and Right Material tab.
    clickNode("dock-tab-bottom-group-timeline");
    clickNode("timeline-btn-key");
    expect(editorState.timeline.tracks.length).toBe(1);

    clickNode("dock-tab-bottom-group-vfx-graph");
    expect(tree.findLayout("vfx-card-vfx-spawn")).toBeDefined();

    clickNode("dock-tab-inspector-group-material");
    expect(tree.findLayout("mat-swatch")).toBeDefined();

    clickNode("dock-tab-bottom-group-profiler");
    expect(tree.findLayout("prof-frame")).toBeDefined();
    expect(tree.findLayout("prof-spark-box")).toBeDefined();

    clickNode("dock-tab-bottom-group-assets");
    expect(tree.findLayout("proj-split")).toBeDefined();

    // 3b. Open & close Ctrl+K Command Palette + toggle Maximize Scene (Zen)!
    clickNode("editor-btn-cmd");
    expect(editorState.commandPaletteOpen).toBe(true);
    expect(tree.findLayout("editor-command-palette")).toBeDefined();
    clickNode("cmd-btn-close");
    expect(editorState.commandPaletteOpen).toBe(false);

    clickNode("editor-btn-zen");
    expect(editorState.zenMode).toBe(true);
    expect(tree.findLayout("editor-hierarchy-tree")).toBeUndefined();
    clickNode("editor-btn-zen");
    expect(editorState.zenMode).toBe(false);
    expect(tree.findLayout("editor-hierarchy-tree")).toBeDefined();

    // 4. Capture Editor UI pixels before upscaling, then enable FSR2 Performance (0.5x) on the 3D Scene
    //    and prove that Editor UI panels (Hierarchy, Inspector, Project, MenuBar) remain bit-for-bit identical!
    app.redraw();
    await client.call("render.screenshot", { path: "editor-native.png" });

    clickNode("editor-btn-upscale-menu");
    expect(editorState.openPopover).toBe("upscale");
    expect(tree.findLayout("editor-upscale-popover")).toBeDefined();

    clickNode("editor-quality-performance");
    clickNode("editor-upscale-wgsl-fsr");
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

    // Close popover, render upscaled frame, and verify ZERO pixel delta across Hierarchy, Inspector, Project & MenuBar!
    clickNode("upscale-popover-close");
    expect(editorState.openPopover).toBeNull();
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
      // MenuBar, Left Hierarchy, Bottom Project, Right Inspector must be 100% pixel-identical (0 diffs)!
      expect(checkRegionIdentical(0, 0, 960, 24)).toBe(0);
      expect(checkRegionIdentical(0, 90, 150, 340)).toBe(0);
      expect(checkRegionIdentical(0, 420, 720, 515)).toBe(0);
      expect(checkRegionIdentical(760, 90, 955, 515)).toBe(0);
    }

    // Reopen popover and click unavailable XeSS -> strict red error banner, NO silent fallback!
    clickNode("editor-btn-upscale-menu");
    clickNode("editor-upscale-xess");
    expect(editorState.upscaleBackend).toBe("wgsl-fsr");
    expect(editorState.errorBanner).toContain("xess");
    expect(tree.findLayout("editor-error-banner")).toBeDefined();
    clickNode("upscale-popover-close");
    expect(editorState.openPopover).toBeNull();

    // 4b. Open Global UI Scale Popover, scale editor cleanly to 125%, click scaled button, then reset via Ctrl+0!
    clickNode("editor-btn-scale-menu");
    expect(editorState.openPopover).toBe("scale");
    expect(tree.findLayout("editor-scale-popover")).toBeDefined();
    clickNode("editor-scale-preset-125");
    expect(editorState.uiScale).toBe(1.25);
    expect(editorState.tree.scale).toBe(1.25);
    expect(editorState.width).toBe(Math.round(960 / 1.25));
    expect(editorState.height).toBe(Math.round(540 / 1.25));
    // Verify physical pointer hit-testing works accurately while scaled at 125% by closing the popover!
    clickNode("scale-popover-close");
    expect(editorState.openPopover).toBeNull();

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
    app.step(1 / 60);
    tree.layout();
    expect(editorState.uiScale).toBe(1);
    expect(editorState.width).toBe(960);

    // 4c. Toggle Light / Dark theme via top-bar button and verify clean theme switch.
    clickNode("editor-btn-theme");
    expect(editorState.theme.name).toBe("icicle-light");
    clickNode("editor-btn-theme");
    expect(editorState.theme.name).toBe("icicle-dark");

    // 5. Render final WebGPU frame of the full GPU Editor workbench and verify non-blank output.
    const shot = await client.call("render.screenshot", {});
    expect(shot.likelyBlank).toBe(false);
    expect(shot.failedPipelines).toBeUndefined();
  } finally {
    await app.dispose();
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
