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
import { buildDockUi, type DockNode } from "./dock.ts";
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
import { type UiNode, UiTree } from "./ui-tree.ts";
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

export interface GpuEditorOptions {
  /** Window id hosting the GPU Editor; defaults to `"main"`. */
  readonly window?: Optional<string>;
  /** Initial color theme; defaults to `"dark"`. */
  readonly theme?: Optional<"dark" | "light">;
  /** Optional list of project asset labels shown in the Asset Browser tab. */
  readonly assetLabels?: Optional<readonly string[]>;
  /** Optional custom spawn callback for the "+ Spawn" Hierarchy button. */
  readonly onSpawnEntity?: Optional<(world: World) => Entity>;
}

export interface GpuEditorState {
  dock: DockNode;
  theme: UiTheme;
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

export function createDefaultEditorDock(): DockNode {
  return {
    kind: "split",
    id: "main-vertical",
    direction: "vertical",
    ratio: 0.7,
    first: {
      kind: "split",
      id: "top-horizontal",
      direction: "horizontal",
      ratio: 0.19,
      first: {
        kind: "tabs",
        id: "left-dock",
        tabs: [{ id: "hierarchy", title: "场景层级" }],
        activeTabId: "hierarchy",
      },
      second: {
        kind: "split",
        id: "center-right",
        direction: "horizontal",
        ratio: 0.74,
        first: {
          kind: "tabs",
          id: "viewport-dock",
          transparentBody: true,
          tabs: [{ id: "viewport", title: "3D 视口" }],
          activeTabId: "viewport",
        },
        second: {
          kind: "tabs",
          id: "right-dock",
          tabs: [
            { id: "inspector", title: "属性检视" },
            { id: "material", title: "材质编辑" },
          ],
          activeTabId: "inspector",
        },
      },
    },
    second: {
      kind: "tabs",
      id: "bottom-dock",
      tabs: [
        { id: "assets", title: "内容资源" },
        { id: "timeline", title: "时间轴" },
        { id: "vfx-graph", title: "特效节点图" },
        { id: "profiler", title: "性能分析" },
        { id: "console", title: "控制台" },
      ],
      activeTabId: "assets",
    },
  };
}

function collectEntityTreeItems(
  w: World,
  theme: UiTheme,
  filterText: string,
): readonly TreeItemSpec[] {
  const items: TreeItemSpec[] = [];
  const needle = filterText.trim().toLowerCase();
  const visit = (entity: Entity, depth: number) => {
    const isCam = w.get(entity, Camera) !== undefined;
    const isMesh = w.get(entity, MeshRenderer) !== undefined;
    const icon: EditorIconName = isCam ? "camera" : isMesh ? "mesh" : "node";
    const iconColor = isCam ? theme.entityCam : isMesh ? theme.entityMesh : theme.entityNode;
    const badge = isCam ? "Cam" : isMesh ? "Mesh" : "Node";
    const label = isCam ? `Camera #${entity}` : isMesh ? `Mesh #${entity}` : `Entity #${entity}`;
    const kids = w.children(entity);
    if (
      needle.length === 0 ||
      label.toLowerCase().includes(needle) ||
      badge.toLowerCase().includes(needle) ||
      String(entity).includes(needle)
    ) {
      items.push({
        id: String(entity),
        label,
        depth: needle.length > 0 ? 0 : depth,
        hasChildren: kids.length > 0 && needle.length === 0,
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

/**
 * Self-hosted 100% GPU-rendered Engine Editor plugin built exclusively on `@icicle-engine/ui`
 * (zero DOM, zero SolidJS, zero Electron), styled after Unreal Engine 5, Blender 4, Godot 4,
 * and Unity 6 with native FreeType TrueType/CJK typography, SDF vector icons, floating viewport
 * toolbars, 3D Transform Gizmo, Undo/Redo, Timeline, VFX Node Graph, Material Editor, and strict
 * zero-fallback Upscaler controls.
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
        // Strict no-fallback: preserve active backend and display clear non-blocking error toast.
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

    const menus: readonly MenuSpec[] = [
      {
        id: "file",
        label: "文件",
        items: [
          {
            id: "new-entity",
            label: "新建实体",
            shortcut: "Ctrl+N",
            onSelect: spawnNewEntity,
          },
          {
            id: "toggle-theme",
            label: theme.name === "icicle-dark" ? "切换浅色主题" : "切换深色主题",
            onSelect: () => {
              state.theme = state.theme.name === "icicle-dark" ? lightEditorTheme : darkEditorTheme;
              logMsg(`[Theme] 已切换主题: ${state.theme.name}`);
              state.dirty = true;
            },
          },
          { id: "sep-1", label: "", separator: true },
          {
            id: "reset-layout",
            label: "重置工作区布局",
            onSelect: () => {
              state.dock = createDefaultEditorDock();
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
          { id: "sep-edit", label: "", separator: true },
          {
            id: "delete",
            label: "删除选中实体",
            shortcut: "Delete",
            disabled: state.selectedEntity === null,
            onSelect: deleteSelectedEntity,
          },
          {
            id: "play-pause",
            label: state.playing ? "暂停模拟" : "运行模拟",
            shortcut: "F5",
            onSelect: () => {
              state.playing = !state.playing;
              state.dirty = true;
            },
          },
        ],
      },
      {
        id: "view",
        label: "视图",
        items: editorViewModes.slice(0, 8).map((mode) => ({
          id: `mode-${mode}`,
          label: `着色模式: ${mode}`,
          checked: state.viewMode === mode,
          onSelect: () => {
            state.viewMode = mode;
            logMsg(`[View] 切换视图模式: ${mode}`);
            state.dirty = true;
          },
        })),
      },
    ];

    const quickUpscalers: readonly {
      id: "none" | "wgsl-fsr" | "wgsl-fsr1" | "fsr3" | "xess";
      label: string;
    }[] = [
      { id: "none", label: "Native" },
      { id: "wgsl-fsr1", label: "FSR1" },
      { id: "wgsl-fsr", label: "FSR2" },
      { id: "fsr3", label: "FSR3" },
      { id: "xess", label: "XeSS" },
    ];

    const brandNode: UiNode = {
      id: "editor-brand",
      kind: "box",
      style: {
        flexDirection: "row",
        alignItems: "center",
        gap: 6,
        padding: [0, 10, 0, 2],
      },
      children: [
        buildIcon("editor-brand-ic", "brand", theme.accent, 15),
        {
          id: "editor-brand-lbl",
          kind: "text",
          text: "Icicle",
          style: {
            fontSize: theme.fontSizeMd,
            fontWeight: "bold",
            color: theme.textPrimary,
          },
        },
      ],
    };

    // Centered UE5 / Unity 6 style transport pill cluster.
    const centerTransport: UiNode[] = [
      {
        id: "editor-transport-pill",
        kind: "box",
        style: {
          flexDirection: "row",
          alignItems: "center",
          gap: 3,
          padding: 3,
          borderRadius: theme.radiusMd,
          backgroundColor: theme.bgInput,
          borderColor: theme.borderSubtle,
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
              borderRadius: theme.radiusSm,
              backgroundColor: [0, 0, 0, 0],
              hoverBackgroundColor: theme.bgHover,
              opacity: state.undo.canUndo ? 1 : 0.35,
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
              width: 24,
              height: 22,
              alignItems: "center",
              justifyContent: "center",
              borderRadius: theme.radiusSm,
              backgroundColor: [0, 0, 0, 0],
              hoverBackgroundColor: theme.bgHover,
              opacity: state.undo.canRedo ? 1 : 0.35,
            },
            children: [buildIcon("editor-ic-redo", "redo", theme.textSecondary, 12)],
            onClick: () => {
              state.undo.redo();
              state.dirty = true;
            },
          },
          {
            id: "editor-transport-sep",
            kind: "box",
            style: { width: 1, height: 14, backgroundColor: theme.borderSubtle, margin: [0, 2] },
          },
          {
            id: "editor-btn-play",
            kind: "button",
            style: {
              height: 22,
              padding: [0, 10],
              gap: 5,
              flexDirection: "row",
              alignItems: "center",
              borderRadius: theme.radiusSm,
              backgroundColor: state.playing ? theme.success : theme.bgSurface,
              hoverBackgroundColor: state.playing ? theme.success : theme.bgHover,
              topHighlight: 0.08,
            },
            children: [
              buildIcon("editor-ic-play", state.playing ? "pause" : "play", [1, 1, 1, 1], 11),
              {
                id: "editor-lbl-play",
                kind: "text",
                text: state.playing ? "运行中" : "播放",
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
        ],
      },
    ];

    // Right segmented Upscaler control + Theme toggle button.
    const rightToolbar: UiNode[] = [
      {
        id: "editor-upscale-group",
        kind: "box",
        style: {
          flexDirection: "row",
          alignItems: "center",
          gap: 2,
          padding: 3,
          borderRadius: theme.radiusMd,
          backgroundColor: theme.bgInput,
          borderColor: theme.borderSubtle,
          borderWidth: 1,
        },
        children: quickUpscalers.map((u): UiNode => {
          const active = state.upscaleBackend === u.id;
          return {
            id: `editor-upscale-${u.id}`,
            kind: "button",
            text: u.label,
            style: {
              height: 22,
              padding: [0, 8],
              borderRadius: theme.radiusSm - 1,
              backgroundColor: active ? theme.accent : [0, 0, 0, 0],
              hoverBackgroundColor: active ? theme.accent : theme.bgHover,
              color: active ? [1, 1, 1, 1] : theme.textSecondary,
              fontSize: theme.fontSizeXs + 1,
              fontWeight: active ? "semibold" : "normal",
              topHighlight: active ? 0.1 : 0,
            },
            onClick: () => applyUpscaling(u.id, state.upscaleQuality),
          };
        }),
      },
      {
        id: "editor-btn-theme",
        kind: "button",
        style: {
          width: 28,
          height: 28,
          alignItems: "center",
          justifyContent: "center",
          borderRadius: theme.radiusSm,
          backgroundColor: theme.bgSurface,
          hoverBackgroundColor: theme.bgHover,
          borderColor: theme.borderSubtle,
          borderWidth: 1,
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
    ];

    const { bar: menuBarNode, overlay: menuOverlay } = buildMenuBar({
      id: "editor-menubar",
      menus,
      openMenuId: state.openMenuId,
      onToggleMenu: (next) => {
        state.openMenuId = next;
        state.dirty = true;
      },
      brandNode,
      centerItems: centerTransport,
      rightItems: rightToolbar,
      theme,
    });

    const entityItems = collectEntityTreeItems(w, theme, state.hierarchyFilter);
    const totalEntities = w.roots().length;
    const dockTop = 36;
    const statusH = 24;
    const dockBounds: LayoutRect = {
      x: 0,
      y: dockTop,
      width: state.width,
      height: Math.max(80, state.height - dockTop - statusH),
    };

    const dockResult = buildDockUi({
      root: state.dock,
      bounds: dockBounds,
      theme,
      onChange: (next) => {
        state.dock = next;
        state.dirty = true;
      },
      renderPanel: (tabId, rect) => {
        if (tabId === "hierarchy") {
          const toolbarH = 36;
          return [
            {
              id: "hier-actions",
              kind: "box",
              style: {
                width: rect.width,
                height: toolbarH,
                padding: [0, 8],
                gap: 6,
                flexDirection: "row",
                alignItems: "center",
                backgroundColor: theme.bgPanel,
                borderColor: theme.borderSubtle,
                borderWidth: 1,
                flexShrink: 0,
              },
              children: [
                {
                  id: "hier-search-wrap",
                  kind: "box",
                  style: {
                    flexGrow: 1,
                    height: 24,
                    padding: [0, 7],
                    gap: 5,
                    flexDirection: "row",
                    alignItems: "center",
                    borderRadius: theme.radiusSm,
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
                      placeholder: "过滤实体...",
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
                  id: "hier-btn-spawn",
                  kind: "button",
                  style: {
                    width: 24,
                    height: 24,
                    alignItems: "center",
                    justifyContent: "center",
                    borderRadius: theme.radiusSm,
                    backgroundColor: theme.accent,
                    hoverBackgroundColor: theme.accentHover,
                    flexShrink: 0,
                  },
                  children: [buildIcon("hier-ic-plus", "plus", [1, 1, 1, 1], 12)],
                  onClick: spawnNewEntity,
                },
                {
                  id: "hier-btn-delete",
                  kind: "button",
                  disabled: state.selectedEntity === null,
                  style: {
                    width: 24,
                    height: 24,
                    alignItems: "center",
                    justifyContent: "center",
                    borderRadius: theme.radiusSm,
                    backgroundColor: theme.bgSurface,
                    hoverBackgroundColor: theme.danger,
                    opacity: state.selectedEntity === null ? 0.35 : 1,
                    flexShrink: 0,
                  },
                  children: [buildIcon("hier-ic-del", "trash", theme.textSecondary, 12)],
                  onClick: deleteSelectedEntity,
                },
              ],
            },
            buildTreeView({
              id: "editor-hierarchy-tree",
              items: entityItems,
              selectedId: state.selectedEntity !== null ? String(state.selectedEntity) : null,
              width: rect.width,
              height: Math.max(20, rect.height - toolbarH),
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

        if (tabId === "viewport") {
          state.viewportRect = rect;
          const main3d = views?.views.find(
            (v) => v.window === windowId && v.path.id !== "icicle.ui",
          );
          const fps = state.lastDtMs > 0.1 ? Math.round(1000 / state.lastDtMs) : 60;
          const upLabel = main3d?.upscaling
            ? `${main3d.upscaling.backend.toUpperCase()} ${main3d.renderSize?.[0]}x${main3d.renderSize?.[1]} -> ${state.width}x${state.height}`
            : `NATIVE ${state.width}x${state.height}`;

          const gizmoModes: readonly {
            readonly id: GizmoMode;
            readonly icon: EditorIconName;
            readonly key: string;
          }[] = [
            { id: "translate", icon: "move", key: "W" },
            { id: "rotate", icon: "rotate", key: "E" },
            { id: "scale", icon: "scale", key: "R" },
          ];

          const gizmoNodes: UiNode[] = [];
          if (main3d && state.selectedEntity !== null && w.alive(state.selectedEntity)) {
            const selEntity = state.selectedEntity;
            const selTx = w.get(selEntity, Transform);
            if (selTx) {
              gizmoNodes.push(
                ...buildTransformGizmoUi({
                  view: main3d,
                  viewportRect: rect,
                  mode: state.gizmoMode,
                  worldPosition: selTx.translation,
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

          return [
            // UE5 / Unity 6 floating top-left translucent Viewport Gizmo & ViewMode pill
            {
              id: "vp-floating-tools",
              kind: "box",
              style: {
                position: "absolute",
                left: 10,
                top: 10,
                padding: 4,
                gap: 4,
                flexDirection: "row",
                alignItems: "center",
                borderRadius: theme.radiusMd,
                backgroundColor: theme.bgElevated,
                borderColor: theme.border,
                borderWidth: 1,
                shadowBlur: 12,
                shadowOffsetY: 3,
                shadowColor: theme.shadowColor,
                zIndex: 80,
              },
              children: [
                ...gizmoModes.map((g): UiNode => {
                  const active = state.gizmoMode === g.id;
                  return {
                    id: `editor-gizmo-${g.id}`,
                    kind: "button",
                    style: {
                      height: 24,
                      padding: [0, 7],
                      gap: 4,
                      flexDirection: "row",
                      alignItems: "center",
                      borderRadius: theme.radiusSm,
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
                  id: "vp-tools-sep",
                  kind: "box",
                  style: {
                    width: 1,
                    height: 14,
                    backgroundColor: theme.borderSubtle,
                    margin: [0, 2],
                  },
                },
                {
                  id: "vp-viewmode-btn",
                  kind: "button",
                  text: state.viewMode.toUpperCase(),
                  style: {
                    height: 24,
                    padding: [0, 8],
                    borderRadius: theme.radiusSm,
                    backgroundColor: theme.bgSurface,
                    hoverBackgroundColor: theme.bgHover,
                    color: theme.textPrimary,
                    fontSize: theme.fontSizeXs,
                    fontFamily: "mono",
                  },
                  onClick: () => {
                    const idx = editorViewModes.indexOf(state.viewMode);
                    const next =
                      editorViewModes[(idx + 1) % Math.min(4, editorViewModes.length)] ?? "lit";
                    state.viewMode = next;
                    state.dirty = true;
                  },
                },
              ],
            },
            // Top-right monospace telemetry HUD pill
            {
              id: "vp-badge",
              kind: "box",
              style: {
                position: "absolute",
                right: 10,
                top: 10,
                padding: [5, 10],
                gap: 6,
                flexDirection: "row",
                alignItems: "center",
                borderRadius: theme.radiusMd,
                backgroundColor: theme.bgElevated,
                borderColor: theme.border,
                borderWidth: 1,
                shadowBlur: 12,
                shadowOffsetY: 3,
                shadowColor: theme.shadowColor,
                zIndex: 80,
              },
              children: [
                {
                  id: "vp-badge-dot",
                  kind: "box",
                  style: {
                    width: 7,
                    height: 7,
                    borderRadius: 4,
                    backgroundColor: state.playing ? theme.success : theme.warning,
                  },
                },
                {
                  id: "vp-badge-text",
                  kind: "text",
                  text: `${upLabel}  |  ${fps} FPS  ·  ${state.lastDtMs.toFixed(1)} ms`,
                  style: {
                    fontSize: theme.fontSizeXs + 1,
                    fontFamily: "mono",
                    color: theme.textPrimary,
                  },
                },
              ],
            },
            ...gizmoNodes,
          ];
        }

        if (tabId === "inspector") {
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
                backgroundColor: theme.bgHeader,
                borderColor: theme.borderSubtle,
                borderWidth: 1,
                margin: [0, 0, 8, 0],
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
                  text: "在左侧场景层级中点击任意对象，即可实时检视组件并在视口中拖拽 3D Gizmo。",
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
                backgroundColor: theme.bgHeader,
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
                  id: "insp-entity-tag",
                  kind: "text",
                  text: isCam ? "CAM" : isMesh ? "MESH" : "NODE",
                  style: {
                    fontSize: theme.fontSizeXs,
                    fontFamily: "mono",
                    color: theme.accentHover,
                  },
                },
              ],
            });

            const tx = w.get(sel, Transform);
            if (tx) {
              sections.push(
                buildCollapsibleSection({
                  id: "insp-sec-transform",
                  title: "变换 Transform",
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
              title: "超分与外观",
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
                  text: `当前后端: ${state.upscaleBackend} (${state.upscaleQuality})`,
                  style: {
                    fontSize: theme.fontSizeXs + 1,
                    fontFamily: "mono",
                    color: theme.textSecondary,
                  },
                },
                buildCheckbox({
                  id: "insp-dark-theme",
                  label: "深色专业主题 (Obsidian Slate)",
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

          return [
            buildScrollView({
              id: "editor-inspector-scroll",
              width: rect.width,
              height: rect.height,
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
                  style: { width: "100%", padding: 8, flexDirection: "column" },
                  children: sections,
                },
              ],
              theme,
            }),
          ];
        }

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
              logMsg(
                `[Timeline] 已记录 Entity #${sel} 关键帧 @ ${state.timeline.time.toFixed(2)}s`,
              );
              state.dirty = true;
            },
          });
        }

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

        if (tabId === "assets") {
          const items: TreeItemSpec[] = assetLabels.map((a, idx) => {
            const ext = a.split(".").pop() ?? "asset";
            const iconColor =
              ext === "ivfx"
                ? theme.warning
                : ext === "imaterial"
                  ? theme.accentHover
                  : ext === "glb"
                    ? theme.entityMesh
                    : theme.textSecondary;
            return {
              id: `asset-${idx}`,
              label: a,
              depth: 0,
              badge: ext.toUpperCase(),
              icon: ext === "glb" ? "mesh" : "node",
              iconColor,
            };
          });
          return [
            buildTreeView({
              id: "editor-assets-list",
              items,
              selectedId: null,
              width: rect.width,
              height: rect.height,
              scrollY: state.bottomScrollY,
              onScroll: (next) => {
                state.bottomScrollY = next;
                state.dirty = true;
              },
              onSelect: (id) => {
                logMsg(`[Asset] 查看资源 ${id}`);
              },
              theme,
            }),
          ];
        }

        if (tabId === "profiler") {
          return [
            {
              id: "prof-wrap",
              kind: "box",
              style: { width: "100%", padding: [8, 4], gap: 4, flexDirection: "column" },
              children: [
                buildProfilerBar({
                  id: "prof-frame",
                  label: "帧总耗时 Frame Total",
                  valueMs: state.lastDtMs,
                  budgetMs: 16.67,
                  theme,
                }),
                buildProfilerBar({
                  id: "prof-ui",
                  label: "GPU UI 渲染 pass",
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
            },
          ];
        }

        // Console panel
        const recent = state.logs.slice(-10);
        return [
          {
            id: "console-wrap",
            kind: "box",
            style: { width: "100%", padding: [6, 10], gap: 3, flexDirection: "column" },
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
      },
    });

    const statusBar: UiNode = {
      id: "editor-statusbar",
      kind: "box",
      style: {
        position: "absolute",
        left: 0,
        bottom: 0,
        width: "100%",
        height: statusH,
        padding: [0, 12],
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "space-between",
        backgroundColor: theme.bgHeader,
        borderColor: theme.borderSubtle,
        borderWidth: 1,
      },
      children: [
        {
          id: "editor-status-left",
          kind: "text",
          text: `实体 ${totalEntities}  ·  选中 ${state.selectedEntity ?? "无"}  ·  工具 ${state.gizmoMode.toUpperCase()}  ·  撤销栈 ${state.undo.undoCount}`,
          style: { fontSize: theme.fontSizeXs + 1, color: theme.textSecondary },
        },
        {
          id: "editor-status-right",
          kind: "text",
          text: `GLFW 3.4 · WebGPU · ${state.upscaleBackend.toUpperCase()}`,
          style: {
            fontSize: theme.fontSizeXs + 1,
            fontFamily: "mono",
            color: theme.textMuted,
          },
        },
      ],
    };

    // UE5-style non-blocking bottom-right error toast with wrapped message & zero overflow.
    const wrapToastMessage = (text: string, maxCols = 52): string => {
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
    };

    const errorNode: Optional<UiNode> = state.errorBanner
      ? {
          id: "editor-error-banner",
          kind: "button",
          style: {
            position: "absolute",
            right: 16,
            bottom: statusH + 14,
            width: Math.min(440, Math.max(280, state.width - 32)),
            padding: [10, 12, 10, 16],
            gap: 10,
            flexDirection: "row",
            alignItems: "start",
            justifyContent: "space-between",
            borderRadius: theme.radiusMd,
            backgroundColor: theme.bgElevated,
            hoverBackgroundColor: theme.bgHover,
            borderColor: theme.danger,
            borderWidth: 1,
            shadowBlur: 18,
            shadowOffsetY: 6,
            shadowColor: theme.shadowColor,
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
                  text: wrapToastMessage(state.errorBanner, 50),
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
      style: { width: "100%", height: "100%", backgroundColor: [0, 0, 0, 0] },
      children: [
        menuBarNode,
        dockResult.uiNode,
        statusBar,
        ...(menuOverlay ? [menuOverlay] : []),
        ...(errorNode ? [errorNode] : []),
      ],
    };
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
      if (winTarget && (winTarget.width !== state.width || winTarget.height !== state.height)) {
        state.width = winTarget.width;
        state.height = winTarget.height;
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
      const width = winSize?.width ?? 1280;
      const height = winSize?.height ?? 720;

      const state: GpuEditorState = {
        dock: createDefaultEditorDock(),
        theme: options.theme === "light" ? lightEditorTheme : darkEditorTheme,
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
        logs: ["[Editor] 自举 GPU 编辑器已就绪 (Obsidian Slate · FreeType 原生字体 · 零 DOM)"],
        viewportRect: { x: 0, y: 0, width, height },
        width,
        height,
        tree: new UiTree(
          { id: "gpu-editor-root", kind: "box", style: { width: "100%", height: "100%" } },
          width,
          height,
        ),
        dirty: true,
        frameCount: 0,
        lastDtMs: 16.67,
      };
      w.insertResource(GpuEditorStateResource, state);

      // Spawn the native-resolution GPU UI HUD overlay camera for the editor workbench.
      w.spawn(...uiHudCamera({ order: 200 }), [Transform, {}]);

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
        ctrl?.registerShortcut("F5", () => {
          state.playing = !state.playing;
          state.dirty = true;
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
