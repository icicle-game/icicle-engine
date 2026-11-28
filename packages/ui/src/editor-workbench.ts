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
    ratio: 0.68,
    first: {
      kind: "split",
      id: "top-horizontal",
      direction: "horizontal",
      ratio: 0.2,
      first: {
        kind: "tabs",
        id: "left-dock",
        tabs: [{ id: "hierarchy", title: "层级 Hierarchy" }],
        activeTabId: "hierarchy",
      },
      second: {
        kind: "split",
        id: "center-right",
        direction: "horizontal",
        ratio: 0.72,
        first: {
          kind: "tabs",
          id: "viewport-dock",
          transparentBody: true,
          tabs: [{ id: "viewport", title: "3D 视口 Viewport" }],
          activeTabId: "viewport",
        },
        second: {
          kind: "tabs",
          id: "right-dock",
          tabs: [
            { id: "inspector", title: "检查器 Inspector" },
            { id: "material", title: "材质 Material" },
          ],
          activeTabId: "inspector",
        },
      },
    },
    second: {
      kind: "tabs",
      id: "bottom-dock",
      tabs: [
        { id: "assets", title: "资源 Assets" },
        { id: "timeline", title: "时间轴 Timeline" },
        { id: "vfx-graph", title: "特效图 VFX Graph" },
        { id: "profiler", title: "性能 Profiler" },
        { id: "console", title: "控制台 Console" },
      ],
      activeTabId: "assets",
    },
  };
}

function collectEntityTreeItems(w: World): readonly TreeItemSpec[] {
  const items: TreeItemSpec[] = [];
  const visit = (entity: Entity, depth: number) => {
    const badges: string[] = [];
    if (w.get(entity, Camera) !== undefined) badges.push("Cam");
    if (w.get(entity, MeshRenderer) !== undefined) badges.push("Mesh");
    if (w.get(entity, Transform) !== undefined && badges.length === 0) badges.push("Node");
    const kids = w.children(entity);
    items.push({
      id: String(entity),
      label: `Entity #${entity}`,
      depth,
      hasChildren: kids.length > 0,
      expanded: true,
      badge: badges.join(" "),
    });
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
 * (zero DOM, zero SolidJS, zero Electron), including 3D Transform Gizmo, Undo/Redo, Timeline,
 * VFX Node Graph, Material Editor, Asset Browser, Profiler, and strict Upscaler controls.
 */
export function createGpuEditorPlugin(options: GpuEditorOptions = {}): Plugin {
  const windowId = options.window ?? "main";
  const assetLabels = options.assetLabels ?? [
    "scenes/main.iscene",
    "models/hero.glb",
    "materials/pbr.imaterial",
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
        logMsg(`[Upscale] Switched to ${backend} (${quality})`);
      } catch (e) {
        // Strict no-fallback: preserve active backend and display clear error banner + console entry.
        const msg = e instanceof Error ? e.message : String(e);
        state.errorBanner = msg;
        logMsg(`[Error] ${msg}`);
      }
      state.dirty = true;
    };

    const spawnNewEntity = () => {
      let spawned: Optional<Entity>;
      state.undo.push({
        label: "Spawn Entity",
        execute: () => {
          spawned = options.onSpawnEntity
            ? options.onSpawnEntity(w)
            : w.spawn([Transform, { translation: [0, 0.5, 0], scale: [1, 1, 1] }]);
          state.selectedEntity = spawned;
          logMsg(`[Scene] Spawned Entity #${spawned}`);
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
        logMsg(`[Scene] Deleted Entity #${target}`);
      }
      state.selectedEntity = null;
      state.dirty = true;
    };

    const menus: readonly MenuSpec[] = [
      {
        id: "file",
        label: "文件 File",
        items: [
          {
            id: "new-entity",
            label: "新建实体 New Entity",
            shortcut: "Ctrl+N",
            onSelect: spawnNewEntity,
          },
          {
            id: "toggle-theme",
            label: theme.name === "icicle-dark" ? "浅色主题 Light" : "深色主题 Dark",
            onSelect: () => {
              state.theme = state.theme.name === "icicle-dark" ? lightEditorTheme : darkEditorTheme;
              logMsg(`[Theme] Switched to ${state.theme.name}`);
              state.dirty = true;
            },
          },
          { id: "sep-1", label: "", separator: true },
          {
            id: "reset-layout",
            label: "重置布局 Reset Dock",
            onSelect: () => {
              state.dock = createDefaultEditorDock();
              state.dirty = true;
            },
          },
        ],
      },
      {
        id: "edit",
        label: "编辑 Edit",
        items: [
          {
            id: "undo",
            label: "撤销 Undo",
            shortcut: "Ctrl+Z",
            disabled: !state.undo.canUndo,
            onSelect: () => {
              state.undo.undo();
              state.dirty = true;
            },
          },
          {
            id: "redo",
            label: "重做 Redo",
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
            label: "删除选中 Delete",
            shortcut: "Delete",
            disabled: state.selectedEntity === null,
            onSelect: deleteSelectedEntity,
          },
          {
            id: "play-pause",
            label: state.playing ? "暂停 Pause" : "运行 Play",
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
        label: "视图 View",
        items: editorViewModes.slice(0, 8).map((mode) => ({
          id: `mode-${mode}`,
          label: `Mode: ${mode}`,
          checked: state.viewMode === mode,
          onSelect: () => {
            state.viewMode = mode;
            logMsg(`[View] Mode set to ${mode}`);
            state.dirty = true;
          },
        })),
      },
    ];

    const gizmoModes: readonly { readonly id: GizmoMode; readonly label: string }[] = [
      { id: "translate", label: "W:Move" },
      { id: "rotate", label: "E:Rot" },
      { id: "scale", label: "R:Scale" },
    ];

    const quickUpscalers: readonly {
      id: "none" | "wgsl-fsr" | "wgsl-fsr1" | "fsr3" | "xess";
      label: string;
    }[] = [
      { id: "none", label: "OFF" },
      { id: "wgsl-fsr", label: "FSR2" },
      { id: "wgsl-fsr1", label: "FSR1" },
      { id: "fsr3", label: "FSR3" },
      { id: "xess", label: "XeSS" },
    ];

    const rightToolbar: UiNode[] = [
      ...gizmoModes.map(
        (g): UiNode => ({
          id: `editor-gizmo-${g.id}`,
          kind: "button",
          text: g.label,
          style: {
            height: 22,
            padding: [3, 6],
            borderRadius: theme.radiusSm,
            backgroundColor: state.gizmoMode === g.id ? theme.accent : theme.bgSurface,
            hoverBackgroundColor: theme.bgHover,
            color: theme.textPrimary,
            fontSize: theme.fontSizeSm,
          },
          onClick: () => {
            state.gizmoMode = g.id;
            state.dirty = true;
          },
        }),
      ),
      {
        id: "editor-btn-play",
        kind: "button",
        text: state.playing ? "Pause" : "Play",
        style: {
          height: 22,
          padding: [3, 10],
          borderRadius: theme.radiusSm,
          backgroundColor: state.playing ? theme.success : theme.bgSurface,
          hoverBackgroundColor: theme.accentHover,
          color: theme.textPrimary,
          fontSize: theme.fontSizeSm,
        },
        onClick: () => {
          state.playing = !state.playing;
          state.dirty = true;
        },
      },
      ...quickUpscalers.map(
        (u): UiNode => ({
          id: `editor-upscale-${u.id}`,
          kind: "button",
          text: u.label,
          style: {
            height: 22,
            padding: [3, 7],
            borderRadius: theme.radiusSm,
            backgroundColor: state.upscaleBackend === u.id ? theme.accent : theme.bgSurface,
            hoverBackgroundColor: theme.bgHover,
            color: theme.textPrimary,
            fontSize: theme.fontSizeSm,
          },
          onClick: () => applyUpscaling(u.id, state.upscaleQuality),
        }),
      ),
    ];

    const { bar: menuBarNode, overlay: menuOverlay } = buildMenuBar({
      id: "editor-menubar",
      menus,
      openMenuId: state.openMenuId,
      onToggleMenu: (next) => {
        state.openMenuId = next;
        state.dirty = true;
      },
      rightItems: rightToolbar,
      theme,
    });

    const entityItems = collectEntityTreeItems(w);
    const dockTop = 30;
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
          const toolbarH = 28;
          return [
            {
              id: "hier-actions",
              kind: "box",
              style: {
                width: rect.width,
                height: toolbarH,
                padding: [3, 6],
                gap: 6,
                flexDirection: "row",
                alignItems: "center",
                backgroundColor: theme.bgSurfaceAlt,
              },
              children: [
                {
                  id: "hier-btn-spawn",
                  kind: "button",
                  text: "+ Spawn",
                  style: {
                    height: 20,
                    padding: [2, 8],
                    borderRadius: theme.radiusSm,
                    backgroundColor: theme.accent,
                    hoverBackgroundColor: theme.accentHover,
                    color: theme.textPrimary,
                    fontSize: theme.fontSizeSm,
                  },
                  onClick: spawnNewEntity,
                },
                {
                  id: "hier-btn-delete",
                  kind: "button",
                  text: "Delete",
                  disabled: state.selectedEntity === null,
                  style: {
                    height: 20,
                    padding: [2, 8],
                    borderRadius: theme.radiusSm,
                    backgroundColor: theme.bgSurface,
                    hoverBackgroundColor: theme.danger,
                    color: theme.textPrimary,
                    fontSize: theme.fontSizeSm,
                  },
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
          const upLabel = main3d?.upscaling
            ? `${main3d.upscaling.backend} ${main3d.renderSize?.[0]}x${main3d.renderSize?.[1]} -> ${state.width}x${state.height}`
            : `Native ${state.width}x${state.height}`;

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
                        `Move ${axis.toUpperCase()}`,
                        `gizmo-move-${selEntity}-${axis}`,
                        { translation: next },
                      );
                    } else if (state.gizmoMode === "scale") {
                      const next: [number, number, number] = [...cur.scale];
                      next[idx] = Math.max(0.05, next[idx] + delta);
                      mutateTransformUndoable(
                        selEntity,
                        `Scale ${axis.toUpperCase()}`,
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
                        `Rotate ${axis.toUpperCase()}`,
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
            {
              id: "vp-badge",
              kind: "box",
              style: {
                position: "absolute",
                right: 10,
                top: 8,
                padding: [4, 8],
                borderRadius: theme.radiusSm,
                backgroundColor: [0.04, 0.06, 0.1, 0.78],
                borderColor: theme.border,
                borderWidth: 1,
              },
              children: [
                {
                  id: "vp-badge-text",
                  kind: "text",
                  text: `${state.viewMode.toUpperCase()} | ${upLabel} | ${state.lastDtMs.toFixed(1)} ms`,
                  style: { fontSize: theme.fontSizeSm, color: theme.textPrimary },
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
              id: "insp-empty",
              kind: "text",
              text: "在左侧层级选择实体以编辑属性",
              style: { padding: 10, fontSize: theme.fontSizeSm, color: theme.textMuted },
            });
          } else {
            sections.push({
              id: "insp-entity-title",
              kind: "text",
              text: `Selected: Entity #${sel}`,
              style: {
                padding: [6, 8],
                fontSize: theme.fontSizeMd,
                color: theme.textPrimary,
              },
            });
            const tx = w.get(sel, Transform);
            if (tx) {
              sections.push(
                buildCollapsibleSection({
                  id: "insp-transform",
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
                      label: "Position",
                      value: tx.translation,
                      step: 0.05,
                      onChange: (next) => {
                        mutateTransformUndoable(sel, "Edit Position", `insp-pos-${sel}`, {
                          translation: [next[0], next[1], next[2]],
                        });
                      },
                      theme,
                    }),
                    buildVec3Field({
                      id: "insp-scale",
                      label: "Scale",
                      value: tx.scale,
                      step: 0.05,
                      onChange: (next) => {
                        mutateTransformUndoable(sel, "Edit Scale", `insp-scale-${sel}`, {
                          scale: [
                            Math.max(0.01, next[0]),
                            Math.max(0.01, next[1]),
                            Math.max(0.01, next[2]),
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
              id: "insp-upscaling",
              title: "Upscaling & Theme",
              expanded: state.upscaleExpanded,
              onToggle: () => {
                state.upscaleExpanded = !state.upscaleExpanded;
                state.dirty = true;
              },
              theme,
              children: [
                buildCheckbox({
                  id: "insp-dark-theme",
                  label: "Dark Editor Theme",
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
              children: sections,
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
                `[Timeline] Recorded keyframe for Entity #${sel} @ ${state.timeline.time.toFixed(2)}s`,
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
          const items: TreeItemSpec[] = assetLabels.map((a, idx) => ({
            id: `asset-${idx}`,
            label: a,
            depth: 0,
            badge: a.split(".").pop() ?? "asset",
          }));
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
                logMsg(`[Asset] Inspected ${id}`);
              },
              theme,
            }),
          ];
        }

        if (tabId === "profiler") {
          return [
            buildProfilerBar({
              id: "prof-frame",
              label: "Frame Total",
              valueMs: state.lastDtMs,
              budgetMs: 16.67,
              theme,
            }),
            buildProfilerBar({
              id: "prof-ui",
              label: "icicle.ui.render",
              valueMs: Math.min(state.lastDtMs * 0.15, 2.4),
              budgetMs: 16.67,
              theme,
            }),
            buildProfilerBar({
              id: "prof-entities",
              label: `Entities (${entityItems.length})`,
              valueMs: entityItems.length * 0.02,
              budgetMs: 16.67,
              theme,
            }),
          ];
        }

        // Console tab
        const logNodes: UiNode[] = state.logs.slice(-12).map((line, i) => ({
          id: `console-line-${i}`,
          kind: "text",
          text: line,
          style: {
            padding: [2, 8],
            fontSize: theme.fontSizeSm,
            color: line.startsWith("[Error]") ? theme.danger : theme.textSecondary,
          },
        }));
        return [
          buildScrollView({
            id: "editor-console-scroll",
            width: rect.width,
            height: rect.height,
            contentHeight: Math.max(rect.height, logNodes.length * 18),
            scrollY: state.bottomScrollY,
            onScroll: (next) => {
              state.bottomScrollY = next;
              state.dirty = true;
            },
            children: logNodes,
            theme,
          }),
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
        width: state.width,
        height: statusH,
        padding: [4, 10],
        flexDirection: "row",
        justifyContent: "space-between",
        alignItems: "center",
        backgroundColor: theme.bgHeader,
        borderColor: theme.borderSubtle,
        borderWidth: 1,
      },
      children: [
        {
          id: "editor-status-left",
          kind: "text",
          text: `Icicle GPU Editor | Entities: ${entityItems.length} | Gizmo: ${state.gizmoMode} | Undo: ${state.undo.undoCount}`,
          style: { fontSize: theme.fontSizeSm, color: theme.textSecondary },
        },
        {
          id: "editor-status-right",
          kind: "text",
          text: `Upscale: ${state.upscaleBackend} (${state.upscaleQuality}) | Frame #${state.frameCount}`,
          style: { fontSize: theme.fontSizeSm, color: theme.textMuted },
        },
      ],
    };

    const errorNode: Optional<UiNode> = state.errorBanner
      ? {
          id: "editor-error-banner",
          kind: "button",
          text: `${state.errorBanner} (点击关闭)`,
          style: {
            position: "absolute",
            left: 16,
            top: 38,
            width: Math.max(240, state.width - 32),
            height: 28,
            padding: [6, 12],
            borderRadius: theme.radiusSm,
            backgroundColor: theme.danger,
            color: [1, 0.96, 0.96, 1],
            fontSize: theme.fontSizeSm,
            zIndex: 300,
          },
          onClick: () => {
            state.errorBanner = undefined;
            state.dirty = true;
          },
        }
      : undefined;

    state.tree.root = {
      id: "gpu-editor-root",
      kind: "box",
      style: { width: "100%", height: "100%" },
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
        logs: ["[Editor] Self-hosted GPU Editor initialized (zero DOM / zero Electron)"],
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
