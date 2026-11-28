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
import { buildDockUi, type DockNode, setDockActiveTab } from "./dock.ts";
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
  buildMenuBar,
  buildProfilerBar,
  buildScrollView,
  buildTreeView,
  buildVec3Field,
  type MenuSpec,
  type TreeItemSpec,
} from "./widgets.ts";

/** View Modes offered by the self-hosted GPU Editor, matching `@icicle-engine/render`. */
export const editorViewModes: readonly ViewMode[] = viewModes;

export type EditorWorkspaceMode = "scene" | "lookdev" | "vfx" | "anim";
export type EditorDrawerTab = "assets" | "timeline" | "vfx-graph" | "profiler" | "console";
export type EditorRightTab = "inspector" | "material";
export type EditorEntityTypeFilter = "all" | "camera" | "mesh";
export type EditorAssetFolder = "all" | "scenes" | "models" | "materials" | "vfx";

export interface GpuEditorOptions {
  /** Window id hosting the GPU Editor; defaults to `"main"`. */
  readonly window?: Optional<string>;
  /** Initial color theme; defaults to `"dark"`. */
  readonly theme?: Optional<"dark" | "light">;
  /** Initial global UI scale factor (`0.75` .. `1.75`); defaults to `1.0`. */
  readonly uiScale?: Optional<number>;
  /** Optional list of project asset labels shown in the Project Browser. */
  readonly assetLabels?: Optional<readonly string[]>;
  /** Optional custom spawn callback for the Hierarchy Create button. */
  readonly onSpawnEntity?: Optional<(world: World) => Entity>;
}

export interface GpuEditorState {
  dock: DockNode;
  theme: UiTheme;
  workspace: EditorWorkspaceMode;
  rightTab: EditorRightTab;
  activeDrawer: Nullable<EditorDrawerTab>;
  assetFolder: EditorAssetFolder;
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
  lastSyncedCamViewport: string;
  lastMain3dViewportKey: string;
  width: number;
  height: number;
  tree: UiTree;
  dirty: boolean;
  frameCount: number;
  lastDtMs: number;
}

export const GpuEditorStateResource: ObjectResource<GpuEditorState> =
  defineObjectResource<GpuEditorState>("icicle.GpuEditorState", { state: false });

/**
 * Authentic Unity 6 Default Dock Layout:
 * - Left/Center (78%) split vertically into Top (70%: Hierarchy 22% | Scene/Game 78%)
 *   and Bottom (30%: Project | Console | Animation | VFX | Profiler)
 * - Right (22%, full height): Inspector | Material
 */
export function createDefaultEditorDock(): DockNode {
  return {
    kind: "split",
    id: "root-h",
    direction: "horizontal",
    ratio: 0.77,
    first: {
      kind: "split",
      id: "main-v",
      direction: "vertical",
      ratio: 0.69,
      first: {
        kind: "split",
        id: "top-h",
        direction: "horizontal",
        ratio: 0.22,
        first: {
          kind: "tabs",
          id: "hierarchy-group",
          tabs: [{ id: "hierarchy", title: "层级 Hierarchy" }],
          activeTabId: "hierarchy",
        },
        second: {
          kind: "tabs",
          id: "viewport-group",
          transparentBody: true,
          tabs: [
            { id: "viewport", title: "场景 Scene" },
            { id: "game", title: "游戏 Game" },
          ],
          activeTabId: "viewport",
        },
      },
      second: {
        kind: "tabs",
        id: "bottom-group",
        tabs: [
          { id: "assets", title: "项目 Project" },
          { id: "console", title: "控制台 Console" },
          { id: "timeline", title: "时间轴 Animation" },
          { id: "vfx-graph", title: "特效图 VFX" },
          { id: "profiler", title: "性能 Profiler" },
        ],
        activeTabId: "assets",
      },
    },
    second: {
      kind: "tabs",
      id: "inspector-group",
      tabs: [
        { id: "inspector", title: "检视器 Inspector" },
        { id: "material", title: "材质 Material" },
      ],
      activeTabId: "inspector",
    },
  };
}

function findActiveTabInGroup(root: DockNode, groupId: string): Optional<string> {
  if (root.kind === "tabs") return root.id === groupId ? root.activeTabId : undefined;
  return findActiveTabInGroup(root.first, groupId) ?? findActiveTabInGroup(root.second, groupId);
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

function syncSceneCameraViewport(
  w: World,
  state: GpuEditorState,
  vpRect: LayoutRect,
  windowId: string,
): void {
  const views = w.resource(RenderViews);
  const main3d = views?.views.find((v) => v.window === windowId && v.path.id !== "icicle.ui");
  if (!main3d) return;
  const cam = w.get(main3d.camera, Camera);
  if (!cam) return;

  const physW = Math.max(1, state.physicalWidth);
  const physH = Math.max(1, state.physicalHeight);
  const s = state.uiScale;
  const fx = Math.max(0, Math.min(0.95, (vpRect.x * s) / physW));
  const fy = Math.max(0, Math.min(0.95, (vpRect.y * s) / physH));
  const fw = Math.max(0.05, Math.min(1 - fx, (vpRect.width * s) / physW));
  const fh = Math.max(0.05, Math.min(1 - fy, (vpRect.height * s) / physH));
  const key = `${fx.toFixed(4)},${fy.toFixed(4)},${fw.toFixed(4)},${fh.toFixed(4)}`;
  if (key === state.lastSyncedCamViewport) return;
  state.lastSyncedCamViewport = key;
  w.insert(main3d.camera, Camera, { ...cam, viewport: [fx, fy, fw, fh] });
}

/**
 * Unity 6-inspired professional docked GPU Editor workbench built on `@icicle-engine/ui`:
 * - Opaque high-contrast Unity Dark (`#383838` / `#282828` / `#2C5D87`) & Unity Light palettes
 * - Top Menu Bar + Unity 6 Main Toolbar (centered Play/Pause/Step + clean Upscaler & UI Zoom popovers)
 * - Draggable 4-Pane Dock Layout: Left Hierarchy (22px zebra tree) | Center Scene/Game (3D camera bound
 *   strictly inside the Scene pane) | Bottom Project (2-column folder tree + tile grid) / Console /
 *   Animation / VFX / Profiler | Full-Height Right Inspector (flat foldouts + bottom 3D Material preview)
 * - Engine-level global HiDPI UI scaling (`75%–175%`) & strict native UI isolation from 3D upscaling
 */
export function createGpuEditorPlugin(options: GpuEditorOptions = {}): Plugin {
  const windowId = options.window ?? "main";
  const assetLabels = options.assetLabels ?? [
    "scenes/main.iscene",
    "models/citadel.glb",
    "materials/pbr_hero.imaterial",
    "materials/obsidian.imaterial",
    "vfx/campfire.ivfx",
    "vfx/explosion.ivfx",
    "vfx/magic_portal.ivfx",
    "vfx/weather_snow.ivfx",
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
    const compact = state.width < 1050;
    const menuBarH = 24;
    const toolbarH = 34;
    const statusBarH = 22;
    const topChromeH = menuBarH + toolbarH;
    const dockBounds: LayoutRect = {
      x: 0,
      y: topChromeH,
      width: state.width,
      height: Math.max(120, state.height - topChromeH - statusBarH),
    };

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
      logMsg(`[UI] 编辑器界面缩放: ${Math.round(clamped * 100)}% (原生 HiDPI)`);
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
        logMsg(`[Upscale] 3D 视口超分已切换至 ${backend} (${quality})`);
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

    const activateBottomTab = (tab: EditorDrawerTab) => {
      state.activeDrawer = tab;
      state.dock = setDockActiveTab(state.dock, "bottom-group", tab);
      state.zenMode = false;
      state.dirty = true;
    };

    const activateRightTab = (tab: EditorRightTab) => {
      state.rightTab = tab;
      state.dock = setDockActiveTab(state.dock, "inspector-group", tab);
      state.zenMode = false;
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
    const uiScalePct = Math.round(state.uiScale * 100);
    const main3d = views?.views.find((v) => v.window === windowId && v.path.id !== "icicle.ui");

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
        ? "超分: 原生"
        : `${activeUpscalerMeta.shortLabel} · ${activeQualityMeta.label}`;

    // ─── 1. Unity 6 Top Menu Bar (24px) ───
    const menus: readonly MenuSpec[] = [
      {
        id: "file",
        label: "文件",
        items: [
          { id: "new-entity", label: "新建 3D 实体", shortcut: "Ctrl+N", onSelect: spawnNewEntity },
          { id: "sep-f1", label: "", separator: true },
          {
            id: "reset-layout",
            label: "恢复默认 Unity 布局",
            onSelect: () => {
              state.dock = createDefaultEditorDock();
              state.zenMode = false;
              state.dirty = true;
            },
          },
        ],
      },
      {
        id: "edit",
        label: "编辑",
        items: [
          {
            id: "undo",
            label: "撤销",
            shortcut: "Ctrl+Z",
            disabled: !state.undo.canUndo,
            onSelect: () => {
              state.undo.undo();
              state.dirty = true;
            },
          },
          {
            id: "redo",
            label: "重做",
            shortcut: "Ctrl+Y",
            disabled: !state.undo.canRedo,
            onSelect: () => {
              state.undo.redo();
              state.dirty = true;
            },
          },
          { id: "sep-e1", label: "", separator: true },
          {
            id: "delete",
            label: "删除选中实体",
            shortcut: "Del",
            disabled: state.selectedEntity === null,
            onSelect: deleteSelectedEntity,
          },
        ],
      },
      {
        id: "gameobject",
        label: "实体",
        items: [
          { id: "go-empty", label: "新建空实体", onSelect: spawnNewEntity },
          {
            id: "go-reset",
            label: "重置选中变换",
            disabled: state.selectedEntity === null,
            onSelect: () => {
              if (state.selectedEntity !== null) {
                mutateTransformUndoable(
                  state.selectedEntity,
                  "重置变换",
                  `reset-${state.selectedEntity}`,
                  { translation: [0, 0, 0], scale: [1, 1, 1] },
                );
              }
            },
          },
        ],
      },
      {
        id: "window",
        label: "窗口",
        items: [
          { id: "win-assets", label: "项目 Project", onSelect: () => activateBottomTab("assets") },
          {
            id: "win-console",
            label: "控制台 Console",
            onSelect: () => activateBottomTab("console"),
          },
          {
            id: "win-anim",
            label: "时间轴 Animation",
            onSelect: () => activateBottomTab("timeline"),
          },
          {
            id: "win-vfx",
            label: "特效图 VFX Graph",
            onSelect: () => activateBottomTab("vfx-graph"),
          },
          { id: "win-prof", label: "性能 Profiler", onSelect: () => activateBottomTab("profiler") },
          { id: "sep-w1", label: "", separator: true },
          { id: "win-mat", label: "材质 Material", onSelect: () => activateRightTab("material") },
          {
            id: "win-zen",
            label: state.zenMode ? "退出场景最大化" : "最大化场景视图",
            shortcut: "F11",
            onSelect: () => {
              state.zenMode = !state.zenMode;
              state.dirty = true;
            },
          },
        ],
      },
      {
        id: "theme",
        label: "外观",
        items: [
          {
            id: "theme-dark",
            label: "Unity 深色主题 (Pro)",
            checked: theme.name === "icicle-dark",
            onSelect: () => {
              state.theme = darkEditorTheme;
              state.dirty = true;
            },
          },
          {
            id: "theme-light",
            label: "Unity 浅色主题",
            checked: theme.name === "icicle-light",
            onSelect: () => {
              state.theme = lightEditorTheme;
              state.dirty = true;
            },
          },
          { id: "sep-t1", label: "", separator: true },
          {
            id: "zoom-100",
            label: "界面缩放 100%",
            shortcut: "Ctrl+0",
            onSelect: () => setUiScale(1),
          },
          { id: "zoom-125", label: "界面缩放 125%", onSelect: () => setUiScale(1.25) },
        ],
      },
    ];

    const menuBar = buildMenuBar({
      id: "editor-menubar",
      menus,
      openMenuId: state.openMenuId,
      onToggleMenu: (next) => {
        state.openPopover = null;
        state.openMenuId = next;
        state.dirty = true;
      },
      brandNode: {
        id: "editor-brand-box",
        kind: "box",
        style: { flexDirection: "row", alignItems: "center", gap: 5, padding: [0, 6, 0, 2] },
        children: [
          buildIcon("editor-brand-ic", "brand", theme.accent, 13),
          {
            id: "editor-brand-lbl",
            kind: "text",
            text: "Icicle",
            style: { fontSize: theme.fontSizeSm, fontWeight: "bold", color: theme.textPrimary },
          },
        ],
      },
      rightItems: [
        {
          id: "editor-btn-cmd",
          kind: "button",
          style: {
            height: 18,
            padding: [0, 7],
            gap: 4,
            flexDirection: "row",
            alignItems: "center",
            borderRadius: 3,
            backgroundColor: theme.bgInput,
            hoverBackgroundColor: theme.bgHover,
            borderColor: theme.border,
            borderWidth: 1,
          },
          children: [
            buildIcon("editor-ic-cmd", "search", theme.textMuted, 10),
            {
              id: "editor-lbl-cmd",
              kind: "text",
              text: "快捷命令 Ctrl+K",
              style: { fontSize: theme.fontSizeXs, color: theme.textSecondary },
            },
          ],
          onClick: () => {
            state.openMenuId = null;
            state.openPopover = null;
            state.commandPaletteOpen = !state.commandPaletteOpen;
            state.dirty = true;
          },
        },
      ],
      theme,
    });

    // ─── 2. Unity 6 Main Toolbar (34px): Tools Left | Play/Pause/Step Center | Render/Scale Right ───
    const gizmoTools: readonly {
      readonly id: GizmoMode;
      readonly icon: EditorIconName;
      readonly key: string;
    }[] = [
      { id: "translate", icon: "move", key: "W" },
      { id: "rotate", icon: "rotate", key: "E" },
      { id: "scale", icon: "scale", key: "R" },
    ];

    const mainToolbar: UiNode = {
      id: "editor-topbar",
      kind: "box",
      style: {
        width: "100%",
        height: toolbarH,
        padding: [0, 8],
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "space-between",
        backgroundColor: theme.bgHeader,
        borderColor: theme.border,
        borderWidth: 1,
      },
      children: [
        // Left: Unity Transform tools + Undo/Redo
        {
          id: "tb-left",
          kind: "box",
          style: { flexDirection: "row", alignItems: "center", gap: 6 },
          children: [
            {
              id: "tb-gizmo-group",
              kind: "box",
              style: {
                flexDirection: "row",
                alignItems: "center",
                gap: 1,
                padding: 2,
                borderRadius: theme.radiusSm,
                backgroundColor: theme.bgInput,
                borderColor: theme.border,
                borderWidth: 1,
              },
              children: gizmoTools.map((g): UiNode => {
                const active = state.gizmoMode === g.id;
                return {
                  id: `editor-gizmo-${g.id}`,
                  kind: "button",
                  style: {
                    height: 22,
                    padding: [0, compact ? 5 : 7],
                    gap: 4,
                    flexDirection: "row",
                    alignItems: "center",
                    borderRadius: 2,
                    backgroundColor: active ? theme.bgSelected : [0, 0, 0, 0],
                    hoverBackgroundColor: active ? theme.bgSelected : theme.bgHover,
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
            },
            {
              id: "tb-undo-group",
              kind: "box",
              style: {
                flexDirection: "row",
                alignItems: "center",
                gap: 1,
                padding: 2,
                borderRadius: theme.radiusSm,
                backgroundColor: theme.bgInput,
                borderColor: theme.border,
                borderWidth: 1,
              },
              children: [
                {
                  id: "editor-btn-undo",
                  kind: "button",
                  disabled: !state.undo.canUndo,
                  style: {
                    width: 24,
                    height: 22,
                    alignItems: "center",
                    justifyContent: "center",
                    borderRadius: 2,
                    backgroundColor: [0, 0, 0, 0],
                    hoverBackgroundColor: theme.bgHover,
                    opacity: state.undo.canUndo ? 1 : 0.35,
                  },
                  children: [buildIcon("editor-ic-undo", "undo", theme.textSecondary, 11)],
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
                    width: 24,
                    height: 22,
                    alignItems: "center",
                    justifyContent: "center",
                    borderRadius: 2,
                    backgroundColor: [0, 0, 0, 0],
                    hoverBackgroundColor: theme.bgHover,
                    opacity: state.undo.canRedo ? 1 : 0.35,
                  },
                  children: [buildIcon("editor-ic-redo", "redo", theme.textSecondary, 11)],
                  onClick: () => {
                    state.undo.redo();
                    state.dirty = true;
                  },
                },
              ],
            },
          ],
        },
        // Center: Iconic Unity 6 Segmented Play / Pause / Step Transport Cluster
        {
          id: "tb-center-transport",
          kind: "box",
          style: {
            flexDirection: "row",
            alignItems: "center",
            gap: 1,
            padding: 2,
            borderRadius: theme.radiusSm,
            backgroundColor: theme.bgInput,
            borderColor: theme.border,
            borderWidth: 1,
          },
          children: [
            {
              id: "editor-btn-play",
              kind: "button",
              style: {
                width: 34,
                height: 22,
                alignItems: "center",
                justifyContent: "center",
                borderRadius: 2,
                backgroundColor: state.playing ? theme.bgSelected : theme.bgSurface,
                hoverBackgroundColor: state.playing ? theme.accent : theme.bgHover,
              },
              children: [
                buildIcon(
                  "editor-ic-play",
                  "play",
                  state.playing ? [1, 1, 1, 1] : theme.textPrimary,
                  11,
                ),
              ],
              onClick: () => {
                state.playing = !state.playing;
                state.dirty = true;
              },
            },
            {
              id: "editor-btn-pause",
              kind: "button",
              style: {
                width: 30,
                height: 22,
                alignItems: "center",
                justifyContent: "center",
                borderRadius: 2,
                backgroundColor: !state.playing ? theme.bgSelected : theme.bgSurface,
                hoverBackgroundColor: !state.playing ? theme.accent : theme.bgHover,
              },
              children: [
                buildIcon(
                  "editor-ic-pause",
                  "pause",
                  !state.playing ? [1, 1, 1, 1] : theme.textSecondary,
                  11,
                ),
              ],
              onClick: () => {
                state.playing = false;
                state.dirty = true;
              },
            },
            {
              id: "editor-btn-step",
              kind: "button",
              style: {
                width: 28,
                height: 22,
                alignItems: "center",
                justifyContent: "center",
                borderRadius: 2,
                backgroundColor: theme.bgSurface,
                hoverBackgroundColor: theme.bgHover,
              },
              children: [buildIcon("editor-ic-step", "chevronRight", theme.textSecondary, 11)],
              onClick: () => {
                state.timeline.time = (state.timeline.time + 1 / 60) % state.timeline.duration;
                applyTimelineToWorld(w, state);
                state.dirty = true;
              },
            },
          ],
        },
        // Right: Sleek Upscaler Popover + UI Zoom Popover + Maximize + Theme
        {
          id: "tb-right",
          kind: "box",
          style: { flexDirection: "row", alignItems: "center", gap: 5 },
          children: [
            {
              id: "editor-btn-upscale-menu",
              kind: "button",
              style: {
                height: 24,
                padding: [0, 8],
                gap: 5,
                flexDirection: "row",
                alignItems: "center",
                borderRadius: theme.radiusSm,
                backgroundColor:
                  state.openPopover === "upscale" || state.upscaleBackend !== "none"
                    ? theme.bgSelected
                    : theme.bgSurface,
                hoverBackgroundColor:
                  state.openPopover === "upscale" || state.upscaleBackend !== "none"
                    ? theme.accent
                    : theme.bgHover,
                borderColor: theme.border,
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
                        ? [1, 1, 1, 1]
                        : theme.textPrimary,
                  },
                },
                buildIcon(
                  "editor-ic-upscale-chev",
                  "chevronDown",
                  state.openPopover === "upscale" || state.upscaleBackend !== "none"
                    ? [1, 1, 1, 0.9]
                    : theme.textMuted,
                  9,
                ),
              ],
              onClick: () => {
                state.openMenuId = null;
                state.openPopover = state.openPopover === "upscale" ? null : "upscale";
                state.dirty = true;
              },
            },
            {
              id: "editor-btn-scale-menu",
              kind: "button",
              style: {
                height: 24,
                padding: [0, 7],
                gap: 4,
                flexDirection: "row",
                alignItems: "center",
                borderRadius: theme.radiusSm,
                backgroundColor:
                  state.openPopover === "scale" || uiScalePct !== 100
                    ? theme.bgSelected
                    : theme.bgSurface,
                hoverBackgroundColor:
                  state.openPopover === "scale" || uiScalePct !== 100
                    ? theme.accent
                    : theme.bgHover,
                borderColor: theme.border,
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
                    color:
                      state.openPopover === "scale" || uiScalePct !== 100
                        ? [1, 1, 1, 1]
                        : theme.textPrimary,
                  },
                },
                buildIcon(
                  "editor-ic-scale-chev",
                  "chevronDown",
                  state.openPopover === "scale" || uiScalePct !== 100
                    ? [1, 1, 1, 0.9]
                    : theme.textMuted,
                  9,
                ),
              ],
              onClick: () => {
                state.openMenuId = null;
                state.openPopover = state.openPopover === "scale" ? null : "scale";
                state.dirty = true;
              },
            },
            {
              id: "editor-btn-zen",
              kind: "button",
              style: {
                width: 24,
                height: 24,
                alignItems: "center",
                justifyContent: "center",
                borderRadius: theme.radiusSm,
                backgroundColor: state.zenMode ? theme.bgSelected : theme.bgSurface,
                hoverBackgroundColor: state.zenMode ? theme.accent : theme.bgHover,
                borderColor: theme.border,
                borderWidth: 1,
              },
              children: [
                buildIcon(
                  "editor-ic-zen",
                  "focus",
                  state.zenMode ? [1, 1, 1, 1] : theme.textSecondary,
                  12,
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
                width: 24,
                height: 24,
                alignItems: "center",
                justifyContent: "center",
                borderRadius: theme.radiusSm,
                backgroundColor: theme.bgSurface,
                hoverBackgroundColor: theme.bgHover,
                borderColor: theme.border,
                borderWidth: 1,
              },
              children: [
                buildIcon(
                  "editor-ic-theme",
                  theme.name === "icicle-dark" ? "sun" : "moon",
                  theme.textSecondary,
                  12,
                ),
              ],
              onClick: () => {
                state.theme =
                  state.theme.name === "icicle-dark" ? lightEditorTheme : darkEditorTheme;
                state.dirty = true;
              },
            },
          ],
        },
      ],
    };

    // ─── 3. Unity 6 Dockable 4-Pane Workspace ───
    const renderPanel = (tabId: string, rect: LayoutRect): readonly UiNode[] => {
      // ── 3a. Hierarchy (Unity Left Panel) ──
      if (tabId === "hierarchy") {
        const subBarH = 28;
        const chipsH = 22;
        const typeChips: readonly {
          readonly id: EditorEntityTypeFilter;
          readonly label: string;
        }[] = [
          { id: "all", label: "全部" },
          { id: "camera", label: "相机" },
          { id: "mesh", label: "网格" },
        ];
        return [
          {
            id: "hier-subbar",
            kind: "box",
            style: {
              width: rect.width,
              height: subBarH,
              padding: [0, 6],
              gap: 5,
              flexDirection: "row",
              alignItems: "center",
              backgroundColor: theme.bgSurface,
              borderColor: theme.border,
              borderWidth: 1,
              flexShrink: 0,
            },
            children: [
              {
                id: "hier-btn-spawn",
                kind: "button",
                style: {
                  width: 22,
                  height: 20,
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: theme.radiusSm,
                  backgroundColor: theme.bgInput,
                  hoverBackgroundColor: theme.bgHover,
                  borderColor: theme.border,
                  borderWidth: 1,
                  flexShrink: 0,
                },
                children: [buildIcon("hier-ic-plus", "plus", theme.textPrimary, 10)],
                onClick: spawnNewEntity,
              },
              {
                id: "hier-search-wrap",
                kind: "box",
                style: {
                  flexGrow: 1,
                  height: 20,
                  padding: [0, 6],
                  gap: 4,
                  flexDirection: "row",
                  alignItems: "center",
                  borderRadius: 10,
                  backgroundColor: theme.bgInput,
                  borderColor: theme.border,
                  borderWidth: 1,
                },
                children: [
                  buildIcon("hier-search-ic", "search", theme.textMuted, 10),
                  {
                    id: "hier-search",
                    kind: "input",
                    text: state.hierarchyFilter,
                    placeholder: "搜索...",
                    style: {
                      flexGrow: 1,
                      height: 18,
                      color: theme.textPrimary,
                      fontSize: theme.fontSizeXs + 1,
                    },
                    onChange: (next) => {
                      state.hierarchyFilter = next;
                      state.hierarchyScrollY = 0;
                      state.dirty = true;
                    },
                  },
                ],
              },
            ],
          },
          {
            id: "hier-filter-row",
            kind: "box",
            style: {
              width: rect.width,
              height: chipsH,
              padding: [0, 6],
              gap: 4,
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
              backgroundColor: theme.glassCard,
              borderColor: theme.borderSubtle,
              borderWidth: 1,
              flexShrink: 0,
            },
            children: [
              {
                id: "hier-type-chips",
                kind: "box",
                style: { flexDirection: "row", alignItems: "center", gap: 3 },
                children: typeChips.map((chip): UiNode => {
                  const active = state.entityTypeFilter === chip.id;
                  return {
                    id: `hier-filter-${chip.id}`,
                    kind: "button",
                    text: chip.label,
                    style: {
                      height: 16,
                      padding: [0, 6],
                      borderRadius: 2,
                      backgroundColor: active ? theme.bgSelected : [0, 0, 0, 0],
                      hoverBackgroundColor: active ? theme.bgSelected : theme.bgHover,
                      color: active ? [1, 1, 1, 1] : theme.textMuted,
                      fontSize: theme.fontSizeXs,
                    },
                    onClick: () => {
                      state.entityTypeFilter = chip.id;
                      state.hierarchyScrollY = 0;
                      state.dirty = true;
                    },
                  };
                }),
              },
              {
                id: "hier-count-lbl",
                kind: "text",
                text: `${entityItems.length}`,
                style: { fontSize: theme.fontSizeXs, fontFamily: "mono", color: theme.textMuted },
              },
            ],
          },
          buildTreeView({
            id: "editor-hierarchy-tree",
            items: entityItems,
            selectedId: state.selectedEntity !== null ? String(state.selectedEntity) : null,
            width: rect.width,
            height: Math.max(40, rect.height - subBarH - chipsH),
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
        ];
      }

      // ── 3b. Scene / Game 3D Viewport (Unobstructed 3D Canvas + Compact Unity Scene Strip) ──
      if (tabId === "viewport" || tabId === "game") {
        const gizmoNodes: UiNode[] = [];
        if (
          tabId === "viewport" &&
          main3d &&
          state.selectedEntity !== null &&
          w.alive(state.selectedEntity)
        ) {
          const selEntity = state.selectedEntity;
          const selTx = w.get(selEntity, Transform);
          if (selTx) {
            gizmoNodes.push(
              ...buildTransformGizmoUi({
                view: main3d,
                viewportRect: rect,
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
                      { translation: next },
                    );
                  } else if (state.gizmoMode === "scale") {
                    const next: [number, number, number] = [...cur.scale];
                    next[idx] = Math.max(0.05, next[idx] + delta);
                    mutateTransformUndoable(
                      selEntity,
                      `缩放 ${axis.toUpperCase()}`,
                      `gizmo-scale-${selEntity}-${axis}`,
                      { scale: next },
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
                      { rotation: rot },
                    );
                  }
                },
              }),
            );
          }
        }

        const sceneBarBg: UiColor =
          theme.name === "icicle-dark" ? [0.16, 0.16, 0.16, 0.92] : [0.8, 0.8, 0.8, 0.92];
        const sceneOverlayBar: UiNode = {
          id: "vp-scene-toolbar",
          kind: "box",
          style: {
            position: "absolute",
            left: 0,
            top: 0,
            width: rect.width,
            height: 24,
            padding: [0, 8],
            flexDirection: "row",
            alignItems: "center",
            justifyContent: "space-between",
            backgroundColor: sceneBarBg,
            borderColor: theme.border,
            borderWidth: 1,
            zIndex: 80,
          },
          children: [
            {
              id: "vp-bar-left",
              kind: "box",
              style: { flexDirection: "row", alignItems: "center", gap: 6 },
              children: [
                {
                  id: "vp-viewmode-btn",
                  kind: "button",
                  text: `${state.viewMode.toUpperCase()} ▾`,
                  style: {
                    height: 18,
                    padding: [0, 7],
                    borderRadius: 2,
                    backgroundColor: theme.bgSurface,
                    hoverBackgroundColor: theme.bgHover,
                    borderColor: theme.border,
                    borderWidth: 1,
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
                {
                  id: "vp-mode-tag",
                  kind: "text",
                  text: tabId === "game" ? "Game View" : "3D · Shaded · Gizmos",
                  style: { fontSize: theme.fontSizeXs, color: theme.textMuted },
                },
              ],
            },
            {
              id: "vp-bar-right",
              kind: "box",
              style: { flexDirection: "row", alignItems: "center", gap: 8 },
              children: [
                {
                  id: "vp-res-badge",
                  kind: "text",
                  text: main3d?.upscaling
                    ? `3D ${main3d.renderSize?.[0]}×${main3d.renderSize?.[1]} → ${main3d.viewport[2]}×${main3d.viewport[3]}`
                    : `3D ${main3d?.viewport[2] ?? Math.round(rect.width * state.uiScale)}×${main3d?.viewport[3] ?? Math.round(rect.height * state.uiScale)}`,
                  style: {
                    fontSize: theme.fontSizeXs,
                    fontFamily: "mono",
                    color: main3d?.upscaling ? theme.accentHover : theme.textMuted,
                  },
                },
                {
                  id: "vp-fps-badge",
                  kind: "text",
                  text: `${fps} FPS`,
                  style: {
                    fontSize: theme.fontSizeXs,
                    fontFamily: "mono",
                    color: theme.success,
                  },
                },
              ],
            },
          ],
        };

        return [...gizmoNodes, sceneOverlayBar];
      }

      // ── 3c. Unity Two-Column Project Browser (Bottom Panel) ──
      if (tabId === "assets") {
        const folderW = Math.min(164, Math.max(120, Math.round(rect.width * 0.2)));
        const gridPaneW = Math.max(160, rect.width - folderW);
        const folders: readonly {
          readonly id: EditorAssetFolder;
          readonly label: string;
          readonly depth: number;
        }[] = [
          { id: "all", label: "Assets", depth: 0 },
          { id: "scenes", label: "Scenes", depth: 1 },
          { id: "models", label: "Models", depth: 1 },
          { id: "materials", label: "Materials", depth: 1 },
          { id: "vfx", label: "VFX", depth: 1 },
        ];
        const matchesFolder = (path: string): boolean => {
          const ext = (path.split(".").pop() ?? "").toLowerCase();
          if (state.assetFolder === "all") return true;
          if (state.assetFolder === "scenes") return ext === "iscene" || ext === "hdr";
          if (state.assetFolder === "models") return ext === "glb" || ext === "mesh";
          if (state.assetFolder === "materials") return ext === "imaterial";
          return ext === "ivfx";
        };
        const visibleAssets = assetLabels.filter(matchesFolder);
        const tileW = 92;
        const tileGap = 8;
        const cols = Math.max(2, Math.floor((gridPaneW - 16 + tileGap) / (tileW + tileGap)));
        const rows: UiNode[] = [];
        for (let start = 0; start < visibleAssets.length; start += cols) {
          const slice = visibleAssets.slice(start, start + cols);
          rows.push({
            id: `proj-row-${start}`,
            kind: "box",
            style: { width: "100%", flexDirection: "row", gap: tileGap },
            children: slice.map((path, idx): UiNode => {
              const ext = (path.split(".").pop() ?? "file").toUpperCase();
              const fileName = path.split("/").pop() ?? path;
              const shortName = fileName.length > 13 ? `${fileName.slice(0, 11)}…` : fileName;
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
                  width: tileW,
                  height: 74,
                  padding: 6,
                  gap: 5,
                  flexDirection: "column",
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: theme.radiusSm,
                  backgroundColor: theme.glassCard,
                  hoverBackgroundColor: theme.bgHover,
                  borderColor: theme.border,
                  borderWidth: 1,
                  flexShrink: 0,
                },
                children: [
                  {
                    id: `asset-emblem-${start + idx}`,
                    kind: "box",
                    style: {
                      width: 34,
                      height: 34,
                      borderRadius: 4,
                      backgroundColor: [accentColor[0], accentColor[1], accentColor[2], 0.16],
                      borderColor: [accentColor[0], accentColor[1], accentColor[2], 0.45],
                      borderWidth: 1,
                      alignItems: "center",
                      justifyContent: "center",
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
                        16,
                      ),
                    ],
                  },
                  {
                    id: `asset-name-${start + idx}`,
                    kind: "text",
                    text: shortName,
                    style: {
                      fontSize: theme.fontSizeXs,
                      color: theme.textPrimary,
                      textAlign: "center",
                    },
                  },
                ],
                onClick: () => {
                  if (ext === "IMATERIAL") activateRightTab("material");
                  logMsg(`[Project] 选中资源: ${path}`);
                },
              };
            }),
          });
        }

        const activeFolderLabel =
          folders.find((f) => f.id === state.assetFolder)?.label ?? "Assets";

        return [
          {
            id: "proj-split",
            kind: "box",
            style: { width: rect.width, height: rect.height, flexDirection: "row" },
            children: [
              // Left Folder Tree
              {
                id: "proj-folders",
                kind: "box",
                style: {
                  width: folderW,
                  height: rect.height,
                  padding: [4, 0],
                  flexDirection: "column",
                  backgroundColor: theme.glassCard,
                  borderColor: theme.border,
                  borderWidth: 1,
                  flexShrink: 0,
                },
                children: folders.map((f): UiNode => {
                  const active = state.assetFolder === f.id;
                  return {
                    id: `proj-folder-${f.id}`,
                    kind: "button",
                    style: {
                      width: "100%",
                      height: 22,
                      padding: [0, 8, 0, 8 + f.depth * 14],
                      gap: 6,
                      flexDirection: "row",
                      alignItems: "center",
                      backgroundColor: active ? theme.bgSelected : [0, 0, 0, 0],
                      hoverBackgroundColor: active ? theme.bgSelected : theme.bgHover,
                    },
                    children: [
                      buildIcon(
                        `proj-folder-ic-${f.id}`,
                        "folder",
                        active ? [1, 1, 1, 0.95] : theme.textSecondary,
                        12,
                      ),
                      {
                        id: `proj-folder-lbl-${f.id}`,
                        kind: "text",
                        text: f.label,
                        style: {
                          fontSize: theme.fontSizeSm - 0.5,
                          color: active ? [1, 1, 1, 1] : theme.textPrimary,
                        },
                      },
                    ],
                    onClick: () => {
                      state.assetFolder = f.id;
                      state.dirty = true;
                    },
                  };
                }),
              },
              // Right Breadcrumb + Asset Tile Grid
              {
                id: "proj-right",
                kind: "box",
                style: {
                  width: gridPaneW,
                  height: rect.height,
                  flexDirection: "column",
                  overflow: "clip",
                },
                children: [
                  {
                    id: "proj-breadcrumb",
                    kind: "box",
                    style: {
                      width: "100%",
                      height: 22,
                      padding: [0, 10],
                      flexDirection: "row",
                      alignItems: "center",
                      justifyContent: "space-between",
                      backgroundColor: theme.bgSurface,
                      borderColor: theme.border,
                      borderWidth: 1,
                      flexShrink: 0,
                    },
                    children: [
                      {
                        id: "proj-crumb-txt",
                        kind: "text",
                        text:
                          state.assetFolder === "all"
                            ? "Assets"
                            : `Assets  ›  ${activeFolderLabel}`,
                        style: { fontSize: theme.fontSizeXs + 1, color: theme.textSecondary },
                      },
                      {
                        id: "proj-crumb-cnt",
                        kind: "text",
                        text: `${visibleAssets.length} 项`,
                        style: {
                          fontSize: theme.fontSizeXs,
                          fontFamily: "mono",
                          color: theme.textMuted,
                        },
                      },
                    ],
                  },
                  {
                    id: "proj-grid-body",
                    kind: "box",
                    style: {
                      width: "100%",
                      flexGrow: 1,
                      padding: 8,
                      gap: 8,
                      flexDirection: "column",
                      overflow: "clip",
                    },
                    children: rows,
                  },
                ],
              },
            ],
          },
        ];
      }

      // ── 3d. Console ──
      if (tabId === "console") {
        const recent = state.logs.slice(-10);
        return [
          {
            id: "console-bar",
            kind: "box",
            style: {
              width: rect.width,
              height: 24,
              padding: [0, 8],
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
              backgroundColor: theme.bgSurface,
              borderColor: theme.border,
              borderWidth: 1,
              flexShrink: 0,
            },
            children: [
              {
                id: "console-btn-clear",
                kind: "button",
                text: "清空 Clear",
                style: {
                  height: 18,
                  padding: [0, 8],
                  borderRadius: 2,
                  backgroundColor: theme.bgInput,
                  hoverBackgroundColor: theme.bgHover,
                  borderColor: theme.border,
                  borderWidth: 1,
                  color: theme.textSecondary,
                  fontSize: theme.fontSizeXs,
                },
                onClick: () => {
                  state.logs = [];
                  state.dirty = true;
                },
              },
              {
                id: "console-cnt",
                kind: "text",
                text: `${state.logs.length} 条日志`,
                style: { fontSize: theme.fontSizeXs, fontFamily: "mono", color: theme.textMuted },
              },
            ],
          },
          {
            id: "console-list",
            kind: "box",
            style: { width: rect.width, padding: [4, 8], gap: 3, flexDirection: "column" },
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
          },
        ];
      }

      // ── 3e. Animation Timeline ──
      if (tabId === "timeline") {
        const sel = state.selectedEntity;
        const canKey = sel !== null && w.alive(sel) && w.get(sel, Transform) !== undefined;
        return buildTimelinePanelUi({
          state: state.timeline,
          rect,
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
            logMsg(`[Timeline] 已记录 Entity #${sel} 关键帧 @ ${state.timeline.time.toFixed(2)}s`);
            state.dirty = true;
          },
        });
      }

      // ── 3f. VFX Node Graph ──
      if (tabId === "vfx-graph") {
        return buildVfxGraphPanelUi({
          state: state.vfxGraph,
          rect,
          theme,
          onMutate: () => {
            state.dirty = true;
          },
        });
      }

      // ── 3g. Profiler (40-Frame Sparkline + Pass Bars) ──
      if (tabId === "profiler") {
        const hist = state.frameHistoryMs;
        const sparkBars: UiNode[] = hist.map((ms, i) => {
          const ratio = Math.max(0.08, Math.min(1, ms / 25));
          const col: UiColor = ms > 16.7 ? theme.danger : ms > 10 ? theme.warning : theme.success;
          return {
            id: `prof-spark-${i}`,
            kind: "box",
            style: {
              flexGrow: 1,
              height: Math.round(ratio * 46),
              borderRadius: 1,
              backgroundColor: col,
            },
          };
        });
        return [
          {
            id: "prof-wrap",
            kind: "box",
            style: { width: rect.width, padding: [8, 10], gap: 5, flexDirection: "column" },
            children: [
              {
                id: "prof-spark-box",
                kind: "box",
                style: {
                  width: "100%",
                  height: 56,
                  padding: [4, 6],
                  gap: 2,
                  flexDirection: "row",
                  alignItems: "end",
                  borderRadius: theme.radiusSm,
                  backgroundColor: theme.bgInput,
                  borderColor: theme.border,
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
                label: "编辑器原生 UI",
                valueMs: Math.min(state.lastDtMs * 0.1, 1.5),
                budgetMs: 16.67,
                theme,
              }),
              buildProfilerBar({
                id: "prof-entities",
                label: `场景实体 (${totalEntities})`,
                valueMs: Math.min(8.0, totalEntities * 0.015),
                budgetMs: 16.67,
                theme,
              }),
            ],
          },
        ];
      }

      // ── 3h. Full Material Editor Tab ──
      if (tabId === "material") {
        return buildMaterialPanelUi({
          state: state.material,
          rect,
          theme,
          onChange: () => {
            state.dirty = true;
          },
        });
      }

      // ── 3i. Full-Height Unity Inspector + Docked Bottom 3D Material Sphere Preview ──
      const previewH = rect.height > 320 ? 106 : 0;
      const scrollH = Math.max(80, rect.height - previewH);
      const sections: UiNode[] = [];
      const sel = state.selectedEntity;

      if (sel === null || !w.alive(sel)) {
        sections.push({
          id: "insp-empty-card",
          kind: "box",
          style: {
            width: "100%",
            padding: 12,
            gap: 4,
            flexDirection: "column",
            backgroundColor: theme.bgPanel,
            borderColor: theme.border,
            borderWidth: 1,
            flexShrink: 0,
          },
          children: [
            {
              id: "insp-empty",
              kind: "text",
              text: "未选择实体",
              style: {
                fontSize: theme.fontSizeSm,
                fontWeight: "semibold",
                color: theme.textSecondary,
              },
            },
            {
              id: "insp-empty-hint",
              kind: "text",
              text: "在左侧 Hierarchy 中点击对象\n即可在此检视并编辑组件属性",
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
            gap: 6,
            flexDirection: "column",
            backgroundColor: theme.bgSurface,
            borderColor: theme.border,
            borderWidth: 1,
            flexShrink: 0,
          },
          children: [
            {
              id: "insp-entity-top",
              kind: "box",
              style: {
                width: "100%",
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
                gap: 6,
              },
              children: [
                {
                  id: "insp-entity-left",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 7, flexGrow: 1 },
                  children: [
                    buildIcon(
                      "insp-entity-ic",
                      isCam ? "camera" : isMesh ? "mesh" : "node",
                      isCam ? theme.entityCam : isMesh ? theme.entityMesh : theme.entityNode,
                      15,
                    ),
                    {
                      id: "insp-name-well",
                      kind: "box",
                      style: {
                        flexGrow: 1,
                        height: 22,
                        padding: [0, 7],
                        justifyContent: "center",
                        borderRadius: theme.radiusSm,
                        backgroundColor: theme.bgInput,
                        borderColor: theme.border,
                        borderWidth: 1,
                      },
                      children: [
                        {
                          id: "insp-entity-title",
                          kind: "text",
                          text: `${isCam ? "Camera" : isMesh ? "Mesh" : "Entity"} #${sel}`,
                          style: {
                            fontSize: theme.fontSizeSm,
                            fontWeight: "semibold",
                            color: theme.textPrimary,
                          },
                        },
                      ],
                    },
                  ],
                },
                {
                  id: "insp-entity-actions",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 3 },
                  children: [
                    {
                      id: "insp-btn-reset",
                      kind: "button",
                      style: {
                        width: 22,
                        height: 22,
                        alignItems: "center",
                        justifyContent: "center",
                        borderRadius: theme.radiusSm,
                        backgroundColor: theme.bgInput,
                        hoverBackgroundColor: theme.bgHover,
                        borderColor: theme.border,
                        borderWidth: 1,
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
                        width: 22,
                        height: 22,
                        alignItems: "center",
                        justifyContent: "center",
                        borderRadius: theme.radiusSm,
                        backgroundColor: theme.bgInput,
                        hoverBackgroundColor: theme.danger,
                        borderColor: theme.border,
                        borderWidth: 1,
                      },
                      children: [buildIcon("hier-ic-del", "trash", theme.textSecondary, 11)],
                      onClick: deleteSelectedEntity,
                    },
                  ],
                },
              ],
            },
            {
              id: "insp-tag-row",
              kind: "box",
              style: {
                width: "100%",
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
              },
              children: [
                {
                  id: "insp-tag-lbl",
                  kind: "text",
                  text: `Tag: ${isCam ? "MainCamera" : isMesh ? "RenderMesh" : "Untagged"}`,
                  style: { fontSize: theme.fontSizeXs, color: theme.textMuted },
                },
                {
                  id: "insp-layer-lbl",
                  kind: "text",
                  text: "Layer: Default",
                  style: { fontSize: theme.fontSizeXs, color: theme.textMuted },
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
              title: "Transform",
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
          title: "渲染管线与界面缩放",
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
                ? `3D 内部 ${main3d.renderSize?.[0]}×${main3d.renderSize?.[1]} → ${main3d.viewport[2]}×${main3d.viewport[3]}`
                : `3D 视口 ${main3d?.viewport[2] ?? state.physicalWidth}×${main3d?.viewport[3] ?? state.physicalHeight}`,
              style: {
                fontSize: theme.fontSizeXs + 1,
                fontFamily: "mono",
                color: theme.textMuted,
              },
            },
            {
              id: "insp-ui-native-summary",
              kind: "text",
              text: `UI 原生 ${state.physicalWidth}×${state.physicalHeight} (不受超分影响)`,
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
                height: 22,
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
                  style: { fontSize: theme.fontSizeSm - 0.5, color: theme.textSecondary },
                },
                {
                  id: "insp-scale-stepper",
                  kind: "box",
                  style: {
                    flexDirection: "row",
                    alignItems: "center",
                    gap: 1,
                    padding: 1,
                    borderRadius: theme.radiusSm,
                    backgroundColor: theme.bgInput,
                    borderColor: theme.border,
                    borderWidth: 1,
                  },
                  children: [
                    {
                      id: "insp-scale-dec",
                      kind: "button",
                      text: "-",
                      style: {
                        width: 22,
                        height: 18,
                        borderRadius: 2,
                        backgroundColor: theme.bgSurface,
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
                        height: 18,
                        borderRadius: 2,
                        backgroundColor: [0, 0, 0, 0],
                        hoverBackgroundColor: theme.bgHover,
                        color: theme.textPrimary,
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
                        height: 18,
                        borderRadius: 2,
                        backgroundColor: theme.bgSurface,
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
              label: "Unity 深色主题",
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

      const matModelCode: 0 | 1 | 2 =
        state.material.shadingModel === "icicle.unlit@1"
          ? 1
          : state.material.shadingModel === "icicle.toon@1"
            ? 2
            : 0;

      const inspectorChildren: UiNode[] = [
        buildScrollView({
          id: "editor-inspector-scroll",
          width: rect.width,
          height: scrollH,
          contentHeight: 340,
          scrollY: state.inspectorScrollY,
          onScroll: (next) => {
            state.inspectorScrollY = next;
            state.dirty = true;
          },
          children: sections,
          theme,
        }),
      ];

      if (previewH > 0) {
        inspectorChildren.push({
          id: "insp-preview-dock",
          kind: "box",
          style: {
            width: rect.width,
            height: previewH,
            flexDirection: "column",
            backgroundColor: theme.bgInput,
            borderColor: theme.border,
            borderWidth: 1,
            flexShrink: 0,
          },
          children: [
            {
              id: "insp-preview-hdr",
              kind: "box",
              style: {
                width: "100%",
                height: 22,
                padding: [0, 8],
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
                backgroundColor: theme.bgSurface,
                borderColor: theme.border,
                borderWidth: 1,
                flexShrink: 0,
              },
              children: [
                {
                  id: "insp-preview-title",
                  kind: "text",
                  text: state.material.name,
                  style: {
                    fontSize: theme.fontSizeXs + 1,
                    fontWeight: "semibold",
                    color: theme.textPrimary,
                  },
                },
                {
                  id: "insp-preview-edit",
                  kind: "button",
                  text: "编辑材质",
                  style: {
                    height: 16,
                    padding: [0, 6],
                    borderRadius: 2,
                    backgroundColor: theme.bgInput,
                    hoverBackgroundColor: theme.bgHover,
                    color: theme.accentHover,
                    fontSize: theme.fontSizeXs,
                  },
                  onClick: () => activateRightTab("material"),
                },
              ],
            },
            {
              id: "insp-preview-stage",
              kind: "box",
              style: {
                width: "100%",
                flexGrow: 1,
                padding: [0, 12],
                gap: 12,
                flexDirection: "row",
                alignItems: "center",
              },
              children: [
                {
                  id: "insp-preview-sphere",
                  kind: "box",
                  style: {
                    width: 64,
                    height: 64,
                    backgroundColor: [
                      state.material.baseColor[0],
                      state.material.baseColor[1],
                      state.material.baseColor[2],
                      1,
                    ],
                    materialSphere: {
                      metallic: state.material.metallic,
                      roughness: state.material.roughness,
                      shadingModel: matModelCode,
                    },
                    flexShrink: 0,
                  },
                },
                {
                  id: "insp-preview-meta",
                  kind: "box",
                  style: { flexDirection: "column", gap: 3 },
                  children: [
                    {
                      id: "insp-preview-shader",
                      kind: "text",
                      text: state.material.shadingModel,
                      style: {
                        fontSize: theme.fontSizeXs + 1,
                        fontFamily: "mono",
                        color: theme.textPrimary,
                      },
                    },
                    {
                      id: "insp-preview-pbr",
                      kind: "text",
                      text: `Metallic ${state.material.metallic.toFixed(2)}\nRoughness ${state.material.roughness.toFixed(2)}`,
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
          ],
        });
      }

      return inspectorChildren;
    };

    const effectiveDock: DockNode = state.zenMode
      ? {
          kind: "tabs",
          id: "viewport-group",
          transparentBody: true,
          tabs: [{ id: "viewport", title: "场景 Scene (最大化 · F11 恢复)" }],
          activeTabId: "viewport",
        }
      : state.dock;

    const dockLayout = buildDockUi({
      root: effectiveDock,
      bounds: dockBounds,
      theme,
      renderPanel,
      onChange: (nextRoot) => {
        if (!state.zenMode) {
          state.dock = nextRoot;
          const bTab = findActiveTabInGroup(nextRoot, "bottom-group") as Optional<EditorDrawerTab>;
          if (bTab) state.activeDrawer = bTab;
          const rTab = findActiveTabInGroup(
            nextRoot,
            "inspector-group",
          ) as Optional<EditorRightTab>;
          if (rTab) state.rightTab = rTab;
        }
        state.dirty = true;
      },
    });

    const vpRect =
      dockLayout.contentRects.get("viewport") ?? dockLayout.contentRects.get("game") ?? dockBounds;
    state.viewportRect = vpRect;
    syncSceneCameraViewport(w, state, vpRect, windowId);

    // ─── 4. Unity 6 Bottom Status Bar (22px) ───
    const latestLog = state.logs[state.logs.length - 1] ?? "Ready";
    const statusBar: UiNode = {
      id: "editor-statusbar",
      kind: "box",
      style: {
        position: "absolute",
        left: 0,
        bottom: 0,
        width: "100%",
        height: statusBarH,
        padding: [0, 8],
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "space-between",
        backgroundColor: theme.bgHeader,
        borderColor: theme.border,
        borderWidth: 1,
        zIndex: 120,
      },
      children: [
        {
          id: "status-log-btn",
          kind: "button",
          style: {
            height: 18,
            gap: 6,
            flexDirection: "row",
            alignItems: "center",
            backgroundColor: [0, 0, 0, 0],
            hoverBackgroundColor: theme.bgHover,
            padding: [0, 4],
            borderRadius: 2,
          },
          children: [
            {
              id: "status-log-dot",
              kind: "box",
              style: {
                width: 6,
                height: 6,
                borderRadius: 3,
                backgroundColor: latestLog.startsWith("[Error]") ? theme.danger : theme.success,
              },
            },
            {
              id: "status-log-txt",
              kind: "text",
              text: latestLog.length > 72 ? `${latestLog.slice(0, 70)}…` : latestLog,
              style: { fontSize: theme.fontSizeXs, fontFamily: "mono", color: theme.textSecondary },
            },
          ],
          onClick: () => activateBottomTab("console"),
        },
        {
          id: "status-right-txt",
          kind: "text",
          text: `实体 ${totalEntities}  |  超分 ${activeUpscalerMeta.shortLabel}  |  UI 原生 ${state.physicalWidth}×${state.physicalHeight} (${uiScalePct}%)`,
          style: { fontSize: theme.fontSizeXs, fontFamily: "mono", color: theme.textMuted },
        },
      ],
    };

    // ─── 5. Crisp Opaque Unity Popovers (Upscaler & UI Scale) ───
    const inspPopW = Math.max(256, Math.min(324, Math.round(state.width * 0.23) - 4));
    let activePopoverNode: Optional<UiNode>;
    if (state.openPopover === "upscale") {
      activePopoverNode = {
        id: "editor-upscale-popover",
        kind: "box",
        style: {
          position: "absolute",
          right: 2,
          top: topChromeH + 2,
          width: inspPopW,
          padding: 10,
          gap: 7,
          flexDirection: "column",
          backgroundColor: theme.bgElevated,
          borderColor: theme.borderFocus,
          borderWidth: 1,
          borderRadius: theme.radiusMd,
          shadowBlur: 18,
          shadowOffsetY: 6,
          shadowColor: theme.shadowColor,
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
                  width: 18,
                  height: 18,
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: 2,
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
              borderRadius: theme.radiusSm,
              backgroundColor: theme.bgInput,
              borderColor: theme.border,
              borderWidth: 1,
            },
            children: [
              {
                id: "upscale-iso-3d",
                kind: "text",
                text: main3d?.upscaling
                  ? `3D 视口: ${main3d.renderSize?.[0]}×${main3d.renderSize?.[1]} → ${main3d.viewport[2]}×${main3d.viewport[3]}`
                  : `3D 视口: 原生 ${main3d?.viewport[2] ?? state.physicalWidth}×${main3d?.viewport[3] ?? state.physicalHeight}`,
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
                style: { fontSize: theme.fontSizeXs, color: theme.success },
              },
            ],
          },
          {
            id: "upscale-backend-list",
            kind: "box",
            style: { width: "100%", flexDirection: "column", gap: 2 },
            children: upscalerChoices.map((u): UiNode => {
              const active = state.upscaleBackend === u.id;
              return {
                id: `editor-upscale-${u.id}`,
                kind: "button",
                style: {
                  width: "100%",
                  height: 26,
                  padding: [0, 8],
                  flexDirection: "row",
                  alignItems: "center",
                  justifyContent: "space-between",
                  borderRadius: theme.radiusSm,
                  backgroundColor: active ? theme.bgSelected : [0, 0, 0, 0],
                  hoverBackgroundColor: active ? theme.bgSelected : theme.bgHover,
                },
                children: [
                  {
                    id: `upscale-opt-l-${u.id}`,
                    kind: "box",
                    style: { flexDirection: "row", alignItems: "center", gap: 7 },
                    children: [
                      {
                        id: `upscale-opt-dot-${u.id}`,
                        kind: "box",
                        style: {
                          width: 6,
                          height: 6,
                          borderRadius: 3,
                          backgroundColor: active ? [1, 1, 1, 1] : theme.textMuted,
                        },
                      },
                      {
                        id: `upscale-opt-title-${u.id}`,
                        kind: "text",
                        text: u.title,
                        style: {
                          fontSize: theme.fontSizeSm - 0.5,
                          fontWeight: active ? "semibold" : "normal",
                          color: active ? [1, 1, 1, 1] : theme.textPrimary,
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
                      color: active ? [1, 1, 1, 0.85] : theme.textMuted,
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
              borderRadius: theme.radiusSm,
              backgroundColor: theme.bgInput,
              borderColor: theme.border,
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
                  height: 20,
                  borderRadius: 2,
                  backgroundColor: active ? theme.bgSelected : [0, 0, 0, 0],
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
          position: "absolute",
          right: 2,
          top: topChromeH + 2,
          width: inspPopW,
          padding: 10,
          gap: 7,
          flexDirection: "column",
          backgroundColor: theme.bgElevated,
          borderColor: theme.borderFocus,
          borderWidth: 1,
          borderRadius: theme.radiusMd,
          shadowBlur: 18,
          shadowOffsetY: 6,
          shadowColor: theme.shadowColor,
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
                  width: 18,
                  height: 18,
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: 2,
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
              padding: 2,
              gap: 3,
              flexDirection: "row",
              alignItems: "center",
              borderRadius: theme.radiusSm,
              backgroundColor: theme.bgInput,
              borderColor: theme.border,
              borderWidth: 1,
            },
            children: [
              {
                id: "editor-scale-dec",
                kind: "button",
                text: "−",
                style: {
                  width: 34,
                  height: 24,
                  borderRadius: 2,
                  backgroundColor: theme.bgSurface,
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
                  height: 24,
                  borderRadius: 2,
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
                  height: 24,
                  borderRadius: 2,
                  backgroundColor: theme.bgSurface,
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
                    height: 22,
                    borderRadius: theme.radiusSm,
                    backgroundColor: active ? theme.bgSelected : theme.bgSurface,
                    hoverBackgroundColor: active ? theme.accent : theme.bgHover,
                    borderColor: theme.border,
                    borderWidth: 1,
                    color: active ? [1, 1, 1, 1] : theme.textPrimary,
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

    // ─── 6. Centered Ctrl+K Quick Search / Command Palette ───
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
        label: theme.name === "icicle-dark" ? "切换 Unity 浅色主题" : "切换 Unity 深色主题",
        shortcut: "Theme",
        icon: theme.name === "icicle-dark" ? "sun" : "moon",
        run: () => {
          state.theme = state.theme.name === "icicle-dark" ? lightEditorTheme : darkEditorTheme;
        },
      },
      {
        id: "zen",
        label: state.zenMode ? "退出场景最大化" : "最大化场景视图",
        shortcut: "F11",
        icon: "focus",
        run: () => {
          state.zenMode = !state.zenMode;
        },
      },
      {
        id: "vfx",
        label: "打开特效图 VFX Graph",
        shortcut: "VFX",
        icon: "nodes",
        run: () => activateBottomTab("vfx-graph"),
      },
      {
        id: "timeline",
        label: "打开时间轴 Animation",
        shortcut: "Anim",
        icon: "timeline",
        run: () => activateBottomTab("timeline"),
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
        label: "重置界面缩放 (100%)",
        shortcut: "Ctrl+0",
        icon: "reset",
        run: () => setUiScale(1.0),
      },
    ];

    const commandPalette: Optional<UiNode> = state.commandPaletteOpen
      ? {
          id: "editor-command-palette",
          kind: "box",
          style: {
            position: "absolute",
            left: Math.max(16, Math.round((state.width - 420) * 0.5)),
            top: Math.max(topChromeH + 12, Math.round(state.height * 0.14)),
            width: Math.min(420, state.width - 32),
            padding: 8,
            gap: 3,
            flexDirection: "column",
            backgroundColor: theme.bgElevated,
            borderColor: theme.borderFocus,
            borderWidth: 1,
            borderRadius: theme.radiusMd,
            shadowBlur: 24,
            shadowOffsetY: 8,
            shadowColor: theme.shadowColor,
            zIndex: 400,
          },
          children: [
            {
              id: "cmd-hdr",
              kind: "box",
              style: {
                width: "100%",
                height: 28,
                padding: [0, 8],
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
                borderColor: theme.border,
                borderWidth: 1,
                borderRadius: theme.radiusSm,
                backgroundColor: theme.bgInput,
                margin: [0, 0, 3, 0],
              },
              children: [
                {
                  id: "cmd-hdr-left",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 6 },
                  children: [
                    buildIcon("cmd-hdr-ic", "search", theme.accentHover, 12),
                    {
                      id: "cmd-hdr-title",
                      kind: "text",
                      text: "Unity Quick Search · 快捷命令",
                      style: { fontSize: theme.fontSizeSm - 0.5, color: theme.textSecondary },
                    },
                  ],
                },
                {
                  id: "cmd-btn-close",
                  kind: "button",
                  style: {
                    width: 20,
                    height: 20,
                    alignItems: "center",
                    justifyContent: "center",
                    borderRadius: 2,
                    hoverBackgroundColor: theme.bgHover,
                  },
                  children: [buildIcon("cmd-close-ic", "close", theme.textMuted, 10)],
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
                  height: 26,
                  padding: [0, 8],
                  flexDirection: "row",
                  alignItems: "center",
                  justifyContent: "space-between",
                  borderRadius: theme.radiusSm,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: theme.bgSelected,
                },
                children: [
                  {
                    id: `cmd-left-${act.id}`,
                    kind: "box",
                    style: { flexDirection: "row", alignItems: "center", gap: 7 },
                    children: [
                      buildIcon(`cmd-ic-${act.id}`, act.icon, theme.accentHover, 12),
                      {
                        id: `cmd-lbl-${act.id}`,
                        kind: "text",
                        text: act.label,
                        style: { fontSize: theme.fontSizeSm - 0.5, color: theme.textPrimary },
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

    // ─── 7. Non-Blocking Top-Center Error Toast (Strict Zero-Fallback) ───
    const toastW = Math.min(440, Math.max(280, state.width - 24));
    const errorNode: Optional<UiNode> = state.errorBanner
      ? {
          id: "editor-error-banner",
          kind: "button",
          style: {
            position: "absolute",
            left: Math.max(12, Math.round((state.width - toastW) * 0.5)),
            top: topChromeH + 56,
            width: toastW,
            padding: [9, 12, 9, 15],
            gap: 10,
            flexDirection: "row",
            alignItems: "start",
            justifyContent: "space-between",
            backgroundColor: theme.bgElevated,
            borderColor: theme.danger,
            borderWidth: 1,
            borderRadius: theme.radiusMd,
            shadowBlur: 18,
            shadowOffsetY: 5,
            shadowColor: theme.shadowColor,
            overflow: "clip",
            zIndex: 380,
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
              style: { flexGrow: 1, flexDirection: "column", gap: 3 },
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
                  style: { fontSize: theme.fontSizeXs + 1, color: theme.textSecondary },
                },
              ],
            },
            buildIcon("editor-error-close", "close", theme.textMuted, 11),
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
      style: {
        position: "relative",
        width: "100%",
        height: "100%",
        flexDirection: "column",
        backgroundColor: [0, 0, 0, 0],
      },
      children: [
        menuBar.bar,
        mainToolbar,
        dockLayout.uiNode,
        statusBar,
        ...(menuBar.overlay ? [menuBar.overlay] : []),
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

      // If the 3D camera viewport resolved to new bounds after syncSceneCameraViewport, rebuild so
      // 3D Transform Gizmo & Scene resolution badges align immediately.
      const main3d = views?.views.find((v) => v.window === windowId && v.path.id !== "icicle.ui");
      if (main3d) {
        const vpKey = `${main3d.viewport[0]},${main3d.viewport[1]},${main3d.viewport[2]},${main3d.viewport[3]}:${main3d.renderSize?.[0] ?? 0}`;
        if (vpKey !== state.lastMain3dViewportKey) {
          state.lastMain3dViewportKey = vpKey;
          state.dirty = true;
        }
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
        activeDrawer: "assets",
        assetFolder: "all",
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
          "[Editor] Icicle Studio (Unity 6 Docked Layout · FreeType OFL · 独立原生 UI 渲染) 已就绪",
        ],
        frameHistoryMs: Array.from({ length: 40 }, () => 8.4),
        viewportRect: { x: 0, y: 0, width, height },
        lastSyncedCamViewport: "",
        lastMain3dViewportKey: "",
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
          state.openMenuId = null;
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
          if (state.openMenuId !== null) {
            state.openMenuId = null;
            state.dirty = true;
          } else if (state.openPopover !== null) {
            state.openPopover = null;
            state.dirty = true;
          } else if (state.commandPaletteOpen) {
            state.commandPaletteOpen = false;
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
