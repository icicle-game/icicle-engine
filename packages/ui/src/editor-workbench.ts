import {
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entity,
  type Nullable,
  type ObjectResource,
  type Optional,
  type Plugin,
  Time,
  Transform,
  Update,
  type UpscaleQuality,
  type UpscalerKind,
  type World,
  world,
} from "@icicle-engine/core";
import { Camera, MeshRenderer, RenderViews, type ViewMode, viewModes } from "@icicle-engine/render";
import type { DockNode } from "./dock.ts";
import { buildTransformGizmoUi, type GizmoAxis, type GizmoMode } from "./editor-gizmo.ts";
import {
  buildMaterialPanelUi,
  createDefaultMaterialState,
  type EditorMaterialState,
} from "./editor-material.ts";
import {
  buildTimelinePanelUi,
  createTimelineState,
  evaluateTimelineTrack,
  recordKeyframe,
  type TimelineState,
} from "./editor-timeline.ts";
import { EditorUndoStack } from "./editor-undo.ts";
import {
  buildVfxGraphPanelUi,
  createDefaultVfxGraph,
  type VfxGraphState,
} from "./editor-vfx-graph.ts";
import { buildIcon, type EditorIconName } from "./icons.ts";
import type { LayoutRect } from "./layout.ts";
import { darkEditorTheme, lightEditorTheme, type UiTheme } from "./theme.ts";
import { UiPlugin, UiRuntime, uiHudCamera } from "./ui-plugin.ts";
import { type UiColor, type UiNode, UiTree } from "./ui-tree.ts";
import {
  buildCheckbox,
  buildCollapsibleSection,
  buildProfilerBar,
  buildScrollView,
  buildTreeView,
  buildVec3Field,
  type TreeItemSpec,
} from "./widgets.ts";

/** View Modes offered by the self-hosted GPU Editor, matching `@icicle-engine/render`. */
export const editorViewModes: readonly ViewMode[] = viewModes;

export type EditorWorkspaceMode = "scene" | "lookdev" | "vfx" | "anim";
export type EditorDrawerTab = "assets" | "timeline" | "vfx-graph" | "profiler" | "console";
export type EditorRightTab = "inspector" | "material";
export type EditorEntityTypeFilter = "all" | "camera" | "mesh";

export interface GpuEditorOptions {
  /** Window id hosting the GPU Editor; defaults to `"main"`. */
  readonly window?: Optional<string>;
  /** Initial color theme; defaults to `"dark"`. */
  readonly theme?: Optional<"dark" | "light">;
  /** Initial global UI scale factor (`0.75` .. `1.75`); defaults to `1.0`. */
  readonly uiScale?: Optional<number>;
  /** Optional list of project asset labels shown in the Content Drawer grid. */
  readonly assetLabels?: Optional<readonly string[]>;
  /** Optional custom spawn callback for the "+ Spawn" Outliner button. */
  readonly onSpawnEntity?: Optional<(world: World) => Entity>;
}

export interface GpuEditorState {
  dock: DockNode;
  theme: UiTheme;
  workspace: EditorWorkspaceMode;
  rightTab: EditorRightTab;
  activeDrawer: Nullable<EditorDrawerTab>;
  openPopover: Nullable<"upscale" | "scale">;
  uiScale: number;
  physicalWidth: number;
  physicalHeight: number;
  leftCollapsed: boolean;
  rightCollapsed: boolean;
  zenMode: boolean;
  commandPaletteOpen: boolean;
  entityTypeFilter: EditorEntityTypeFilter;
  openMenuId: Nullable<string>;
  selectedEntity: Nullable<Entity>;
  hierarchyFilter: string;
  gizmoMode: GizmoMode;
  undo: EditorUndoStack;
  timeline: TimelineState;
  vfxGraph: VfxGraphState;
  material: EditorMaterialState;
  hierarchyScrollY: number;
  inspectorScrollY: number;
  bottomScrollY: number;
  transformExpanded: boolean;
  upscaleExpanded: boolean;
  playing: boolean;
  viewMode: ViewMode;
  upscaleBackend: "none" | "auto" | UpscalerKind;
  upscaleQuality: UpscaleQuality;
  errorBanner: Optional<string>;
  logs: string[];
  frameHistoryMs: number[];
  viewportRect: LayoutRect;
  width: number;
  height: number;
  tree: UiTree;
  dirty: boolean;
  frameCount: number;
  lastDtMs: number;
}

export const GpuEditorStateResource: ObjectResource<GpuEditorState> =
  defineObjectResource<GpuEditorState>("icicle.GpuEditorState", { state: false });

/** Preserved dock tree factory for custom docked extensions. */
export function createDefaultEditorDock(): DockNode {
  return {
    kind: "tabs",
    id: "viewport-dock",
    transparentBody: true,
    tabs: [{ id: "viewport", title: "3D 视口" }],
    activeTabId: "viewport",
  };
}

function collectEntityTreeItems(
  w: World,
  theme: UiTheme,
  filterText: string,
  typeFilter: EditorEntityTypeFilter,
): readonly TreeItemSpec[] {
  const items: TreeItemSpec[] = [];
  const needle = filterText.trim().toLowerCase();
  const visit = (entity: Entity, depth: number) => {
    const isCam = w.get(entity, Camera) !== undefined;
    const isMesh = w.get(entity, MeshRenderer) !== undefined;
    const matchesType =
      typeFilter === "all" ||
      (typeFilter === "camera" && isCam) ||
      (typeFilter === "mesh" && isMesh);
    const icon: EditorIconName = isCam ? "camera" : isMesh ? "mesh" : "node";
    const iconColor = isCam ? theme.entityCam : isMesh ? theme.entityMesh : theme.entityNode;
    const badge = isCam ? "Cam" : isMesh ? "Mesh" : "Node";
    const label = isCam ? `Camera #${entity}` : isMesh ? `Mesh #${entity}` : `Entity #${entity}`;
    const kids = w.children(entity);
    const matchesSearch =
      needle.length === 0 ||
      label.toLowerCase().includes(needle) ||
      badge.toLowerCase().includes(needle) ||
      String(entity).includes(needle);
    if (matchesType && matchesSearch) {
      items.push({
        id: String(entity),
        label,
        depth: needle.length > 0 || typeFilter !== "all" ? 0 : depth,
        hasChildren: kids.length > 0 && needle.length === 0 && typeFilter === "all",
        expanded: true,
        badge,
        icon,
        iconColor,
      });
    }
    for (const child of kids) {
      visit(child, depth + 1);
    }
  };
  for (const root of w.roots()) {
    visit(root, 0);
  }
  return items;
}

function wrapToastMessage(text: string, maxCols = 48): string {
  const words = text.split(/\s+/);
  const out: string[] = [];
  let cur = "";
  for (const word of words) {
    if (cur.length === 0) {
      cur = word;
    } else if (cur.length + 1 + word.length <= maxCols) {
      cur += ` ${word}`;
    } else {
      out.push(cur);
      cur = word;
    }
  }
  if (cur.length > 0) out.push(cur);
  return out.slice(0, 3).join("\n");
}

function glassSurfaceStyle(
  theme: UiTheme,
  radius: number,
  shadowBlur = 20,
): {
  readonly backgroundColor: UiColor;
  readonly backdropBlur: number;
  readonly borderColor: UiColor;
  readonly borderWidth: number;
  readonly borderRadius: number;
  readonly shadowBlur: number;
  readonly shadowOffsetY: number;
  readonly shadowColor: UiColor;
  readonly topHighlight: number;
} {
  return {
    backgroundColor: theme.glassBg,
    backdropBlur: 1,
    borderColor: theme.glassBorder,
    borderWidth: 1,
    borderRadius: radius,
    shadowBlur,
    shadowOffsetY: Math.round(shadowBlur * 0.25),
    shadowColor: theme.shadowColor,
    topHighlight: 0.07,
  };
}

/**
 * Next-generation Floating Frosted-Glass Studio GPU Editor built on `@icicle-engine/ui`:
 * - 100% edge-to-edge full-bleed 3D canvas with real-time WebGPU Gaussian frosted glass islands
 * - 3 detached floating top glass capsules (Brand & Workspace Modes | Center Gizmo/Play | Render & Upscaler)
 * - Collapsible floating Left Outliner (live search + type filter chips + inset-pill zero-drift TreeView)
 * - Collapsible floating Right Inspector & Material LookDev island (live 3D analytical lit sphere)
 * - Floating macOS/UE5-style Bottom Dock pill with on-demand Slide-Up Frosted-Glass Drawers
 * - Centered `Ctrl+K` Command Palette & `F11` Zen Focus Mode
 */
export function createGpuEditorPlugin(options: GpuEditorOptions = {}): Plugin {
  const windowId = options.window ?? "main";
  const assetLabels = options.assetLabels ?? [
    "scenes/main.iscene",
    "models/citadel.glb",
    "materials/pbr_hero.imaterial",
    "vfx/campfire.ivfx",
    "vfx/explosion.ivfx",
    "vfx/magic_portal.ivfx",
    "vfx/weather_snow.ivfx",
    "vfx/lightning_arc.ivfx",
  ];

  const applyTimelineToWorld = (w: World, state: GpuEditorState): void => {
    for (const track of state.timeline.tracks) {
      if (!w.alive(track.entity)) continue;
      const cur = w.get(track.entity, Transform);
      if (!cur) continue;
      const evaled = evaluateTimelineTrack(track, state.timeline.time);
      if (!evaled) continue;
      w.insert(track.entity, Transform, {
        ...cur,
        translation: [evaled.translation[0], evaled.translation[1], evaled.translation[2]],
        scale: [evaled.scale[0], evaled.scale[1], evaled.scale[2]],
      });
    }
  };

  const rebuildEditorUi = (w: World, state: GpuEditorState): void => {
    const theme = state.theme;
    const views = w.resource(RenderViews);
    const compact = state.width < 1100;
    const margin = compact ? 8 : 12;
    const leftW = compact ? 206 : 248;
    const rightW = compact ? 236 : 292;
    const topBarY = margin;
    const topBarH = 38;
    const sideTop = topBarY + topBarH + 10;
    const bottomDockH = 40;
    const sideBottom = margin + bottomDockH + 10;
    const sideH = Math.max(160, state.height - sideTop - sideBottom);

    state.viewportRect = { x: 0, y: 0, width: state.width, height: state.height };

    const logMsg = (msg: string) => {
      state.logs.push(msg);
      if (state.logs.length > 60) state.logs.shift();
      state.dirty = true;
    };

    const mutateTransformUndoable = (
      entity: Entity,
      label: string,
      mergeKey: string,
      nextFields: Partial<{
        readonly translation: [number, number, number];
        readonly rotation: [number, number, number, number];
        readonly scale: [number, number, number];
      }>,
    ) => {
      const prev = w.get(entity, Transform);
      if (!prev) return;
      const prevCopy = {
        translation: [...prev.translation] as [number, number, number],
        rotation: [...prev.rotation] as [number, number, number, number],
        scale: [...prev.scale] as [number, number, number],
      };
      const nextCopy = {
        translation: nextFields.translation ?? prevCopy.translation,
        rotation: nextFields.rotation ?? prevCopy.rotation,
        scale: nextFields.scale ?? prevCopy.scale,
      };
      state.undo.push({
        label,
        mergeKey,
        execute: () => {
          if (w.alive(entity)) w.insert(entity, Transform, nextCopy);
          state.dirty = true;
        },
        undo: () => {
          if (w.alive(entity)) w.insert(entity, Transform, prevCopy);
          state.dirty = true;
        },
      });
    };

    const setUiScale = (nextScale: number) => {
      const clamped = Math.round(Math.max(0.75, Math.min(1.75, nextScale)) * 100) / 100;
      if (clamped === state.uiScale) return;
      state.uiScale = clamped;
      state.width = Math.max(320, Math.round(state.physicalWidth / clamped));
      state.height = Math.max(200, Math.round(state.physicalHeight / clamped));
      state.tree.setScale(clamped);
      state.tree.setViewport(state.width, state.height);
      logMsg(`[UI] 编辑器界面缩放: ${Math.round(clamped * 100)}% (矢量原生渲染)`);
      state.dirty = true;
    };

    const applyUpscaling = (backend: "none" | "auto" | UpscalerKind, quality: UpscaleQuality) => {
      if (!views) return;
      try {
        if (backend === "none") {
          views.setUpscaling(windowId, { enabled: false });
        } else {
          views.setUpscaling(windowId, { enabled: true, backend, quality, sharpness: 0.25 });
        }
        state.upscaleBackend = backend;
        state.upscaleQuality = quality;
        state.errorBanner = undefined;
        logMsg(`[Upscale] 已切换至 ${backend} (${quality})`);
      } catch (e) {
        const msg = e instanceof Error ? e.message : String(e);
        state.errorBanner = msg;
        logMsg(`[Error] ${msg}`);
      }
      state.dirty = true;
    };

    const spawnNewEntity = () => {
      let spawned: Optional<Entity>;
      state.undo.push({
        label: "新建实体",
        execute: () => {
          spawned = options.onSpawnEntity
            ? options.onSpawnEntity(w)
            : w.spawn([Transform, { translation: [0, 0.5, 0], scale: [1, 1, 1] }]);
          state.selectedEntity = spawned;
          logMsg(`[Scene] 已创建实体 #${spawned}`);
        },
        undo: () => {
          if (spawned !== undefined && w.alive(spawned)) {
            w.despawn(spawned);
            if (state.selectedEntity === spawned) state.selectedEntity = null;
          }
          state.dirty = true;
        },
      });
    };

    const deleteSelectedEntity = () => {
      if (state.selectedEntity === null) return;
      const target = state.selectedEntity;
      if (w.alive(target)) {
        w.despawn(target);
        logMsg(`[Scene] 已删除实体 #${target}`);
      }
      state.selectedEntity = null;
      state.dirty = true;
    };

    const switchWorkspace = (mode: EditorWorkspaceMode) => {
      state.workspace = mode;
      state.zenMode = false;
      if (mode === "scene") {
        state.rightTab = "inspector";
        state.activeDrawer = null;
        state.leftCollapsed = false;
        state.rightCollapsed = false;
      } else if (mode === "lookdev") {
        state.rightTab = "material";
        state.rightCollapsed = false;
        state.activeDrawer = null;
      } else if (mode === "vfx") {
        state.activeDrawer = "vfx-graph";
      } else if (mode === "anim") {
        state.activeDrawer = "timeline";
      }
      state.dirty = true;
    };

    const entityItems = collectEntityTreeItems(
      w,
      theme,
      state.hierarchyFilter,
      state.entityTypeFilter,
    );
    const totalEntities = w.roots().length;
    const fps = state.lastDtMs > 0.1 ? Math.round(1000 / state.lastDtMs) : 60;

    // ─── 1. Full-Bleed 3D Transform Gizmo directly over the 100% 3D Canvas ───
    const main3d = views?.views.find((v) => v.window === windowId && v.path.id !== "icicle.ui");
    const gizmoNodes: UiNode[] = [];
    if (main3d && state.selectedEntity !== null && w.alive(state.selectedEntity)) {
      const selEntity = state.selectedEntity;
      const selTx = w.get(selEntity, Transform);
      if (selTx) {
        gizmoNodes.push(
          ...buildTransformGizmoUi({
            view: main3d,
            viewportRect: state.viewportRect,
            mode: state.gizmoMode,
            worldPosition: selTx.translation,
            uiScale: state.uiScale,
            theme,
            onAxisDelta: (axis: GizmoAxis, delta: number) => {
              const cur = w.get(selEntity, Transform);
              if (!cur) return;
              const idx = axis === "x" ? 0 : axis === "y" ? 1 : 2;
              if (state.gizmoMode === "translate") {
                const next: [number, number, number] = [...cur.translation];
                next[idx] += delta;
                mutateTransformUndoable(
                  selEntity,
                  `移动 ${axis.toUpperCase()}`,
                  `gizmo-move-${selEntity}-${axis}`,
                  {
                    translation: next,
                  },
                );
              } else if (state.gizmoMode === "scale") {
                const next: [number, number, number] = [...cur.scale];
                next[idx] = Math.max(0.05, next[idx] + delta);
                mutateTransformUndoable(
                  selEntity,
                  `缩放 ${axis.toUpperCase()}`,
                  `gizmo-scale-${selEntity}-${axis}`,
                  {
                    scale: next,
                  },
                );
              } else {
                const half = delta * 0.5;
                const [x, y, z, qw] = cur.rotation;
                const s = Math.sin(half);
                const c = Math.cos(half);
                const rot: [number, number, number, number] =
                  axis === "y"
                    ? [c * x + s * z, c * y + s * qw, c * z - s * x, c * qw - s * y]
                    : axis === "x"
                      ? [c * x + s * qw, c * y + s * z, c * z - s * y, c * qw - s * x]
                      : [c * x - s * y, c * y + s * x, c * z + s * qw, c * qw - s * z];
                mutateTransformUndoable(
                  selEntity,
                  `旋转 ${axis.toUpperCase()}`,
                  `gizmo-rot-${selEntity}-${axis}`,
                  {
                    rotation: rot,
                  },
                );
              }
            },
          }),
        );
      }
    }

    // ─── 2. Detached 3-Capsule Floating Frosted-Glass Top Bar ───
    const workspaces: readonly { readonly id: EditorWorkspaceMode; readonly label: string }[] = [
      { id: "scene", label: "场景" },
      { id: "lookdev", label: "材质" },
      { id: "vfx", label: "特效" },
      { id: "anim", label: "动画" },
    ];
    const gizmoTools: readonly {
      readonly id: GizmoMode;
      readonly icon: EditorIconName;
      readonly key: string;
    }[] = [
      { id: "translate", icon: "move", key: "W" },
      { id: "rotate", icon: "rotate", key: "E" },
      { id: "scale", icon: "scale", key: "R" },
    ];
    const upscalerChoices: readonly {
      readonly id: "none" | "wgsl-fsr1" | "wgsl-fsr" | "fsr3" | "xess";
      readonly title: string;
      readonly shortLabel: string;
      readonly tag: string;
    }[] = [
      { id: "none", title: "原生渲染", shortLabel: "原生", tag: "100%" },
      { id: "wgsl-fsr1", title: "WGSL FSR 1", shortLabel: "FSR1", tag: "空间" },
      { id: "wgsl-fsr", title: "WGSL FSR 2", shortLabel: "FSR2", tag: "时域" },
      { id: "fsr3", title: "AMD FSR 3", shortLabel: "FSR3", tag: "原生" },
      { id: "xess", title: "Intel XeSS", shortLabel: "XeSS", tag: "AI" },
    ];
    const qualityChoices: readonly { readonly id: UpscaleQuality; readonly label: string }[] = [
      { id: "ultraQuality", label: "极致" },
      { id: "quality", label: "质量" },
      { id: "balanced", label: "平衡" },
      { id: "performance", label: "性能" },
    ];
    const activeUpscalerMeta =
      upscalerChoices.find((u) => u.id === state.upscaleBackend) ??
      (upscalerChoices[0] as (typeof upscalerChoices)[number]);
    const activeQualityMeta =
      qualityChoices.find((q) => q.id === state.upscaleQuality) ??
      (qualityChoices[1] as (typeof qualityChoices)[number]);
    const upscaleTriggerText =
      state.upscaleBackend === "none"
        ? "超分 · 原生"
        : `${activeUpscalerMeta.shortLabel} · ${activeQualityMeta.label}`;
    const uiScalePct = Math.round(state.uiScale * 100);

    const topLeftCapsule: UiNode = {
      id: "top-capsule-brand",
      kind: "box",
      style: {
        ...glassSurfaceStyle(theme, 11, 18),
        height: topBarH,
        padding: [0, 8, 0, 10],
        gap: 6,
        flexDirection: "row",
        alignItems: "center",
      },
      children: [
        buildIcon("editor-brand-ic", "brand", theme.accent, 15),
        {
          id: "editor-brand-lbl",
          kind: "text",
          text: "Icicle",
          style: { fontSize: theme.fontSizeMd, fontWeight: "bold", color: theme.textPrimary },
        },
        {
          id: "top-left-sep",
          kind: "box",
          style: { width: 1, height: 16, backgroundColor: theme.borderSubtle, margin: [0, 2] },
        },
        ...workspaces.map((ws): UiNode => {
          const active = state.workspace === ws.id;
          return {
            id: `ws-mode-${ws.id}`,
            kind: "button",
            text: ws.label,
            style: {
              height: 24,
              padding: [0, compact ? 7 : 9],
              borderRadius: 6,
              backgroundColor: active ? theme.accentMuted : [0, 0, 0, 0],
              hoverBackgroundColor: active ? theme.accentMuted : theme.bgHover,
              color: active ? theme.accentHover : theme.textSecondary,
              fontSize: theme.fontSizeSm - 1,
              fontWeight: active ? "semibold" : "normal",
            },
            onClick: () => switchWorkspace(ws.id),
          };
        }),
        {
          id: "editor-btn-cmd",
          kind: "button",
          style: {
            height: 24,
            padding: [0, 7],
            gap: 4,
            flexDirection: "row",
            alignItems: "center",
            borderRadius: 6,
            backgroundColor: theme.bgInput,
            hoverBackgroundColor: theme.bgHover,
            borderColor: theme.borderSubtle,
            borderWidth: 1,
          },
          children: [
            buildIcon("editor-ic-cmd", "command", theme.textMuted, 11),
            {
              id: "editor-lbl-cmd",
              kind: "text",
              text: "K",
              style: { fontSize: theme.fontSizeXs, fontFamily: "mono", color: theme.textMuted },
            },
          ],
          onClick: () => {
            state.commandPaletteOpen = !state.commandPaletteOpen;
            state.dirty = true;
          },
        },
      ],
    };

    const topCenterCapsule: UiNode = {
      id: "top-capsule-transport",
      kind: "box",
      style: {
        ...glassSurfaceStyle(theme, 11, 18),
        height: topBarH,
        padding: [0, 6],
        gap: 4,
        flexDirection: "row",
        alignItems: "center",
      },
      children: [
        ...gizmoTools.map((g): UiNode => {
          const active = state.gizmoMode === g.id;
          return {
            id: `editor-gizmo-${g.id}`,
            kind: "button",
            style: {
              height: 26,
              padding: [0, compact ? 6 : 8],
              gap: 4,
              flexDirection: "row",
              alignItems: "center",
              borderRadius: 7,
              backgroundColor: active ? theme.accent : [0, 0, 0, 0],
              hoverBackgroundColor: active ? theme.accent : theme.bgHover,
            },
            children: [
              buildIcon(
                `editor-gizmo-ic-${g.id}`,
                g.icon,
                active ? [1, 1, 1, 1] : theme.textSecondary,
                12,
              ),
              {
                id: `editor-gizmo-key-${g.id}`,
                kind: "text",
                text: g.key,
                style: {
                  fontSize: theme.fontSizeXs,
                  fontFamily: "mono",
                  color: active ? [1, 1, 1, 1] : theme.textMuted,
                },
              },
            ],
            onClick: () => {
              state.gizmoMode = g.id;
              state.dirty = true;
            },
          };
        }),
        {
          id: "top-center-sep1",
          kind: "box",
          style: { width: 1, height: 16, backgroundColor: theme.borderSubtle, margin: [0, 2] },
        },
        {
          id: "editor-btn-play",
          kind: "button",
          style: {
            height: 26,
            padding: [0, 10],
            gap: 5,
            flexDirection: "row",
            alignItems: "center",
            borderRadius: 7,
            backgroundColor: state.playing ? theme.success : theme.bgSurface,
            hoverBackgroundColor: state.playing ? theme.success : theme.bgHover,
            topHighlight: 0.1,
          },
          children: [
            buildIcon("editor-ic-play", state.playing ? "pause" : "play", [1, 1, 1, 1], 11),
            {
              id: "editor-lbl-play",
              kind: "text",
              text: state.playing ? "运行" : "播放",
              style: {
                fontSize: theme.fontSizeSm - 1,
                fontWeight: "semibold",
                color: [1, 1, 1, 1],
              },
            },
          ],
          onClick: () => {
            state.playing = !state.playing;
            state.dirty = true;
          },
        },
        {
          id: "editor-btn-undo",
          kind: "button",
          disabled: !state.undo.canUndo,
          style: {
            width: 26,
            height: 26,
            alignItems: "center",
            justifyContent: "center",
            borderRadius: 7,
            backgroundColor: [0, 0, 0, 0],
            hoverBackgroundColor: theme.bgHover,
            opacity: state.undo.canUndo ? 1 : 0.32,
          },
          children: [buildIcon("editor-ic-undo", "undo", theme.textSecondary, 12)],
          onClick: () => {
            state.undo.undo();
            state.dirty = true;
          },
        },
        {
          id: "editor-btn-redo",
          kind: "button",
          disabled: !state.undo.canRedo,
          style: {
            width: 26,
            height: 26,
            alignItems: "center",
            justifyContent: "center",
            borderRadius: 7,
            backgroundColor: [0, 0, 0, 0],
            hoverBackgroundColor: theme.bgHover,
            opacity: state.undo.canRedo ? 1 : 0.32,
          },
          children: [buildIcon("editor-ic-redo", "redo", theme.textSecondary, 12)],
          onClick: () => {
            state.undo.redo();
            state.dirty = true;
          },
        },
        {
          id: "top-center-sep2",
          kind: "box",
          style: { width: 1, height: 16, backgroundColor: theme.borderSubtle, margin: [0, 2] },
        },
        {
          id: "vp-viewmode-btn",
          kind: "button",
          text: state.viewMode.toUpperCase(),
          style: {
            height: 26,
            padding: [0, 8],
            borderRadius: 7,
            backgroundColor: theme.bgInput,
            hoverBackgroundColor: theme.bgHover,
            color: theme.textPrimary,
            fontSize: theme.fontSizeXs,
            fontFamily: "mono",
          },
          onClick: () => {
            const idx = editorViewModes.indexOf(state.viewMode);
            state.viewMode =
              editorViewModes[(idx + 1) % Math.min(4, editorViewModes.length)] ?? "lit";
            state.dirty = true;
          },
        },
      ],
    };

    const topRightCapsule: UiNode = {
      id: "top-capsule-render",
      kind: "box",
      style: {
        ...glassSurfaceStyle(theme, 11, 18),
        height: topBarH,
        padding: [0, 6, 0, 10],
        gap: 6,
        flexDirection: "row",
        alignItems: "center",
      },
      children: [
        ...(!compact
          ? [
              {
                id: "top-fps-dot",
                kind: "box" as const,
                style: {
                  width: 7,
                  height: 7,
                  borderRadius: 4,
                  backgroundColor: state.playing ? theme.success : theme.warning,
                },
              },
              {
                id: "top-fps-text",
                kind: "text" as const,
                text: `${fps} FPS`,
                style: {
                  fontSize: theme.fontSizeXs + 1,
                  fontFamily: "mono" as const,
                  color: theme.textSecondary,
                },
              },
              {
                id: "top-right-sep",
                kind: "box" as const,
                style: { width: 1, height: 16, backgroundColor: theme.borderSubtle },
              },
            ]
          : []),
        {
          id: "editor-btn-upscale-menu",
          kind: "button",
          style: {
            height: 26,
            padding: [0, 8],
            gap: 5,
            flexDirection: "row",
            alignItems: "center",
            borderRadius: 7,
            backgroundColor:
              state.openPopover === "upscale" || state.upscaleBackend !== "none"
                ? theme.accentMuted
                : theme.bgInput,
            hoverBackgroundColor: theme.bgHover,
            borderColor:
              state.openPopover === "upscale" || state.upscaleBackend !== "none"
                ? [theme.accent[0], theme.accent[1], theme.accent[2], 0.45]
                : theme.borderSubtle,
            borderWidth: 1,
          },
          children: [
            {
              id: "editor-lbl-upscale-menu",
              kind: "text",
              text: upscaleTriggerText,
              style: {
                fontSize: theme.fontSizeXs + 1,
                fontWeight: state.upscaleBackend !== "none" ? "semibold" : "normal",
                color:
                  state.openPopover === "upscale" || state.upscaleBackend !== "none"
                    ? theme.accentHover
                    : theme.textPrimary,
              },
            },
            buildIcon(
              "editor-ic-upscale-chev",
              "chevronDown",
              state.openPopover === "upscale" ? theme.accentHover : theme.textMuted,
              10,
            ),
          ],
          onClick: () => {
            state.openPopover = state.openPopover === "upscale" ? null : "upscale";
            state.dirty = true;
          },
        },
        {
          id: "editor-btn-scale-menu",
          kind: "button",
          style: {
            height: 26,
            padding: [0, 8],
            gap: 4,
            flexDirection: "row",
            alignItems: "center",
            borderRadius: 7,
            backgroundColor:
              state.openPopover === "scale" || uiScalePct !== 100
                ? theme.accentMuted
                : theme.bgInput,
            hoverBackgroundColor: theme.bgHover,
            borderColor:
              state.openPopover === "scale" || uiScalePct !== 100
                ? [theme.accent[0], theme.accent[1], theme.accent[2], 0.45]
                : theme.borderSubtle,
            borderWidth: 1,
          },
          children: [
            {
              id: "editor-lbl-scale-menu",
              kind: "text",
              text: `${uiScalePct}%`,
              style: {
                fontSize: theme.fontSizeXs + 1,
                fontFamily: "mono",
                fontWeight: uiScalePct !== 100 ? "semibold" : "normal",
                color:
                  state.openPopover === "scale" || uiScalePct !== 100
                    ? theme.accentHover
                    : theme.textSecondary,
              },
            },
            buildIcon(
              "editor-ic-scale-chev",
              "chevronDown",
              state.openPopover === "scale" ? theme.accentHover : theme.textMuted,
              10,
            ),
          ],
          onClick: () => {
            state.openPopover = state.openPopover === "scale" ? null : "scale";
            state.dirty = true;
          },
        },
        {
          id: "editor-btn-zen",
          kind: "button",
          style: {
            width: 26,
            height: 26,
            alignItems: "center",
            justifyContent: "center",
            borderRadius: 7,
            backgroundColor: state.zenMode ? theme.accent : [0, 0, 0, 0],
            hoverBackgroundColor: state.zenMode ? theme.accent : theme.bgHover,
          },
          children: [
            buildIcon(
              "editor-ic-zen",
              "focus",
              state.zenMode ? [1, 1, 1, 1] : theme.textSecondary,
              13,
            ),
          ],
          onClick: () => {
            state.zenMode = !state.zenMode;
            state.dirty = true;
          },
        },
        {
          id: "editor-btn-theme",
          kind: "button",
          style: {
            width: 26,
            height: 26,
            alignItems: "center",
            justifyContent: "center",
            borderRadius: 7,
            backgroundColor: [0, 0, 0, 0],
            hoverBackgroundColor: theme.bgHover,
          },
          children: [
            buildIcon(
              "editor-ic-theme",
              theme.name === "icicle-dark" ? "sun" : "moon",
              theme.textSecondary,
              13,
            ),
          ],
          onClick: () => {
            state.theme = state.theme.name === "icicle-dark" ? lightEditorTheme : darkEditorTheme;
            state.dirty = true;
          },
        },
      ],
    };

    const topBarRow: UiNode = {
      id: "editor-topbar",
      kind: "box",
      style: {
        position: "absolute",
        left: 0,
        top: topBarY,
        width: "100%",
        height: topBarH,
        padding: [0, margin],
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "space-between",
        zIndex: 120,
      },
      children: [topLeftCapsule, topCenterCapsule, topRightCapsule],
    };

    // ─── 3. Floating Left Outliner Frosted-Glass Island ───
    const typeChips: readonly { readonly id: EditorEntityTypeFilter; readonly label: string }[] = [
      { id: "all", label: "全部" },
      { id: "camera", label: "相机" },
      { id: "mesh", label: "网格" },
    ];

    let leftIsland: Optional<UiNode>;
    if (!state.zenMode) {
      if (state.leftCollapsed) {
        leftIsland = {
          id: "editor-expand-left",
          kind: "button",
          style: {
            ...glassSurfaceStyle(theme, 10, 16),
            position: "absolute",
            left: margin,
            top: sideTop,
            width: 36,
            height: 36,
            alignItems: "center",
            justifyContent: "center",
            hoverBackgroundColor: theme.bgHover,
            zIndex: 110,
          },
          children: [buildIcon("editor-expand-left-ic", "layers", theme.textPrimary, 15)],
          onClick: () => {
            state.leftCollapsed = false;
            state.dirty = true;
          },
        };
      } else {
        const headerH = 38;
        const filterAreaH = 62;
        leftIsland = {
          id: "island-outliner",
          kind: "box",
          style: {
            ...glassSurfaceStyle(theme, theme.radiusLg, 22),
            position: "absolute",
            left: margin,
            top: sideTop,
            width: leftW,
            height: sideH,
            flexDirection: "column",
            overflow: "clip",
            zIndex: 110,
          },
          children: [
            {
              id: "outliner-hdr",
              kind: "box",
              style: {
                width: "100%",
                height: headerH,
                padding: [0, 10, 0, 12],
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
                borderColor: theme.borderSubtle,
                borderWidth: 1,
                flexShrink: 0,
              },
              children: [
                {
                  id: "outliner-hdr-left",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 7 },
                  children: [
                    buildIcon("outliner-hdr-ic", "layers", theme.accentHover, 13),
                    {
                      id: "outliner-hdr-title",
                      kind: "text",
                      text: "场景大纲",
                      style: {
                        fontSize: theme.fontSizeSm,
                        fontWeight: "semibold",
                        color: theme.textPrimary,
                      },
                    },
                    {
                      id: "outliner-count",
                      kind: "box",
                      style: {
                        height: 18,
                        padding: [0, 6],
                        borderRadius: 9,
                        backgroundColor: theme.bgInput,
                        alignItems: "center",
                        justifyContent: "center",
                      },
                      children: [
                        {
                          id: "outliner-count-txt",
                          kind: "text",
                          text: String(entityItems.length),
                          style: {
                            fontSize: theme.fontSizeXs,
                            fontFamily: "mono",
                            color: theme.textMuted,
                          },
                        },
                      ],
                    },
                  ],
                },
                {
                  id: "outliner-hdr-actions",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 4 },
                  children: [
                    {
                      id: "hier-btn-spawn",
                      kind: "button",
                      style: {
                        width: 24,
                        height: 24,
                        alignItems: "center",
                        justifyContent: "center",
                        borderRadius: 6,
                        backgroundColor: theme.accent,
                        hoverBackgroundColor: theme.accentHover,
                      },
                      children: [buildIcon("hier-ic-plus", "plus", [1, 1, 1, 1], 11)],
                      onClick: spawnNewEntity,
                    },
                    {
                      id: "editor-collapse-left",
                      kind: "button",
                      style: {
                        width: 24,
                        height: 24,
                        alignItems: "center",
                        justifyContent: "center",
                        borderRadius: 6,
                        backgroundColor: [0, 0, 0, 0],
                        hoverBackgroundColor: theme.bgHover,
                      },
                      children: [
                        buildIcon("editor-collapse-left-ic", "chevronLeft", theme.textMuted, 11),
                      ],
                      onClick: () => {
                        state.leftCollapsed = true;
                        state.dirty = true;
                      },
                    },
                  ],
                },
              ],
            },
            {
              id: "outliner-filter-area",
              kind: "box",
              style: {
                width: "100%",
                height: filterAreaH,
                padding: [8, 8, 6, 8],
                gap: 6,
                flexDirection: "column",
                flexShrink: 0,
              },
              children: [
                {
                  id: "hier-search-wrap",
                  kind: "box",
                  style: {
                    width: "100%",
                    height: 24,
                    padding: [0, 8],
                    gap: 6,
                    flexDirection: "row",
                    alignItems: "center",
                    borderRadius: 7,
                    backgroundColor: theme.bgInput,
                    borderColor: theme.borderSubtle,
                    borderWidth: 1,
                  },
                  children: [
                    buildIcon("hier-search-ic", "search", theme.textMuted, 11),
                    {
                      id: "hier-search",
                      kind: "input",
                      text: state.hierarchyFilter,
                      placeholder: "搜索实体...",
                      style: {
                        flexGrow: 1,
                        height: 22,
                        color: theme.textPrimary,
                        fontSize: theme.fontSizeSm - 1,
                      },
                      onChange: (next) => {
                        state.hierarchyFilter = next;
                        state.hierarchyScrollY = 0;
                        state.dirty = true;
                      },
                    },
                  ],
                },
                {
                  id: "hier-type-chips",
                  kind: "box",
                  style: { width: "100%", height: 20, flexDirection: "row", gap: 4 },
                  children: typeChips.map((chip): UiNode => {
                    const active = state.entityTypeFilter === chip.id;
                    return {
                      id: `hier-filter-${chip.id}`,
                      kind: "button",
                      text: chip.label,
                      style: {
                        flexGrow: 1,
                        height: 20,
                        borderRadius: 5,
                        backgroundColor: active ? theme.accentMuted : theme.bgInput,
                        hoverBackgroundColor: theme.bgHover,
                        color: active ? theme.accentHover : theme.textMuted,
                        fontSize: theme.fontSizeXs,
                        fontWeight: active ? "semibold" : "normal",
                        textAlign: "center",
                      },
                      onClick: () => {
                        state.entityTypeFilter = chip.id;
                        state.hierarchyScrollY = 0;
                        state.dirty = true;
                      },
                    };
                  }),
                },
              ],
            },
            buildTreeView({
              id: "editor-hierarchy-tree",
              items: entityItems,
              selectedId: state.selectedEntity !== null ? String(state.selectedEntity) : null,
              width: leftW,
              height: Math.max(40, sideH - headerH - filterAreaH - 6),
              scrollY: state.hierarchyScrollY,
              onScroll: (nextY) => {
                state.hierarchyScrollY = nextY;
                state.dirty = true;
              },
              onSelect: (id) => {
                state.selectedEntity = Number(id) as Entity;
                state.dirty = true;
              },
              theme,
            }),
          ],
        };
      }
    }

    // ─── 4. Floating Right Inspector / Material LookDev Frosted-Glass Island ───
    let rightIsland: Optional<UiNode>;
    if (!state.zenMode) {
      if (state.rightCollapsed) {
        rightIsland = {
          id: "editor-expand-right",
          kind: "button",
          style: {
            ...glassSurfaceStyle(theme, 10, 16),
            position: "absolute",
            right: margin,
            top: sideTop,
            width: 36,
            height: 36,
            alignItems: "center",
            justifyContent: "center",
            hoverBackgroundColor: theme.bgHover,
            zIndex: 110,
          },
          children: [buildIcon("editor-expand-right-ic", "chevronLeft", theme.textPrimary, 14)],
          onClick: () => {
            state.rightCollapsed = false;
            state.dirty = true;
          },
        };
      } else {
        const headerH = 38;
        const bodyH = Math.max(80, sideH - headerH);
        const bodyRect: LayoutRect = { x: 0, y: 0, width: rightW, height: bodyH };
        const rightBodyNodes: UiNode[] = [];

        if (state.rightTab === "material") {
          rightBodyNodes.push(
            ...buildMaterialPanelUi({
              state: state.material,
              rect: bodyRect,
              theme,
              onChange: () => {
                state.dirty = true;
              },
            }),
          );
        } else {
          const sections: UiNode[] = [];
          const sel = state.selectedEntity;
          if (sel === null || !w.alive(sel)) {
            sections.push({
              id: "insp-empty-card",
              kind: "box",
              style: {
                width: "100%",
                padding: 14,
                gap: 6,
                flexDirection: "column",
                borderRadius: theme.radiusMd,
                backgroundColor: theme.glassCard,
                borderColor: theme.borderSubtle,
                borderWidth: 1,
                margin: [0, 0, 8, 0],
                flexShrink: 0,
              },
              children: [
                {
                  id: "insp-empty",
                  kind: "text",
                  text: "未选择对象",
                  style: {
                    fontSize: theme.fontSizeSm,
                    fontWeight: "semibold",
                    color: theme.textSecondary,
                  },
                },
                {
                  id: "insp-empty-hint",
                  kind: "text",
                  text: "在左侧场景大纲中点击任意实体\n即可编辑变换并拖拽 3D Gizmo",
                  style: { fontSize: theme.fontSizeXs + 1, color: theme.textMuted },
                },
              ],
            });
          } else {
            const isCam = w.get(sel, Camera) !== undefined;
            const isMesh = w.get(sel, MeshRenderer) !== undefined;
            sections.push({
              id: "insp-entity-card",
              kind: "box",
              style: {
                width: "100%",
                padding: [8, 10],
                gap: 8,
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
                borderRadius: theme.radiusMd,
                backgroundColor: theme.glassCard,
                borderColor: theme.borderSubtle,
                borderWidth: 1,
                margin: [0, 0, 8, 0],
                flexShrink: 0,
              },
              children: [
                {
                  id: "insp-entity-left",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 8 },
                  children: [
                    buildIcon(
                      "insp-entity-ic",
                      isCam ? "camera" : isMesh ? "mesh" : "node",
                      isCam ? theme.entityCam : isMesh ? theme.entityMesh : theme.entityNode,
                      15,
                    ),
                    {
                      id: "insp-entity-title",
                      kind: "text",
                      text: `${isCam ? "Camera" : isMesh ? "Mesh" : "Entity"} #${sel}`,
                      style: {
                        fontSize: theme.fontSizeMd,
                        fontWeight: "semibold",
                        color: theme.textPrimary,
                      },
                    },
                  ],
                },
                {
                  id: "insp-entity-actions",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 4 },
                  children: [
                    {
                      id: "insp-btn-reset",
                      kind: "button",
                      style: {
                        width: 24,
                        height: 24,
                        alignItems: "center",
                        justifyContent: "center",
                        borderRadius: 6,
                        backgroundColor: theme.bgInput,
                        hoverBackgroundColor: theme.bgHover,
                      },
                      children: [buildIcon("insp-ic-reset", "reset", theme.textSecondary, 11)],
                      onClick: () => {
                        mutateTransformUndoable(sel, "重置变换", `reset-${sel}`, {
                          translation: [0, 0, 0],
                          scale: [1, 1, 1],
                        });
                      },
                    },
                    {
                      id: "hier-btn-delete",
                      kind: "button",
                      style: {
                        width: 24,
                        height: 24,
                        alignItems: "center",
                        justifyContent: "center",
                        borderRadius: 6,
                        backgroundColor: theme.bgInput,
                        hoverBackgroundColor: theme.danger,
                      },
                      children: [buildIcon("hier-ic-del", "trash", theme.textSecondary, 11)],
                      onClick: deleteSelectedEntity,
                    },
                  ],
                },
              ],
            });

            const tx = w.get(sel, Transform);
            if (tx) {
              sections.push(
                buildCollapsibleSection({
                  id: "insp-sec-transform",
                  title: "空间变换 Transform",
                  expanded: state.transformExpanded,
                  onToggle: () => {
                    state.transformExpanded = !state.transformExpanded;
                    state.dirty = true;
                  },
                  theme,
                  children: [
                    buildVec3Field({
                      id: "insp-pos",
                      label: "位置",
                      value: tx.translation,
                      step: 0.05,
                      onChange: (next) => {
                        mutateTransformUndoable(sel, "调整位置", `insp-pos-${sel}`, {
                          translation: [next[0], next[1], next[2]],
                        });
                      },
                      theme,
                    }),
                    buildVec3Field({
                      id: "insp-scale",
                      label: "缩放",
                      value: tx.scale,
                      step: 0.05,
                      onChange: (next) => {
                        mutateTransformUndoable(sel, "调整缩放", `insp-scale-${sel}`, {
                          scale: [
                            Math.max(0.05, next[0]),
                            Math.max(0.05, next[1]),
                            Math.max(0.05, next[2]),
                          ],
                        });
                      },
                      theme,
                    }),
                  ],
                }),
              );
            }
          }

          sections.push(
            buildCollapsibleSection({
              id: "insp-sec-upscale",
              title: "渲染管线与外观",
              expanded: state.upscaleExpanded,
              onToggle: () => {
                state.upscaleExpanded = !state.upscaleExpanded;
                state.dirty = true;
              },
              theme,
              children: [
                {
                  id: "insp-upscale-summary",
                  kind: "text",
                  text:
                    state.upscaleBackend === "none"
                      ? "3D 超分: 原生渲染 (关闭)"
                      : `3D 超分: ${activeUpscalerMeta.title} (${activeQualityMeta.label})`,
                  style: {
                    fontSize: theme.fontSizeXs + 1,
                    fontFamily: "mono",
                    color: theme.accentHover,
                  },
                },
                {
                  id: "insp-res-summary",
                  kind: "text",
                  text: main3d?.upscaling
                    ? `3D 内部 ${main3d.renderSize?.[0]}×${main3d.renderSize?.[1]} → ${state.physicalWidth}×${state.physicalHeight}`
                    : `3D 原生 ${state.physicalWidth}×${state.physicalHeight}`,
                  style: {
                    fontSize: theme.fontSizeXs + 1,
                    fontFamily: "mono",
                    color: theme.textMuted,
                  },
                },
                {
                  id: "insp-ui-native-summary",
                  kind: "text",
                  text: `UI 原生 ${state.physicalWidth}×${state.physicalHeight} · 缩放 ${uiScalePct}%`,
                  style: {
                    fontSize: theme.fontSizeXs + 1,
                    fontFamily: "mono",
                    color: theme.success,
                  },
                },
                {
                  id: "insp-scale-row",
                  kind: "box",
                  style: {
                    width: "100%",
                    height: 26,
                    flexDirection: "row",
                    alignItems: "center",
                    justifyContent: "space-between",
                    gap: 6,
                  },
                  children: [
                    {
                      id: "insp-scale-lbl",
                      kind: "text",
                      text: "界面缩放",
                      style: { fontSize: theme.fontSizeSm, color: theme.textPrimary },
                    },
                    {
                      id: "insp-scale-stepper",
                      kind: "box",
                      style: {
                        flexDirection: "row",
                        alignItems: "center",
                        gap: 2,
                        padding: 2,
                        borderRadius: 6,
                        backgroundColor: theme.bgInput,
                        borderColor: theme.borderSubtle,
                        borderWidth: 1,
                      },
                      children: [
                        {
                          id: "insp-scale-dec",
                          kind: "button",
                          text: "-",
                          style: {
                            width: 22,
                            height: 20,
                            borderRadius: 4,
                            backgroundColor: [0, 0, 0, 0],
                            hoverBackgroundColor: theme.bgHover,
                            color: theme.textPrimary,
                            fontSize: theme.fontSizeSm,
                            fontFamily: "mono",
                            textAlign: "center",
                          },
                          onClick: () => setUiScale(state.uiScale - 0.1),
                        },
                        {
                          id: "insp-scale-val",
                          kind: "button",
                          text: `${uiScalePct}%`,
                          style: {
                            width: 44,
                            height: 20,
                            borderRadius: 4,
                            backgroundColor: [0, 0, 0, 0],
                            hoverBackgroundColor: theme.bgHover,
                            color: theme.accentHover,
                            fontSize: theme.fontSizeXs + 1,
                            fontFamily: "mono",
                            textAlign: "center",
                          },
                          onClick: () => setUiScale(1.0),
                        },
                        {
                          id: "insp-scale-inc",
                          kind: "button",
                          text: "+",
                          style: {
                            width: 22,
                            height: 20,
                            borderRadius: 4,
                            backgroundColor: [0, 0, 0, 0],
                            hoverBackgroundColor: theme.bgHover,
                            color: theme.textPrimary,
                            fontSize: theme.fontSizeSm,
                            fontFamily: "mono",
                            textAlign: "center",
                          },
                          onClick: () => setUiScale(state.uiScale + 0.1),
                        },
                      ],
                    },
                  ],
                },
                buildCheckbox({
                  id: "insp-dark-theme",
                  label: "深色毛玻璃主题",
                  checked: state.theme.name === "icicle-dark",
                  onChange: (dark) => {
                    state.theme = dark ? darkEditorTheme : lightEditorTheme;
                    state.dirty = true;
                  },
                  theme,
                }),
              ],
            }),
          );

          rightBodyNodes.push(
            buildScrollView({
              id: "editor-inspector-scroll",
              width: rightW,
              height: bodyH,
              contentHeight: 360,
              scrollY: state.inspectorScrollY,
              onScroll: (next) => {
                state.inspectorScrollY = next;
                state.dirty = true;
              },
              children: [
                {
                  id: "editor-inspector-pad",
                  kind: "box",
                  style: { width: "100%", padding: 10, flexDirection: "column" },
                  children: sections,
                },
              ],
              theme,
            }),
          );
        }

        rightIsland = {
          id: "island-inspector",
          kind: "box",
          style: {
            ...glassSurfaceStyle(theme, theme.radiusLg, 22),
            position: "absolute",
            right: margin,
            top: sideTop,
            width: rightW,
            height: sideH,
            flexDirection: "column",
            overflow: "clip",
            zIndex: 110,
          },
          children: [
            {
              id: "right-hdr",
              kind: "box",
              style: {
                width: "100%",
                height: headerH,
                padding: [0, 8],
                gap: 6,
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
                borderColor: theme.borderSubtle,
                borderWidth: 1,
                flexShrink: 0,
              },
              children: [
                {
                  id: "right-seg-tabs",
                  kind: "box",
                  style: {
                    flexGrow: 1,
                    height: 26,
                    padding: 2,
                    gap: 2,
                    flexDirection: "row",
                    borderRadius: 7,
                    backgroundColor: theme.bgInput,
                  },
                  children: [
                    {
                      id: "right-tab-inspector",
                      kind: "button",
                      text: "属性检视",
                      style: {
                        flexGrow: 1,
                        height: 22,
                        borderRadius: 5,
                        backgroundColor:
                          state.rightTab === "inspector" ? theme.accent : [0, 0, 0, 0],
                        hoverBackgroundColor:
                          state.rightTab === "inspector" ? theme.accent : theme.bgHover,
                        color: state.rightTab === "inspector" ? [1, 1, 1, 1] : theme.textSecondary,
                        fontSize: theme.fontSizeSm - 1,
                        fontWeight: state.rightTab === "inspector" ? "semibold" : "normal",
                        textAlign: "center",
                      },
                      onClick: () => {
                        state.rightTab = "inspector";
                        state.dirty = true;
                      },
                    },
                    {
                      id: "right-tab-material",
                      kind: "button",
                      text: "材质球",
                      style: {
                        flexGrow: 1,
                        height: 22,
                        borderRadius: 5,
                        backgroundColor:
                          state.rightTab === "material" ? theme.accent : [0, 0, 0, 0],
                        hoverBackgroundColor:
                          state.rightTab === "material" ? theme.accent : theme.bgHover,
                        color: state.rightTab === "material" ? [1, 1, 1, 1] : theme.textSecondary,
                        fontSize: theme.fontSizeSm - 1,
                        fontWeight: state.rightTab === "material" ? "semibold" : "normal",
                        textAlign: "center",
                      },
                      onClick: () => {
                        state.rightTab = "material";
                        state.dirty = true;
                      },
                    },
                  ],
                },
                {
                  id: "editor-collapse-right",
                  kind: "button",
                  style: {
                    width: 24,
                    height: 24,
                    alignItems: "center",
                    justifyContent: "center",
                    borderRadius: 6,
                    backgroundColor: [0, 0, 0, 0],
                    hoverBackgroundColor: theme.bgHover,
                    flexShrink: 0,
                  },
                  children: [
                    buildIcon("editor-collapse-right-ic", "chevronRight", theme.textMuted, 11),
                  ],
                  onClick: () => {
                    state.rightCollapsed = true;
                    state.dirty = true;
                  },
                },
              ],
            },
            ...rightBodyNodes,
          ],
        };
      }
    }

    // ─── 5. On-Demand Slide-Up Frosted-Glass Bottom Drawer ───
    const drawerTabs: readonly {
      readonly id: EditorDrawerTab;
      readonly label: string;
      readonly icon: EditorIconName;
    }[] = [
      { id: "assets", label: "内容资源", icon: "folder" },
      { id: "timeline", label: "时间轴", icon: "timeline" },
      { id: "vfx-graph", label: "特效图", icon: "nodes" },
      { id: "profiler", label: "性能", icon: "activity" },
      { id: "console", label: "控制台", icon: "terminal" },
    ];

    let slideUpDrawer: Optional<UiNode>;
    if (!state.zenMode && state.activeDrawer !== null) {
      const activeTab = state.activeDrawer;
      const dLeft = !state.leftCollapsed ? margin + leftW + 10 : margin;
      const dRight = !state.rightCollapsed ? margin + rightW + 10 : margin;
      const dW = Math.max(380, state.width - dLeft - dRight);
      const dH = Math.min(238, Math.max(176, Math.round(state.height * 0.27)));
      const dHdrH = 32;
      const dBodyRect: LayoutRect = {
        x: dLeft,
        y: state.height - sideBottom - dH + dHdrH,
        width: dW,
        height: dH - dHdrH,
      };
      const tabMeta = drawerTabs.find((t) => t.id === activeTab);
      const drawerContent: UiNode[] = [];

      if (activeTab === "assets") {
        // Modern visual Asset Thumbnail Card Grid with uniform card width across every row
        const cardsPerRow = Math.max(3, Math.floor((dW - 20) / 184));
        const cardW = Math.floor((dW - 20 - 8 * (cardsPerRow - 1)) / cardsPerRow);
        const rows: UiNode[] = [];
        for (let start = 0; start < assetLabels.length; start += cardsPerRow) {
          const slice = assetLabels.slice(start, start + cardsPerRow);
          rows.push({
            id: `asset-grid-row-${start}`,
            kind: "box",
            style: { width: "100%", flexDirection: "row", gap: 8 },
            children: slice.map((path, idx): UiNode => {
              const ext = (path.split(".").pop() ?? "file").toUpperCase();
              const fileName = path.split("/").pop() ?? path;
              const accentColor: UiColor =
                ext === "IVFX"
                  ? theme.warning
                  : ext === "IMATERIAL"
                    ? theme.accentHover
                    : ext === "GLB" || ext === "MESH"
                      ? theme.entityMesh
                      : theme.entityCam;
              return {
                id: `asset-card-${start + idx}`,
                kind: "button",
                style: {
                  width: cardW,
                  height: 62,
                  padding: 8,
                  gap: 8,
                  flexDirection: "row",
                  alignItems: "center",
                  borderRadius: 8,
                  backgroundColor: theme.glassCard,
                  hoverBackgroundColor: theme.bgHover,
                  borderColor: theme.borderSubtle,
                  borderWidth: 1,
                  flexShrink: 0,
                },
                children: [
                  {
                    id: `asset-emblem-${start + idx}`,
                    kind: "box",
                    style: {
                      width: 36,
                      height: 36,
                      borderRadius: 8,
                      backgroundColor: [accentColor[0], accentColor[1], accentColor[2], 0.16],
                      borderColor: [accentColor[0], accentColor[1], accentColor[2], 0.35],
                      borderWidth: 1,
                      alignItems: "center",
                      justifyContent: "center",
                      flexShrink: 0,
                    },
                    children: [
                      buildIcon(
                        `asset-ic-${start + idx}`,
                        ext === "GLB" || ext === "MESH"
                          ? "mesh"
                          : ext === "IVFX"
                            ? "nodes"
                            : ext === "IMATERIAL"
                              ? "layers"
                              : "folder",
                        accentColor,
                        15,
                      ),
                    ],
                  },
                  {
                    id: `asset-meta-${start + idx}`,
                    kind: "box",
                    style: { flexDirection: "column", gap: 3, flexGrow: 1, overflow: "clip" },
                    children: [
                      {
                        id: `asset-name-${start + idx}`,
                        kind: "text",
                        text: fileName,
                        style: {
                          fontSize: theme.fontSizeSm - 1,
                          fontWeight: "semibold",
                          color: theme.textPrimary,
                        },
                      },
                      {
                        id: `asset-ext-${start + idx}`,
                        kind: "text",
                        text: ext,
                        style: {
                          fontSize: theme.fontSizeXs,
                          fontFamily: "mono",
                          color: accentColor,
                        },
                      },
                    ],
                  },
                ],
                onClick: () => {
                  logMsg(`[Asset] 已选中资源: ${path}`);
                },
              };
            }),
          });
        }
        drawerContent.push({
          id: "asset-grid-wrap",
          kind: "box",
          style: { width: "100%", padding: 10, gap: 8, flexDirection: "column" },
          children: rows,
        });
      } else if (activeTab === "timeline") {
        const sel = state.selectedEntity;
        const canKey = sel !== null && w.alive(sel) && w.get(sel, Transform) !== undefined;
        drawerContent.push(
          ...buildTimelinePanelUi({
            state: state.timeline,
            rect: dBodyRect,
            canRecordKey: canKey,
            theme,
            onScrub: (nextTime) => {
              state.timeline.time = nextTime;
              applyTimelineToWorld(w, state);
              state.dirty = true;
            },
            onTogglePlay: () => {
              state.timeline.playing = !state.timeline.playing;
              state.dirty = true;
            },
            onStop: () => {
              state.timeline.playing = false;
              state.timeline.time = 0;
              applyTimelineToWorld(w, state);
              state.dirty = true;
            },
            onRecordKey: () => {
              if (sel === null || !w.alive(sel)) return;
              const tx = w.get(sel, Transform);
              if (!tx) return;
              recordKeyframe(state.timeline, sel, state.timeline.time, tx.translation, tx.scale);
              logMsg(
                `[Timeline] 已记录 Entity #${sel} 关键帧 @ ${state.timeline.time.toFixed(2)}s`,
              );
              state.dirty = true;
            },
          }),
        );
      } else if (activeTab === "vfx-graph") {
        drawerContent.push(
          ...buildVfxGraphPanelUi({
            state: state.vfxGraph,
            rect: dBodyRect,
            theme,
            onMutate: () => {
              state.dirty = true;
            },
          }),
        );
      } else if (activeTab === "profiler") {
        // Real-time 40-bar rolling frame-time sparkline histogram + pass bars
        const hist = state.frameHistoryMs;
        const sparkBars: UiNode[] = hist.map((ms, i) => {
          const ratio = Math.max(0.08, Math.min(1, ms / 25));
          const col: UiColor = ms > 16.7 ? theme.danger : ms > 10 ? theme.warning : theme.success;
          return {
            id: `prof-spark-${i}`,
            kind: "box",
            style: {
              flexGrow: 1,
              height: Math.round(ratio * 44),
              borderRadius: 2,
              backgroundColor: col,
            },
          };
        });
        drawerContent.push({
          id: "prof-wrap",
          kind: "box",
          style: { width: "100%", padding: [8, 12], gap: 6, flexDirection: "column" },
          children: [
            {
              id: "prof-spark-box",
              kind: "box",
              style: {
                width: "100%",
                height: 54,
                padding: [4, 6],
                gap: 3,
                flexDirection: "row",
                alignItems: "end",
                borderRadius: 7,
                backgroundColor: theme.bgInput,
                borderColor: theme.borderSubtle,
                borderWidth: 1,
              },
              children: sparkBars,
            },
            buildProfilerBar({
              id: "prof-frame",
              label: "帧总耗时 Frame",
              valueMs: state.lastDtMs,
              budgetMs: 16.67,
              theme,
            }),
            buildProfilerBar({
              id: "prof-ui",
              label: "GPU 毛玻璃 UI",
              valueMs: Math.min(state.lastDtMs * 0.14, 2.2),
              budgetMs: 16.67,
              theme,
            }),
            buildProfilerBar({
              id: "prof-entities",
              label: `活跃实体 (${totalEntities})`,
              valueMs: Math.min(8.0, totalEntities * 0.015),
              budgetMs: 16.67,
              theme,
            }),
          ],
        });
      } else {
        const recent = state.logs.slice(-8);
        drawerContent.push({
          id: "console-wrap",
          kind: "box",
          style: { width: "100%", padding: [8, 12], gap: 4, flexDirection: "column" },
          children: recent.map((line, i) => ({
            id: `editor-log-${i}`,
            kind: "text",
            text: line,
            style: {
              fontSize: theme.fontSizeXs + 1,
              fontFamily: "mono",
              color: line.startsWith("[Error]")
                ? theme.danger
                : line.startsWith("[Upscale]")
                  ? theme.accentHover
                  : line.startsWith("[Scene]")
                    ? theme.success
                    : theme.textSecondary,
            },
          })),
        });
      }

      slideUpDrawer = {
        id: "island-bottom-drawer",
        kind: "box",
        style: {
          ...glassSurfaceStyle(theme, theme.radiusLg, 24),
          position: "absolute",
          left: dLeft,
          bottom: sideBottom,
          width: dW,
          height: dH,
          flexDirection: "column",
          overflow: "clip",
          zIndex: 115,
        },
        children: [
          {
            id: "drawer-hdr",
            kind: "box",
            style: {
              width: "100%",
              height: dHdrH,
              padding: [0, 10, 0, 12],
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
              borderColor: theme.borderSubtle,
              borderWidth: 1,
              flexShrink: 0,
            },
            children: [
              {
                id: "drawer-hdr-left",
                kind: "box",
                style: { flexDirection: "row", alignItems: "center", gap: 7 },
                children: [
                  ...(tabMeta
                    ? [buildIcon("drawer-hdr-ic", tabMeta.icon, theme.accentHover, 13)]
                    : []),
                  {
                    id: "drawer-hdr-title",
                    kind: "text",
                    text: tabMeta?.label ?? activeTab,
                    style: {
                      fontSize: theme.fontSizeSm,
                      fontWeight: "semibold",
                      color: theme.textPrimary,
                    },
                  },
                ],
              },
              {
                id: "drawer-btn-close",
                kind: "button",
                style: {
                  width: 22,
                  height: 22,
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: 6,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: theme.bgHover,
                },
                children: [buildIcon("drawer-close-ic", "close", theme.textMuted, 11)],
                onClick: () => {
                  state.activeDrawer = null;
                  state.dirty = true;
                },
              },
            ],
          },
          ...drawerContent,
        ],
      };
    }

    // ─── 6. Centered macOS / UE5 Floating Bottom Dock Capsule ───
    const bottomDockRow: Optional<UiNode> = !state.zenMode
      ? {
          id: "editor-bottom-dock-row",
          kind: "box",
          style: {
            position: "absolute",
            left: 0,
            bottom: margin,
            width: "100%",
            height: bottomDockH,
            flexDirection: "row",
            alignItems: "center",
            justifyContent: "center",
            zIndex: 130,
          },
          children: [
            {
              id: "editor-bottom-dock-pill",
              kind: "box",
              style: {
                ...glassSurfaceStyle(theme, 12, 20),
                height: bottomDockH,
                padding: [0, 8],
                gap: 4,
                flexDirection: "row",
                alignItems: "center",
              },
              children: [
                ...drawerTabs.map((t): UiNode => {
                  const active = state.activeDrawer === t.id;
                  return {
                    id: `dock-pill-${t.id}`,
                    kind: "button",
                    style: {
                      height: 28,
                      padding: [0, compact ? 8 : 11],
                      gap: 6,
                      flexDirection: "row",
                      alignItems: "center",
                      borderRadius: 8,
                      backgroundColor: active ? theme.accent : [0, 0, 0, 0],
                      hoverBackgroundColor: active ? theme.accent : theme.bgHover,
                      topHighlight: active ? 0.1 : 0,
                    },
                    children: [
                      buildIcon(
                        `dock-pill-ic-${t.id}`,
                        t.icon,
                        active ? [1, 1, 1, 1] : theme.textSecondary,
                        13,
                      ),
                      {
                        id: `dock-pill-lbl-${t.id}`,
                        kind: "text",
                        text: t.label,
                        style: {
                          fontSize: theme.fontSizeSm - 1,
                          fontWeight: active ? "semibold" : "normal",
                          color: active ? [1, 1, 1, 1] : theme.textSecondary,
                        },
                      },
                    ],
                    onClick: () => {
                      state.activeDrawer = active ? null : t.id;
                      state.dirty = true;
                    },
                  };
                }),
                {
                  id: "dock-pill-sep",
                  kind: "box",
                  style: {
                    width: 1,
                    height: 18,
                    backgroundColor: theme.borderSubtle,
                    margin: [0, 4],
                  },
                },
                {
                  id: "dock-status-pill",
                  kind: "text",
                  text: `实体 ${totalEntities} · ${state.upscaleBackend.toUpperCase()}`,
                  style: {
                    padding: [0, 6],
                    fontSize: theme.fontSizeXs,
                    fontFamily: "mono",
                    color: theme.textMuted,
                  },
                },
              ],
            },
          ],
        }
      : undefined;

    // ─── 7. Centered Ctrl+K Frosted-Glass Command Palette Modal ───
    const paletteActions: readonly {
      readonly id: string;
      readonly label: string;
      readonly shortcut: string;
      readonly icon: EditorIconName;
      readonly run: () => void;
    }[] = [
      { id: "spawn", label: "新建 3D 实体", shortcut: "Ctrl+N", icon: "plus", run: spawnNewEntity },
      {
        id: "theme",
        label: theme.name === "icicle-dark" ? "切换浅色毛玻璃主题" : "切换深色毛玻璃主题",
        shortcut: "Theme",
        icon: theme.name === "icicle-dark" ? "sun" : "moon",
        run: () => {
          state.theme = state.theme.name === "icicle-dark" ? lightEditorTheme : darkEditorTheme;
        },
      },
      {
        id: "zen",
        label: state.zenMode ? "退出沉浸视口模式" : "进入沉浸视口模式 (Zen)",
        shortcut: "F11",
        icon: "focus",
        run: () => {
          state.zenMode = !state.zenMode;
        },
      },
      {
        id: "vfx",
        label: "打开特效节点图抽屉",
        shortcut: "VFX",
        icon: "nodes",
        run: () => switchWorkspace("vfx"),
      },
      {
        id: "timeline",
        label: "打开关键帧时间轴抽屉",
        shortcut: "Anim",
        icon: "timeline",
        run: () => switchWorkspace("anim"),
      },
      {
        id: "fsr2",
        label: "开启 WGSL FSR 2 时域超分",
        shortcut: "FSR2",
        icon: "activity",
        run: () => applyUpscaling("wgsl-fsr", state.upscaleQuality),
      },
      {
        id: "zoom-in",
        label: "放大编辑器界面 (+10%)",
        shortcut: "Ctrl+=",
        icon: "plus",
        run: () => setUiScale(state.uiScale + 0.1),
      },
      {
        id: "zoom-reset",
        label: "重置编辑器界面缩放 (100%)",
        shortcut: "Ctrl+0",
        icon: "reset",
        run: () => setUiScale(1.0),
      },
    ];

    // ─── 7b. Floating Frosted-Glass Popovers (Upscaler Settings & Global UI Zoom) ───
    const popoverBg: UiColor =
      theme.name === "icicle-dark" ? [0.09, 0.105, 0.138, 0.94] : [0.96, 0.97, 0.99, 0.95];
    let activePopoverNode: Optional<UiNode>;
    if (state.openPopover === "upscale") {
      activePopoverNode = {
        id: "editor-upscale-popover",
        kind: "box",
        style: {
          ...glassSurfaceStyle(theme, 12, 26),
          backgroundColor: popoverBg,
          borderColor: [theme.accent[0], theme.accent[1], theme.accent[2], 0.32],
          position: "absolute",
          right: margin,
          top: sideTop,
          width: rightW,
          padding: 10,
          gap: 8,
          flexDirection: "column",
          zIndex: 350,
        },
        children: [
          {
            id: "upscale-pop-hdr",
            kind: "box",
            style: {
              width: "100%",
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
            },
            children: [
              {
                id: "upscale-pop-title",
                kind: "text",
                text: "3D 视口超采样",
                style: {
                  fontSize: theme.fontSizeSm,
                  fontWeight: "semibold",
                  color: theme.textPrimary,
                },
              },
              {
                id: "upscale-popover-close",
                kind: "button",
                style: {
                  width: 20,
                  height: 20,
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: 5,
                  hoverBackgroundColor: theme.bgHover,
                },
                children: [buildIcon("upscale-pop-close-ic", "close", theme.textMuted, 10)],
                onClick: () => {
                  state.openPopover = null;
                  state.dirty = true;
                },
              },
            ],
          },
          {
            id: "upscale-isolation-note",
            kind: "box",
            style: {
              width: "100%",
              padding: [6, 8],
              gap: 3,
              flexDirection: "column",
              borderRadius: 7,
              backgroundColor: theme.bgInput,
              borderColor: theme.borderSubtle,
              borderWidth: 1,
            },
            children: [
              {
                id: "upscale-iso-3d",
                kind: "text",
                text: main3d?.upscaling
                  ? `3D 视口: ${main3d.renderSize?.[0]}×${main3d.renderSize?.[1]} → ${state.physicalWidth}×${state.physicalHeight}`
                  : `3D 视口: 原生 ${state.physicalWidth}×${state.physicalHeight}`,
                style: {
                  fontSize: theme.fontSizeXs,
                  fontFamily: "mono",
                  color: theme.accentHover,
                },
              },
              {
                id: "upscale-iso-ui",
                kind: "text",
                text: `编辑器 UI: 独立原生 ${state.physicalWidth}×${state.physicalHeight} (不受超分影响)`,
                style: {
                  fontSize: theme.fontSizeXs,
                  color: theme.success,
                },
              },
            ],
          },
          {
            id: "upscale-backend-list",
            kind: "box",
            style: { width: "100%", flexDirection: "column", gap: 3 },
            children: upscalerChoices.map((u): UiNode => {
              const active = state.upscaleBackend === u.id;
              return {
                id: `editor-upscale-${u.id}`,
                kind: "button",
                style: {
                  width: "100%",
                  height: 28,
                  padding: [0, 8],
                  flexDirection: "row",
                  alignItems: "center",
                  justifyContent: "space-between",
                  borderRadius: 7,
                  backgroundColor: active ? theme.bgSelected : [0, 0, 0, 0],
                  hoverBackgroundColor: active ? theme.bgSelected : theme.bgHover,
                  borderColor: active
                    ? [theme.accent[0], theme.accent[1], theme.accent[2], 0.4]
                    : [0, 0, 0, 0],
                  borderWidth: active ? 1 : 0,
                },
                children: [
                  {
                    id: `upscale-opt-l-${u.id}`,
                    kind: "box",
                    style: { flexDirection: "row", alignItems: "center", gap: 8 },
                    children: [
                      {
                        id: `upscale-opt-dot-${u.id}`,
                        kind: "box",
                        style: {
                          width: 7,
                          height: 7,
                          borderRadius: 4,
                          backgroundColor: active ? theme.accent : theme.border,
                        },
                      },
                      {
                        id: `upscale-opt-title-${u.id}`,
                        kind: "text",
                        text: u.title,
                        style: {
                          fontSize: theme.fontSizeSm - 1,
                          fontWeight: active ? "semibold" : "normal",
                          color: active ? theme.textPrimary : theme.textSecondary,
                        },
                      },
                    ],
                  },
                  {
                    id: `upscale-opt-tag-${u.id}`,
                    kind: "text",
                    text: u.tag,
                    style: {
                      fontSize: theme.fontSizeXs,
                      fontFamily: "mono",
                      color: active ? theme.accentHover : theme.textMuted,
                    },
                  },
                ],
                onClick: () => applyUpscaling(u.id, state.upscaleQuality),
              };
            }),
          },
          {
            id: "upscale-quality-lbl",
            kind: "text",
            text: "画质档位",
            style: { fontSize: theme.fontSizeXs, color: theme.textMuted },
          },
          {
            id: "upscale-quality-row",
            kind: "box",
            style: {
              width: "100%",
              padding: 2,
              gap: 2,
              flexDirection: "row",
              borderRadius: 7,
              backgroundColor: theme.bgInput,
              borderColor: theme.borderSubtle,
              borderWidth: 1,
            },
            children: qualityChoices.map((q): UiNode => {
              const active = state.upscaleQuality === q.id;
              return {
                id: `editor-quality-${q.id}`,
                kind: "button",
                text: q.label,
                style: {
                  flexGrow: 1,
                  height: 22,
                  borderRadius: 5,
                  backgroundColor: active ? theme.accent : [0, 0, 0, 0],
                  hoverBackgroundColor: active ? theme.accent : theme.bgHover,
                  color: active ? [1, 1, 1, 1] : theme.textSecondary,
                  fontSize: theme.fontSizeXs,
                  fontWeight: active ? "semibold" : "normal",
                  textAlign: "center",
                },
                onClick: () => {
                  state.upscaleQuality = q.id;
                  if (state.upscaleBackend !== "none") {
                    applyUpscaling(state.upscaleBackend, q.id);
                  } else {
                    state.dirty = true;
                  }
                },
              };
            }),
          },
        ],
      };
    } else if (state.openPopover === "scale") {
      const presets = [0.8, 0.9, 1.0, 1.15, 1.25, 1.5];
      activePopoverNode = {
        id: "editor-scale-popover",
        kind: "box",
        style: {
          ...glassSurfaceStyle(theme, 12, 26),
          backgroundColor: popoverBg,
          borderColor: [theme.accent[0], theme.accent[1], theme.accent[2], 0.32],
          position: "absolute",
          right: margin,
          top: sideTop,
          width: rightW,
          padding: 10,
          gap: 8,
          flexDirection: "column",
          zIndex: 350,
        },
        children: [
          {
            id: "scale-pop-hdr",
            kind: "box",
            style: {
              width: "100%",
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
            },
            children: [
              {
                id: "scale-pop-title",
                kind: "text",
                text: "界面全局缩放",
                style: {
                  fontSize: theme.fontSizeSm,
                  fontWeight: "semibold",
                  color: theme.textPrimary,
                },
              },
              {
                id: "scale-popover-close",
                kind: "button",
                style: {
                  width: 20,
                  height: 20,
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: 5,
                  hoverBackgroundColor: theme.bgHover,
                },
                children: [buildIcon("scale-pop-close-ic", "close", theme.textMuted, 10)],
                onClick: () => {
                  state.openPopover = null;
                  state.dirty = true;
                },
              },
            ],
          },
          {
            id: "scale-stepper-row",
            kind: "box",
            style: {
              width: "100%",
              padding: 3,
              gap: 4,
              flexDirection: "row",
              alignItems: "center",
              borderRadius: 8,
              backgroundColor: theme.bgInput,
              borderColor: theme.borderSubtle,
              borderWidth: 1,
            },
            children: [
              {
                id: "editor-scale-dec",
                kind: "button",
                text: "−",
                style: {
                  width: 34,
                  height: 26,
                  borderRadius: 6,
                  backgroundColor: theme.glassCard,
                  hoverBackgroundColor: theme.bgHover,
                  color: theme.textPrimary,
                  fontSize: theme.fontSizeMd,
                  textAlign: "center",
                },
                onClick: () => setUiScale(state.uiScale - 0.1),
              },
              {
                id: "editor-scale-reset",
                kind: "button",
                text: `${uiScalePct}%`,
                style: {
                  flexGrow: 1,
                  height: 26,
                  borderRadius: 6,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: theme.bgHover,
                  color: theme.accentHover,
                  fontSize: theme.fontSizeSm,
                  fontFamily: "mono",
                  fontWeight: "semibold",
                  textAlign: "center",
                },
                onClick: () => setUiScale(1.0),
              },
              {
                id: "editor-scale-inc",
                kind: "button",
                text: "+",
                style: {
                  width: 34,
                  height: 26,
                  borderRadius: 6,
                  backgroundColor: theme.glassCard,
                  hoverBackgroundColor: theme.bgHover,
                  color: theme.textPrimary,
                  fontSize: theme.fontSizeMd,
                  textAlign: "center",
                },
                onClick: () => setUiScale(state.uiScale + 0.1),
              },
            ],
          },
          ...[0, 3].map(
            (rowStart): UiNode => ({
              id: `scale-preset-row-${rowStart}`,
              kind: "box",
              style: { width: "100%", flexDirection: "row", gap: 4 },
              children: presets.slice(rowStart, rowStart + 3).map((preset): UiNode => {
                const pct = Math.round(preset * 100);
                const active = Math.abs(state.uiScale - preset) < 0.01;
                return {
                  id: `editor-scale-preset-${pct}`,
                  kind: "button",
                  text: `${pct}%`,
                  style: {
                    flexGrow: 1,
                    height: 24,
                    borderRadius: 6,
                    backgroundColor: active ? theme.accent : theme.bgInput,
                    hoverBackgroundColor: active ? theme.accent : theme.bgHover,
                    color: active ? [1, 1, 1, 1] : theme.textSecondary,
                    fontSize: theme.fontSizeXs + 1,
                    fontFamily: "mono",
                    fontWeight: active ? "semibold" : "normal",
                    textAlign: "center",
                  },
                  onClick: () => setUiScale(preset),
                };
              }),
            }),
          ),
          {
            id: "scale-pop-hint",
            kind: "text",
            text: "快捷键 Ctrl+ / Ctrl− / Ctrl+0",
            style: { fontSize: theme.fontSizeXs, fontFamily: "mono", color: theme.textMuted },
          },
        ],
      };
    }

    const commandPalette: Optional<UiNode> = state.commandPaletteOpen
      ? {
          id: "editor-command-palette",
          kind: "box",
          style: {
            ...glassSurfaceStyle(theme, 14, 30),
            position: "absolute",
            left: Math.max(16, Math.round((state.width - 420) * 0.5)),
            top: Math.max(66, Math.round(state.height * 0.16)),
            width: Math.min(420, state.width - 32),
            padding: 8,
            gap: 4,
            flexDirection: "column",
            zIndex: 400,
          },
          children: [
            {
              id: "cmd-hdr",
              kind: "box",
              style: {
                width: "100%",
                height: 32,
                padding: [0, 8],
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
                borderColor: theme.borderSubtle,
                borderWidth: 1,
                borderRadius: 7,
                backgroundColor: theme.bgInput,
                margin: [0, 0, 4, 0],
              },
              children: [
                {
                  id: "cmd-hdr-left",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 7 },
                  children: [
                    buildIcon("cmd-hdr-ic", "command", theme.accentHover, 13),
                    {
                      id: "cmd-hdr-title",
                      kind: "text",
                      text: "快捷命令面板 Command Palette",
                      style: { fontSize: theme.fontSizeSm, color: theme.textSecondary },
                    },
                  ],
                },
                {
                  id: "cmd-btn-close",
                  kind: "button",
                  style: {
                    width: 22,
                    height: 22,
                    alignItems: "center",
                    justifyContent: "center",
                    borderRadius: 5,
                    hoverBackgroundColor: theme.bgHover,
                  },
                  children: [buildIcon("cmd-close-ic", "close", theme.textMuted, 11)],
                  onClick: () => {
                    state.commandPaletteOpen = false;
                    state.dirty = true;
                  },
                },
              ],
            },
            ...paletteActions.map(
              (act): UiNode => ({
                id: `cmd-action-${act.id}`,
                kind: "button",
                style: {
                  width: "100%",
                  height: 30,
                  padding: [0, 10],
                  flexDirection: "row",
                  alignItems: "center",
                  justifyContent: "space-between",
                  borderRadius: 7,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: theme.bgSelected,
                },
                children: [
                  {
                    id: `cmd-left-${act.id}`,
                    kind: "box",
                    style: { flexDirection: "row", alignItems: "center", gap: 8 },
                    children: [
                      buildIcon(`cmd-ic-${act.id}`, act.icon, theme.accentHover, 13),
                      {
                        id: `cmd-lbl-${act.id}`,
                        kind: "text",
                        text: act.label,
                        style: { fontSize: theme.fontSizeSm, color: theme.textPrimary },
                      },
                    ],
                  },
                  {
                    id: `cmd-sc-${act.id}`,
                    kind: "text",
                    text: act.shortcut,
                    style: {
                      fontSize: theme.fontSizeXs,
                      fontFamily: "mono",
                      color: theme.textMuted,
                    },
                  },
                ],
                onClick: () => {
                  state.commandPaletteOpen = false;
                  act.run();
                  state.dirty = true;
                },
              }),
            ),
          ],
        }
      : undefined;

    // ─── 8. Non-Blocking Top-Center Frosted-Glass Error Toast (Strict Zero-Fallback) ───
    const toastW = Math.min(440, Math.max(280, state.width - margin * 2));
    const errorNode: Optional<UiNode> = state.errorBanner
      ? {
          id: "editor-error-banner",
          kind: "button",
          style: {
            ...glassSurfaceStyle(theme, 11, 24),
            position: "absolute",
            left: Math.max(margin, Math.round((state.width - toastW) * 0.5)),
            top: sideTop,
            width: toastW,
            padding: [10, 12, 10, 16],
            gap: 10,
            flexDirection: "row",
            alignItems: "start",
            justifyContent: "space-between",
            borderColor: theme.danger,
            overflow: "clip",
            zIndex: 300,
          },
          children: [
            {
              id: "editor-error-accent",
              kind: "box",
              style: {
                position: "absolute",
                left: 0,
                top: 0,
                width: 4,
                height: "100%",
                backgroundColor: theme.danger,
              },
            },
            {
              id: "editor-error-col",
              kind: "box",
              style: { flexGrow: 1, flexDirection: "column", gap: 4 },
              children: [
                {
                  id: "editor-error-title",
                  kind: "text",
                  text: "超分后端不可用 · 请重新选择",
                  style: {
                    fontSize: theme.fontSizeSm,
                    fontWeight: "semibold",
                    color: theme.danger,
                  },
                },
                {
                  id: "editor-error-msg",
                  kind: "text",
                  text: wrapToastMessage(state.errorBanner, 46),
                  style: {
                    fontSize: theme.fontSizeXs + 1,
                    color: theme.textSecondary,
                  },
                },
              ],
            },
            buildIcon("editor-error-close", "close", theme.textMuted, 12),
          ],
          onClick: () => {
            state.errorBanner = undefined;
            state.dirty = true;
          },
        }
      : undefined;

    state.tree.root = {
      id: "gpu-editor-root",
      kind: "box",
      style: { position: "relative", width: "100%", height: "100%", backgroundColor: [0, 0, 0, 0] },
      children: [
        ...gizmoNodes,
        topBarRow,
        ...(leftIsland ? [leftIsland] : []),
        ...(rightIsland ? [rightIsland] : []),
        ...(slideUpDrawer ? [slideUpDrawer] : []),
        ...(bottomDockRow ? [bottomDockRow] : []),
        ...(activePopoverNode ? [activePopoverNode] : []),
        ...(commandPalette ? [commandPalette] : []),
        ...(errorNode ? [errorNode] : []),
      ],
    };
    state.tree.setScale(state.uiScale);
    state.tree.setViewport(state.width, state.height);
    state.dirty = false;
  };

  const editorSyncSystem = defineSystem({
    id: "icicle.gpuEditor.sync",
    on: Update,
    params: { w: world() },
    run({ w }) {
      const state = w.resource(GpuEditorStateResource);
      if (!state) return;
      const time = w.resource(Time);
      const dt = time?.dt ?? 1 / 60;
      state.frameCount += 1;
      state.lastDtMs = dt * 1000;
      state.frameHistoryMs.push(state.lastDtMs);
      if (state.frameHistoryMs.length > 40) state.frameHistoryMs.shift();

      if (state.timeline.playing) {
        state.timeline.time += dt;
        if (state.timeline.time > state.timeline.duration) {
          if (state.timeline.loop) {
            state.timeline.time %= state.timeline.duration;
          } else {
            state.timeline.time = state.timeline.duration;
            state.timeline.playing = false;
          }
        }
        applyTimelineToWorld(w, state);
        state.dirty = true;
      }

      const views = w.resource(RenderViews);
      const winTarget = views?.targets.windows.get(windowId);
      if (
        winTarget &&
        (winTarget.width !== state.physicalWidth || winTarget.height !== state.physicalHeight)
      ) {
        state.physicalWidth = winTarget.width;
        state.physicalHeight = winTarget.height;
        state.width = Math.max(320, Math.round(winTarget.width / state.uiScale));
        state.height = Math.max(200, Math.round(winTarget.height / state.uiScale));
        state.tree.setScale(state.uiScale);
        state.tree.setViewport(state.width, state.height);
        state.dirty = true;
      }

      if (state.dirty || state.frameCount % 15 === 1) {
        rebuildEditorUi(w, state);
      }
    },
  });

  return definePlugin({
    name: "icicle.gpu_editor",
    requires: [UiPlugin],
    register: [GpuEditorStateResource, editorSyncSystem],
    start({ world: w }) {
      const views = w.resource(RenderViews);
      const winSize = views?.targets.windows.get(windowId);
      const physicalWidth = winSize?.width ?? 1280;
      const physicalHeight = winSize?.height ?? 720;
      const uiScale =
        Math.round(Math.max(0.75, Math.min(1.75, options.uiScale ?? 1.0)) * 100) / 100;
      const width = Math.max(320, Math.round(physicalWidth / uiScale));
      const height = Math.max(200, Math.round(physicalHeight / uiScale));

      const state: GpuEditorState = {
        dock: createDefaultEditorDock(),
        theme: options.theme === "light" ? lightEditorTheme : darkEditorTheme,
        workspace: "scene",
        rightTab: "inspector",
        activeDrawer: null,
        openPopover: null,
        uiScale,
        physicalWidth,
        physicalHeight,
        leftCollapsed: false,
        rightCollapsed: false,
        zenMode: false,
        commandPaletteOpen: false,
        entityTypeFilter: "all",
        openMenuId: null,
        selectedEntity: null,
        hierarchyFilter: "",
        gizmoMode: "translate",
        undo: new EditorUndoStack(),
        timeline: createTimelineState(5.0),
        vfxGraph: createDefaultVfxGraph(),
        material: createDefaultMaterialState(),
        hierarchyScrollY: 0,
        inspectorScrollY: 0,
        bottomScrollY: 0,
        transformExpanded: true,
        upscaleExpanded: true,
        playing: true,
        viewMode: "lit",
        upscaleBackend: "none",
        upscaleQuality: "quality",
        errorBanner: undefined,
        logs: [
          "[Editor] Icicle 浮窗毛玻璃工作台已就绪 (WebGPU Backdrop Blur · FreeType OFL · 独立原生渲染)",
        ],
        frameHistoryMs: Array.from({ length: 40 }, () => 8.4),
        viewportRect: { x: 0, y: 0, width, height },
        width,
        height,
        tree: new UiTree(
          { id: "gpu-editor-root", kind: "box", style: { width: "100%", height: "100%" } },
          width,
          height,
          uiScale,
        ),
        dirty: true,
        frameCount: 0,
        lastDtMs: 16.67,
      };
      w.insertResource(GpuEditorStateResource, state);

      // Spawn the native-resolution GPU UI HUD overlay camera for the editor workbench.
      w.spawn(...uiHudCamera({ order: 200 }), [Transform, {}]);

      const applyScaleShortcut = (nextScale: number) => {
        const clamped = Math.round(Math.max(0.75, Math.min(1.75, nextScale)) * 100) / 100;
        if (clamped === state.uiScale) return;
        state.uiScale = clamped;
        state.width = Math.max(320, Math.round(state.physicalWidth / clamped));
        state.height = Math.max(200, Math.round(state.physicalHeight / clamped));
        state.tree.setScale(clamped);
        state.tree.setViewport(state.width, state.height);
        state.dirty = true;
      };

      const ui = w.resource(UiRuntime);
      if (ui) {
        const surface = ui.setWindowUi(windowId, state.tree);
        const ctrl = surface.controller;
        ctrl?.registerShortcut("W", () => {
          state.gizmoMode = "translate";
          state.dirty = true;
        });
        ctrl?.registerShortcut("E", () => {
          state.gizmoMode = "rotate";
          state.dirty = true;
        });
        ctrl?.registerShortcut("R", () => {
          state.gizmoMode = "scale";
          state.dirty = true;
        });
        ctrl?.registerShortcut("Ctrl+Z", () => {
          state.undo.undo();
          state.dirty = true;
        });
        ctrl?.registerShortcut("Ctrl+Y", () => {
          state.undo.redo();
          state.dirty = true;
        });
        ctrl?.registerShortcut("Ctrl+Shift+Z", () => {
          state.undo.redo();
          state.dirty = true;
        });
        ctrl?.registerShortcut("Ctrl+=", () => applyScaleShortcut(state.uiScale + 0.1));
        ctrl?.registerShortcut("Ctrl++", () => applyScaleShortcut(state.uiScale + 0.1));
        ctrl?.registerShortcut("Ctrl+-", () => applyScaleShortcut(state.uiScale - 0.1));
        ctrl?.registerShortcut("Ctrl+0", () => applyScaleShortcut(1.0));
        ctrl?.registerShortcut("Ctrl+K", () => {
          state.openPopover = null;
          state.commandPaletteOpen = !state.commandPaletteOpen;
          state.dirty = true;
        });
        ctrl?.registerShortcut("F11", () => {
          state.openPopover = null;
          state.zenMode = !state.zenMode;
          state.dirty = true;
        });
        ctrl?.registerShortcut("F5", () => {
          state.playing = !state.playing;
          state.dirty = true;
        });
        ctrl?.registerShortcut("Escape", () => {
          if (state.openPopover !== null) {
            state.openPopover = null;
            state.dirty = true;
          } else if (state.commandPaletteOpen) {
            state.commandPaletteOpen = false;
            state.dirty = true;
          } else if (state.activeDrawer !== null) {
            state.activeDrawer = null;
            state.dirty = true;
          }
        });
        ctrl?.registerShortcut("Delete", () => {
          if (state.selectedEntity !== null && w.alive(state.selectedEntity)) {
            w.despawn(state.selectedEntity);
            state.selectedEntity = null;
            state.dirty = true;
          }
        });
      }

      rebuildEditorUi(w, state);
    },
  });
}
