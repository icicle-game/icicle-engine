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
} from "@icicle-engine/render";
import { createGpuEditorPlugin, GpuEditorStateResource, UiRuntime } from "@icicle-engine/ui";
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
  const baseHost = nodeHost({ adapter: activeAdapter });
  const host = { ...baseHost, input };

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
      const cx = laid.x + laid.width / 2;
      const cy = laid.y + laid.height / 2;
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

    // 1. Select the 3D cube entity inside the GPU Hierarchy TreeView.
    clickNode(`editor-hierarchy-tree-row-${cube}`);
    expect(editorState.selectedEntity).toBe(cube);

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

    // 3. Switch Bottom Dock tabs: Timeline (+Keyframe), VFX Graph, Profiler, and Right Dock Material tab.
    clickNode("dock-tab-bottom-dock-timeline");
    clickNode("timeline-btn-key");
    expect(editorState.timeline.tracks.length).toBe(1);

    clickNode("dock-tab-bottom-dock-vfx-graph");
    expect(tree.findLayout("vfx-card-vfx-spawn")).toBeDefined();

    clickNode("dock-tab-right-dock-material");
    expect(tree.findLayout("mat-swatch")).toBeDefined();

    clickNode("dock-tab-bottom-dock-profiler");
    expect(tree.findLayout("prof-frame")).toBeDefined();

    // 4. Enable FSR2 via toolbar, then click unavailable XeSS -> strict red error banner, NO silent fallback!
    clickNode("editor-upscale-wgsl-fsr");
    expect(editorState.upscaleBackend).toBe("wgsl-fsr");
    expect(editorState.errorBanner).toBeUndefined();

    clickNode("editor-upscale-xess");
    expect(editorState.upscaleBackend).toBe("wgsl-fsr");
    expect(editorState.errorBanner).toContain("xess");
    expect(tree.findLayout("editor-error-banner")).toBeDefined();

    // 4b. Toggle Light / Dark theme via top-bar button and verify clean theme switch.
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
