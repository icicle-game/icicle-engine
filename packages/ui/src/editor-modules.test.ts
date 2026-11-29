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
import { testTokens } from "./tokens/test-tokens.ts";
import { UiTree } from "./ui-tree.ts";

const t = testTokens();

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
    let planeMoves = 0;
    const nodes = buildTransformGizmoUi({
      t,
      view,
      viewportRect: { x: 0, y: 0, width: 800, height: 600 },
      mode: "translate",
      worldPosition: [0, 0, 0],
      activeHandleId: "gizmo-axis-x",
      onAxisDelta: (axis, delta) => {
        if (axis === "x") deltaX += delta;
      },
      onPlaneDelta: (plane, da, db) => {
        if (plane === "xy" && (Math.abs(da) > 0.01 || Math.abs(db) > 0.01)) planeMoves += 1;
      },
    });
    const tree = new UiTree(
      { id: "vp", kind: "box", style: { width: 800, height: 600 }, children: [...nodes] },
      800,
      600,
    );
    tree.layout();

    // Redesigned studio Gizmo draws solid SDF cones & plane quads without circular letter pills!
    // (Camera sits straight on +Z so head-on Z axis is foreshortening-culled, leaving X/Y cones + XY plane.)
    const vecLayer = tree.findLayout("gizmo-vectors");
    const planeLayer = tree.findLayout("gizmo-planes-fill");
    expect(vecLayer?.node.vectorTriangles?.length ?? 0).toBeGreaterThanOrEqual(4);
    expect(planeLayer?.node.vectorTriangles?.length ?? 0).toBeGreaterThanOrEqual(2);
    // Active handle (`gizmo-axis-x`) renders in studio gold highlight.
    expect(vecLayer?.node.vectorTriangles?.some((t) => t.color[0] > 0.95 && t.color[1] > 0.8)).toBe(
      true,
    );
    const xHandle = tree.findLayout("gizmo-axis-x");
    expect(xHandle).toBeDefined();
    expect(xHandle?.node.text).toBeUndefined();
    const xyPlane = tree.findLayout("gizmo-plane-xy");
    expect(xyPlane).toBeDefined();

    const ctrl = new UiInteractionController("main");
    const dragId = (t: UiTree, id: string, dx: number, dy: number) => {
      const h = t.findLayout(id);
      expect(h).toBeDefined();
      if (!h) return;
      const cx = h.x + h.width / 2;
      const cy = h.y + h.height / 2;
      ctrl.dispatchEvent(t, {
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
      ctrl.dispatchEvent(t, {
        kind: "pointer",
        window: "main",
        phase: "move",
        pointerId: 1,
        x: cx + dx,
        y: cy + dy,
        button: -1,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(t, {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: cx + dx,
        y: cy + dy,
        button: 0,
        buttons: 0,
        modifiers: 0,
      });
    };

    dragId(tree, "gizmo-axis-x", 40, 0);
    expect(deltaX).toBeGreaterThan(0.2);

    dragId(tree, "gizmo-plane-xy", 30, -25);
    expect(planeMoves).toBeGreaterThanOrEqual(1);

    // Rotate mode renders 3D perspective-projected orthogonal rings with hemisphere depth cueing and drags Z ring.
    let rotZ = 0;
    const rotNodes = buildTransformGizmoUi({
      t,
      view,
      viewportRect: { x: 0, y: 0, width: 800, height: 600 },
      mode: "rotate",
      worldPosition: [0, 0, 0],
      onAxisDelta: (axis, delta) => {
        if (axis === "z") rotZ += delta;
      },
    });
    const rotTree = new UiTree(
      { id: "vp-rot", kind: "box", style: { width: 800, height: 600 }, children: [...rotNodes] },
      800,
      600,
    );
    rotTree.layout();
    expect(
      rotTree.findLayout("gizmo-vectors")?.node.vectorPaths?.length ?? 0,
    ).toBeGreaterThanOrEqual(40);
    dragId(rotTree, "gizmo-axis-z", 0, -35);
    expect(Math.abs(rotZ)).toBeGreaterThan(0.05);

    // Scale mode renders 3D shaded cubes (2+ faces visible on off-axis tip cubes) and supports center uniform scale handle.
    let uniformScale = 0;
    const scaleNodes = buildTransformGizmoUi({
      t,
      view,
      viewportRect: { x: 0, y: 0, width: 800, height: 600 },
      mode: "scale",
      worldPosition: [0, 0, 0],
      onAxisDelta: () => {},
      onUniformScale: (d) => {
        uniformScale += d;
      },
    });
    const scaleTree = new UiTree(
      {
        id: "vp-scale",
        kind: "box",
        style: { width: 800, height: 600 },
        children: [...scaleNodes],
      },
      800,
      600,
    );
    scaleTree.layout();
    expect(
      scaleTree.findLayout("gizmo-vectors")?.node.vectorTriangles?.length ?? 0,
    ).toBeGreaterThanOrEqual(10);
    dragId(scaleTree, "gizmo-axis-uniform", 35, 0);
    expect(uniformScale).toBeGreaterThan(0.1);

    // Angled 3D camera at (4, 3, 5) looking toward origin: all 3 axes & all 3 planes visible,
    // depth-sorted back-to-front, Scale single-axis drags work, and non-left clicks pass through!
    const invCamLen = 1 / Math.hypot(4, 3, 5);
    const fx = -4 * invCamLen;
    const fy = -3 * invCamLen;
    const fz = -5 * invCamLen;
    const rLen = Math.hypot(-fz, fx);
    const rx = -fz / rLen;
    const ry = 0;
    const rz = fx / rLen;
    const ux = ry * fz - rz * fy;
    const uy = rz * fx - rx * fz;
    const uz = rx * fy - ry * fx;
    const angledView: CameraView = {
      ...view,
      transform: [rx, ux, -fx, 4, ry, uy, -fy, 3, rz, uz, -fz, 5],
    };
    const planeHits: string[] = [];
    const angledMoveNodes = buildTransformGizmoUi({
      t,
      view: angledView,
      viewportRect: { x: 0, y: 0, width: 800, height: 600 },
      mode: "translate",
      worldPosition: [0, 0, 0],
      onAxisDelta: () => {},
      onPlaneDelta: (plane, da, db) => {
        if (Math.abs(da) > 0.001 || Math.abs(db) > 0.001) planeHits.push(plane);
      },
    });
    let behindRmbDown = 0;
    const angledTree = new UiTree(
      {
        id: "vp-angled",
        kind: "box",
        style: { width: 800, height: 600 },
        children: [
          {
            id: "behind-vp-surface",
            kind: "box",
            interactive: true,
            style: { position: "absolute", left: 0, top: 0, width: 800, height: 600, zIndex: 10 },
            onPointerDown: (ev) => {
              if (ev.button === 2) behindRmbDown += 1;
            },
          },
          ...angledMoveNodes,
        ],
      },
      800,
      600,
    );
    angledTree.layout();
    // All 3 axes (6 cone tris) & all 3 planes (6 plane tris) rendered; Z (closest to [4,3,5]) is drawn LAST!
    const angledTris = angledTree.findLayout("gizmo-vectors")?.node.vectorTriangles ?? [];
    expect(angledTris.length).toBe(6);
    // Last 2 triangles belong to closest axis (Z = blue channel dominant).
    const lastTri = angledTris[angledTris.length - 1];
    expect((lastTri?.color[2] ?? 0) > (lastTri?.color[0] ?? 0)).toBe(true);
    expect(angledTree.findLayout("gizmo-planes-fill")?.node.vectorTriangles?.length).toBe(6);
    dragId(angledTree, "gizmo-plane-xy", 20, -15);
    dragId(angledTree, "gizmo-plane-xz", 20, 15);
    dragId(angledTree, "gizmo-plane-yz", -20, -15);
    expect(new Set(planeHits)).toEqual(new Set(["xy", "xz", "yz"]));

    // Right-click directly on top of `gizmo-axis-x` passes through (`primaryButtonOnly`) to `behind-vp-surface`!
    const angledX = angledTree.findLayout("gizmo-axis-x");
    expect(angledX).toBeDefined();
    if (angledX) {
      ctrl.dispatchEvent(angledTree, {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: angledX.x + angledX.width / 2,
        y: angledX.y + angledX.height / 2,
        button: 2,
        buttons: 2,
        modifiers: 0,
      });
      expect(behindRmbDown).toBe(1);
    }

    // Angled Scale mode: single-axis X/Y/Z drags work cleanly!
    const scaleAxes = new Set<string>();
    const angledScaleNodes = buildTransformGizmoUi({
      t,
      view: angledView,
      viewportRect: { x: 0, y: 0, width: 800, height: 600 },
      mode: "scale",
      worldPosition: [0, 0, 0],
      onAxisDelta: (axis, delta) => {
        if (Math.abs(delta) > 0.01) scaleAxes.add(axis);
      },
    });
    const angledScaleTree = new UiTree(
      {
        id: "vp-angled-scale",
        kind: "box",
        style: { width: 800, height: 600 },
        children: [...angledScaleNodes],
      },
      800,
      600,
    );
    angledScaleTree.layout();
    dragId(angledScaleTree, "gizmo-axis-x", 30, 0);
    dragId(angledScaleTree, "gizmo-axis-y", 0, -30);
    dragId(angledScaleTree, "gizmo-axis-z", -30, 20);
    expect(scaleAxes).toEqual(new Set(["x", "y", "z"]));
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
      t,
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
      t,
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
      t,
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
