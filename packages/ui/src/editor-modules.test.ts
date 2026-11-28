import type { Entity } from "@icicle-engine/core";
import type { CameraView } from "@icicle-engine/render";
import { describe, expect, test } from "vitest";
import { buildTransformGizmoUi, projectWorldPoint } from "./editor-gizmo.ts";
import { buildMaterialPanelUi, createDefaultMaterialState } from "./editor-material.ts";
import {
  buildTimelinePanelUi,
  createTimelineState,
  evaluateTimelineTrack,
  recordKeyframe,
} from "./editor-timeline.ts";
import { EditorUndoStack } from "./editor-undo.ts";
import { buildVfxGraphPanelUi, createDefaultVfxGraph } from "./editor-vfx-graph.ts";
import { UiInteractionController } from "./interaction.ts";
import { UiTree } from "./ui-tree.ts";

describe("GPU Editor core modules (Undo, Gizmo, Timeline, VFX Graph, Material)", () => {
  test("EditorUndoStack executes, coalesces continuous drags, undoes and redoes cleanly", () => {
    const stack = new EditorUndoStack();
    let value = 1;
    stack.push({
      label: "Drag X",
      mergeKey: "drag-x",
      execute: () => {
        value = 2;
      },
      undo: () => {
        value = 1;
      },
    });
    stack.push({
      label: "Drag X",
      mergeKey: "drag-x",
      execute: () => {
        value = 5;
      },
      undo: () => {
        value = 2;
      },
    });
    expect(value).toBe(5);
    expect(stack.undoCount).toBe(1);

    expect(stack.undo()).toBe(true);
    expect(value).toBe(1);
    expect(stack.canRedo).toBe(true);

    expect(stack.redo()).toBe(true);
    expect(value).toBe(5);
  });

  test("3D Transform Gizmo projects world axes through CameraView and drags X axis", () => {
    const view: CameraView = {
      id: "cam-0",
      camera: 1 as Entity,
      window: "main",
      order: 0,
      clearColor: [0, 0, 0, 1],
      layers: 0xffffffff,
      path: { id: "icicle.forwardPlus", features: [] },
      target: {} as GPUTexture,
      viewport: [0, 0, 800, 600],
      // Camera at (0, 0, 5) looking down -Z.
      transform: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 5],
      // Simple perspective projection (fovY = 90 deg, aspect = 4/3).
      projection: [0.75, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, -1, 0, 0, 0.1, 0],
    };

    const projected = projectWorldPoint(view, [0, 0, 0]);
    expect(projected.visible).toBe(true);
    expect(projected.x).toBeCloseTo(400, 1);
    expect(projected.y).toBeCloseTo(300, 1);

    let deltaX = 0;
    const nodes = buildTransformGizmoUi({
      view,
      viewportRect: { x: 0, y: 0, width: 800, height: 600 },
      mode: "translate",
      worldPosition: [0, 0, 0],
      onAxisDelta: (axis, delta) => {
        if (axis === "x") deltaX += delta;
      },
    });
    const tree = new UiTree(
      { id: "vp", kind: "box", style: { width: 800, height: 600 }, children: [...nodes] },
      800,
      600,
    );
    tree.layout();
    const xHandle = tree.findLayout("gizmo-axis-x");
    expect(xHandle).toBeDefined();

    const ctrl = new UiInteractionController("main");
    if (xHandle) {
      const cx = xHandle.x + xHandle.width / 2;
      const cy = xHandle.y + xHandle.height / 2;
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: cx,
        y: cy,
        button: 0,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "move",
        pointerId: 1,
        x: cx + 40,
        y: cy,
        button: -1,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: cx + 40,
        y: cy,
        button: 0,
        buttons: 0,
        modifiers: 0,
      });
    }
    expect(deltaX).toBeGreaterThan(0.2);
  });

  test("Timeline records and interpolates keyframes; VFX Graph and Material panels mutate live state", () => {
    const tl = createTimelineState(4.0);
    const e = 7 as Entity;
    recordKeyframe(tl, e, 0.0, [0, 0, 0], [1, 1, 1]);
    recordKeyframe(tl, e, 2.0, [4, 2, -2], [2, 2, 2]);
    const track = tl.tracks[0];
    expect(track).toBeDefined();
    const mid = track ? evaluateTimelineTrack(track, 1.0) : undefined;
    expect(mid?.translation).toEqual([2, 1, -1]);
    expect(mid?.scale).toEqual([1.5, 1.5, 1.5]);

    const tlNodes = buildTimelinePanelUi({
      state: tl,
      rect: { x: 0, y: 0, width: 640, height: 140 },
      canRecordKey: true,
      onScrub: (t) => {
        tl.time = t;
      },
      onTogglePlay: () => {
        tl.playing = !tl.playing;
      },
      onStop: () => {
        tl.playing = false;
        tl.time = 0;
      },
      onRecordKey: () => {},
    });
    expect(tlNodes.length).toBeGreaterThanOrEqual(3);

    // VFX Graph drag node + edit param.
    const vfx = createDefaultVfxGraph();
    const vfxNodes = buildVfxGraphPanelUi({
      state: vfx,
      rect: { x: 0, y: 0, width: 820, height: 180 },
      onMutate: () => {},
    });
    const vfxTree = new UiTree(
      { id: "vfx-root", kind: "box", style: { width: 820, height: 180 }, children: [...vfxNodes] },
      820,
      180,
    );
    vfxTree.layout();
    const spawnCard = vfxTree.findLayout("vfx-card-vfx-spawn");
    expect(spawnCard).toBeDefined();
    const ctrl = new UiInteractionController("main");
    if (spawnCard) {
      ctrl.dispatchEvent(vfxTree, {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: spawnCard.x + 10,
        y: spawnCard.y + 8,
        button: 0,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(vfxTree, {
        kind: "pointer",
        window: "main",
        phase: "move",
        pointerId: 1,
        x: spawnCard.x + 40,
        y: spawnCard.y + 24,
        button: -1,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(vfxTree, {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: spawnCard.x + 40,
        y: spawnCard.y + 24,
        button: 0,
        buttons: 0,
        modifiers: 0,
      });
    }
    expect(vfx.nodes[0]?.x).toBeGreaterThan(30);

    // Material panel shading model switch.
    const mat = createDefaultMaterialState();
    const matNodes = buildMaterialPanelUi({
      state: mat,
      rect: { x: 0, y: 0, width: 520, height: 160 },
      onChange: () => {},
    });
    const matTree = new UiTree(
      { id: "mat-root", kind: "box", style: { width: 520, height: 160 }, children: [...matNodes] },
      520,
      160,
    );
    matTree.layout();
    const toonBtn = matTree.findLayout("mat-model-icicle.toon@1");
    expect(toonBtn).toBeDefined();
    if (toonBtn) {
      ctrl.dispatchEvent(matTree, {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: toonBtn.x + 6,
        y: toonBtn.y + 6,
        button: 0,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(matTree, {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: toonBtn.x + 6,
        y: toonBtn.y + 6,
        button: 0,
        buttons: 0,
        modifiers: 0,
      });
    }
    expect(mat.shadingModel).toBe("icicle.toon@1");
  });
});
