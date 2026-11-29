import {
  ChildOf,
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entity,
  type HostWindowControls,
  type HostWindowResizeEdge,
  type Nullable,
  type ObjectResource,
  type Optional,
  type Plugin,
  PostUpdate,
  type Scene,
  SceneId,
  saveScene,
  Transform,
  type UpscaleQuality,
  type UpscalerKind,
  type World,
  world,
} from "@icicle-engine/core";
import {
  Camera,
  type CameraView,
  MeshRenderer,
  Projection,
  RenderViews,
  type ViewMode,
  Visibility,
  viewModes,
} from "@icicle-engine/render";
import { buildDockUi, type DockNode, setDockActiveTab } from "./dock.ts";
import {
  buildTransformGizmoUi,
  type GizmoAxis,
  type GizmoMode,
  type GizmoPlane,
} from "./editor-gizmo.ts";
import {
  buildMaterialPanelUi,
  createDefaultMaterialState,
  type EditorMaterialState,
} from "./editor-material.ts";
import { pickSceneEntity, worldMatrixOfEntity } from "./editor-picking.ts";
import { buildSettingsModalUi, type EditorSettingsCategory } from "./editor-settings.ts";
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
import { withAlpha } from "./tokens/color.ts";
import type { Density } from "./tokens/scale.ts";
import { builtinTheme, DEFAULT_THEME_ID } from "./tokens/theme.ts";
import { type DesignTokens, resolveDesignTokens, stateColor } from "./tokens/tokens.ts";
import { UiPlugin, UiRuntime, uiHudCamera } from "./ui-plugin.ts";
import {
  type UiColor,
  type UiDragEvent,
  type UiNode,
  type UiPointerEvent,
  type UiTooltip,
  UiTree,
  type UiVectorStroke,
} from "./ui-tree.ts";
import {
  buildCheckbox,
  buildCollapsibleSection,
  buildDragNumber,
  buildMenuBar,
  buildScrollView,
  buildTreeView,
  buildVec3Field,
  type MenuSpec,
  type TreeItemSpec,
} from "./widgets.ts";

/** View Modes offered by the self-hosted GPU Editor, matching `@icicle-engine/render`. */
export const editorViewModes: readonly ViewMode[] = viewModes;

export type EditorPlayMode = "edit" | "playing" | "paused";
export type EditorPlayTransition = "play" | "play-paused" | "stop";
export type EditorSceneTool = "view" | GizmoMode;
export type EditorDrawerTab = "assets" | "timeline" | "vfx-graph" | "console";
export type EditorRightTab = "inspector" | "material";
export type EditorEntityTypeFilter = "all" | "camera" | "mesh";
export type EditorAssetFolder = "all" | "scenes" | "models" | "materials" | "vfx";

/** Independent render-side camera backing the Editor's Scene viewport (never mutates World entities). */
export interface EditorSceneCamera {
  position: [number, number, number];
  rotation: [number, number, number, number];
  fovY: number;
  near: number;
  far: number;
  speed: number;
  initialized: boolean;
}

/** Stable SceneId for the Editor's internal screen-space HUD camera, stripped from PIE scene snapshots. */
export const EDITOR_HUD_CAMERA_SCENE_ID = "__icicle_editor_hud__";

interface TransformValues {
  readonly translation: [number, number, number];
  readonly rotation: [number, number, number, number];
  readonly scale: [number, number, number];
}

export interface GpuEditorOptions {
  /** Window id hosting the GPU Editor; defaults to `"main"`. */
  readonly window?: Optional<string>;
  /** Initial built-in Theme id; defaults to `"glacier"`. */
  readonly theme?: Optional<string>;
  /** Initial Density; defaults to `"default"`. */
  readonly density?: Optional<Density>;
  /** Initial global UI scale factor (`0.75` .. `1.75`); defaults to `1.0`. */
  readonly uiScale?: Optional<number>;
  /** Hover dwell delay in milliseconds before showing a tooltip; defaults to `220`. */
  readonly tooltipDelayMs?: Optional<number>;
  /** Optional list of project asset labels shown in the Project Browser. */
  readonly assetLabels?: Optional<readonly string[]>;
  /** Optional custom spawn callback for the Hierarchy Create button. */
  readonly onSpawnEntity?: Optional<(world: World) => Entity>;
  /** Shared UI shell state reused across Edit App and Play App inside `createPieEditorSession`. */
  readonly sharedState?: Optional<GpuEditorState>;
}

export interface ActiveEditorTooltip {
  readonly nodeId: string;
  readonly tooltip: UiTooltip;
  readonly x: number;
  readonly y: number;
}

export interface GpuEditorState {
  dock: DockNode;
  /** Design tokens every panel builds from; replaced as a whole when the appearance changes. */
  tokens: DesignTokens;
  playMode: EditorPlayMode;
  stepOnceRequested: boolean;
  pendingPlayTransition: Nullable<EditorPlayTransition>;
  assetFolder: EditorAssetFolder;
  openPopover: Nullable<"add-component">;
  settingsOpen: boolean;
  settingsCategory: EditorSettingsCategory;
  settingsScrollY: number;
  tooltipDelayMs: number;
  uiScale: number;
  physicalWidth: number;
  physicalHeight: number;
  zenMode: boolean;
  showGizmos: boolean;
  showFps: boolean;
  focusGameOnPlay: boolean;
  sceneCamera: EditorSceneCamera;
  commandPaletteOpen: boolean;
  entityTypeFilter: EditorEntityTypeFilter;
  openMenuId: Nullable<string>;
  selectedEntity: Nullable<Entity>;
  hierarchyFilter: string;
  sceneTool: EditorSceneTool;
  gizmoMode: GizmoMode;
  undo: EditorUndoStack;
  timeline: TimelineState;
  vfxGraph: VfxGraphState;
  material: EditorMaterialState;
  hierarchyScrollY: number;
  inspectorScrollY: number;
  transformExpanded: boolean;
  rendererExpanded: boolean;
  cameraExpanded: boolean;
  viewMode: ViewMode;
  upscaleBackend: "none" | "auto" | UpscalerKind;
  upscaleQuality: UpscaleQuality;
  upscaleSharpness: number;
  lastExternalUpscaleKey: string;
  errorBanner: Optional<string>;
  hoverTooltipId: Nullable<string>;
  hoverElapsedMs: number;
  activeTooltip: Nullable<ActiveEditorTooltip>;
  activeGizmoHandle: Nullable<string>;
  sceneFlyActive: boolean;
  vpPointerDownPos: Nullable<readonly [number, number]>;
  vpDragged: boolean;
  logs: string[];
  viewportRect: LayoutRect;
  lastSyncedCamViewport: string;
  lastSceneOverrideKey: string;
  lastMain3dViewportKey: string;
  lastHostNowMs: Optional<number>;
  lastTitlebarClickMs: Nullable<number>;
  hostNow?: Optional<() => number>;
  windowControls?: Optional<HostWindowControls>;
  width: number;
  height: number;
  tree: UiTree;
  dirty: boolean;
  frameCount: number;
  lastDtMs: number;
}

export const GpuEditorStateResource: ObjectResource<GpuEditorState> =
  defineObjectResource<GpuEditorState>("icicle.GpuEditorState", { state: false });

const worldRebuildHooks = new WeakMap<World, () => void>();

/** Design tokens for the initial appearance; throws on an unknown Theme id. */
export function initialEditorTokens(
  options: Pick<GpuEditorOptions, "theme" | "density">,
): DesignTokens {
  const id = options.theme ?? DEFAULT_THEME_ID;
  const theme = builtinTheme(id);
  if (!theme) throw new Error(`Unknown theme "${id}".`);
  return resolveDesignTokens({ theme, density: options.density ?? "default", reduceMotion: false });
}

/**
 * Resolves a new token set for a Theme or Density change and marks the tree for a full rebuild.
 * Returns `false` (and changes nothing) for an unknown Theme id.
 */
export function setEditorAppearance(
  state: Pick<GpuEditorState, "tokens" | "dirty">,
  change: { readonly theme?: Optional<string>; readonly density?: Optional<Density> },
): boolean {
  const theme = change.theme === undefined ? state.tokens.theme : builtinTheme(change.theme);
  if (!theme) return false;
  state.tokens = resolveDesignTokens({
    theme,
    density: change.density ?? state.tokens.density,
    reduceMotion: state.tokens.reduceMotion,
  });
  state.dirty = true;
  return true;
}

/** Immediately rebuilds the GPU Editor UI tree bound to `w` (used across PIE App switches). */
export function rebuildEditorUiNow(w: World): void {
  worldRebuildHooks.get(w)?.();
}

/** Pulls external RenderViews upscaling configuration into `state` whenever it changes. */
export function pullRenderSettingsFromViews(
  w: World,
  state: GpuEditorState,
  windowId: string,
): void {
  const views = w.resource(RenderViews);
  if (!views) return;
  const setting = views.upscalingSetting(windowId);
  const key = setting?.enabled
    ? `${setting.backend ?? "auto"}:${setting.quality ?? "quality"}:${setting.sharpness ?? 0.25}`
    : "none";
  if (key === state.lastExternalUpscaleKey) return;
  state.lastExternalUpscaleKey = key;
  if (!setting?.enabled || setting.backend === "none") {
    state.upscaleBackend = "none";
  } else {
    state.upscaleBackend = setting.backend ?? "auto";
    if (setting.quality !== undefined) state.upscaleQuality = setting.quality;
    if (setting.sharpness !== undefined) state.upscaleSharpness = setting.sharpness;
  }
  state.dirty = true;
}

function findViewportTabInDock(dock: DockNode): Optional<"viewport" | "game"> {
  if (dock.kind === "tabs") {
    return dock.id === "viewport-group"
      ? dock.activeTabId === "game"
        ? "game"
        : "viewport"
      : undefined;
  }
  return findViewportTabInDock(dock.first) ?? findViewportTabInDock(dock.second);
}

/** Returns whether the Editor viewport tab group currently shows `"viewport"` (Scene) or `"game"` (Game). */
export function getActiveViewportTab(dock: DockNode): "viewport" | "game" {
  return findViewportTabInDock(dock) ?? "viewport";
}

function collectWindowCameras(w: World): readonly {
  readonly entity: Entity;
  readonly path: string;
  readonly order: number;
}[] {
  const result: { readonly entity: Entity; readonly path: string; readonly order: number }[] = [];
  const visit = (e: Entity): void => {
    const cam = w.get(e, Camera);
    if (cam && cam.target === "window" && cam.path !== "icicle.ui") {
      result.push({ entity: e, path: cam.path, order: cam.order });
    }
    for (const child of w.children(e)) visit(child);
  };
  for (const root of w.roots()) visit(root);
  result.sort((a, b) => a.order - b.order || (a.entity as number) - (b.entity as number));
  return result;
}

function findPrimary3dCameraEntity(w: World): Optional<Entity> {
  return collectWindowCameras(w).find((c) => c.path !== "icicle.2d")?.entity;
}

function hasOnly2dWindowCamera(w: World): boolean {
  const cams = collectWindowCameras(w);
  return cams.length > 0 && cams.every((c) => c.path === "icicle.2d");
}

function quatFromMat3x4(m: readonly number[]): [number, number, number, number] {
  const c0x = m[0] ?? 1;
  const c0y = m[4] ?? 0;
  const c0z = m[8] ?? 0;
  const c1x = m[1] ?? 0;
  const c1y = m[5] ?? 1;
  const c1z = m[9] ?? 0;
  const c2x = m[2] ?? 0;
  const c2y = m[6] ?? 0;
  const c2z = m[10] ?? 1;
  const l0 = Math.hypot(c0x, c0y, c0z) || 1;
  const l1 = Math.hypot(c1x, c1y, c1z) || 1;
  const l2 = Math.hypot(c2x, c2y, c2z) || 1;
  const m00 = c0x / l0;
  const m10 = c0y / l0;
  const m20 = c0z / l0;
  const m01 = c1x / l1;
  const m11 = c1y / l1;
  const m21 = c1z / l1;
  const m02 = c2x / l2;
  const m12 = c2y / l2;
  const m22 = c2z / l2;
  const trace = m00 + m11 + m22;
  let x = 0;
  let y = 0;
  let z = 0;
  let w = 1;
  if (trace > 0) {
    const s = Math.sqrt(trace + 1.0) * 2;
    w = 0.25 * s;
    x = (m21 - m12) / s;
    y = (m02 - m20) / s;
    z = (m10 - m01) / s;
  } else if (m00 > m11 && m00 > m22) {
    const s = Math.sqrt(1.0 + m00 - m11 - m22) * 2;
    w = (m21 - m12) / s;
    x = 0.25 * s;
    y = (m01 + m10) / s;
    z = (m02 + m20) / s;
  } else if (m11 > m22) {
    const s = Math.sqrt(1.0 + m11 - m00 - m22) * 2;
    w = (m02 - m20) / s;
    x = (m01 + m10) / s;
    y = 0.25 * s;
    z = (m12 + m21) / s;
  } else {
    const s = Math.sqrt(1.0 + m22 - m00 - m11) * 2;
    w = (m10 - m01) / s;
    x = (m02 + m20) / s;
    y = (m12 + m21) / s;
    z = 0.25 * s;
  }
  const len = Math.hypot(x, y, z, w) || 1;
  return [x / len, y / len, z / len, w / len];
}

function worldDeltaToParentLocal(
  w: World,
  entity: Entity,
  delta: readonly [number, number, number],
): [number, number, number] {
  const parent = w.get(entity, ChildOf)?.parent;
  if (parent === undefined) return [delta[0], delta[1], delta[2]];
  const m = worldMatrixOfEntity(w, parent);
  if (!m) return [delta[0], delta[1], delta[2]];
  const a00 = m[0] ?? 1;
  const a01 = m[1] ?? 0;
  const a02 = m[2] ?? 0;
  const a10 = m[4] ?? 0;
  const a11 = m[5] ?? 1;
  const a12 = m[6] ?? 0;
  const a20 = m[8] ?? 0;
  const a21 = m[9] ?? 0;
  const a22 = m[10] ?? 1;
  const c00 = a11 * a22 - a12 * a21;
  const c01 = -(a10 * a22 - a12 * a20);
  const c02 = a10 * a21 - a11 * a20;
  const det = a00 * c00 + a01 * c01 + a02 * c02;
  if (Math.abs(det) < 1e-9) return [delta[0], delta[1], delta[2]];
  const inv = 1 / det;
  const i00 = c00 * inv;
  const i01 = -(a01 * a22 - a02 * a21) * inv;
  const i02 = (a01 * a12 - a02 * a11) * inv;
  const i10 = c01 * inv;
  const i11 = (a00 * a22 - a02 * a20) * inv;
  const i12 = -(a00 * a12 - a02 * a10) * inv;
  const i20 = c02 * inv;
  const i21 = -(a00 * a21 - a01 * a20) * inv;
  const i22 = (a00 * a11 - a01 * a10) * inv;
  return [
    i00 * delta[0] + i01 * delta[1] + i02 * delta[2],
    i10 * delta[0] + i11 * delta[1] + i12 * delta[2],
    i20 * delta[0] + i21 * delta[1] + i22 * delta[2],
  ];
}

function worldAxisToParentLocal(
  w: World,
  entity: Entity,
  axisDir: readonly [number, number, number],
): [number, number, number] {
  const parent = w.get(entity, ChildOf)?.parent;
  if (parent === undefined) return [axisDir[0], axisDir[1], axisDir[2]];
  const m = worldMatrixOfEntity(w, parent);
  if (!m) return [axisDir[0], axisDir[1], axisDir[2]];
  const [qx, qy, qz, qw] = quatFromMat3x4(m);
  const v = rotateVecByQuat([-qx, -qy, -qz, qw], axisDir);
  const len = Math.hypot(v[0], v[1], v[2]) || 1;
  return [v[0] / len, v[1] / len, v[2] / len];
}

/** Seeds `state.sceneCamera` from the World's primary 3D camera entity (or sensible studio defaults). */
export function resetSceneCameraFromWorld(w: World, state: GpuEditorState): void {
  const camEntity = findPrimary3dCameraEntity(w);
  const worldMat = camEntity !== undefined ? worldMatrixOfEntity(w, camEntity) : undefined;
  const proj = camEntity !== undefined ? w.get(camEntity, Projection) : undefined;
  if (worldMat) {
    state.sceneCamera.position = [worldMat[3] ?? 0, worldMat[7] ?? 0, worldMat[11] ?? 0];
    state.sceneCamera.rotation = quatFromMat3x4(worldMat);
  } else {
    state.sceneCamera.position = [0, 3.2, 5.5];
    state.sceneCamera.rotation = [-0.12, 0, 0, 0.992774];
  }
  state.sceneCamera.fovY = proj && proj.fovY > 0.05 ? proj.fovY : 0.85;
  state.sceneCamera.near = proj && proj.near > 0 ? proj.near : 0.1;
  state.sceneCamera.far = proj && proj.far > state.sceneCamera.near ? proj.far : 200;
  state.sceneCamera.initialized = camEntity !== undefined;
}

/**
 * Synchronizes `RenderViews.setOverride` so the `Scene` tab always renders through the Editor's
 * independent `state.sceneCamera` (even during Play Mode), while the `Game` tab (or pure 2D
 * orthographic projects) clears the override and renders directly through the live `Camera` entity.
 */
export function syncSceneCameraOverride(w: World, state: GpuEditorState, windowId: string): void {
  const views = w.resource(RenderViews);
  if (!views) return;
  if (getActiveViewportTab(state.dock) === "game" || hasOnly2dWindowCamera(w)) {
    if (views.hasOverride(windowId)) {
      views.setOverride(windowId, null);
    }
    state.lastSceneOverrideKey = "none";
    return;
  }
  if (!state.sceneCamera.initialized) {
    resetSceneCameraFromWorld(w, state);
  }
  const cam = state.sceneCamera;
  const key = `${cam.position.join(",")}|${cam.rotation.join(",")}|${cam.fovY}|${cam.near}|${cam.far}`;
  if (views.hasOverride(windowId) && state.lastSceneOverrideKey === key) {
    return;
  }
  state.lastSceneOverrideKey = key;
  views.setOverride(windowId, {
    transform: {
      translation: [cam.position[0], cam.position[1], cam.position[2]],
      rotation: [cam.rotation[0], cam.rotation[1], cam.rotation[2], cam.rotation[3]],
    },
    projection: {
      kind: "perspective",
      fovY: cam.fovY,
      near: cam.near,
      far: cam.far,
    },
  });
}

/** Ensures the Editor's internal native-resolution HUD overlay camera is alive in `w`. */
export function ensureEditorHudCamera(w: World): Entity {
  for (const root of w.roots()) {
    if (w.get(root, SceneId) === EDITOR_HUD_CAMERA_SCENE_ID) return root;
  }
  return w.spawn([SceneId, EDITOR_HUD_CAMERA_SCENE_ID], ...uiHudCamera({ order: 200 }), [
    Transform,
    {},
  ]);
}

/**
 * Captures the full authoritative Scene from `w` via `saveScene`, excluding only the Editor's
 * internal HUD camera entity so PIE Play Apps clone every authored Entity, Component, Hierarchy,
 * and Resource cleanly.
 */
export function captureEditorScene(w: World): { scene: Scene; uncovered: readonly string[] } {
  const { scene, uncovered } = saveScene(w);
  return {
    scene: {
      ...scene,
      entities: scene.entities.filter((e) => e.id !== EDITOR_HUD_CAMERA_SCENE_ID),
    },
    uncovered,
  };
}

/**
 * Default High-Density Studio Dock Layout:
 * - Left/Center (77.5%) split vertically: Top (72% = Hierarchy 21% | Scene/Game 79%) / Bottom (28%)
 * - Right (22.5%, full height): Inspector | Material
 */
export function createDefaultEditorDock(): DockNode {
  return {
    kind: "split",
    id: "root-h",
    direction: "horizontal",
    ratio: 0.775,
    first: {
      kind: "split",
      id: "main-v",
      direction: "vertical",
      ratio: 0.72,
      first: {
        kind: "split",
        id: "top-h",
        direction: "horizontal",
        ratio: 0.21,
        first: {
          kind: "tabs",
          id: "hierarchy-group",
          tabs: [
            {
              id: "hierarchy",
              title: "Hierarchy",
              icon: "layers",
              tooltip: {
                title: "层级视图",
                description: "显示并管理当前场景中全部实体的父子层级结构。",
                doc: "World.roots()",
              },
            },
          ],
          activeTabId: "hierarchy",
        },
        second: {
          kind: "tabs",
          id: "viewport-group",
          transparentBody: true,
          tabs: [
            {
              id: "viewport",
              title: "Scene",
              icon: "mesh",
              tooltip: {
                title: "场景视图 (独立编辑相机)",
                description:
                  "使用独立编辑器相机观察与编辑场景，不随游戏摄像机移动（右键旋转、中键平移、滚轮缩放、F 聚焦）。",
              },
            },
            {
              id: "game",
              title: "Game",
              icon: "play",
              tooltip: {
                title: "游戏视图",
                description: "按主相机最终渲染画面进行无遮挡预览。",
              },
            },
          ],
          activeTabId: "viewport",
        },
      },
      second: {
        kind: "tabs",
        id: "bottom-group",
        tabs: [
          {
            id: "assets",
            title: "Project",
            icon: "folder",
            tooltip: {
              title: "项目浏览器",
              description: "浏览工程中的场景、模型、材质与特效资产。",
            },
          },
          {
            id: "console",
            title: "Console",
            icon: "terminal",
            tooltip: {
              title: "控制台",
              description: "查看编辑器状态日志、场景操作与运行时错误提示。",
            },
          },
          {
            id: "timeline",
            title: "Animation",
            icon: "timeline",
            tooltip: {
              title: "动画时间轴",
              description: "为选中实体录制与插值 Transform 关键帧动画。",
            },
          },
          {
            id: "vfx-graph",
            title: "VFX Graph",
            icon: "nodes",
            tooltip: {
              title: "粒子特效图",
              description: "可视化编辑 GPU 粒子发射、形状、力场、SDF 碰撞与渲染参数。",
            },
          },
        ],
        activeTabId: "assets",
      },
    },
    second: {
      kind: "tabs",
      id: "inspector-group",
      tabs: [
        {
          id: "inspector",
          title: "Inspector",
          icon: "sliders",
          tooltip: {
            title: "检视器",
            description: "查看并实时修改当前选中实体的 ECS 组件与属性。",
          },
        },
        {
          id: "material",
          title: "Material",
          icon: "brand",
          tooltip: {
            title: "材质编辑器",
            description: "调整着色模型（PBR / Unlit / Toon）与反照率、金属度、粗糙度。",
          },
        },
      ],
      activeTabId: "inspector",
    },
  };
}

/** Converts a quaternion `[x, y, z, w]` to Unity-style Euler angles in degrees `[pitch, yaw, roll]`. */
function quatToEulerDeg(q: readonly [number, number, number, number]): [number, number, number] {
  const [x, y, z, w] = q;
  const sinr = 2 * (w * x + y * z);
  const cosr = 1 - 2 * (x * x + y * y);
  const rx = Math.atan2(sinr, cosr);

  const sinp = 2 * (w * y - z * x);
  const ry = Math.abs(sinp) >= 1 ? Math.sign(sinp) * (Math.PI / 2) : Math.asin(sinp);

  const siny = 2 * (w * z + x * y);
  const cosy = 1 - 2 * (y * y + z * z);
  const rz = Math.atan2(siny, cosy);

  const toDeg = 180 / Math.PI;
  return [rx * toDeg, ry * toDeg, rz * toDeg];
}

/** Converts Euler angles in degrees `[pitch, yaw, roll]` to a unit quaternion `[x, y, z, w]`. */
function eulerDegToQuat(e: readonly [number, number, number]): [number, number, number, number] {
  const toRad = Math.PI / 180;
  const hx = e[0] * toRad * 0.5;
  const hy = e[1] * toRad * 0.5;
  const hz = e[2] * toRad * 0.5;
  const cx = Math.cos(hx);
  const sx = Math.sin(hx);
  const cy = Math.cos(hy);
  const sy = Math.sin(hy);
  const cz = Math.cos(hz);
  const sz = Math.sin(hz);
  return [
    sx * cy * cz - cx * sy * sz,
    cx * sy * cz + sx * cy * sz,
    cx * cy * sz - sx * sy * cz,
    cx * cy * cz + sx * sy * sz,
  ];
}

/** Builds a unit look-at orientation quaternion for Scene Camera framing (`F` key). */
function lookAtQuat(
  eye: readonly [number, number, number],
  target: readonly [number, number, number],
): [number, number, number, number] {
  let zx = eye[0] - target[0];
  let zy = eye[1] - target[1];
  let zz = eye[2] - target[2];
  const zLen = Math.hypot(zx, zy, zz) || 1;
  zx /= zLen;
  zy /= zLen;
  zz /= zLen;
  let xx = zz;
  let xz = -zx;
  const xLen = Math.hypot(xx, xz) || 1;
  xx /= xLen;
  xz /= xLen;
  const yx = zy * xz;
  const yy = zz * xx - zx * xz;
  const yz = -zy * xx;
  const trace = xx + yy + zz;
  if (trace > 0) {
    const s = Math.sqrt(trace + 1) * 2;
    return [(yz - zy) / s, (zx - xz) / s, -yx / s, 0.25 * s];
  }
  if (xx > yy && xx > zz) {
    const s = Math.sqrt(1 + xx - yy - zz) * 2;
    return [0.25 * s, yx / s, (zx + xz) / s, (yz - zy) / s];
  }
  if (yy > zz) {
    const s = Math.sqrt(1 + yy - xx - zz) * 2;
    return [yx / s, 0.25 * s, (yz + zy) / s, (zx - xz) / s];
  }
  const s = Math.sqrt(1 + zz - xx - yy) * 2;
  return [(zx + xz) / s, (yz + zy) / s, 0.25 * s, -yx / s];
}

function rotateVecByQuat(
  q: readonly [number, number, number, number],
  v: readonly [number, number, number],
): [number, number, number] {
  const [qx, qy, qz, qw] = q;
  const [vx, vy, vz] = v;
  const tx = 2 * (qy * vz - qz * vy);
  const ty = 2 * (qz * vx - qx * vz);
  const tz = 2 * (qx * vy - qy * vx);
  return [
    vx + qw * tx + (qy * tz - qz * ty),
    vy + qw * ty + (qz * tx - qx * tz),
    vz + qw * tz + (qx * ty - qy * tx),
  ];
}

function mulQuat(
  a: readonly [number, number, number, number],
  b: readonly [number, number, number, number],
): [number, number, number, number] {
  const [ax, ay, az, aw] = a;
  const [bx, by, bz, bw] = b;
  const x = aw * bx + ax * bw + ay * bz - az * by;
  const y = aw * by - ax * bz + ay * bw + az * bx;
  const z = aw * bz + ax * by - ay * bx + az * bw;
  const w = aw * bw - ax * bx - ay * by - az * bz;
  const len = Math.hypot(x, y, z, w) || 1;
  return [x / len, y / len, z / len, w / len];
}

function collectEntityTreeItems(
  w: World,
  t: DesignTokens,
  filterText: string,
  typeFilter: EditorEntityTypeFilter,
): readonly TreeItemSpec[] {
  const items: TreeItemSpec[] = [];
  const needle = filterText.trim().toLowerCase();
  const visit = (entity: Entity, depth: number) => {
    const sceneId = w.get(entity, SceneId);
    // Exclude only the Editor's internal HUD overlay camera from the user's Scene Hierarchy.
    if (sceneId === EDITOR_HUD_CAMERA_SCENE_ID) return;
    const cam = w.get(entity, Camera);
    const isCam = cam !== undefined;
    const isMesh = w.get(entity, MeshRenderer) !== undefined;
    const matchesType =
      typeFilter === "all" ||
      (typeFilter === "camera" && isCam) ||
      (typeFilter === "mesh" && isMesh);
    const icon: EditorIconName = isCam ? "camera" : isMesh ? "mesh" : "node";
    const iconColor = isCam
      ? t.color.text.secondary
      : isMesh
        ? t.color.text.secondary
        : t.color.text.secondary;
    const label =
      sceneId ?? (isCam ? `Camera #${entity}` : isMesh ? `Mesh #${entity}` : `Object #${entity}`);
    const kids = w.children(entity);
    const matchesSearch =
      needle.length === 0 ||
      label.toLowerCase().includes(needle) ||
      String(entity).includes(needle);
    if (matchesType && matchesSearch) {
      items.push({
        id: String(entity),
        label,
        depth: needle.length > 0 || typeFilter !== "all" ? 0 : depth,
        hasChildren: kids.length > 0 && needle.length === 0 && typeFilter === "all",
        expanded: true,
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

function wrapToastMessage(text: string, maxCols = 46): string {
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
  if (!views) return;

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
  views.setViewportRect(windowId, [fx, fy, fw, fh]);
}

const NO_LINE_START_PUNCT = new Set("），。；、：！？)].,;:!?");

function wrapTooltipLines(text: string, maxUnits = 20): readonly string[] {
  const lines: string[] = [];
  for (const para of text.split("\n")) {
    let cur = "";
    let units = 0;
    for (const ch of para) {
      const w = (ch.codePointAt(0) ?? 0) > 0xff ? 1.0 : 0.56;
      if (units + w > maxUnits && cur.length > 0 && !NO_LINE_START_PUNCT.has(ch)) {
        lines.push(cur);
        cur = ch === " " ? "" : ch;
        units = ch === " " ? 0 : w;
      } else {
        cur += ch;
        units += w;
      }
    }
    if (cur.length > 0) lines.push(cur);
  }
  return lines.slice(0, 4);
}

function visualUnits(text: string): number {
  let u = 0;
  for (const ch of text) {
    u += (ch.codePointAt(0) ?? 0) > 0xff ? 1.0 : 0.56;
  }
  return u;
}

/** Builds a viewport-clamped Unity-style hover tooltip card with Chinese explanation and doc hint. */
function buildTooltipOverlay(
  active: ActiveEditorTooltip,
  viewportW: number,
  viewportH: number,
  t: DesignTokens,
): UiNode {
  const { tooltip } = active;
  const descLines = tooltip.description ? wrapTooltipLines(tooltip.description, 20.5) : [];
  const titleFont = t.type.body.fontSize;
  const descFont = t.type.caption.fontSize;
  const docFont = t.type.caption.fontSize;

  const headerUnits =
    visualUnits(tooltip.title) + (tooltip.shortcut ? visualUnits(tooltip.shortcut) + 2.8 : 0);
  let maxPx = Math.ceil(headerUnits * titleFont) + 26;
  for (const line of descLines) {
    maxPx = Math.max(maxPx, Math.ceil(visualUnits(line) * descFont) + 24);
  }
  if (tooltip.doc) {
    // Monospace glyphs advance ~0.62 * fontSize per ASCII character in FreeType.
    maxPx = Math.max(maxPx, Math.ceil(tooltip.doc.length * 0.62 * docFont) + 24);
  }
  const tipW = Math.min(Math.max(80, viewportW - 12), Math.max(132, Math.min(284, maxPx)));
  // Match GlyphAtlas.measureText lineHeight (`Math.ceil(fontSize * 1.35)`) + vertical padding (12) + gaps (3).
  const titleH = Math.ceil(titleFont * 1.35);
  const descLineH = Math.ceil(descFont * 1.35);
  const docH = Math.ceil(docFont * 1.35);
  const tipH = 14 + titleH + descLines.length * (descLineH + 3) + (tooltip.doc ? docH + 3 : 0);

  let left = active.x + 12;
  let top = active.y + 18;
  if (left + tipW > viewportW - 8) left = active.x - tipW - 12;
  if (top + tipH > viewportH - 8) top = active.y - tipH - 12;
  left = Math.round(Math.max(6, Math.min(viewportW - tipW - 6, left)));
  top = Math.round(Math.max(6, Math.min(viewportH - tipH - 6, top)));

  return {
    id: "editor-tooltip",
    kind: "box",
    interactive: false,
    style: {
      position: "absolute",
      left,
      top,
      width: tipW,
      padding: [6, 9, 6, 11],
      gap: 3,
      flexDirection: "column",
      backgroundColor: t.color.surface.overlay,
      borderColor: t.color.border.default,
      borderWidth: 1,
      borderRadius: t.radius.sm,
      shadowBlur: 14,
      shadowOffsetY: 4,
      shadowColor: t.color.shadow.color,
      overflow: "clip",
      zIndex: 500,
    },
    children: [
      {
        id: "editor-tooltip-accent",
        kind: "box",
        style: {
          position: "absolute",
          left: 0,
          top: 0,
          width: 2,
          height: "100%",
          backgroundColor: t.color.accent.base,
        },
      },
      {
        id: "editor-tooltip-hdr",
        kind: "box",
        style: {
          width: "100%",
          flexDirection: "row",
          alignItems: "center",
          justifyContent: "space-between",
          gap: 8,
        },
        children: [
          {
            id: "editor-tooltip-title",
            kind: "text",
            text: tooltip.title,
            style: {
              fontSize: titleFont,
              fontWeight: "semibold",
              color: t.color.text.primary,
            },
          },
          ...(tooltip.shortcut
            ? [
                {
                  id: "editor-tooltip-sc-box",
                  kind: "box" as const,
                  style: {
                    padding: [1, 5] as const,
                    borderRadius: t.radius.xs,
                    backgroundColor: t.color.surface.input,
                    flexShrink: 0,
                  },
                  children: [
                    {
                      id: "editor-tooltip-sc",
                      kind: "text" as const,
                      text: tooltip.shortcut,
                      style: {
                        fontSize: t.type.caption.fontSize,
                        fontFamily: "mono" as const,
                        color: t.color.text.secondary,
                      },
                    },
                  ],
                },
              ]
            : []),
        ],
      },
      ...descLines.map(
        (line, idx): UiNode => ({
          id: `editor-tooltip-desc-${idx}`,
          kind: "text",
          text: line,
          style: { fontSize: descFont, color: t.color.text.secondary },
        }),
      ),
      ...(tooltip.doc
        ? [
            {
              id: "editor-tooltip-doc",
              kind: "text" as const,
              text: tooltip.doc,
              style: {
                fontSize: docFont,
                fontFamily: "mono" as const,
                color: t.color.accent.text,
              },
            },
          ]
        : []),
    ],
  };
}

/** Builds a UE5-style live bottom-left 3D Orientation Axis Triad reflecting `main3d.transform`. */
function buildSceneAxisCompass(view: CameraView, t: DesignTokens): UiNode {
  const m = view.transform;
  // View-from-world basis columns (rows of R^T): world X, Y, Z projected into camera view space.
  const axes: readonly {
    readonly id: string;
    readonly label: string;
    readonly col: readonly [number, number, number];
    readonly color: UiColor;
  }[] = [
    { id: "x", label: "X", col: [m[0] ?? 1, m[1] ?? 0, m[2] ?? 0], color: t.color.axis.x },
    { id: "y", label: "Y", col: [m[4] ?? 0, m[5] ?? 1, m[6] ?? 0], color: t.color.axis.y },
    { id: "z", label: "Z", col: [m[8] ?? 0, m[9] ?? 0, m[10] ?? 1], color: t.color.axis.z },
  ];
  const sorted = [...axes].sort((a, b) => a.col[2] - b.col[2]);
  const cx = 23;
  const cy = 23;
  const arm = 14.5;
  const strokes: UiVectorStroke[] = [];
  const tipNodes: UiNode[] = [];
  for (const a of sorted) {
    const tx = cx + a.col[0] * arm;
    const ty = cy - a.col[1] * arm;
    strokes.push({
      points: [
        [cx, cy],
        [tx, ty],
      ],
      width: 1.7,
      color: a.color,
    });
    tipNodes.push({
      id: `vp-compass-tip-${a.id}`,
      kind: "box",
      style: {
        position: "absolute",
        left: Math.round(tx - 5),
        top: Math.round(ty - 5),
        width: 10,
        height: 10,
        borderRadius: t.radius.md,
        backgroundColor: a.color,
        alignItems: "center",
        justifyContent: "center",
      },
      children: [
        {
          id: `vp-compass-lbl-${a.id}`,
          kind: "text",
          text: a.label,
          style: {
            fontSize: t.type.caption.fontSize,
            fontWeight: "bold",
            color: t.color.shadow.color,
          },
        },
      ],
    });
  }

  return {
    id: "vp-axis-compass",
    kind: "box",
    tooltip: {
      title: "3D 世界坐标轴指南针",
      description: "实时反映当前场景相机的世界坐标轴（X 红 / Y 绿 / Z 蓝）朝向。",
      doc: "CameraView.transform",
    },
    style: {
      position: "absolute",
      left: 10,
      bottom: 8,
      width: 46,
      height: 46,
      zIndex: 75,
    },
    vectorPaths: strokes,
    children: [
      {
        id: "vp-compass-center",
        kind: "box",
        style: {
          position: "absolute",
          left: cx - 2.5,
          top: cy - 2.5,
          width: 5,
          height: 5,
          borderRadius: t.radius.sm,
          backgroundColor: t.color.text.secondary,
        },
      },
      ...tipNodes,
    ],
  };
}

/**
 * Self-hosted GPU Editor workbench built on `@icicle-engine/ui`:
 * - Launches in real Edit Mode (game simulation & camera scripts frozen until Play is pressed;
 *   Play/Pause/Step control simulation live and Stop restores the pre-Play Edit Mode world)
 * - Interactive Scene View camera navigation (RMB+WASD/QE fly, orbit, pan, dolly zoom, `F` to frame)
 * - Clean border-disciplined 4-pane dock layout with crisp vector tab icons, UE5-style unified
 *   Scene top viewport toolbar (Persp, View Mode, Gizmos, Q/W/E/R transform tools, Camera Speed,
 *   Stat FPS toggle), borderless top-right Stat FPS HUD, bottom-left 3D Axis Triad, dynamic ECS
 *   Component Inspector, borderless Project tile browser, and a dedicated Studio Settings modal
 */
export function createGpuEditorPlugin(options: GpuEditorOptions = {}): Plugin {
  const windowId = options.window ?? "main";
  const tooltipDelayMs = Math.max(0, options.tooltipDelayMs ?? 220);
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

  const logMsg = (state: GpuEditorState, msg: string): void => {
    state.logs.push(msg);
    if (state.logs.length > 60) state.logs.shift();
    state.dirty = true;
  };

  const togglePlayMode = (state: GpuEditorState): void => {
    state.pendingPlayTransition = state.playMode === "edit" ? "play" : "stop";
    state.dirty = true;
  };

  const setUiScale = (state: GpuEditorState, nextScale: number): void => {
    const clamped = Math.round(Math.max(0.75, Math.min(1.75, nextScale)) * 100) / 100;
    if (clamped === state.uiScale) return;
    state.uiScale = clamped;
    state.width = Math.max(320, Math.round(state.physicalWidth / clamped));
    state.height = Math.max(200, Math.round(state.physicalHeight / clamped));
    state.tree.setScale(clamped);
    state.tree.setViewport(state.width, state.height);
    state.dirty = true;
  };

  const spawnNewEntity = (w: World, state: GpuEditorState): void => {
    const doSpawn = () => {
      const spawned = options.onSpawnEntity
        ? options.onSpawnEntity(w)
        : w.spawn([Transform, { translation: [0, 0.5, 0], scale: [1, 1, 1] }]);
      state.selectedEntity = spawned;
      logMsg(state, `[Scene] Created Entity #${spawned}`);
      return spawned;
    };
    if (state.playMode !== "edit") {
      doSpawn();
      return;
    }
    let spawned: Optional<Entity>;
    state.undo.push({
      label: "New Entity",
      execute: () => {
        spawned = doSpawn();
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

  const deleteSelectedEntity = (w: World, state: GpuEditorState): void => {
    if (state.selectedEntity === null) return;
    const target = state.selectedEntity;
    if (w.alive(target)) {
      w.despawn(target);
      logMsg(state, `[Scene] Deleted Entity #${target}`);
    }
    state.selectedEntity = null;
    state.dirty = true;
  };

  const rebuildEditorUi = (w: World, state: GpuEditorState): void => {
    const t = state.tokens;
    const views = w.resource(RenderViews);
    const topChromeH = 30;
    const statusBarH = 18;
    const dockBounds: LayoutRect = {
      x: 0,
      y: topChromeH,
      width: state.width,
      height: Math.max(120, state.height - topChromeH - statusBarH),
    };

    const togglePauseMode = () => {
      if (state.playMode === "playing") {
        state.playMode = "paused";
      } else if (state.playMode === "paused") {
        state.playMode = "playing";
      }
      state.dirty = true;
    };

    const requestSingleStep = () => {
      if (state.playMode === "edit") {
        state.pendingPlayTransition = "play-paused";
      } else {
        state.playMode = "paused";
        state.stepOnceRequested = true;
      }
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
      const prevCopy: TransformValues = {
        translation: [...prev.translation] as [number, number, number],
        rotation: [...prev.rotation] as [number, number, number, number],
        scale: [...prev.scale] as [number, number, number],
      };
      const nextCopy: TransformValues = {
        translation: nextFields.translation ?? prevCopy.translation,
        rotation: nextFields.rotation ?? prevCopy.rotation,
        scale: nextFields.scale ?? prevCopy.scale,
      };
      if (state.playMode !== "edit") {
        if (w.alive(entity)) w.insert(entity, Transform, nextCopy);
        state.dirty = true;
        return;
      }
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
          state.lastExternalUpscaleKey = "none";
        } else {
          views.setUpscaling(windowId, {
            enabled: true,
            backend,
            quality,
            sharpness: state.upscaleSharpness,
          });
          state.lastExternalUpscaleKey = `${backend}:${quality}:${state.upscaleSharpness}`;
        }
        state.upscaleBackend = backend;
        state.upscaleQuality = quality;
        state.errorBanner = undefined;
      } catch (e) {
        const msg = e instanceof Error ? e.message : String(e);
        state.errorBanner = msg;
        logMsg(state, `[Error] ${msg}`);
      }
      state.dirty = true;
    };

    const activateBottomTab = (tab: EditorDrawerTab) => {
      state.dock = setDockActiveTab(state.dock, "bottom-group", tab);
      state.zenMode = false;
      state.dirty = true;
    };

    const activateRightTab = (tab: EditorRightTab) => {
      state.dock = setDockActiveTab(state.dock, "inspector-group", tab);
      state.zenMode = false;
      state.dirty = true;
    };

    const entityItems = collectEntityTreeItems(w, t, state.hierarchyFilter, state.entityTypeFilter);
    const totalEntities = entityItems.length;
    const rawFps = state.lastDtMs > 0.1 ? Math.min(999, 1000 / state.lastDtMs) : 60;

    const blurInputFocus = () => {
      const ctrl = w.resource(UiRuntime)?.windowSurface(windowId)?.controller;
      if (ctrl && ctrl.state.focusedId !== null) {
        ctrl.dispatchEvent(state.tree, { kind: "focus", window: windowId, focused: false });
      }
    };

    const openSettings = (category?: EditorSettingsCategory) => {
      blurInputFocus();
      state.openMenuId = null;
      state.openPopover = null;
      state.commandPaletteOpen = false;
      if (category && category !== state.settingsCategory) {
        state.settingsCategory = category;
        state.settingsScrollY = 0;
      }
      state.settingsOpen = true;
      state.dirty = true;
    };

    const inPlaySession = state.playMode !== "edit";
    const menus: readonly MenuSpec[] = [
      {
        id: "file",
        label: "File",
        tooltip: { title: "文件", description: "新建场景对象与恢复默认窗口布局。" },
        items: [
          {
            id: "new-entity",
            label: "New Entity",
            shortcut: "Ctrl+N",
            tooltip: {
              title: "新建空实体",
              description: "在原点创建带默认 Transform 的 ECS 实体。",
              shortcut: "Ctrl+N",
            },
            onSelect: () => spawnNewEntity(w, state),
          },
          { id: "sep-f1", label: "", separator: true },
          {
            id: "reset-layout",
            label: "Reset Layout",
            tooltip: {
              title: "恢复默认布局",
              description: "重置所有停靠面板与分割比例为 Unity 默认四区布局。",
            },
            onSelect: () => {
              state.dock = createDefaultEditorDock();
              state.zenMode = false;
              syncSceneCameraOverride(w, state, windowId);
              state.dirty = true;
            },
          },
        ],
      },
      {
        id: "edit",
        label: "Edit",
        tooltip: { title: "编辑", description: "撤销、重做与删除选中实体。" },
        items: [
          {
            id: "undo",
            label: "Undo",
            shortcut: "Ctrl+Z",
            disabled: inPlaySession || !state.undo.canUndo,
            tooltip: {
              title: "撤销",
              description: "回退最近一次场景变换或实体操作。",
              shortcut: "Ctrl+Z",
            },
            onSelect: () => {
              if (state.playMode !== "edit") return;
              state.undo.undo();
              state.dirty = true;
            },
          },
          {
            id: "redo",
            label: "Redo",
            shortcut: "Ctrl+Y",
            disabled: inPlaySession || !state.undo.canRedo,
            tooltip: { title: "重做", description: "重新执行刚撤销的操作。", shortcut: "Ctrl+Y" },
            onSelect: () => {
              if (state.playMode !== "edit") return;
              state.undo.redo();
              state.dirty = true;
            },
          },
          { id: "sep-e1", label: "", separator: true },
          {
            id: "delete",
            label: "Delete",
            shortcut: "Del",
            disabled: state.selectedEntity === null,
            tooltip: {
              title: "删除对象",
              description: "从 ECS 世界销毁当前选中的实体。",
              shortcut: "Del",
            },
            onSelect: () => deleteSelectedEntity(w, state),
          },
          { id: "sep-e2", label: "", separator: true },
          {
            id: "settings",
            label: "Settings...",
            shortcut: "Ctrl+,",
            tooltip: {
              title: "编辑器设置",
              description: "打开外观、超采样渲染、场景相机与快捷键设置页面。",
              shortcut: "Ctrl+,",
            },
            onSelect: () => openSettings(),
          },
        ],
      },
      {
        id: "gameobject",
        label: "GameObject",
        tooltip: { title: "游戏对象", description: "创建实体与重置选中对象的变换矩阵。" },
        items: [
          {
            id: "go-empty",
            label: "Create Empty",
            tooltip: { title: "新建空对象", description: "生成一个仅含 Transform 组件的空实体。" },
            onSelect: () => spawnNewEntity(w, state),
          },
          {
            id: "go-reset",
            label: "Reset Transform",
            disabled: state.selectedEntity === null,
            tooltip: {
              title: "重置变换",
              description: "将选中实体的位置归零、旋转归单位四元数、缩放恢复为 1。",
            },
            onSelect: () => {
              if (state.selectedEntity !== null) {
                mutateTransformUndoable(
                  state.selectedEntity,
                  "Reset Transform",
                  `reset-${state.selectedEntity}`,
                  { translation: [0, 0, 0], rotation: [0, 0, 0, 1], scale: [1, 1, 1] },
                );
              }
            },
          },
        ],
      },
      {
        id: "window",
        label: "Window",
        tooltip: { title: "窗口", description: "快速切换底部与右侧功能面板，或最大化 3D 视口。" },
        items: [
          {
            id: "win-assets",
            label: "Project",
            tooltip: { title: "项目浏览器", description: "切换到资产目录与瓦片面板。" },
            onSelect: () => activateBottomTab("assets"),
          },
          {
            id: "win-console",
            label: "Console",
            tooltip: { title: "控制台", description: "查看日志与错误信息。" },
            onSelect: () => activateBottomTab("console"),
          },
          {
            id: "win-anim",
            label: "Animation",
            tooltip: { title: "动画时间轴", description: "编辑关键帧轨道。" },
            onSelect: () => activateBottomTab("timeline"),
          },
          {
            id: "win-vfx",
            label: "VFX Graph",
            tooltip: { title: "粒子特效图", description: "打开 GPU 粒子节点图。" },
            onSelect: () => activateBottomTab("vfx-graph"),
          },
          { id: "sep-w1", label: "", separator: true },
          {
            id: "win-mat",
            label: "Material",
            tooltip: { title: "材质编辑器", description: "在右侧打开材质球与 PBR 参数面板。" },
            onSelect: () => activateRightTab("material"),
          },
          {
            id: "win-zen",
            label: state.zenMode ? "Restore Layout" : "Maximize Scene",
            shortcut: "F11",
            tooltip: {
              title: "最大化场景",
              description: "隐藏周边停靠面板，专注查看 3D 场景视口。",
              shortcut: "F11",
            },
            onSelect: () => {
              state.zenMode = !state.zenMode;
              state.dirty = true;
            },
          },
          { id: "sep-w2", label: "", separator: true },
          {
            id: "win-settings",
            label: "Settings...",
            shortcut: "Ctrl+,",
            tooltip: {
              title: "打开设置页面",
              description: "配置主题、界面缩放、3D 超采样与场景相机选项。",
              shortcut: "Ctrl+,",
            },
            onSelect: () => openSettings(),
          },
        ],
      },
    ];

    // ─── 1. Single-Row Integrated 30px Studio Header Bar (Menus + Undo/Redo | Centered Play/Pause/Step | Tools + Native Window Controls) ───
    const winCtrl = state.windowControls;
    const isMaximized = winCtrl?.isMaximized(windowId) ?? false;

    const transportCluster: UiNode = {
      id: "tb-center-transport",
      kind: "box",
      style: {
        ...(state.width >= 960
          ? {
              position: "absolute" as const,
              left: Math.round((state.width - 78) * 0.5),
              top: 4,
            }
          : {}),
        flexDirection: "row",
        alignItems: "center",
        gap: 1,
        padding: 1,
        borderRadius: t.radius.sm,
        backgroundColor: t.color.surface.app,
        borderColor: t.color.border.default,
        borderWidth: 1,
      },
      children: [
        {
          id: "editor-btn-play",
          kind: "button",
          tooltip: {
            title: inPlaySession ? "停止运行" : "运行场景",
            description: inPlaySession
              ? "销毁独立 Play App（彻底释放运行时实体、物理、粒子与脚本状态），无缝切回原封不动的 Edit World。"
              : "克隆完整场景到独立 Play App 运行 Startup/FixedUpdate/Update 仿真；Edit World 全程隔离不变。",
            shortcut: "F5",
          },
          style: {
            width: 26,
            height: 20,
            alignItems: "center",
            justifyContent: "center",
            borderRadius: t.radius.sm,
            backgroundColor: inPlaySession ? t.color.selection.focused : t.color.surface.raised,
            hoverBackgroundColor: inPlaySession
              ? stateColor(t.color.selection.focused, "hover", t)
              : t.color.state.hover,
            topHighlight: 0.06,
          },
          children: [
            buildIcon(
              "editor-ic-play",
              "play",
              inPlaySession ? t.color.text.primary : t.color.text.primary,
              9.5,
            ),
          ],
          onClick: () => togglePlayMode(state),
        },
        {
          id: "editor-btn-pause",
          kind: "button",
          tooltip: {
            title: state.playMode === "paused" ? "继续运行" : "暂停运行",
            description: "在运行态下冻结模拟推进，同时保持 UI 与检视器可交互。",
          },
          style: {
            width: 24,
            height: 20,
            alignItems: "center",
            justifyContent: "center",
            borderRadius: t.radius.sm,
            backgroundColor:
              state.playMode === "paused" ? t.color.selection.focused : t.color.surface.raised,
            hoverBackgroundColor:
              state.playMode === "paused"
                ? stateColor(t.color.selection.focused, "hover", t)
                : t.color.state.hover,
            topHighlight: 0.06,
          },
          children: [
            buildIcon(
              "editor-ic-pause",
              "pause",
              state.playMode === "paused" ? t.color.text.primary : t.color.text.secondary,
              9.5,
            ),
          ],
          onClick: togglePauseMode,
        },
        {
          id: "editor-btn-step",
          kind: "button",
          tooltip: {
            title: "单帧步进",
            description: "在暂停状态下向前推进单帧仿真更新，便于逐帧调试。",
          },
          style: {
            width: 24,
            height: 20,
            alignItems: "center",
            justifyContent: "center",
            borderRadius: t.radius.sm,
            backgroundColor: t.color.surface.raised,
            hoverBackgroundColor: stateColor(t.color.surface.raised, "hover", t),
            topHighlight: 0.06,
          },
          children: [buildIcon("editor-ic-step", "stepForward", t.color.text.secondary, 9.5)],
          onClick: requestSingleStep,
        },
      ],
    };

    const windowControlButtons: readonly UiNode[] = winCtrl
      ? [
          {
            id: "tb-win-sep",
            kind: "box",
            style: {
              width: 1,
              height: 12,
              backgroundColor: t.color.border.default,
              margin: [0, 3],
            },
          },
          {
            id: "editor-win-min",
            kind: "button",
            tooltip: { title: "最小化窗口" },
            style: {
              width: 24,
              height: 20,
              flexShrink: 0,
              alignItems: "center",
              justifyContent: "center",
              borderRadius: t.radius.sm,
              backgroundColor: [0, 0, 0, 0],
              hoverBackgroundColor: t.color.state.hover,
            },
            children: [buildIcon("editor-ic-win-min", "minimize", t.color.text.secondary, 9.5)],
            onClick: () => winCtrl.minimize(windowId),
          },
          {
            id: "editor-win-max",
            kind: "button",
            tooltip: { title: isMaximized ? "还原窗口" : "最大化窗口" },
            style: {
              width: 24,
              height: 20,
              flexShrink: 0,
              alignItems: "center",
              justifyContent: "center",
              borderRadius: t.radius.sm,
              backgroundColor: [0, 0, 0, 0],
              hoverBackgroundColor: t.color.state.hover,
            },
            children: [
              buildIcon(
                "editor-ic-win-max",
                isMaximized ? "restore" : "maximize",
                t.color.text.secondary,
                9,
              ),
            ],
            onClick: () => {
              winCtrl.toggleMaximize(windowId);
              state.dirty = true;
            },
          },
          {
            id: "editor-win-close",
            kind: "button",
            tooltip: { title: "关闭编辑器" },
            style: {
              width: 24,
              height: 20,
              flexShrink: 0,
              alignItems: "center",
              justifyContent: "center",
              borderRadius: t.radius.sm,
              backgroundColor: [0, 0, 0, 0],
              hoverBackgroundColor: t.color.status.danger,
            },
            children: [buildIcon("editor-ic-win-close", "close", t.color.text.secondary, 9.5)],
            onClick: () => winCtrl.close(windowId),
          },
        ]
      : [];

    const headerBar = buildMenuBar({
      id: "editor-menubar",
      height: topChromeH,
      menus,
      openMenuId: state.openMenuId,
      onToggleMenu: (next) => {
        state.openPopover = null;
        state.openMenuId = next;
        state.dirty = true;
      },
      onBarPointerDown: winCtrl
        ? () => {
            if (state.openMenuId !== null || state.openPopover !== null) {
              state.openMenuId = null;
              state.openPopover = null;
              state.dirty = true;
            }
            const now = state.hostNow?.();
            if (
              now !== undefined &&
              state.lastTitlebarClickMs !== null &&
              now - state.lastTitlebarClickMs >= 0 &&
              now - state.lastTitlebarClickMs < 340
            ) {
              state.lastTitlebarClickMs = null;
              winCtrl.toggleMaximize(windowId);
              state.dirty = true;
              return;
            }
            state.lastTitlebarClickMs = now ?? null;
            winCtrl.startMove(windowId);
          }
        : undefined,
      bottomLine: {
        id: "tb-bottom-line",
        kind: "box",
        style: {
          position: "absolute",
          left: 0,
          bottom: 0,
          width: "100%",
          height: inPlaySession ? 2 : 1,
          backgroundColor: inPlaySession ? t.color.play.running : t.color.surface.app,
        },
      },
      brandNode: {
        id: "editor-brand-box",
        kind: "box",
        style: { flexDirection: "row", alignItems: "center", gap: 5, padding: [0, 6, 0, 2] },
        children: [
          buildIcon("editor-brand-ic", "brand", t.color.accent.base, 11.5),
          {
            id: "editor-brand-lbl",
            kind: "text",
            text: "Icicle",
            style: {
              fontSize: t.type.body.fontSize,
              fontWeight: "semibold",
              color: t.color.text.primary,
            },
          },
        ],
      },
      leftExtra: [
        {
          id: "tb-left-sep",
          kind: "box",
          style: { width: 1, height: 12, backgroundColor: t.color.border.default, margin: [0, 3] },
        },
        {
          // Absorb stray clicks on disabled Undo/Redo buttons so they never fall through to titlebar drag.
          id: "editor-undo-redo-group",
          kind: "box",
          interactive: true,
          style: { flexDirection: "row", alignItems: "center", gap: 2 },
          children: [
            {
              id: "editor-btn-undo",
              kind: "button",
              disabled: inPlaySession || !state.undo.canUndo,
              tooltip: {
                title: "撤销",
                description: "撤销最近一次 Transform 编辑或新建对象操作。",
                shortcut: "Ctrl+Z",
              },
              style: {
                width: 22,
                height: 20,
                alignItems: "center",
                justifyContent: "center",
                borderRadius: t.radius.sm,
                backgroundColor: [0, 0, 0, 0],
                hoverBackgroundColor: t.color.state.hover,
                opacity: !inPlaySession && state.undo.canUndo ? 1 : 0.3,
              },
              children: [buildIcon("editor-ic-undo", "undo", t.color.text.secondary, 10)],
              onClick: () => {
                if (state.playMode !== "edit") return;
                state.undo.undo();
                state.dirty = true;
              },
            },
            {
              id: "editor-btn-redo",
              kind: "button",
              disabled: inPlaySession || !state.undo.canRedo,
              tooltip: {
                title: "重做",
                description: "重做已撤销的操作。",
                shortcut: "Ctrl+Y",
              },
              style: {
                width: 22,
                height: 20,
                alignItems: "center",
                justifyContent: "center",
                borderRadius: t.radius.sm,
                backgroundColor: [0, 0, 0, 0],
                hoverBackgroundColor: t.color.state.hover,
                opacity: !inPlaySession && state.undo.canRedo ? 1 : 0.3,
              },
              children: [buildIcon("editor-ic-redo", "redo", t.color.text.secondary, 10)],
              onClick: () => {
                if (state.playMode !== "edit") return;
                state.undo.redo();
                state.dirty = true;
              },
            },
          ],
        },
      ],
      ...(state.width >= 960
        ? { centerAbsolute: transportCluster }
        : { centerItems: [transportCluster] }),
      rightItems: [
        {
          id: "editor-btn-cmd",
          kind: "button",
          tooltip: {
            title: "快捷命令面板",
            description: "快速执行新建对象、运行/停止、打开设置等常用命令。",
            shortcut: "Ctrl+K",
          },
          style: {
            width: 22,
            height: 20,
            alignItems: "center",
            justifyContent: "center",
            borderRadius: t.radius.sm,
            backgroundColor: state.commandPaletteOpen ? t.color.selection.focused : [0, 0, 0, 0],
            hoverBackgroundColor: state.commandPaletteOpen
              ? stateColor(t.color.selection.focused, "hover", t)
              : t.color.state.hover,
          },
          children: [
            buildIcon(
              "editor-ic-cmd",
              "search",
              state.commandPaletteOpen ? t.color.text.primary : t.color.text.secondary,
              10,
            ),
          ],
          onClick: () => {
            state.openMenuId = null;
            state.openPopover = null;
            state.settingsOpen = false;
            state.commandPaletteOpen = !state.commandPaletteOpen;
            state.dirty = true;
          },
        },
        {
          id: "editor-btn-settings",
          kind: "button",
          tooltip: {
            title: "编辑器设置 (Settings)",
            description: "打开外观主题、全局缩放、3D 超采样、场景相机与快捷键设置页。",
            shortcut: "Ctrl+,",
          },
          style: {
            width: 22,
            height: 20,
            alignItems: "center",
            justifyContent: "center",
            borderRadius: t.radius.sm,
            backgroundColor: state.settingsOpen ? t.color.selection.focused : [0, 0, 0, 0],
            hoverBackgroundColor: state.settingsOpen
              ? stateColor(t.color.selection.focused, "hover", t)
              : t.color.state.hover,
          },
          children: [
            buildIcon(
              "editor-ic-settings",
              "settings",
              state.settingsOpen ? t.color.text.primary : t.color.text.secondary,
              10.5,
            ),
          ],
          onClick: () => {
            if (state.settingsOpen) {
              state.settingsOpen = false;
              state.dirty = true;
            } else {
              openSettings();
            }
          },
        },
        {
          id: "editor-btn-zen",
          kind: "button",
          tooltip: {
            title: state.zenMode ? "恢复布局" : "最大化场景",
            description: "全屏展开 3D 场景视口，或恢复标准四区停靠布局。",
            shortcut: "F11",
          },
          style: {
            width: 22,
            height: 20,
            alignItems: "center",
            justifyContent: "center",
            borderRadius: t.radius.sm,
            backgroundColor: state.zenMode ? t.color.selection.focused : [0, 0, 0, 0],
            hoverBackgroundColor: state.zenMode
              ? stateColor(t.color.selection.focused, "hover", t)
              : t.color.state.hover,
          },
          children: [
            buildIcon(
              "editor-ic-zen",
              "focus",
              state.zenMode ? t.color.text.primary : t.color.text.secondary,
              10,
            ),
          ],
          onClick: () => {
            state.zenMode = !state.zenMode;
            state.dirty = true;
          },
        },
        ...windowControlButtons,
      ],
      t,
    });

    // ─── 3. Unity 6 Dockable 4-Pane Workspace ───
    const renderPanel = (tabId: string, rect: LayoutRect): readonly UiNode[] => {
      // ── 3a. Hierarchy ──
      if (tabId === "hierarchy") {
        const subBarH = 24;
        const filterH = 20;
        const typeChips: readonly {
          readonly id: EditorEntityTypeFilter;
          readonly label: string;
          readonly tooltip: UiTooltip;
        }[] = [
          {
            id: "all",
            label: "All",
            tooltip: {
              title: "全部实体",
              description: "显示场景中的所有对象（已隐藏内部编辑器 UI 相机）。",
            },
          },
          {
            id: "camera",
            label: "Camera",
            tooltip: { title: "仅显示相机", description: "筛选包含 Camera 组件的实体。" },
          },
          {
            id: "mesh",
            label: "Mesh",
            tooltip: {
              title: "仅显示网格",
              description: "筛选包含 MeshRenderer 组件的 3D 网格实体。",
            },
          },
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
              backgroundColor: t.color.surface.input,
              flexShrink: 0,
            },
            children: [
              {
                id: "hier-btn-spawn",
                kind: "button",
                tooltip: {
                  title: "新建实体",
                  description: "向当前场景添加一个带默认 Transform 的新实体。",
                  shortcut: "Ctrl+N",
                },
                style: {
                  width: 18,
                  height: 18,
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: t.radius.sm,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: t.color.state.hover,
                  flexShrink: 0,
                },
                children: [buildIcon("hier-ic-plus", "plus", t.color.text.secondary, 9.5)],
                onClick: () => spawnNewEntity(w, state),
              },
              {
                id: "hier-search-wrap",
                kind: "box",
                tooltip: {
                  title: "搜索层级对象",
                  description: "输入名称或实体 ID 实时过滤层级列表。",
                },
                style: {
                  flexGrow: 1,
                  height: 18,
                  padding: [0, 7],
                  gap: 4,
                  flexDirection: "row",
                  alignItems: "center",
                  borderRadius: t.radius.full,
                  backgroundColor: t.color.surface.input,
                  borderColor: t.color.border.default,
                  borderWidth: 1,
                },
                children: [
                  buildIcon("hier-search-ic", "search", t.color.text.tertiary, 9),
                  {
                    id: "hier-search",
                    kind: "input",
                    text: state.hierarchyFilter,
                    placeholder: "Search...",
                    style: {
                      flexGrow: 1,
                      height: 16,
                      color: t.color.text.primary,
                      fontSize: t.type.caption.fontSize,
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
              position: "relative",
              width: rect.width,
              height: filterH,
              padding: [0, 6],
              gap: 2,
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
              backgroundColor: t.color.surface.input,
              flexShrink: 0,
            },
            children: [
              {
                id: "hier-type-chips",
                kind: "box",
                style: { flexDirection: "row", alignItems: "center", gap: 2 },
                children: typeChips.map((chip): UiNode => {
                  const active = state.entityTypeFilter === chip.id;
                  return {
                    id: `hier-filter-${chip.id}`,
                    kind: "button",
                    text: chip.label,
                    tooltip: chip.tooltip,
                    style: {
                      height: 15,
                      padding: [0, 6],
                      borderRadius: t.radius.sm,
                      backgroundColor: active ? t.color.surface.raised : [0, 0, 0, 0],
                      hoverBackgroundColor: active ? t.color.surface.raised : t.color.state.hover,
                      ...(active
                        ? {
                            borderColor: t.color.border.default,
                            borderWidth: 1,
                            topHighlight: 0.04,
                          }
                        : {}),
                      color: active ? t.color.text.primary : t.color.text.tertiary,
                      fontSize: t.type.caption.fontSize,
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
                style: {
                  fontSize: t.type.caption.fontSize,
                  fontFamily: "mono",
                  color: t.color.text.tertiary,
                },
              },
              {
                id: "hier-sep-line",
                kind: "box",
                style: {
                  position: "absolute",
                  left: 0,
                  bottom: 0,
                  width: "100%",
                  height: 1,
                  backgroundColor: t.color.border.default,
                },
              },
            ],
          },
          buildTreeView({
            id: "editor-hierarchy-tree",
            items: entityItems,
            selectedId: state.selectedEntity !== null ? String(state.selectedEntity) : null,
            width: rect.width,
            height: Math.max(40, rect.height - subBarH - filterH),
            scrollY: state.hierarchyScrollY,
            onScroll: (nextY) => {
              state.hierarchyScrollY = nextY;
              state.dirty = true;
            },
            onSelect: (id) => {
              state.selectedEntity = Number(id) as Entity;
              state.dirty = true;
            },
            t,
          }),
        ];
      }

      // ── 3b. Scene / Game Viewport with UE5-Style Top Bar, Stat FPS HUD, Camera Nav & Axis Triad ──
      if (tabId === "viewport" || tabId === "game") {
        // Synchronize render-side viewport rect and scene camera override BEFORE projecting Gizmos & Compass
        // so first-frame scene loads, resize, Zen toggle, and dock drags never lag by one frame.
        syncSceneCameraViewport(w, state, rect, windowId);
        syncSceneCameraOverride(w, state, windowId);
        const vpMain3d = views?.views.find(
          (v) => v.window === windowId && v.path.id !== "icicle.ui",
        );
        const sceneNodes: UiNode[] = [];

        const handleScenePointerDown = (ev: UiPointerEvent): void => {
          if (ev.button === 0) {
            state.vpPointerDownPos = [ev.x, ev.y];
            state.vpDragged = false;
          } else if (ev.button === 2) {
            state.sceneFlyActive = true;
            state.dirty = true;
          }
        };

        const handleScenePointerUp = (ev: UiPointerEvent): void => {
          if (ev.button === 2 && state.sceneFlyActive) {
            state.sceneFlyActive = false;
            state.dirty = true;
          }
        };

        const handleSceneDrag = (ev: UiDragEvent): void => {
          if (
            state.vpPointerDownPos &&
            Math.hypot(ev.x - state.vpPointerDownPos[0], ev.y - state.vpPointerDownPos[1]) >= 4
          ) {
            state.vpDragged = true;
          }
          const cam = state.sceneCamera;
          // Shift+Left or Middle drag pans; Right drag always orbits/looks so RMB+Shift fly boost steers cleanly!
          const isPan = ev.button === 1 || (ev.button === 0 && (ev.modifiers & 1) !== 0);
          const isOrbit = ev.button === 2 || (ev.modifiers & 4) !== 0 || state.sceneTool === "view";
          if (isPan) {
            const right = rotateVecByQuat(cam.rotation, [1, 0, 0]);
            const up = rotateVecByQuat(cam.rotation, [0, 1, 0]);
            const speed = 0.03 * cam.speed;
            cam.position = [
              cam.position[0] - right[0] * ev.dx * speed + up[0] * ev.dy * speed,
              cam.position[1] - right[1] * ev.dx * speed + up[1] * ev.dy * speed,
              cam.position[2] - right[2] * ev.dx * speed + up[2] * ev.dy * speed,
            ];
            cam.initialized = true;
            syncSceneCameraOverride(w, state, windowId);
            state.dirty = true;
          } else if (isOrbit) {
            const yaw = -ev.dx * 0.0055 * cam.speed;
            const pitch = Math.max(-0.5, Math.min(0.5, -ev.dy * 0.0045 * cam.speed));
            const qYaw: [number, number, number, number] = [
              0,
              Math.sin(yaw * 0.5),
              0,
              Math.cos(yaw * 0.5),
            ];
            const qPitch: [number, number, number, number] = [
              Math.sin(pitch * 0.5),
              0,
              0,
              Math.cos(pitch * 0.5),
            ];
            const curFwd = rotateVecByQuat(cam.rotation, [0, 0, -1]);
            const yawed = mulQuat(qYaw, cam.rotation);
            const candidate = mulQuat(yawed, qPitch);
            const nextFwd = rotateVecByQuat(candidate, [0, 0, -1]);
            const nextUp = rotateVecByQuat(candidate, [0, 1, 0]);
            const allowPitch =
              nextUp[1] > 0 &&
              (Math.abs(nextFwd[1]) <= 0.985 || Math.abs(nextFwd[1]) < Math.abs(curFwd[1]));
            cam.rotation = allowPitch ? candidate : yawed;
            cam.initialized = true;
            syncSceneCameraOverride(w, state, windowId);
            state.dirty = true;
          }
        };

        // Interactive independent Scene Camera navigation + direct 3D object ray-picking
        // (active in Scene tab in BOTH Edit Mode and Play Mode!)
        if (tabId === "viewport") {
          sceneNodes.push({
            id: "vp-camera-surface",
            kind: "box",
            interactive: true,
            style: {
              position: "absolute",
              left: 0,
              top: 0,
              width: rect.width,
              height: rect.height,
              cursor: state.sceneFlyActive || state.sceneTool === "view" ? "grab" : "default",
              zIndex: 10,
            },
            onPointerDown: handleScenePointerDown,
            onPointerUp: handleScenePointerUp,
            onDrag: handleSceneDrag,
            onClick: (ev) => {
              const liveView = views?.views.find(
                (v) => v.window === windowId && v.path.id !== "icicle.ui",
              );
              if (ev.button !== 0 || state.vpDragged || !liveView) {
                state.vpDragged = false;
                state.vpPointerDownPos = null;
                return;
              }
              state.vpPointerDownPos = null;
              const picked = pickSceneEntity(w, liveView, ev.x, ev.y, state.uiScale);
              if (picked !== state.selectedEntity) {
                state.selectedEntity = picked;
                state.dirty = true;
              }
            },
            onWheel: (ev) => {
              const cam = state.sceneCamera;
              const forward = rotateVecByQuat(cam.rotation, [0, 0, -1]);
              const step = ev.dy * 0.85 * cam.speed;
              cam.position = [
                cam.position[0] + forward[0] * step,
                cam.position[1] + forward[1] * step,
                cam.position[2] + forward[2] * step,
              ];
              cam.initialized = true;
              syncSceneCameraOverride(w, state, windowId);
              state.dirty = true;
            },
          });
        }

        // Studio-grade 3D Transform Gizmo (visible in Scene tab in BOTH Edit and Play Mode)
        if (
          tabId === "viewport" &&
          state.showGizmos &&
          vpMain3d &&
          state.selectedEntity !== null &&
          w.alive(state.selectedEntity)
        ) {
          const selEntity = state.selectedEntity;
          const selTx = w.get(selEntity, Transform);
          if (selTx) {
            const worldMat = worldMatrixOfEntity(w, selEntity);
            const worldPos: readonly [number, number, number] = worldMat
              ? [worldMat[3] ?? 0, worldMat[7] ?? 0, worldMat[11] ?? 0]
              : selTx.translation;
            sceneNodes.push(
              ...buildTransformGizmoUi({
                view: vpMain3d,
                viewportRect: rect,
                mode: state.gizmoMode,
                worldPosition: worldPos,
                activeHandleId: state.activeGizmoHandle,
                uiScale: state.uiScale,
                t,
                onAxisDelta: (axis: GizmoAxis, delta: number) => {
                  const cur = w.get(selEntity, Transform);
                  if (!cur) return;
                  const idx = axis === "x" ? 0 : axis === "y" ? 1 : 2;
                  if (state.gizmoMode === "translate") {
                    const worldDelta: readonly [number, number, number] =
                      axis === "x" ? [delta, 0, 0] : axis === "y" ? [0, delta, 0] : [0, 0, delta];
                    const localDelta = worldDeltaToParentLocal(w, selEntity, worldDelta);
                    const next: [number, number, number] = [
                      cur.translation[0] + localDelta[0],
                      cur.translation[1] + localDelta[1],
                      cur.translation[2] + localDelta[2],
                    ];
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
                    const worldAxis: readonly [number, number, number] =
                      axis === "x" ? [1, 0, 0] : axis === "y" ? [0, 1, 0] : [0, 0, 1];
                    const localAxis = worldAxisToParentLocal(w, selEntity, worldAxis);
                    const half = delta * 0.5;
                    const s = Math.sin(half);
                    const c = Math.cos(half);
                    const qDelta: readonly [number, number, number, number] = [
                      localAxis[0] * s,
                      localAxis[1] * s,
                      localAxis[2] * s,
                      c,
                    ];
                    const raw = mulQuat(qDelta, cur.rotation);
                    const len = Math.hypot(raw[0], raw[1], raw[2], raw[3]) || 1;
                    const rot: [number, number, number, number] = [
                      raw[0] / len,
                      raw[1] / len,
                      raw[2] / len,
                      raw[3] / len,
                    ];
                    mutateTransformUndoable(
                      selEntity,
                      `Rotate ${axis.toUpperCase()}`,
                      `gizmo-rot-${selEntity}-${axis}`,
                      { rotation: rot },
                    );
                  }
                },
                onPlaneDelta: (plane: GizmoPlane, da: number, db: number) => {
                  const cur = w.get(selEntity, Transform);
                  if (!cur) return;
                  const worldDelta: readonly [number, number, number] =
                    plane === "xy" ? [da, db, 0] : plane === "xz" ? [da, 0, db] : [0, da, db];
                  const localDelta = worldDeltaToParentLocal(w, selEntity, worldDelta);
                  const next: [number, number, number] = [
                    cur.translation[0] + localDelta[0],
                    cur.translation[1] + localDelta[1],
                    cur.translation[2] + localDelta[2],
                  ];
                  mutateTransformUndoable(
                    selEntity,
                    `Move ${plane.toUpperCase()}`,
                    `gizmo-plane-${selEntity}-${plane}`,
                    { translation: next },
                  );
                },
                onUniformScale: (delta: number) => {
                  const cur = w.get(selEntity, Transform);
                  if (!cur) return;
                  const next: [number, number, number] = [
                    Math.max(0.05, cur.scale[0] + delta),
                    Math.max(0.05, cur.scale[1] + delta),
                    Math.max(0.05, cur.scale[2] + delta),
                  ];
                  mutateTransformUndoable(
                    selEntity,
                    "Scale Uniform",
                    `gizmo-scale-uniform-${selEntity}`,
                    { scale: next },
                  );
                },
              }),
            );
          }
        }

        // Unreal Engine 5-style Unified Single-Row Top Viewport Bar + Borderless Stat FPS HUD + Bottom-Left Triad
        if (tabId === "viewport") {
          const barBg = t.color.viewport.chrome;
          const toolStripBg = t.color.surface.input;
          const statColor =
            rawFps >= 50
              ? t.color.status.success
              : rawFps >= 25
                ? t.color.status.warning
                : t.color.status.danger;
          const statSubColor = statColor;
          const viewModeLabels: Record<string, string> = {
            lit: "Lit",
            unlit: "Unlit",
            lighting: "Lighting",
            wireframe: "Wire",
            normals: "Normals",
          };
          const viewModeLabel = viewModeLabels[state.viewMode] ?? state.viewMode;
          const compactToolbar = rect.width < 430;
          const toolButtons: readonly {
            readonly id: EditorSceneTool;
            readonly icon: EditorIconName;
            readonly tooltip: UiTooltip;
          }[] = [
            {
              id: "view",
              icon: "hand",
              tooltip: {
                title: "视角工具 (View)",
                description: "在场景视口内左键拖拽旋转视角，中键/Shift 平移，滚轮缩放。",
                shortcut: "Q",
              },
            },
            {
              id: "translate",
              icon: "move",
              tooltip: {
                title: "移动工具 (Move)",
                description: "拖动选中对象的 3D 轴柄沿 X / Y / Z 轴平移。",
                shortcut: "W",
              },
            },
            {
              id: "rotate",
              icon: "rotate",
              tooltip: {
                title: "旋转工具 (Rotate)",
                description: "拖动选中对象的 3D 轴柄绕 X / Y / Z 轴旋转。",
                shortcut: "E",
              },
            },
            {
              id: "scale",
              icon: "scale",
              tooltip: {
                title: "缩放工具 (Scale)",
                description: "拖动选中对象的 3D 轴柄沿各轴缩放比例。",
                shortcut: "R",
              },
            },
          ];

          // Unified UE5-style Single-Row Scene Viewport Top Toolbar (View Controls Left | Transform Tools + Speed + Stat FPS Right)
          sceneNodes.push({
            id: "vp-scene-toolbar",
            kind: "box",
            interactive: true,
            onWheel: () => {},
            style: {
              position: "absolute",
              left: 0,
              top: 0,
              width: "100%",
              height: 25,
              padding: [0, compactToolbar ? 5 : 8],
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
              backgroundColor: barBg,
              topHighlight: 0.04,
              overflow: "clip",
              zIndex: 80,
            },
            children: [
              {
                id: "vp-toolbar-left",
                kind: "box",
                style: {
                  flexDirection: "row",
                  alignItems: "center",
                  flexShrink: 0,
                  gap: compactToolbar ? 2 : 3,
                },
                children: [
                  {
                    id: "vp-btn-camera-reset",
                    kind: "button",
                    tooltip: {
                      title: "透视视口相机 (Perspective)",
                      description:
                        "独立场景相机（右键 + WASD/QE 飞行，滚轮缩放）；点击复位到场景默认视角。",
                    },
                    style: {
                      height: 18,
                      padding: [0, compactToolbar ? 4 : 6],
                      gap: 4,
                      flexDirection: "row",
                      alignItems: "center",
                      borderRadius: t.radius.sm,
                      backgroundColor: [0, 0, 0, 0],
                      hoverBackgroundColor: t.color.state.hover,
                    },
                    children: [
                      buildIcon("vp-ic-persp", "camera", t.color.text.secondary, 9.5),
                      ...(compactToolbar
                        ? []
                        : [
                            {
                              id: "vp-lbl-persp",
                              kind: "text" as const,
                              text: "Persp",
                              style: {
                                fontSize: t.type.caption.fontSize,
                                color: t.color.text.primary,
                              },
                            },
                          ]),
                    ],
                    onClick: () => {
                      resetSceneCameraFromWorld(w, state);
                      syncSceneCameraOverride(w, state, windowId);
                      state.dirty = true;
                    },
                  },
                  {
                    id: "vp-viewmode-btn",
                    kind: "button",
                    text: `${viewModeLabel} ▾`,
                    tooltip: {
                      title: "着色视图模式 (View Mode)",
                      description:
                        "循环切换主 3D 视口的着色调试模式（Lit / Unlit / Lighting / Wireframe）。",
                      doc: "RenderViews.setMode",
                    },
                    style: {
                      height: 18,
                      padding: [0, compactToolbar ? 4 : 6],
                      borderRadius: t.radius.sm,
                      backgroundColor: [0, 0, 0, 0],
                      hoverBackgroundColor: t.color.state.hover,
                      color: t.color.text.primary,
                      fontSize: t.type.caption.fontSize,
                    },
                    onClick: () => {
                      const idx = editorViewModes.indexOf(state.viewMode);
                      state.viewMode =
                        editorViewModes[(idx + 1) % Math.min(4, editorViewModes.length)] ?? "lit";
                      views?.setMode(windowId, state.viewMode);
                      state.dirty = true;
                    },
                  },
                  {
                    id: "vp-btn-gizmos",
                    kind: "button",
                    tooltip: {
                      title: "显示 / 隐藏 Gizmos",
                      description: "控制 Scene 视口中 3D 变换坐标轴操纵器的显示状态。",
                    },
                    style: {
                      height: 18,
                      padding: [0, compactToolbar ? 4 : 6],
                      gap: 4,
                      flexDirection: "row",
                      alignItems: "center",
                      borderRadius: t.radius.sm,
                      backgroundColor: state.showGizmos ? t.color.surface.raised : [0, 0, 0, 0],
                      hoverBackgroundColor: t.color.state.hover,
                      ...(state.showGizmos
                        ? { borderColor: t.color.border.default, borderWidth: 1 }
                        : {}),
                    },
                    children: [
                      buildIcon(
                        "vp-ic-gizmos",
                        "grid",
                        state.showGizmos ? t.color.accent.text : t.color.text.tertiary,
                        9.5,
                      ),
                      ...(compactToolbar
                        ? []
                        : [
                            {
                              id: "vp-lbl-gizmos",
                              kind: "text" as const,
                              text: "Gizmos",
                              style: {
                                fontSize: t.type.caption.fontSize,
                                color: state.showGizmos
                                  ? t.color.text.primary
                                  : t.color.text.tertiary,
                              },
                            },
                          ]),
                    ],
                    onClick: () => {
                      state.showGizmos = !state.showGizmos;
                      state.dirty = true;
                    },
                  },
                ],
              },
              {
                id: "vp-toolbar-right",
                kind: "box",
                style: {
                  flexDirection: "row",
                  alignItems: "center",
                  flexShrink: 0,
                  gap: compactToolbar ? 3 : 5,
                },
                children: [
                  {
                    id: "vp-tools-group",
                    kind: "box",
                    style: {
                      flexDirection: "row",
                      alignItems: "center",
                      gap: 1,
                      padding: 1,
                      borderRadius: t.radius.sm,
                      backgroundColor: toolStripBg,
                      borderColor: t.color.border.subtle,
                      borderWidth: 1,
                    },
                    children: toolButtons.map((tool): UiNode => {
                      const active = state.sceneTool === tool.id;
                      return {
                        id: `editor-gizmo-${tool.id}`,
                        kind: "button",
                        tooltip: tool.tooltip,
                        style: {
                          width: 20,
                          height: 16,
                          alignItems: "center",
                          justifyContent: "center",
                          borderRadius: t.radius.xs,
                          backgroundColor: active ? t.color.selection.focused : [0, 0, 0, 0],
                          hoverBackgroundColor: active
                            ? stateColor(t.color.selection.focused, "hover", t)
                            : t.color.state.hover,
                          ...(active ? { topHighlight: 0.08 } : {}),
                        },
                        children: [
                          buildIcon(
                            `editor-gizmo-ic-${tool.id}`,
                            tool.icon,
                            active ? t.color.text.primary : t.color.text.secondary,
                            9.5,
                          ),
                        ],
                        onClick: () => {
                          state.sceneTool = tool.id;
                          if (tool.id !== "view") state.gizmoMode = tool.id;
                          state.dirty = true;
                        },
                      };
                    }),
                  },
                  {
                    id: "vp-sep-1",
                    kind: "box",
                    style: { width: 1, height: 11, backgroundColor: t.color.border.default },
                  },
                  {
                    id: "vp-cam-speed-wrap",
                    kind: "box",
                    tooltip: {
                      title: "相机速度 (Camera Speed)",
                      description:
                        "左右拖拽数值调节 Scene 视口飞行、旋转与平移速度倍率（0.25 – 3.00，按住 Shift 以 0.01 步进精细微调）。",
                    },
                    style: {
                      flexDirection: "row",
                      alignItems: "center",
                      gap: 4,
                    },
                    children: [
                      ...(compactToolbar
                        ? []
                        : [
                            {
                              id: "vp-cam-speed-lbl",
                              kind: "text" as const,
                              text: "Spd",
                              style: {
                                fontSize: t.type.caption.fontSize,
                                color: t.color.text.tertiary,
                              },
                            },
                          ]),
                      buildDragNumber({
                        id: "vp-cam-speed",
                        value: state.sceneCamera.speed,
                        step: 0.1,
                        min: 0.25,
                        max: 3.0,
                        precision: 2,
                        width: 40,
                        tooltip: {
                          title: "相机速度 (Camera Speed)",
                          description:
                            "左右拖拽数值调节 Scene 视口飞行、旋转与平移速度倍率（0.25 – 3.00，按住 Shift 以 0.01 步进精细微调）。",
                        },
                        onChange: (next) => {
                          state.sceneCamera.speed = Math.max(0.25, Math.min(3.0, next));
                          state.dirty = true;
                        },
                        t,
                      }),
                    ],
                  },
                  {
                    id: "vp-sep-2",
                    kind: "box",
                    style: { width: 1, height: 11, backgroundColor: t.color.border.default },
                  },
                  {
                    id: "vp-btn-fps",
                    kind: "button",
                    tooltip: {
                      title: "帧率统计叠层 (Stat FPS)",
                      description: "在 Scene 视口右上角切换 UE5 风格无边框实时 FPS 与帧耗时显示。",
                      shortcut: "Ctrl+Shift+H",
                    },
                    style: {
                      height: 18,
                      padding: [0, compactToolbar ? 4 : 6],
                      gap: 4,
                      flexDirection: "row",
                      alignItems: "center",
                      borderRadius: t.radius.sm,
                      backgroundColor: state.showFps ? t.color.surface.raised : [0, 0, 0, 0],
                      hoverBackgroundColor: t.color.state.hover,
                      ...(state.showFps
                        ? { borderColor: t.color.border.default, borderWidth: 1 }
                        : {}),
                    },
                    children: [
                      {
                        id: "vp-fps-dot",
                        kind: "box",
                        style: {
                          width: 4,
                          height: 4,
                          borderRadius: t.radius.xs,
                          backgroundColor: state.showFps ? statColor : t.color.text.tertiary,
                        },
                      },
                      {
                        id: "vp-lbl-fps",
                        kind: "text",
                        text: "FPS",
                        style: {
                          fontSize: t.type.caption.fontSize,
                          fontFamily: "mono",
                          color: state.showFps ? t.color.text.primary : t.color.text.tertiary,
                        },
                      },
                    ],
                    onClick: () => {
                      state.showFps = !state.showFps;
                      state.dirty = true;
                    },
                  },
                ],
              },
              {
                id: "vp-toolbar-divider",
                kind: "box",
                style: {
                  position: "absolute",
                  left: 0,
                  bottom: 0,
                  width: "100%",
                  height: 1,
                  backgroundColor: t.color.border.subtle,
                },
              },
            ],
          });

          // Unreal Engine 5-style Borderless Non-Interactive Top-Right Stat FPS HUD
          if (state.showFps) {
            const fpsText = `${rawFps.toFixed(1)} FPS`;
            const msText = `${state.lastDtMs.toFixed(2)} ms`;
            sceneNodes.push({
              id: "vp-fps-hud",
              kind: "box",
              interactive: false,
              style: {
                position: "absolute",
                right: 12,
                top: 31,
                width: 88,
                height: 28,
                zIndex: 75,
              },
              children: [
                {
                  id: "vp-fps-val-shadow",
                  kind: "text",
                  text: fpsText,
                  style: {
                    position: "absolute",
                    left: 1,
                    top: 1,
                    width: 88,
                    fontSize: t.type.body.fontSize,
                    fontFamily: "mono",
                    fontWeight: "bold",
                    textAlign: "right",
                    color: withAlpha(t.color.shadow.color, 0.88),
                  },
                },
                {
                  id: "vp-fps-val",
                  kind: "text",
                  text: fpsText,
                  style: {
                    position: "absolute",
                    left: 0,
                    top: 0,
                    width: 88,
                    fontSize: t.type.body.fontSize,
                    fontFamily: "mono",
                    fontWeight: "bold",
                    textAlign: "right",
                    color: statColor,
                  },
                },
                {
                  id: "vp-fps-ms-shadow",
                  kind: "text",
                  text: msText,
                  style: {
                    position: "absolute",
                    left: 1,
                    top: 15,
                    width: 88,
                    fontSize: t.type.caption.fontSize,
                    fontFamily: "mono",
                    textAlign: "right",
                    color: withAlpha(t.color.shadow.color, 0.85),
                  },
                },
                {
                  id: "vp-fps-ms",
                  kind: "text",
                  text: msText,
                  style: {
                    position: "absolute",
                    left: 0,
                    top: 14,
                    width: 88,
                    fontSize: t.type.caption.fontSize,
                    fontFamily: "mono",
                    textAlign: "right",
                    color: statSubColor,
                  },
                },
              ],
            });
          }

          // Live Bottom-Left 3D Orientation Axis Triad (UE5 Viewport Style)
          if (vpMain3d) {
            sceneNodes.push(buildSceneAxisCompass(vpMain3d, t));
          }
        }

        return sceneNodes;
      }

      // ── 3c. Compact Two-Column Project Browser (Delicate Asset Tiles) ──
      if (tabId === "assets") {
        const folderW = Math.min(148, Math.max(112, Math.round(rect.width * 0.175)));
        const gridPaneW = Math.max(160, rect.width - folderW - 1);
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
        const tileW = 68;
        const tileGap = 6;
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
              const shortName = fileName.length > 11 ? `${fileName.slice(0, 9)}…` : fileName;
              const accentColor: UiColor =
                ext === "IVFX"
                  ? t.color.status.warning
                  : ext === "IMATERIAL"
                    ? t.color.accent.text
                    : ext === "GLB" || ext === "MESH"
                      ? t.color.text.secondary
                      : t.color.text.secondary;
              return {
                id: `asset-card-${start + idx}`,
                kind: "button",
                tooltip: {
                  title: fileName,
                  description:
                    ext === "IMATERIAL"
                      ? `材质资产 (${path})，点击在右侧 Material 面板中编辑。`
                      : `工程资产 (${path})，点击在控制台记录路径。`,
                },
                style: {
                  width: tileW,
                  height: 62,
                  padding: 3,
                  gap: 4,
                  flexDirection: "column",
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: t.radius.sm,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: t.color.state.hover,
                  flexShrink: 0,
                },
                children: [
                  {
                    id: `asset-emblem-${start + idx}`,
                    kind: "box",
                    style: {
                      width: 36,
                      height: 36,
                      borderRadius: t.radius.md,
                      backgroundColor: t.color.surface.input,
                      borderColor: t.color.border.subtle,
                      borderWidth: 1,
                      topHighlight: 0.04,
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
                              ? "brand"
                              : "folder",
                        accentColor,
                        15,
                      ),
                    ],
                  },
                  {
                    id: `asset-name-${start + idx}`,
                    kind: "text",
                    text: shortName,
                    style: {
                      fontSize: t.type.caption.fontSize,
                      color: t.color.text.secondary,
                      textAlign: "center",
                    },
                  },
                ],
                onClick: () => {
                  if (ext === "IMATERIAL") activateRightTab("material");
                  logMsg(state, `[Project] ${path}`);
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
              {
                id: "proj-folders",
                kind: "box",
                style: {
                  width: folderW,
                  height: rect.height,
                  padding: [4, 4],
                  gap: 1,
                  flexDirection: "column",
                  backgroundColor: t.color.surface.input,
                  flexShrink: 0,
                },
                children: folders.map((f): UiNode => {
                  const active = state.assetFolder === f.id;
                  return {
                    id: `proj-folder-${f.id}`,
                    kind: "button",
                    tooltip: {
                      title: `目录 · ${f.label}`,
                      description:
                        f.id === "all"
                          ? "显示当前工程下的全部资产。"
                          : `筛选 ${f.label} 类别下的工程资产。`,
                    },
                    style: {
                      width: "100%",
                      height: 19,
                      padding: [0, 6, 0, 6 + f.depth * 11],
                      gap: 5,
                      borderRadius: t.radius.sm,
                      flexDirection: "row",
                      alignItems: "center",
                      backgroundColor: active ? t.color.selection.focused : [0, 0, 0, 0],
                      hoverBackgroundColor: active
                        ? t.color.selection.focused
                        : t.color.state.hover,
                      ...(active ? { topHighlight: 0.05 } : {}),
                    },
                    children: [
                      buildIcon(
                        `proj-folder-ic-${f.id}`,
                        "folder",
                        active ? t.color.text.primary : t.color.text.secondary,
                        10,
                      ),
                      {
                        id: `proj-folder-lbl-${f.id}`,
                        kind: "text",
                        text: f.label,
                        style: {
                          fontSize: t.type.body.fontSize,
                          color: active ? t.color.text.primary : t.color.text.primary,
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
              {
                id: "proj-vdiv",
                kind: "box",
                style: {
                  width: 1,
                  height: rect.height,
                  backgroundColor: t.color.border.default,
                  flexShrink: 0,
                },
              },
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
                      position: "relative",
                      width: "100%",
                      height: 20,
                      padding: [0, 8],
                      flexDirection: "row",
                      alignItems: "center",
                      justifyContent: "space-between",
                      backgroundColor: t.color.surface.input,
                      flexShrink: 0,
                    },
                    children: [
                      {
                        id: "proj-crumb-txt",
                        kind: "text",
                        text:
                          state.assetFolder === "all" ? "Assets" : `Assets › ${activeFolderLabel}`,
                        style: { fontSize: t.type.caption.fontSize, color: t.color.text.secondary },
                      },
                      {
                        id: "proj-crumb-cnt",
                        kind: "text",
                        text: `${visibleAssets.length}`,
                        style: {
                          fontSize: t.type.caption.fontSize,
                          fontFamily: "mono",
                          color: t.color.text.tertiary,
                        },
                      },
                      {
                        id: "proj-crumb-line",
                        kind: "box",
                        style: {
                          position: "absolute",
                          left: 0,
                          bottom: 0,
                          width: "100%",
                          height: 1,
                          backgroundColor: t.color.border.default,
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
                      padding: 10,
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
              position: "relative",
              width: rect.width,
              height: 24,
              padding: [0, 8],
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
              backgroundColor: t.color.surface.input,
              flexShrink: 0,
            },
            children: [
              {
                id: "console-btn-clear",
                kind: "button",
                text: "Clear",
                tooltip: { title: "清空控制台", description: "清除当前所有日志记录。" },
                style: {
                  height: 18,
                  padding: [0, 8],
                  borderRadius: t.radius.xs,
                  backgroundColor: t.color.surface.raised,
                  hoverBackgroundColor: stateColor(t.color.surface.raised, "hover", t),
                  color: t.color.text.primary,
                  fontSize: t.type.caption.fontSize,
                },
                onClick: () => {
                  state.logs = [];
                  state.dirty = true;
                },
              },
              {
                id: "console-cnt",
                kind: "text",
                text: `${state.logs.length}`,
                style: {
                  fontSize: t.type.caption.fontSize,
                  fontFamily: "mono",
                  color: t.color.text.tertiary,
                },
              },
              {
                id: "console-bar-line",
                kind: "box",
                style: {
                  position: "absolute",
                  left: 0,
                  bottom: 0,
                  width: "100%",
                  height: 1,
                  backgroundColor: t.color.border.default,
                },
              },
            ],
          },
          {
            id: "console-list",
            kind: "box",
            style: { width: rect.width, padding: [5, 10], gap: 3, flexDirection: "column" },
            children: recent.map((line, i) => ({
              id: `editor-log-${i}`,
              kind: "text",
              text: line,
              style: {
                fontSize: t.type.caption.fontSize,
                fontFamily: "mono",
                color: line.startsWith("[Error]")
                  ? t.color.status.danger
                  : line.startsWith("[PIE]") || line.startsWith("[Play]")
                    ? t.color.accent.text
                    : t.color.text.secondary,
              },
            })),
          },
        ];
      }

      // ── 3e. Animation Timeline ──
      if (tabId === "timeline") {
        const sel = state.selectedEntity;
        const canKey =
          !inPlaySession && sel !== null && w.alive(sel) && w.get(sel, Transform) !== undefined;
        return buildTimelinePanelUi({
          state: state.timeline,
          rect,
          canRecordKey: canKey,
          t,
          onScrub: (nextTime) => {
            if (state.playMode !== "edit") return;
            state.timeline.time = nextTime;
            applyTimelineToWorld(w, state);
            state.dirty = true;
          },
          onTogglePlay: () => {
            if (state.playMode !== "edit") return;
            state.timeline.playing = !state.timeline.playing;
            state.dirty = true;
          },
          onStop: () => {
            if (state.playMode !== "edit") return;
            state.timeline.playing = false;
            state.timeline.time = 0;
            applyTimelineToWorld(w, state);
            state.dirty = true;
          },
          onRecordKey: () => {
            if (state.playMode !== "edit" || sel === null || !w.alive(sel)) return;
            const tx = w.get(sel, Transform);
            if (!tx) return;
            recordKeyframe(state.timeline, sel, state.timeline.time, tx.translation, tx.scale);
            logMsg(state, `[Timeline] #${sel} @ ${state.timeline.time.toFixed(2)}s`);
            state.dirty = true;
          },
        });
      }

      // ── 3f. VFX Graph ──
      if (tabId === "vfx-graph") {
        return buildVfxGraphPanelUi({
          state: state.vfxGraph,
          rect,
          t,
          onMutate: () => {
            state.dirty = true;
          },
        });
      }

      // ── 3g. Full Material Editor Tab ──
      if (tabId === "material") {
        return buildMaterialPanelUi({
          state: state.material,
          rect,
          t,
          onChange: () => {
            state.dirty = true;
          },
        });
      }

      // ── 3h. Precision Entity Inspector (Selected Object Components + Compact Material Preview) ──
      const previewH = rect.height > 290 ? 84 : 0;
      const scrollH = Math.max(80, rect.height - previewH);
      const sections: UiNode[] = [];
      const sel = state.selectedEntity;

      if (sel === null || !w.alive(sel)) {
        sections.push({
          id: "insp-empty-card",
          kind: "box",
          style: {
            width: "100%",
            height: Math.min(140, scrollH),
            alignItems: "center",
            justifyContent: "center",
          },
          children: [
            {
              id: "insp-empty",
              kind: "text",
              text: "No Object Selected",
              tooltip: {
                title: "未选择对象",
                description: "在左侧 Hierarchy 列表中点击实体即可查看并编辑其组件。",
              },
              style: { fontSize: t.type.body.fontSize, color: t.color.text.tertiary },
            },
          ],
        });
      } else {
        const camComp = w.get(sel, Camera);
        const projComp = w.get(sel, Projection);
        const meshComp = w.get(sel, MeshRenderer);
        const isCam = camComp !== undefined;
        const isMesh = meshComp !== undefined;

        // Compact Entity Header
        sections.push({
          id: "insp-entity-card",
          kind: "box",
          style: {
            position: "relative",
            width: "100%",
            padding: [6, 8, 7, 8],
            gap: 5,
            flexDirection: "column",
            backgroundColor: t.color.surface.input,
            flexShrink: 0,
          },
          children: [
            {
              id: "insp-entity-line",
              kind: "box",
              style: {
                position: "absolute",
                left: 0,
                bottom: 0,
                width: "100%",
                height: 1,
                backgroundColor: t.color.border.subtle,
              },
            },
            {
              id: "insp-entity-top",
              kind: "box",
              style: {
                width: "100%",
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
                gap: 5,
              },
              children: [
                {
                  id: "insp-entity-left",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 6, flexGrow: 1 },
                  children: [
                    buildIcon(
                      "insp-entity-ic",
                      isCam ? "camera" : isMesh ? "mesh" : "node",
                      isCam
                        ? t.color.text.secondary
                        : isMesh
                          ? t.color.text.secondary
                          : t.color.text.secondary,
                      13,
                    ),
                    {
                      id: "insp-name-well",
                      kind: "box",
                      tooltip: {
                        title: "当前选中实体",
                        description: `ECS Entity #${sel}；按 F 键可将场景相机聚焦到此对象。`,
                        shortcut: "F",
                      },
                      style: {
                        flexGrow: 1,
                        height: 20,
                        padding: [0, 6],
                        flexDirection: "row",
                        alignItems: "center",
                        borderRadius: t.radius.sm,
                        backgroundColor: t.color.surface.input,
                        borderColor: t.color.border.default,
                        borderWidth: 1,
                      },
                      children: [
                        {
                          id: "insp-entity-title",
                          kind: "text",
                          text: `${isCam ? "Camera" : isMesh ? "Mesh" : "Object"} #${sel}`,
                          style: {
                            fontSize: t.type.body.fontSize,
                            fontWeight: "semibold",
                            color: t.color.text.primary,
                          },
                        },
                      ],
                    },
                  ],
                },
                {
                  id: "insp-entity-actions",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 2 },
                  children: [
                    {
                      id: "insp-btn-reset",
                      kind: "button",
                      tooltip: {
                        title: "重置 Transform",
                        description: "将位置归 (0,0,0)、旋转归零、缩放恢复为 (1,1,1)（可撤销）。",
                      },
                      style: {
                        width: 20,
                        height: 20,
                        alignItems: "center",
                        justifyContent: "center",
                        borderRadius: t.radius.sm,
                        backgroundColor: [0, 0, 0, 0],
                        hoverBackgroundColor: t.color.state.hover,
                      },
                      children: [buildIcon("insp-ic-reset", "reset", t.color.text.secondary, 10)],
                      onClick: () => {
                        mutateTransformUndoable(sel, "Reset Transform", `reset-${sel}`, {
                          translation: [0, 0, 0],
                          rotation: [0, 0, 0, 1],
                          scale: [1, 1, 1],
                        });
                      },
                    },
                    {
                      id: "insp-btn-delete",
                      kind: "button",
                      tooltip: {
                        title: "删除实体",
                        description: "从 ECS 世界中销毁当前选中的实体。",
                        shortcut: "Del",
                      },
                      style: {
                        width: 20,
                        height: 20,
                        alignItems: "center",
                        justifyContent: "center",
                        borderRadius: t.radius.sm,
                        backgroundColor: [0, 0, 0, 0],
                        hoverBackgroundColor: t.color.status.danger,
                      },
                      children: [buildIcon("insp-ic-del", "trash", t.color.text.secondary, 10)],
                      onClick: () => deleteSelectedEntity(w, state),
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
                padding: [0, 2],
              },
              children: [
                {
                  id: "insp-tag-lbl",
                  kind: "text",
                  text: `Tag  ${isCam ? "MainCamera" : "Untagged"}`,
                  tooltip: {
                    title: "对象标签 (Tag)",
                    description: "用于标识实体角色（如 MainCamera）。",
                  },
                  style: { fontSize: t.type.caption.fontSize, color: t.color.text.tertiary },
                },
                {
                  id: "insp-layer-lbl",
                  kind: "text",
                  text: "Layer  Default",
                  tooltip: {
                    title: "渲染层 (Layer)",
                    description: "控制相机可见性掩码与射线拾取过滤层。",
                  },
                  style: { fontSize: t.type.caption.fontSize, color: t.color.text.tertiary },
                },
              ],
            },
          ],
        });

        // Transform Component (Position, Euler Rotation, Scale)
        const tx = w.get(sel, Transform);
        if (tx) {
          const euler = quatToEulerDeg(tx.rotation);
          sections.push(
            buildCollapsibleSection({
              id: "insp-sec-transform",
              title: "Transform",
              tooltip: {
                title: "变换组件 (Transform)",
                description:
                  "定义实体在 3D 空间中的位置、旋转与缩放，并自动级联更新 GlobalTransform。",
                doc: "Transform · @icicle-engine/core",
              },
              icon: "move",
              iconColor: t.color.accent.text,
              expanded: state.transformExpanded,
              onToggle: () => {
                state.transformExpanded = !state.transformExpanded;
                state.dirty = true;
              },
              t,
              children: [
                buildVec3Field({
                  id: "insp-pos",
                  label: "Position",
                  tooltip: {
                    title: "位置 (Position)",
                    description:
                      "实体在局部坐标系下的 X / Y / Z 坐标（米）；左右拖拽调节，按住 Shift 微调。",
                    doc: "Transform.translation",
                  },
                  value: tx.translation,
                  step: 0.05,
                  onChange: (next) => {
                    mutateTransformUndoable(sel, "Move", `insp-pos-${sel}`, {
                      translation: [next[0], next[1], next[2]],
                    });
                  },
                  t,
                }),
                buildVec3Field({
                  id: "insp-rot",
                  label: "Rotation",
                  tooltip: {
                    title: "旋转 (Rotation)",
                    description: "欧拉角（度：Pitch / Yaw / Roll），修改后实时归一化为四元数存储。",
                    doc: "Transform.rotation",
                  },
                  value: euler,
                  step: 1,
                  precision: 1,
                  onChange: (next) => {
                    mutateTransformUndoable(sel, "Rotate", `insp-rot-${sel}`, {
                      rotation: eulerDegToQuat(next),
                    });
                  },
                  t,
                }),
                buildVec3Field({
                  id: "insp-scale",
                  label: "Scale",
                  tooltip: {
                    title: "缩放 (Scale)",
                    description: "沿 X / Y / Z 三轴的局部缩放倍数（最小 0.05）。",
                    doc: "Transform.scale",
                  },
                  value: tx.scale,
                  step: 0.05,
                  onChange: (next) => {
                    mutateTransformUndoable(sel, "Scale", `insp-scale-${sel}`, {
                      scale: [
                        Math.max(0.05, next[0]),
                        Math.max(0.05, next[1]),
                        Math.max(0.05, next[2]),
                      ],
                    });
                  },
                  t,
                }),
              ],
            }),
          );
        }

        // MeshRenderer Component (dynamic — only when entity has MeshRenderer)
        if (meshComp) {
          const propRow = (
            id: string,
            label: string,
            val: string,
            tooltip: UiTooltip,
            onClick?: () => void,
          ): UiNode => ({
            id,
            kind: "box",
            tooltip,
            style: {
              width: "100%",
              height: 20,
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
              gap: 6,
            },
            children: [
              {
                id: `${id}-l`,
                kind: "text",
                text: label,
                style: { width: 46, fontSize: t.type.body.fontSize, color: t.color.text.secondary },
              },
              {
                id: `${id}-v`,
                kind: onClick ? "button" : "box",
                style: {
                  flexGrow: 1,
                  height: 19,
                  padding: [0, 6],
                  flexDirection: "row",
                  alignItems: "center",
                  borderRadius: t.radius.sm,
                  backgroundColor: t.color.surface.input,
                  hoverBackgroundColor: onClick ? t.color.state.hover : t.color.surface.input,
                  borderColor: t.color.border.default,
                  borderWidth: 1,
                },
                children: [
                  {
                    id: `${id}-t`,
                    kind: "text",
                    text: val,
                    style: {
                      fontSize: t.type.caption.fontSize,
                      fontFamily: "mono",
                      color: onClick ? t.color.accent.text : t.color.text.primary,
                    },
                  },
                ],
                ...(onClick ? { onClick } : {}),
              },
            ],
          });

          sections.push(
            buildCollapsibleSection({
              id: "insp-sec-mesh",
              title: "Mesh Renderer",
              tooltip: {
                title: "网格渲染器 (Mesh Renderer)",
                description:
                  "将几何体网格与材质提交至渲染管线（支持 Visibility Buffer 与阴影绘制）。",
                doc: "MeshRenderer · @icicle-engine/render",
              },
              icon: "mesh",
              iconColor: t.color.text.secondary,
              expanded: state.rendererExpanded,
              onToggle: () => {
                state.rendererExpanded = !state.rendererExpanded;
                state.dirty = true;
              },
              t,
              children: [
                propRow("insp-mesh-slot", "Mesh", `MeshAsset #${sel}`, {
                  title: "网格资产 (Mesh)",
                  description: "该渲染器绑定的烘焙几何体网格句柄。",
                  doc: "MeshRenderer.mesh",
                }),
                propRow(
                  "insp-mat-slot",
                  "Material",
                  state.material.name,
                  {
                    title: "材质槽 (Material)",
                    description: "点击可直接跳转到右侧 Material 面板实时调节着色参数。",
                    doc: "MeshRenderer.material",
                  },
                  () => activateRightTab("material"),
                ),
                buildCheckbox({
                  id: "insp-visible",
                  label: "Visible",
                  tooltip: {
                    title: "可见性 (Visibility)",
                    description:
                      "切换实体的渲染可见状态（inherited / hidden），编辑与运行模式均即时生效。",
                    doc: "Visibility · @icicle-engine/render",
                  },
                  checked: w.get(sel, Visibility)?.mode !== "hidden",
                  onChange: (checked) => {
                    w.insert(sel, Visibility, { mode: checked ? "inherited" : "hidden" });
                    state.dirty = true;
                  },
                  t,
                }),
              ],
            }),
          );
        }

        // Camera Component (dynamic — only when entity has Camera)
        if (camComp && projComp) {
          const fovDeg = Math.round(((projComp.fovY ?? Math.PI / 4) * 180) / Math.PI);
          sections.push(
            buildCollapsibleSection({
              id: "insp-sec-camera",
              title: "Camera",
              tooltip: {
                title: "相机组件 (Camera)",
                description: "定义 3D 视口投影参数与渲染路径。",
                doc: "Camera + Projection",
              },
              icon: "camera",
              iconColor: t.color.text.secondary,
              expanded: state.cameraExpanded,
              onToggle: () => {
                state.cameraExpanded = !state.cameraExpanded;
                state.dirty = true;
              },
              t,
              children: [
                buildDragNumber({
                  id: "insp-cam-fov",
                  label: "FOV",
                  tooltip: {
                    title: "垂直视野角 (Field of View)",
                    description: "透视相机纵向可视角度（20°–110°），数值越大视野越广。",
                    doc: "Projection.fovY",
                  },
                  value: fovDeg,
                  min: 20,
                  max: 110,
                  step: 1,
                  precision: 0,
                  width: "100%",
                  onChange: (deg) => {
                    w.insert(sel, Projection, { ...projComp, fovY: (deg * Math.PI) / 180 });
                    state.dirty = true;
                  },
                  t,
                }),
                buildDragNumber({
                  id: "insp-cam-near",
                  label: "Near",
                  tooltip: {
                    title: "近裁剪面 (Near Clip Plane)",
                    description:
                      "相机最近可见深度距离（米）；反向 Z 深度缓冲下保持适度数值可提高远景精度。",
                    doc: "Projection.near",
                  },
                  value: projComp.near ?? 0.1,
                  min: 0.01,
                  max: 50,
                  step: 0.05,
                  precision: 2,
                  width: "100%",
                  onChange: (near) => {
                    w.insert(sel, Projection, { ...projComp, near });
                    state.dirty = true;
                  },
                  t,
                }),
              ],
            }),
          );
        }

        // Classic Unity centered "Add Component" button + live ECS component picker
        const addableComponents: {
          readonly id: string;
          readonly label: string;
          readonly tooltip: UiTooltip;
          readonly add: () => void;
        }[] = [];
        if (!tx) {
          addableComponents.push({
            id: "transform",
            label: "Transform",
            tooltip: {
              title: "添加 Transform 组件",
              description: "赋予实体 3D 空间位置、旋转与缩放能力。",
              doc: "Transform",
            },
            add: () => {
              w.insert(sel, Transform, {});
              logMsg(state, `[Inspector] #${sel} + Transform`);
            },
          });
        }
        if (!meshComp) {
          addableComponents.push({
            id: "mesh",
            label: "Mesh Renderer",
            tooltip: {
              title: "添加 Mesh Renderer 组件",
              description: "使实体支持几何体网格与材质渲染。",
              doc: "MeshRenderer",
            },
            add: () => {
              w.insert(sel, MeshRenderer, {});
              logMsg(state, `[Inspector] #${sel} + Mesh Renderer`);
            },
          });
        }
        if (!camComp) {
          addableComponents.push({
            id: "camera",
            label: "Camera",
            tooltip: {
              title: "添加 Camera 组件",
              description: "附加透视相机与 Projection，使其可输出渲染视图。",
              doc: "Camera + Projection",
            },
            add: () => {
              w.insert(sel, Camera, { path: "icicle.forwardPlus", order: 1, clear: "none" });
              w.insert(sel, Projection, { kind: "perspective" });
              logMsg(state, `[Inspector] #${sel} + Camera`);
            },
          });
        }
        if (!w.get(sel, Visibility)) {
          addableComponents.push({
            id: "visibility",
            label: "Visibility",
            tooltip: {
              title: "添加 Visibility 组件",
              description: "显式控制该实体及其子树的渲染可见状态。",
              doc: "Visibility",
            },
            add: () => {
              w.insert(sel, Visibility, { mode: "inherited" });
              logMsg(state, `[Inspector] #${sel} + Visibility`);
            },
          });
        }

        const addCompChildren: UiNode[] = [
          {
            id: "insp-btn-add-comp",
            kind: "button",
            text: "Add Component",
            tooltip: {
              title: "添加 ECS 组件",
              description: "展开可挂载到当前实体的内置组件列表。",
              doc: "World.insert()",
            },
            style: {
              width: 144,
              height: 22,
              borderRadius: t.radius.sm,
              backgroundColor:
                state.openPopover === "add-component"
                  ? t.color.selection.focused
                  : t.color.surface.raised,
              hoverBackgroundColor:
                state.openPopover === "add-component"
                  ? stateColor(t.color.selection.focused, "hover", t)
                  : t.color.state.hover,
              borderColor: t.color.border.default,
              borderWidth: 1,
              topHighlight: 0.055,
              color:
                state.openPopover === "add-component" ? t.color.text.primary : t.color.text.primary,
              fontSize: t.type.body.fontSize,
              textAlign: "center",
            },
            onClick: () => {
              state.openMenuId = null;
              state.openPopover = state.openPopover === "add-component" ? null : "add-component";
              state.dirty = true;
            },
          },
        ];

        if (state.openPopover === "add-component") {
          addCompChildren.push({
            id: "insp-add-comp-menu",
            kind: "box",
            style: {
              width: "100%",
              padding: 4,
              gap: 2,
              flexDirection: "column",
              borderRadius: t.radius.sm,
              backgroundColor: t.color.surface.overlay,
              borderColor: t.color.border.default,
              borderWidth: 1,
            },
            children:
              addableComponents.length > 0
                ? addableComponents.map(
                    (comp): UiNode => ({
                      id: `insp-add-comp-${comp.id}`,
                      kind: "button",
                      text: comp.label,
                      tooltip: comp.tooltip,
                      style: {
                        width: "100%",
                        height: 22,
                        padding: [0, 8],
                        borderRadius: t.radius.xs,
                        backgroundColor: [0, 0, 0, 0],
                        hoverBackgroundColor: t.color.selection.focused,
                        color: t.color.text.primary,
                        fontSize: t.type.body.fontSize,
                      },
                      onClick: () => {
                        comp.add();
                        state.openPopover = null;
                        state.dirty = true;
                      },
                    }),
                  )
                : [
                    {
                      id: "insp-add-comp-none",
                      kind: "text",
                      text: "No more components",
                      style: {
                        padding: [4, 8],
                        fontSize: t.type.caption.fontSize,
                        color: t.color.text.tertiary,
                      },
                    },
                  ],
          });
        }

        sections.push({
          id: "insp-add-comp-wrap",
          kind: "box",
          style: {
            width: "100%",
            padding: [10, 18],
            gap: 4,
            flexDirection: "column",
            alignItems: "center",
            flexShrink: 0,
          },
          children: addCompChildren,
        });
      }

      const matModelCode: 0 | 1 | 2 =
        state.material.shadingModel === "icicle.unlit@1"
          ? 1
          : state.material.shadingModel === "icicle.toon@1"
            ? 2
            : 0;

      const inspectorContentH = Math.max(
        380,
        120 + sections.length * 105 + (state.openPopover === "add-component" ? 130 : 0),
      );

      const inspectorChildren: UiNode[] = [
        buildScrollView({
          id: "editor-inspector-scroll",
          width: rect.width,
          height: scrollH,
          contentHeight: inspectorContentH,
          scrollY: state.inspectorScrollY,
          onScroll: (next) => {
            state.inspectorScrollY = next;
            state.dirty = true;
          },
          children: sections,
          t,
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
            backgroundColor: t.color.surface.input,
            flexShrink: 0,
          },
          children: [
            {
              id: "insp-preview-top-line",
              kind: "box",
              style: { width: "100%", height: 1, backgroundColor: t.color.border.default },
            },
            {
              id: "insp-preview-hdr",
              kind: "box",
              style: {
                width: "100%",
                height: 20,
                padding: [0, 8],
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
                backgroundColor: t.color.surface.raised,
                topHighlight: 0.035,
                flexShrink: 0,
              },
              children: [
                {
                  id: "insp-preview-title",
                  kind: "text",
                  text: state.material.name,
                  style: {
                    fontSize: t.type.caption.fontSize,
                    fontWeight: "semibold",
                    color: t.color.text.primary,
                  },
                },
                {
                  id: "insp-preview-edit",
                  kind: "button",
                  text: "Edit",
                  tooltip: {
                    title: "编辑材质",
                    description: "切换到右侧 Material 面板调节着色器与 PBR 参数。",
                  },
                  style: {
                    height: 15,
                    padding: [0, 6],
                    borderRadius: t.radius.sm,
                    backgroundColor: [0, 0, 0, 0],
                    hoverBackgroundColor: t.color.state.hover,
                    color: t.color.accent.text,
                    fontSize: t.type.caption.fontSize,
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
                padding: [0, 10],
                gap: 10,
                flexDirection: "row",
                alignItems: "center",
              },
              children: [
                {
                  id: "insp-preview-sphere",
                  kind: "box",
                  style: {
                    width: 48,
                    height: 48,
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
                        fontSize: t.type.caption.fontSize,
                        fontFamily: "mono",
                        color: t.color.text.primary,
                      },
                    },
                    {
                      id: "insp-preview-pbr",
                      kind: "text",
                      text: `M ${state.material.metallic.toFixed(2)}  R ${state.material.roughness.toFixed(2)}`,
                      style: {
                        fontSize: t.type.caption.fontSize,
                        fontFamily: "mono",
                        color: t.color.text.tertiary,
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

    const activeViewportTab = getActiveViewportTab(state.dock);
    const effectiveDock: DockNode = state.zenMode
      ? {
          kind: "tabs",
          id: "viewport-group",
          transparentBody: true,
          tabs: [
            {
              id: "viewport",
              title: "Scene",
              icon: "mesh",
              tooltip: {
                title: "场景视图 (独立编辑相机)",
                description: "使用独立编辑器相机观察与编辑场景，不随游戏摄像机移动。",
                shortcut: "F11",
              },
            },
            {
              id: "game",
              title: "Game",
              icon: "play",
              tooltip: {
                title: "游戏视图 (实时主相机)",
                description: "按游戏自身主相机渲染最终画面。",
              },
            },
          ],
          activeTabId: activeViewportTab,
        }
      : state.dock;

    const dockLayout = buildDockUi({
      root: effectiveDock,
      bounds: dockBounds,
      t,
      renderPanel,
      onChange: (nextRoot) => {
        if (!state.zenMode) {
          state.dock = nextRoot;
        } else if (nextRoot.kind === "tabs") {
          state.dock = setDockActiveTab(state.dock, "viewport-group", nextRoot.activeTabId);
        }
        syncSceneCameraOverride(w, state, windowId);
        state.dirty = true;
      },
    });

    const vpRect =
      dockLayout.contentRects.get("viewport") ?? dockLayout.contentRects.get("game") ?? dockBounds;
    state.viewportRect = vpRect;
    syncSceneCameraViewport(w, state, vpRect, windowId);
    syncSceneCameraOverride(w, state, windowId);

    // ─── 4. Quiet Minimal Studio Status Bar (18px) ───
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
        padding: [0, 8, 4, 8],
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "space-between",
        backgroundColor: t.color.surface.app,
        zIndex: 120,
      },
      children: [
        {
          id: "status-log-btn",
          kind: "button",
          tooltip: { title: "最近日志", description: "点击打开 Console 控制台查看完整输出。" },
          style: {
            height: 14,
            gap: 6,
            flexDirection: "row",
            alignItems: "center",
            backgroundColor: [0, 0, 0, 0],
            hoverBackgroundColor: t.color.state.hover,
            padding: [0, 4],
            borderRadius: t.radius.xs,
          },
          children: [
            {
              id: "status-log-dot",
              kind: "box",
              style: {
                width: 5,
                height: 5,
                borderRadius: t.radius.sm,
                backgroundColor: latestLog.startsWith("[Error]")
                  ? t.color.status.danger
                  : inPlaySession
                    ? t.color.accent.base
                    : t.color.text.tertiary,
              },
            },
            {
              id: "status-log-txt",
              kind: "text",
              text: latestLog.length > 72 ? `${latestLog.slice(0, 70)}…` : latestLog,
              style: {
                fontSize: t.type.caption.fontSize,
                fontFamily: "mono",
                color: t.color.text.tertiary,
              },
            },
          ],
          onClick: () => activateBottomTab("console"),
        },
        {
          id: "status-right-txt",
          kind: "text",
          text: `${totalEntities} Objects`,
          tooltip: {
            title: "场景对象计数",
            description: "当前场景中的实体总数（不含内部编辑器 UI 相机）。",
          },
          style: {
            fontSize: t.type.caption.fontSize,
            fontFamily: "mono",
            color: t.color.text.tertiary,
          },
        },
      ],
    };

    // ─── 5. Dedicated Categorized Studio Settings Modal (zIndex 420) ───
    const latestMain3d = views?.views.find(
      (v) => v.window === windowId && v.path.id !== "icicle.ui",
    );
    const upscaleResLabel = latestMain3d?.upscaling
      ? `3D ${latestMain3d.renderSize?.[0]}×${latestMain3d.renderSize?.[1]} → ${latestMain3d.viewport[2]}×${latestMain3d.viewport[3]}`
      : `3D ${latestMain3d?.viewport[2] ?? state.physicalWidth}×${latestMain3d?.viewport[3] ?? state.physicalHeight}`;
    const settingsModal: Optional<UiNode> = state.settingsOpen
      ? buildSettingsModalUi({
          category: state.settingsCategory,
          viewportWidth: state.width,
          viewportHeight: state.height,
          physicalWidth: state.physicalWidth,
          physicalHeight: state.physicalHeight,
          themeId: t.theme.id,
          uiScale: state.uiScale,
          tooltipDelayMs: state.tooltipDelayMs,
          upscaleBackend: state.upscaleBackend,
          resolvedUpscalerBackend: latestMain3d?.upscaling?.backend,
          upscaleQuality: state.upscaleQuality,
          upscaleSharpness: state.upscaleSharpness,
          upscaleResolutionLabel: upscaleResLabel,
          viewMode: state.viewMode,
          showGizmos: state.showGizmos,
          showFps: state.showFps,
          focusGameOnPlay: state.focusGameOnPlay,
          sceneCameraSpeed: state.sceneCamera.speed,
          sceneCameraPosition: state.sceneCamera.position,
          scrollY: state.settingsScrollY,
          onScroll: (y) => {
            state.settingsScrollY = y;
            state.dirty = true;
          },
          t,
          onSelectCategory: (cat) => {
            state.settingsCategory = cat;
            state.settingsScrollY = 0;
            state.dirty = true;
          },
          onClose: () => {
            state.settingsOpen = false;
            state.dirty = true;
          },
          onSetTheme: (next) => setEditorAppearance(state, { theme: next }),
          onSetUiScale: (next) => setUiScale(state, next),
          onSetTooltipDelay: (ms) => {
            state.tooltipDelayMs = Math.max(0, ms);
            state.dirty = true;
          },
          onResetLayout: () => {
            state.dock = createDefaultEditorDock();
            state.zenMode = false;
            syncSceneCameraOverride(w, state, windowId);
            state.dirty = true;
          },
          onSetUpscaler: (backend, quality) => {
            if (backend === "none" && state.upscaleBackend === "none") {
              state.upscaleQuality = quality;
              state.dirty = true;
            } else {
              applyUpscaling(backend, quality);
            }
          },
          onSetSharpness: (sharpness) => {
            state.upscaleSharpness = Math.max(0, Math.min(1, sharpness));
            if (state.upscaleBackend !== "none") {
              applyUpscaling(state.upscaleBackend, state.upscaleQuality);
            } else {
              state.dirty = true;
            }
          },
          onSetViewMode: (mode) => {
            state.viewMode = mode;
            views?.setMode(windowId, mode);
            state.dirty = true;
          },
          onToggleGizmos: (show) => {
            state.showGizmos = show;
            state.dirty = true;
          },
          onToggleShowFps: (show) => {
            state.showFps = show;
            state.dirty = true;
          },
          onToggleFocusGameOnPlay: (focus) => {
            state.focusGameOnPlay = focus;
            state.dirty = true;
          },
          onSetSceneCameraSpeed: (speed) => {
            state.sceneCamera.speed = Math.max(0.25, Math.min(3.0, speed));
            state.dirty = true;
          },
          onResetSceneCamera: () => {
            resetSceneCameraFromWorld(w, state);
            syncSceneCameraOverride(w, state, windowId);
            state.dirty = true;
          },
        })
      : undefined;

    // ─── 6. Centered Ctrl+K Command Palette ───
    const paletteActions: readonly {
      readonly id: string;
      readonly label: string;
      readonly shortcut: string;
      readonly icon: EditorIconName;
      readonly tooltip: UiTooltip;
      readonly run: () => void;
    }[] = [
      {
        id: "settings",
        label: "Open Settings",
        shortcut: "Ctrl+,",
        icon: "settings",
        tooltip: {
          title: "打开编辑器设置",
          description: "进入外观、超采样渲染、场景视口与快捷键设置页面。",
        },
        run: () => openSettings(),
      },
      {
        id: "spawn",
        label: "New Entity",
        shortcut: "Ctrl+N",
        icon: "plus",
        tooltip: { title: "新建空对象", description: "向场景添加一个默认实体。" },
        run: () => spawnNewEntity(w, state),
      },
      {
        id: "play",
        label: state.playMode === "edit" ? "Play Scene" : "Stop Play",
        shortcut: "F5",
        icon: "play",
        tooltip: {
          title: "运行 / 停止场景",
          description: "启动或销毁独立 Play App；Edit World 全程隔离不受污染。",
        },
        run: () => togglePlayMode(state),
      },
      {
        id: "theme",
        label: t.theme.seeds.mode === "dark" ? "Switch to Light Theme" : "Switch to Dark Theme",
        shortcut: "Settings",
        icon: t.theme.seeds.mode === "dark" ? "sun" : "moon",
        tooltip: { title: "切换明暗主题", description: "在 Glacier 与 Glacier Light 之间切换。" },
        run: () => {
          setEditorAppearance(state, {
            theme: t.theme.seeds.mode === "dark" ? "glacier-light" : DEFAULT_THEME_ID,
          });
        },
      },
      {
        id: "zen",
        label: state.zenMode ? "Restore Layout" : "Maximize Scene",
        shortcut: "F11",
        icon: "focus",
        tooltip: { title: "最大化场景", description: "隐藏或恢复周围停靠面板。" },
        run: () => {
          state.zenMode = !state.zenMode;
        },
      },
      {
        id: "zoom-reset",
        label: "Reset UI Scale",
        shortcut: "Ctrl+0",
        icon: "reset",
        tooltip: { title: "重置界面缩放", description: "恢复为 100% 默认缩放。" },
        run: () => setUiScale(state, 1.0),
      },
    ];

    const commandPalette: Optional<UiNode> = state.commandPaletteOpen
      ? {
          id: "editor-command-palette",
          kind: "box",
          style: {
            position: "absolute",
            left: Math.max(16, Math.round((state.width - 380) * 0.5)),
            top: Math.max(topChromeH + 16, Math.round(state.height * 0.14)),
            width: Math.min(380, state.width - 32),
            padding: 8,
            gap: 2,
            flexDirection: "column",
            backgroundColor: t.color.surface.overlay,
            borderColor: t.color.border.default,
            borderWidth: 1,
            borderRadius: t.radius.sm,
            shadowBlur: 24,
            shadowOffsetY: 8,
            shadowColor: t.color.shadow.color,
            zIndex: 400,
          },
          children: [
            {
              id: "cmd-hdr",
              kind: "box",
              style: {
                width: "100%",
                height: 26,
                padding: [0, 8],
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
                borderRadius: t.radius.sm,
                backgroundColor: t.color.surface.input,
                margin: [0, 0, 4, 0],
              },
              children: [
                {
                  id: "cmd-hdr-left",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 6 },
                  children: [
                    buildIcon("cmd-hdr-ic", "search", t.color.text.tertiary, 11),
                    {
                      id: "cmd-hdr-title",
                      kind: "text",
                      text: "Command Palette",
                      style: { fontSize: t.type.body.fontSize, color: t.color.text.secondary },
                    },
                  ],
                },
                {
                  id: "cmd-btn-close",
                  kind: "button",
                  style: {
                    width: 18,
                    height: 18,
                    alignItems: "center",
                    justifyContent: "center",
                    borderRadius: t.radius.xs,
                    hoverBackgroundColor: t.color.state.hover,
                  },
                  children: [buildIcon("cmd-close-ic", "close", t.color.text.tertiary, 10)],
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
                tooltip: act.tooltip,
                style: {
                  width: "100%",
                  height: 25,
                  padding: [0, 8],
                  flexDirection: "row",
                  alignItems: "center",
                  justifyContent: "space-between",
                  borderRadius: t.radius.sm,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: t.color.selection.focused,
                },
                children: [
                  {
                    id: `cmd-left-${act.id}`,
                    kind: "box",
                    style: { flexDirection: "row", alignItems: "center", gap: 7 },
                    children: [
                      buildIcon(`cmd-ic-${act.id}`, act.icon, t.color.text.secondary, 11),
                      {
                        id: `cmd-lbl-${act.id}`,
                        kind: "text",
                        text: act.label,
                        style: { fontSize: t.type.body.fontSize, color: t.color.text.primary },
                      },
                    ],
                  },
                  {
                    id: `cmd-sc-${act.id}`,
                    kind: "text",
                    text: act.shortcut,
                    style: {
                      fontSize: t.type.caption.fontSize,
                      fontFamily: "mono",
                      color: t.color.text.tertiary,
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

    // ─── 7. Non-Blocking Bottom-Right Error Toast (Strict Zero-Fallback, VS Code / JetBrains style) ───
    const toastW = Math.min(400, Math.max(260, state.width - 24));
    const errorNode: Optional<UiNode> = state.errorBanner
      ? {
          id: "editor-error-banner",
          kind: "button",
          style: {
            position: "absolute",
            right: 12,
            bottom: 30,
            width: toastW,
            padding: [8, 12, 8, 14],
            gap: 10,
            flexDirection: "row",
            alignItems: "start",
            justifyContent: "space-between",
            backgroundColor: t.color.surface.overlay,
            borderColor: t.color.status.danger,
            borderWidth: 1,
            borderRadius: t.radius.sm,
            shadowBlur: 18,
            shadowOffsetY: 5,
            shadowColor: t.color.shadow.color,
            overflow: "clip",
            zIndex: 450,
          },
          children: [
            {
              id: "editor-error-accent",
              kind: "box",
              style: {
                position: "absolute",
                left: 0,
                top: 0,
                width: 3,
                height: "100%",
                backgroundColor: t.color.status.danger,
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
                  text: /upscal/i.test(state.errorBanner) ? "Upscaler Unavailable" : "Editor Error",
                  style: {
                    fontSize: t.type.body.fontSize,
                    fontWeight: "semibold",
                    color: t.color.status.danger,
                  },
                },
                {
                  id: "editor-error-msg",
                  kind: "text",
                  text: wrapToastMessage(state.errorBanner, 46),
                  style: { fontSize: t.type.caption.fontSize, color: t.color.text.secondary },
                },
              ],
            },
            buildIcon("editor-error-close", "close", t.color.text.tertiary, 10),
          ],
          onClick: () => {
            state.errorBanner = undefined;
            state.dirty = true;
          },
        }
      : undefined;

    // ─── 8. Floating Chinese Hover Tooltip Overlay (zIndex 500) ───
    const tooltipNode: Optional<UiNode> = state.activeTooltip
      ? buildTooltipOverlay(state.activeTooltip, state.width, state.height, t)
      : undefined;

    // ─── 9. Invisible Frameless Window Perimeter Resize Grips (when unmaximized) ───
    const resizeGrips: UiNode[] = [];
    if (winCtrl && !isMaximized) {
      const gTop = 3;
      const g = 4;
      const c = 6;
      const makeGrip = (
        edge: HostWindowResizeEdge,
        cursor: string,
        pos: {
          readonly left?: Optional<number>;
          readonly right?: Optional<number>;
          readonly top?: Optional<number>;
          readonly bottom?: Optional<number>;
          readonly width: number;
          readonly height: number;
        },
      ): UiNode => ({
        id: `editor-win-resize-${edge}`,
        kind: "box",
        interactive: true,
        style: { position: "absolute", ...pos, cursor, zIndex: 250 },
        onPointerDown: (ev) => {
          if (ev.button === 0) winCtrl.startResize(windowId, edge);
        },
      });
      resizeGrips.push(
        makeGrip("n", "ns-resize", {
          left: c,
          top: 0,
          width: Math.max(10, state.width - c * 2),
          height: gTop,
        }),
        makeGrip("s", "ns-resize", {
          left: c,
          bottom: 0,
          width: Math.max(10, state.width - c * 2),
          height: g,
        }),
        makeGrip("w", "ew-resize", {
          left: 0,
          top: c,
          width: g,
          height: Math.max(10, state.height - c * 2),
        }),
        makeGrip("e", "ew-resize", {
          right: 0,
          top: c,
          width: g,
          height: Math.max(10, state.height - c * 2),
        }),
        makeGrip("nw", "nwse-resize", { left: 0, top: 0, width: c, height: c }),
        makeGrip("ne", "nesw-resize", { right: 0, top: 0, width: c, height: c }),
        makeGrip("sw", "nesw-resize", { left: 0, bottom: 0, width: c, height: c }),
        makeGrip("se", "nwse-resize", { right: 0, bottom: 0, width: c, height: c }),
      );
    }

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
        headerBar.bar,
        dockLayout.uiNode,
        statusBar,
        ...(headerBar.overlay ? [headerBar.overlay] : []),
        ...(commandPalette ? [commandPalette] : []),
        ...(settingsModal ? [settingsModal] : []),
        ...(errorNode ? [errorNode] : []),
        ...resizeGrips,
        ...(tooltipNode ? [tooltipNode] : []),
      ],
    };
    state.tree.setScale(state.uiScale);
    state.tree.setViewport(state.width, state.height);
    state.dirty = false;
  };

  let livePresentationCanvas: Optional<{ readonly width: number; readonly height: number }>;

  // Runs in PostUpdate so it executes identically in Edit Mode and Play Mode.
  const editorSyncSystem = defineSystem({
    id: "icicle.gpuEditor.sync",
    on: PostUpdate,
    params: { w: world() },
    run({ w }) {
      const state = w.resource(GpuEditorStateResource);
      if (!state) return;
      ensureEditorHudCamera(w);
      const now = state.hostNow?.();
      const frameDtMs =
        now !== undefined && state.lastHostNowMs !== undefined
          ? Math.max(0.5, Math.min(100, now - state.lastHostNowMs))
          : 16.67;
      if (now !== undefined) state.lastHostNowMs = now;
      state.frameCount += 1;
      state.lastDtMs = frameDtMs;

      if (state.playMode === "edit" && state.timeline.playing) {
        const dt = frameDtMs / 1000;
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
      const presentedCanvas = livePresentationCanvas;
      const winSize =
        presentedCanvas && presentedCanvas.width > 0 && presentedCanvas.height > 0
          ? { width: presentedCanvas.width, height: presentedCanvas.height }
          : (views?.targets.windows.get(windowId) ?? views?.windows?.get(windowId)?.size);
      if (
        winSize &&
        (winSize.width !== state.physicalWidth || winSize.height !== state.physicalHeight)
      ) {
        state.physicalWidth = winSize.width;
        state.physicalHeight = winSize.height;
        state.width = Math.max(320, Math.round(winSize.width / state.uiScale));
        state.height = Math.max(200, Math.round(winSize.height / state.uiScale));
        state.tree.setScale(state.uiScale);
        state.tree.setViewport(state.width, state.height);
        state.dirty = true;
      }

      pullRenderSettingsFromViews(w, state, windowId);
      syncSceneCameraOverride(w, state, windowId);
      const main3d = views?.views.find((v) => v.window === windowId && v.path.id !== "icicle.ui");
      if (main3d) {
        const vpKey = `${main3d.viewport[0]},${main3d.viewport[1]},${main3d.viewport[2]},${main3d.viewport[3]}:${main3d.renderSize?.[0] ?? 0}`;
        if (vpKey !== state.lastMain3dViewportKey) {
          state.lastMain3dViewportKey = vpKey;
          state.dirty = true;
        }
      }

      // Live hover tooltip dwell + warm-switch tracking, Gizmo active-handle highlight, and RMB+WASD/QE Fly-Cam.
      const ctrl = w.resource(UiRuntime)?.windowSurface(windowId)?.controller;
      if (ctrl) {
        const inputState = ctrl.state;
        // Track hovered / captured 3D Gizmo handle for instantaneous studio gold highlight (suppressed during fly-cam).
        const rawHandle = state.sceneFlyActive
          ? null
          : (inputState.capturedId ?? inputState.hoveredId);
        const nextGizmoHandle = rawHandle?.startsWith("gizmo-") ? rawHandle : null;
        if (nextGizmoHandle !== state.activeGizmoHandle) {
          state.activeGizmoHandle = nextGizmoHandle;
          state.dirty = true;
        }

        // Unity / Unreal RMB + WASD/QE Fly Camera (works smoothly in BOTH Edit Mode and Play Mode!).
        if (state.sceneFlyActive) {
          if (inputState.capturedId !== "vp-camera-surface") {
            state.sceneFlyActive = false;
            state.dirty = true;
          } else if (!state.settingsOpen && getActiveViewportTab(state.dock) === "viewport") {
            const keys = inputState.pressedKeys;
            const fwd = (keys.has("KeyW") ? 1 : 0) - (keys.has("KeyS") ? 1 : 0);
            const right = (keys.has("KeyD") ? 1 : 0) - (keys.has("KeyA") ? 1 : 0);
            const up = (keys.has("KeyE") ? 1 : 0) - (keys.has("KeyQ") ? 1 : 0);
            if (fwd !== 0 || right !== 0 || up !== 0) {
              const boost = keys.has("ShiftLeft") || keys.has("ShiftRight") ? 2.5 : 1.0;
              const dtSec = Math.max(0.004, Math.min(0.1, frameDtMs / 1000));
              const step = 6.5 * state.sceneCamera.speed * boost * dtSec;
              const cam = state.sceneCamera;
              const vFwd = rotateVecByQuat(cam.rotation, [0, 0, -1]);
              const vRight = rotateVecByQuat(cam.rotation, [1, 0, 0]);
              cam.position = [
                cam.position[0] + (vFwd[0] * fwd + vRight[0] * right) * step,
                cam.position[1] + (vFwd[1] * fwd + vRight[1] * right + up) * step,
                cam.position[2] + (vFwd[2] * fwd + vRight[2] * right) * step,
              ];
              cam.initialized = true;
              syncSceneCameraOverride(w, state, windowId);
              state.dirty = true;
            }
          }
        }

        const tipId =
          inputState.activeId === null && inputState.capturedId === null
            ? inputState.tooltipId
            : null;
        if (tipId === null) {
          if (state.hoverTooltipId !== null || state.activeTooltip !== null) {
            state.hoverTooltipId = null;
            state.hoverElapsedMs = 0;
            state.activeTooltip = null;
            state.dirty = true;
          }
        } else {
          const delayMs = state.tooltipDelayMs;
          if (tipId !== state.hoverTooltipId) {
            state.hoverTooltipId = tipId;
            state.hoverElapsedMs = state.activeTooltip !== null ? delayMs : 0;
          } else {
            state.hoverElapsedMs = Math.min(delayMs, state.hoverElapsedMs + frameDtMs);
          }
          if (state.hoverElapsedMs >= delayMs) {
            const nextTip = state.tree.findLayout(tipId)?.node.tooltip ?? null;
            const prev = state.activeTooltip;
            const changed =
              prev === null ||
              prev.nodeId !== tipId ||
              (nextTip !== null &&
                (prev.tooltip.title !== nextTip.title ||
                  prev.tooltip.description !== nextTip.description)) ||
              Math.abs(prev.x - inputState.pointerX) > 12 ||
              Math.abs(prev.y - inputState.pointerY) > 12;
            if (nextTip && changed) {
              state.activeTooltip = {
                nodeId: tipId,
                tooltip: nextTip,
                x: inputState.pointerX,
                y: inputState.pointerY,
              };
              state.dirty = true;
            } else if (!nextTip) {
              state.hoverTooltipId = null;
              state.hoverElapsedMs = 0;
              if (prev !== null) {
                state.activeTooltip = null;
                state.dirty = true;
              }
            }
          }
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
    start({ world: w, host }) {
      const views = w.resource(RenderViews);
      livePresentationCanvas = host.presentationTargets?.get(windowId)?.canvas;
      const winSize =
        livePresentationCanvas &&
        livePresentationCanvas.width > 0 &&
        livePresentationCanvas.height > 0
          ? { width: livePresentationCanvas.width, height: livePresentationCanvas.height }
          : (views?.windows?.get(windowId)?.size ?? views?.targets.windows.get(windowId));
      const physicalWidth = winSize?.width ?? 1280;
      const physicalHeight = winSize?.height ?? 720;
      const uiScale =
        Math.round(Math.max(0.75, Math.min(1.75, options.uiScale ?? 1.0)) * 100) / 100;
      const width = Math.max(320, Math.round(physicalWidth / uiScale));
      const height = Math.max(200, Math.round(physicalHeight / uiScale));
      const hostNow = host.now?.bind(host);

      const state: GpuEditorState = options.sharedState ?? {
        dock: createDefaultEditorDock(),
        tokens: initialEditorTokens(options),
        playMode: "edit",
        stepOnceRequested: false,
        pendingPlayTransition: null,
        assetFolder: "all",
        openPopover: null,
        settingsOpen: false,
        settingsCategory: "appearance",
        settingsScrollY: 0,
        tooltipDelayMs,
        uiScale,
        physicalWidth,
        physicalHeight,
        zenMode: false,
        showGizmos: true,
        showFps: true,
        focusGameOnPlay: false,
        sceneCamera: {
          position: [0, 3.2, 5.5],
          rotation: [-0.12, 0, 0, 0.992774],
          fovY: 0.85,
          near: 0.1,
          far: 200,
          speed: 1.0,
          initialized: false,
        },
        commandPaletteOpen: false,
        entityTypeFilter: "all",
        openMenuId: null,
        selectedEntity: null,
        hierarchyFilter: "",
        sceneTool: "translate",
        gizmoMode: "translate",
        undo: new EditorUndoStack(),
        timeline: createTimelineState(5.0),
        vfxGraph: createDefaultVfxGraph(),
        material: createDefaultMaterialState(),
        hierarchyScrollY: 0,
        inspectorScrollY: 0,
        transformExpanded: true,
        rendererExpanded: true,
        cameraExpanded: true,
        viewMode: "lit",
        upscaleBackend: "none",
        upscaleQuality: "quality",
        upscaleSharpness: 0.25,
        lastExternalUpscaleKey: "none",
        errorBanner: undefined,
        hoverTooltipId: null,
        hoverElapsedMs: 0,
        activeTooltip: null,
        activeGizmoHandle: null,
        sceneFlyActive: false,
        vpPointerDownPos: null,
        vpDragged: false,
        logs: ["Ready"],
        viewportRect: { x: 0, y: 0, width, height },
        lastSyncedCamViewport: "",
        lastSceneOverrideKey: "",
        lastMain3dViewportKey: "",
        lastHostNowMs: hostNow?.(),
        lastTitlebarClickMs: null,
        hostNow,
        windowControls: host.windowControls,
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
      state.hostNow = hostNow;
      state.windowControls = host.windowControls;
      if (
        winSize &&
        (winSize.width !== state.physicalWidth || winSize.height !== state.physicalHeight)
      ) {
        state.physicalWidth = winSize.width;
        state.physicalHeight = winSize.height;
        state.width = Math.max(320, Math.round(winSize.width / state.uiScale));
        state.height = Math.max(200, Math.round(winSize.height / state.uiScale));
        state.tree.setScale(state.uiScale);
        state.tree.setViewport(state.width, state.height);
      }
      w.insertResource(GpuEditorStateResource, state);
      worldRebuildHooks.set(w, () => {
        rebuildEditorUi(w, state);
        const atlas = w.resource(UiRuntime)?.atlas;
        state.tree.layout(
          atlas
            ? (text, fontSize, family, weight) =>
                atlas.measureText(text, fontSize, family, weight, state.tree.scale)
            : undefined,
        );
      });

      // Spawn the native-resolution GPU UI HUD overlay camera for the editor workbench.
      ensureEditorHudCamera(w);

      const frameSelected = () => {
        if (
          state.settingsOpen ||
          state.sceneFlyActive ||
          getActiveViewportTab(state.dock) !== "viewport"
        ) {
          return;
        }
        if (state.selectedEntity === null || !w.alive(state.selectedEntity)) return;
        const worldMat = worldMatrixOfEntity(w, state.selectedEntity);
        if (!worldMat) return;
        const p: readonly [number, number, number] = [
          worldMat[3] ?? 0,
          worldMat[7] ?? 0,
          worldMat[11] ?? 0,
        ];
        const eye: [number, number, number] = [p[0] + 4.5, p[1] + 3.2, p[2] + 6.5];
        state.sceneCamera.position = eye;
        state.sceneCamera.rotation = lookAtQuat(eye, p);
        state.sceneCamera.initialized = true;
        syncSceneCameraOverride(w, state, windowId);
        state.dirty = true;
      };

      const ui = w.resource(UiRuntime);
      if (ui) {
        const surface = ui.setWindowUi(windowId, state.tree);
        const ctrl = surface.controller;
        ctrl?.registerShortcut("Q", () => {
          if (state.settingsOpen || state.sceneFlyActive) return;
          state.sceneTool = "view";
          state.dirty = true;
        });
        ctrl?.registerShortcut("W", () => {
          if (state.settingsOpen || state.sceneFlyActive) return;
          state.sceneTool = "translate";
          state.gizmoMode = "translate";
          state.dirty = true;
        });
        ctrl?.registerShortcut("E", () => {
          if (state.settingsOpen || state.sceneFlyActive) return;
          state.sceneTool = "rotate";
          state.gizmoMode = "rotate";
          state.dirty = true;
        });
        ctrl?.registerShortcut("R", () => {
          if (state.settingsOpen || state.sceneFlyActive) return;
          state.sceneTool = "scale";
          state.gizmoMode = "scale";
          state.dirty = true;
        });
        ctrl?.registerShortcut("F", frameSelected);
        ctrl?.registerShortcut("Ctrl+N", () => {
          if (state.settingsOpen) return;
          spawnNewEntity(w, state);
        });
        ctrl?.registerShortcut("Ctrl+Z", () => {
          if (state.settingsOpen || state.playMode !== "edit") return;
          state.undo.undo();
          state.dirty = true;
        });
        ctrl?.registerShortcut("Ctrl+Y", () => {
          if (state.settingsOpen || state.playMode !== "edit") return;
          state.undo.redo();
          state.dirty = true;
        });
        ctrl?.registerShortcut("Ctrl+Shift+Z", () => {
          if (state.settingsOpen || state.playMode !== "edit") return;
          state.undo.redo();
          state.dirty = true;
        });
        ctrl?.registerShortcut("Ctrl+=", () => setUiScale(state, state.uiScale + 0.1));
        ctrl?.registerShortcut("Ctrl++", () => setUiScale(state, state.uiScale + 0.1));
        ctrl?.registerShortcut("Ctrl+-", () => setUiScale(state, state.uiScale - 0.1));
        ctrl?.registerShortcut("Ctrl+0", () => setUiScale(state, 1.0));
        ctrl?.registerShortcut("Ctrl+K", () => {
          state.openPopover = null;
          state.openMenuId = null;
          state.settingsOpen = false;
          state.commandPaletteOpen = !state.commandPaletteOpen;
          state.dirty = true;
        });
        ctrl?.registerShortcut("Ctrl+,", () => {
          if (ctrl.state.focusedId !== null) {
            ctrl.dispatchEvent(state.tree, { kind: "focus", window: windowId, focused: false });
          }
          state.openPopover = null;
          state.openMenuId = null;
          state.commandPaletteOpen = false;
          state.settingsOpen = !state.settingsOpen;
          state.dirty = true;
        });
        ctrl?.registerShortcut("F11", () => {
          if (state.settingsOpen) return;
          state.openPopover = null;
          state.zenMode = !state.zenMode;
          state.dirty = true;
        });
        ctrl?.registerShortcut("Ctrl+Shift+H", () => {
          const focused =
            ctrl.state.focusedId !== null ? state.tree.findNode(ctrl.state.focusedId) : undefined;
          if (state.settingsOpen || focused?.kind === "input") return;
          state.showFps = !state.showFps;
          state.dirty = true;
        });
        ctrl?.registerShortcut("F5", () => togglePlayMode(state));
        ctrl?.registerShortcut("Escape", () => {
          if (state.settingsOpen) {
            state.settingsOpen = false;
            state.dirty = true;
          } else if (state.commandPaletteOpen) {
            state.commandPaletteOpen = false;
            state.dirty = true;
          } else if (state.openMenuId !== null) {
            state.openMenuId = null;
            state.dirty = true;
          } else if (state.openPopover !== null) {
            state.openPopover = null;
            state.dirty = true;
          }
        });
        ctrl?.registerShortcut("Delete", () => {
          if (state.settingsOpen) return;
          deleteSelectedEntity(w, state);
        });
      }

      rebuildEditorUi(w, state);
    },
  });
}
