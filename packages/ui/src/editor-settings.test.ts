import { describe, expect, test } from "vitest";
import {
  BUILTIN_THEMES,
  buildSettingsModalUi,
  type EditorSettingsCategory,
  initialEditorTokens,
  UiInteractionController,
  UiTree,
} from "./index.ts";

const t = initialEditorTokens({});

describe("Editor Settings modal", () => {
  test("renders categorized studio settings across Appearance, Rendering, Scene View, and Shortcuts", () => {
    const actions: string[] = [];
    const buildFor = (
      category: EditorSettingsCategory,
      overrides?: Partial<Parameters<typeof buildSettingsModalUi>[0]>,
    ) => {
      const node = buildSettingsModalUi({
        category,
        viewportWidth: 1280,
        viewportHeight: 720,
        physicalWidth: 1280,
        physicalHeight: 720,
        themeId: "glacier",
        t,
        uiScale: 1.0,
        tooltipDelayMs: 220,
        upscaleBackend: "none",
        upscaleQuality: "quality",
        upscaleSharpness: 0.25,
        upscaleResolutionLabel: "3D 900×520",
        viewMode: "lit",
        showGizmos: true,
        showFps: true,
        focusGameOnPlay: false,
        sceneCameraSpeed: 1.0,
        sceneCameraPosition: [0, 3.2, 5.5],
        onSelectCategory: (c) => actions.push(`cat:${c}`),
        onClose: () => actions.push("close"),
        onSetTheme: (t) => actions.push(`theme:${t}`),
        onSetUiScale: (s) => actions.push(`scale:${s}`),
        onSetTooltipDelay: (ms) => actions.push(`tip:${ms}`),
        onResetLayout: () => actions.push("reset-layout"),
        onSetUpscaler: (b, q) => actions.push(`upscale:${b}:${q}`),
        onSetSharpness: (v) => actions.push(`sharp:${v.toFixed(2)}`),
        onSetViewMode: (m) => actions.push(`mode:${m}`),
        onToggleGizmos: (v) => actions.push(`gizmos:${v}`),
        onToggleShowFps: (v) => actions.push(`fps:${v}`),
        onToggleFocusGameOnPlay: (v) => actions.push(`focus-game:${v}`),
        onSetSceneCameraSpeed: (v) => actions.push(`speed:${v.toFixed(2)}`),
        onResetSceneCamera: () => actions.push("reset-cam"),
        ...overrides,
      });
      const w = overrides?.viewportWidth ?? 1280;
      const h = overrides?.viewportHeight ?? 720;
      const tree = new UiTree(
        {
          id: "root",
          kind: "box",
          style: { position: "relative", width: w, height: h },
          children: [node],
        },
        w,
        h,
      );
      tree.layout();
      return tree;
    };

    const click = (tree: UiTree, id: string) => {
      const laid = tree.findLayout(id);
      expect(laid).toBeDefined();
      if (!laid) return;
      const ctrl = new UiInteractionController("main");
      const cx = laid.x + laid.width / 2;
      const cy = laid.y + laid.height / 2;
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
        phase: "up",
        pointerId: 1,
        x: cx,
        y: cy,
        button: 0,
        buttons: 0,
        modifiers: 0,
      });
    };

    const appearanceTree = buildFor("appearance");
    expect(appearanceTree.findLayout("editor-settings-modal")).toBeDefined();
    for (const theme of BUILTIN_THEMES) {
      expect(appearanceTree.findLayout(`editor-settings-theme-${theme.id}`)?.node.text).toBe(
        theme.name,
      );
    }
    click(appearanceTree, "editor-settings-theme-glacier-light");
    click(appearanceTree, "editor-settings-scale-125");
    click(appearanceTree, "editor-settings-tip-0");
    click(appearanceTree, "editor-settings-reset-layout");

    const renderingTree = buildFor("rendering", {
      upscaleBackend: "auto",
      resolvedUpscalerBackend: "wgsl-fsr",
    });
    // `auto` resolves active highlight onto the resolved backend row (`wgsl-fsr`).
    const fsr2Row = renderingTree.findLayout("editor-upscale-wgsl-fsr");
    expect(fsr2Row?.node.style?.backgroundColor).not.toEqual([0, 0, 0, 0]);
    click(renderingTree, "editor-upscale-wgsl-fsr");
    click(renderingTree, "editor-settings-viewmode-wireframe");

    const sceneTree = buildFor("scene");
    click(sceneTree, "editor-settings-gizmos");
    click(sceneTree, "editor-settings-show-fps");
    click(sceneTree, "editor-settings-focus-game");
    click(sceneTree, "editor-settings-reset-cam");

    const shortcutsTree = buildFor("shortcuts");
    const shortcutList = shortcutsTree.findLayout("editor-settings-shortcuts-list");
    expect(shortcutList).toBeDefined();
    const shortcutKeys =
      shortcutList?.node.children?.map((row) => row.children?.[1]?.text ?? "") ?? [];
    expect(shortcutKeys).toContain("Ctrl+Shift+H");
    click(shortcutsTree, "editor-settings-close");

    expect(actions).toEqual([
      "theme:glacier-light",
      "scale:1.25",
      "tip:0",
      "reset-layout",
      "upscale:wgsl-fsr:quality",
      "mode:wireframe",
      "gizmos:false",
      "fps:false",
      "focus-game:true",
      "reset-cam",
      "close",
    ]);

    // Tight high-UI-scale logical viewport (e.g. 960x540 @ 175% -> 549x309): modal stays clamped inside bounds!
    const compactTree = buildFor("rendering", { viewportWidth: 549, viewportHeight: 309 });
    const compactModal = compactTree.findLayout("editor-settings-modal");
    expect(compactModal).toBeDefined();
    if (compactModal) {
      expect(compactModal.y).toBeGreaterThanOrEqual(12);
      expect(compactModal.y + compactModal.height).toBeLessThanOrEqual(309);
    }
  });

  test("backdrop click closes modal, interior click keeps modal open, and wheel events do not bleed through", () => {
    let closed = 0;
    let behindWheelHits = 0;
    const modal = buildSettingsModalUi({
      category: "appearance",
      viewportWidth: 1000,
      viewportHeight: 600,
      physicalWidth: 1000,
      physicalHeight: 600,
      themeId: "glacier",
      t,
      uiScale: 1.0,
      tooltipDelayMs: 220,
      upscaleBackend: "none",
      upscaleQuality: "quality",
      upscaleSharpness: 0.25,
      upscaleResolutionLabel: "3D 800×480",
      viewMode: "lit",
      showGizmos: true,
      showFps: true,
      focusGameOnPlay: false,
      sceneCameraSpeed: 1.0,
      sceneCameraPosition: [0, 3.2, 5.5],
      onSelectCategory: () => {},
      onClose: () => {
        closed += 1;
      },
      onSetTheme: () => {},
      onSetUiScale: () => {},
      onSetTooltipDelay: () => {},
      onResetLayout: () => {},
      onSetUpscaler: () => {},
      onSetSharpness: () => {},
      onSetViewMode: () => {},
      onToggleGizmos: () => {},
      onToggleShowFps: () => {},
      onToggleFocusGameOnPlay: () => {},
      onSetSceneCameraSpeed: () => {},
      onResetSceneCamera: () => {},
    });

    const tree = new UiTree(
      {
        id: "root",
        kind: "box",
        style: { position: "relative", width: 1000, height: 600 },
        children: [
          {
            id: "behind-camera-surface",
            kind: "box",
            interactive: true,
            style: { position: "absolute", left: 0, top: 0, width: 1000, height: 600, zIndex: 10 },
            onWheel: () => {
              behindWheelHits += 1;
            },
          },
          modal,
        ],
      },
      1000,
      600,
    );
    tree.layout();
    const ctrl = new UiInteractionController("main");

    // 1. Wheel over modal backdrop AND inside modal must NOT reach behind-camera-surface!
    ctrl.dispatchEvent(tree, {
      kind: "wheel",
      window: "main",
      x: 20,
      y: 20,
      dx: 0,
      dy: -3,
      modifiers: 0,
    });
    ctrl.dispatchEvent(tree, {
      kind: "wheel",
      window: "main",
      x: 500,
      y: 300,
      dx: 0,
      dy: -3,
      modifiers: 0,
    });
    expect(behindWheelHits).toBe(0);

    // 2. Clicking blank space inside the modal does NOT close it.
    const modalRect = tree.findLayout("editor-settings-modal");
    expect(modalRect).toBeDefined();
    if (modalRect) {
      const ix = modalRect.x + modalRect.width - 20;
      const iy = modalRect.y + modalRect.height - 20;
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "down",
        pointerId: 1,
        x: ix,
        y: iy,
        button: 0,
        buttons: 1,
        modifiers: 0,
      });
      ctrl.dispatchEvent(tree, {
        kind: "pointer",
        window: "main",
        phase: "up",
        pointerId: 1,
        x: ix,
        y: iy,
        button: 0,
        buttons: 0,
        modifiers: 0,
      });
      expect(closed).toBe(0);
    }

    // 3. Clicking the dimmed backdrop outside the modal closes it cleanly.
    ctrl.dispatchEvent(tree, {
      kind: "pointer",
      window: "main",
      phase: "down",
      pointerId: 1,
      x: 10,
      y: 10,
      button: 0,
      buttons: 1,
      modifiers: 0,
    });
    ctrl.dispatchEvent(tree, {
      kind: "pointer",
      window: "main",
      phase: "up",
      pointerId: 1,
      x: 10,
      y: 10,
      button: 0,
      buttons: 0,
      modifiers: 0,
    });
    expect(closed).toBe(1);
  });
});
