import {
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entity,
  type Nullable,
  type ObjectResource,
  type Optional,
  type Plugin,
  PostUpdate,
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
import { type UiColor, type UiNode, UiTree, type UiVectorStroke } from "./ui-tree.ts";
import {
  buildCheckbox,
  buildCollapsibleSection,
  buildDragNumber,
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

export type EditorPlayMode = "edit" | "playing" | "paused";
export type EditorSceneTool = "view" | GizmoMode;
export type EditorDrawerTab = "assets" | "timeline" | "vfx-graph" | "profiler" | "console";
export type EditorRightTab = "inspector" | "material";
export type EditorEntityTypeFilter = "all" | "camera" | "mesh";
export type EditorAssetFolder = "all" | "scenes" | "models" | "materials" | "vfx";

interface TransformSnapshot {
  readonly translation: [number, number, number];
  readonly rotation: [number, number, number, number];
  readonly scale: [number, number, number];
}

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
  playMode: EditorPlayMode;
  stepOnceRequested: boolean;
  editSnapshot: Map<Entity, TransformSnapshot>;
  assetFolder: EditorAssetFolder;
  openPopover: Nullable<"upscale" | "scale" | "add-component">;
  uiScale: number;
  physicalWidth: number;
  physicalHeight: number;
  zenMode: boolean;
  showGizmos: boolean;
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
  errorBanner: Optional<string>;
  logs: string[];
  frameHistoryMs: number[];
  viewportRect: LayoutRect;
  lastSyncedCamViewport: string;
  lastMain3dViewportKey: string;
  lastHostNowMs: Optional<number>;
  hostNow?: Optional<() => number>;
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
 * Simulation tick gate for desktop Hosts running the GPU Editor:
 * - In Edit Mode (`playMode === "edit"`) or Paused Mode, returns `false` so the Host calls
 *   `app.redraw()` (keeping input, UI, Gizmos, Scene Camera navigation, and rendering live while
 *   completely freezing game simulation & camera scripts).
 * - In Play Mode (`playMode === "playing"`) or on a single-frame Step request, returns `true`.
 */
export function consumeEditorSimulationTick(w: World): boolean {
  const state = w.resource(GpuEditorStateResource);
  if (!state) return true;
  if (state.playMode === "playing") return true;
  if (state.stepOnceRequested) {
    state.stepOnceRequested = false;
    return true;
  }
  return false;
}

/**
 * Unity 6 Default Dock Layout:
 * - Left/Center (77%) split vertically: Top (70% = Hierarchy 22% | Scene/Game 78%) / Bottom (30%)
 * - Right (23%, full height): Inspector | Material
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
      ratio: 0.7,
      first: {
        kind: "split",
        id: "top-h",
        direction: "horizontal",
        ratio: 0.22,
        first: {
          kind: "tabs",
          id: "hierarchy-group",
          tabs: [{ id: "hierarchy", title: "层级", icon: "layers" }],
          activeTabId: "hierarchy",
        },
        second: {
          kind: "tabs",
          id: "viewport-group",
          transparentBody: true,
          tabs: [
            { id: "viewport", title: "场景", icon: "mesh" },
            { id: "game", title: "游戏", icon: "play" },
          ],
          activeTabId: "viewport",
        },
      },
      second: {
        kind: "tabs",
        id: "bottom-group",
        tabs: [
          { id: "assets", title: "项目", icon: "folder" },
          { id: "console", title: "控制台", icon: "terminal" },
          { id: "timeline", title: "动画", icon: "timeline" },
          { id: "vfx-graph", title: "特效", icon: "nodes" },
          { id: "profiler", title: "性能", icon: "activity" },
        ],
        activeTabId: "assets",
      },
    },
    second: {
      kind: "tabs",
      id: "inspector-group",
      tabs: [
        { id: "inspector", title: "检视器", icon: "sliders" },
        { id: "material", title: "材质", icon: "brand" },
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
  theme: UiTheme,
  filterText: string,
  typeFilter: EditorEntityTypeFilter,
): readonly TreeItemSpec[] {
  const items: TreeItemSpec[] = [];
  const needle = filterText.trim().toLowerCase();
  const visit = (entity: Entity, depth: number) => {
    const cam = w.get(entity, Camera);
    // Exclude internal editor HUD overlay camera from the user's Scene Hierarchy.
    if (cam && cam.path === "icicle.ui") return;
    const isCam = cam !== undefined;
    const isMesh = w.get(entity, MeshRenderer) !== undefined;
    const matchesType =
      typeFilter === "all" ||
      (typeFilter === "camera" && isCam) ||
      (typeFilter === "mesh" && isMesh);
    const icon: EditorIconName = isCam ? "camera" : isMesh ? "mesh" : "node";
    const iconColor = isCam ? theme.entityCam : isMesh ? theme.entityMesh : theme.entityNode;
    const label = isCam ? `Camera #${entity}` : isMesh ? `Mesh #${entity}` : `Object #${entity}`;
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

function snapshotTransforms(w: World): Map<Entity, TransformSnapshot> {
  const map = new Map<Entity, TransformSnapshot>();
  const visit = (e: Entity) => {
    const tx = w.get(e, Transform);
    if (tx) {
      map.set(e, {
        translation: [tx.translation[0], tx.translation[1], tx.translation[2]],
        rotation: [tx.rotation[0], tx.rotation[1], tx.rotation[2], tx.rotation[3]],
        scale: [tx.scale[0], tx.scale[1], tx.scale[2]],
      });
    }
    for (const child of w.children(e)) visit(child);
  };
  for (const root of w.roots()) visit(root);
  return map;
}

function restoreTransforms(w: World, snap: Map<Entity, TransformSnapshot>): void {
  for (const [e, tx] of snap) {
    if (!w.alive(e)) continue;
    w.insert(e, Transform, {
      translation: [...tx.translation],
      rotation: [...tx.rotation],
      scale: [...tx.scale],
    });
  }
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

/** Builds Unity's iconic live 3D Orientation Axis Compass reflecting `main3d.transform`. */
function buildSceneAxisCompass(view: CameraView, theme: UiTheme): UiNode {
  const m = view.transform;
  // View-from-world basis columns (rows of R^T): world X, Y, Z projected into camera view space.
  const axes: readonly {
    readonly id: string;
    readonly label: string;
    readonly col: readonly [number, number, number];
    readonly color: UiColor;
  }[] = [
    { id: "x", label: "X", col: [m[0] ?? 1, m[1] ?? 0, m[2] ?? 0], color: theme.axisX },
    { id: "y", label: "Y", col: [m[4] ?? 0, m[5] ?? 1, m[6] ?? 0], color: theme.axisY },
    { id: "z", label: "Z", col: [m[8] ?? 0, m[9] ?? 0, m[10] ?? 1], color: theme.axisZ },
  ];
  const sorted = [...axes].sort((a, b) => a.col[2] - b.col[2]);
  const cx = 28;
  const cy = 26;
  const arm = 18;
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
      width: 2.0,
      color: a.color,
    });
    tipNodes.push({
      id: `vp-compass-tip-${a.id}`,
      kind: "box",
      style: {
        position: "absolute",
        left: Math.round(tx - 6),
        top: Math.round(ty - 6),
        width: 12,
        height: 12,
        borderRadius: 6,
        backgroundColor: a.color,
        alignItems: "center",
        justifyContent: "center",
      },
      children: [
        {
          id: `vp-compass-lbl-${a.id}`,
          kind: "text",
          text: a.label,
          style: { fontSize: 8, fontWeight: "bold", color: [0.06, 0.06, 0.06, 1] },
        },
      ],
    });
  }

  return {
    id: "vp-axis-compass",
    kind: "box",
    style: {
      position: "absolute",
      right: 12,
      top: 44,
      width: 56,
      height: 62,
      zIndex: 75,
    },
    vectorPaths: strokes,
    children: [
      {
        id: "vp-compass-center",
        kind: "box",
        style: {
          position: "absolute",
          left: cx - 3,
          top: cy - 3,
          width: 6,
          height: 6,
          borderRadius: 3,
          backgroundColor: theme.textSecondary,
        },
      },
      ...tipNodes,
      {
        id: "vp-compass-mode",
        kind: "text",
        text: "Persp",
        style: {
          position: "absolute",
          left: 0,
          bottom: 0,
          width: 56,
          fontSize: 9,
          fontFamily: "mono",
          textAlign: "center",
          color: [0.88, 0.9, 0.95, 0.9],
        },
      },
    ],
  };
}

/**
 * Unity 6-styled self-hosted GPU Editor workbench built on `@icicle-engine/ui`:
 * - Launches in real Edit Mode (game simulation & camera scripts frozen until Play is pressed;
 *   Play/Pause/Step control simulation live and Stop restores the pre-Play Edit Mode world)
 * - Interactive Unity Scene View camera navigation (orbit, pan, dolly zoom, `F` to frame)
 * - Clean border-disciplined Unity 6 4-pane dock layout with crisp vector tab icons, floating
 *   Scene Overlays (Q/W/E/R tool capsule, Shading/Gizmo pill, live 3D Orientation Axis Compass),
 *   dynamic ECS Component Inspector (`Transform` with Euler degrees, `Mesh Renderer`, `Camera`,
 *   docked 3D Material Sphere preview), borderless Project tile browser, and clean Popovers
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

  const logMsg = (state: GpuEditorState, msg: string): void => {
    state.logs.push(msg);
    if (state.logs.length > 60) state.logs.shift();
    state.dirty = true;
  };

  const togglePlayMode = (w: World, state: GpuEditorState): void => {
    if (state.playMode === "edit") {
      state.editSnapshot = snapshotTransforms(w);
      state.playMode = "playing";
      logMsg(state, "[Play] 进入运行模式");
    } else {
      if (state.editSnapshot.size > 0) {
        restoreTransforms(w, state.editSnapshot);
        state.editSnapshot.clear();
      }
      state.playMode = "edit";
      logMsg(state, "[Edit] 已停止运行并恢复场景");
    }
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
    let spawned: Optional<Entity>;
    state.undo.push({
      label: "新建对象",
      execute: () => {
        spawned = options.onSpawnEntity
          ? options.onSpawnEntity(w)
          : w.spawn([Transform, { translation: [0, 0.5, 0], scale: [1, 1, 1] }]);
        state.selectedEntity = spawned;
        logMsg(state, `[Scene] 创建对象 #${spawned}`);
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
      logMsg(state, `[Scene] 删除对象 #${target}`);
    }
    state.selectedEntity = null;
    state.dirty = true;
  };

  const rebuildEditorUi = (w: World, state: GpuEditorState): void => {
    const theme = state.theme;
    const views = w.resource(RenderViews);
    const menuBarH = 24;
    const toolbarH = 34;
    const statusBarH = 20;
    const topChromeH = menuBarH + toolbarH;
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
        state.editSnapshot = snapshotTransforms(w);
        state.playMode = "paused";
      } else if (state.playMode === "playing") {
        state.playMode = "paused";
      }
      state.stepOnceRequested = true;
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
      const prevCopy: TransformSnapshot = {
        translation: [...prev.translation] as [number, number, number],
        rotation: [...prev.rotation] as [number, number, number, number],
        scale: [...prev.scale] as [number, number, number],
      };
      const nextCopy: TransformSnapshot = {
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

    const entityItems = collectEntityTreeItems(
      w,
      theme,
      state.hierarchyFilter,
      state.entityTypeFilter,
    );
    const totalEntities = entityItems.length;
    const fps = state.lastDtMs > 0.1 ? Math.round(1000 / state.lastDtMs) : 60;
    const uiScalePct = Math.round(state.uiScale * 100);
    const main3d = views?.views.find((v) => v.window === windowId && v.path.id !== "icicle.ui");

    const upscalerChoices: readonly {
      readonly id: "none" | "wgsl-fsr1" | "wgsl-fsr" | "fsr3" | "xess";
      readonly title: string;
      readonly shortLabel: string;
      readonly tag: string;
    }[] = [
      { id: "none", title: "原生", shortLabel: "原生", tag: "100%" },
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
        ? "原生"
        : `${activeUpscalerMeta.shortLabel} · ${activeQualityMeta.label}`;

    // ─── 1. Clean Unity Top Menu Bar (24px) ───
    const menus: readonly MenuSpec[] = [
      {
        id: "file",
        label: "文件",
        items: [
          {
            id: "new-entity",
            label: "新建对象",
            shortcut: "Ctrl+N",
            onSelect: () => spawnNewEntity(w, state),
          },
          { id: "sep-f1", label: "", separator: true },
          {
            id: "reset-layout",
            label: "恢复默认布局",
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
            label: "删除",
            shortcut: "Del",
            disabled: state.selectedEntity === null,
            onSelect: () => deleteSelectedEntity(w, state),
          },
        ],
      },
      {
        id: "gameobject",
        label: "对象",
        items: [
          { id: "go-empty", label: "新建空对象", onSelect: () => spawnNewEntity(w, state) },
          {
            id: "go-reset",
            label: "重置变换",
            disabled: state.selectedEntity === null,
            onSelect: () => {
              if (state.selectedEntity !== null) {
                mutateTransformUndoable(
                  state.selectedEntity,
                  "重置变换",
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
        label: "窗口",
        items: [
          { id: "win-assets", label: "项目", onSelect: () => activateBottomTab("assets") },
          { id: "win-console", label: "控制台", onSelect: () => activateBottomTab("console") },
          { id: "win-anim", label: "动画", onSelect: () => activateBottomTab("timeline") },
          { id: "win-vfx", label: "特效", onSelect: () => activateBottomTab("vfx-graph") },
          { id: "win-prof", label: "性能", onSelect: () => activateBottomTab("profiler") },
          { id: "sep-w1", label: "", separator: true },
          { id: "win-mat", label: "材质", onSelect: () => activateRightTab("material") },
          {
            id: "win-zen",
            label: state.zenMode ? "恢复布局" : "最大化场景",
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
            label: "深色主题",
            checked: theme.name === "icicle-dark",
            onSelect: () => {
              state.theme = darkEditorTheme;
              state.dirty = true;
            },
          },
          {
            id: "theme-light",
            label: "浅色主题",
            checked: theme.name === "icicle-light",
            onSelect: () => {
              state.theme = lightEditorTheme;
              state.dirty = true;
            },
          },
          { id: "sep-t1", label: "", separator: true },
          {
            id: "zoom-100",
            label: "缩放 100%",
            shortcut: "Ctrl+0",
            onSelect: () => setUiScale(state, 1),
          },
          { id: "zoom-125", label: "缩放 125%", onSelect: () => setUiScale(state, 1.25) },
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
        style: { flexDirection: "row", alignItems: "center", gap: 5, padding: [0, 8, 0, 2] },
        children: [
          buildIcon("editor-brand-ic", "brand", theme.accent, 12),
          {
            id: "editor-brand-lbl",
            kind: "text",
            text: "Icicle",
            style: {
              fontSize: theme.fontSizeSm - 0.5,
              fontWeight: "bold",
              color: theme.textPrimary,
            },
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
            gap: 5,
            flexDirection: "row",
            alignItems: "center",
            borderRadius: 3,
            backgroundColor: theme.bgHeader,
            hoverBackgroundColor: theme.bgHover,
          },
          children: [
            buildIcon("editor-ic-cmd", "search", theme.textMuted, 10),
            {
              id: "editor-lbl-cmd",
              kind: "text",
              text: "Ctrl+K",
              style: { fontSize: theme.fontSizeXs, fontFamily: "mono", color: theme.textMuted },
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

    // ─── 2. Unity 6 Main Toolbar (34px): Undo/Redo | Centered Play/Pause/Step | Render/Scale/Theme ───
    const inPlaySession = state.playMode !== "edit";
    const mainToolbar: UiNode = {
      id: "editor-topbar",
      kind: "box",
      style: {
        position: "relative",
        width: "100%",
        height: toolbarH,
        padding: [0, 10],
        flexDirection: "row",
        alignItems: "center",
        justifyContent: "space-between",
        backgroundColor: theme.bgHeader,
      },
      children: [
        // Subtle 2px bottom accent when Play Mode is active (classic Unity visual cue)
        {
          id: "tb-bottom-line",
          kind: "box",
          style: {
            position: "absolute",
            left: 0,
            bottom: 0,
            width: "100%",
            height: inPlaySession ? 2 : 1,
            backgroundColor: inPlaySession ? theme.accent : theme.bgCanvas,
          },
        },
        // Left: Undo / Redo + Edit/Play indicator pill
        {
          id: "tb-left",
          kind: "box",
          style: { flexDirection: "row", alignItems: "center", gap: 4 },
          children: [
            {
              id: "editor-btn-undo",
              kind: "button",
              disabled: !state.undo.canUndo,
              style: {
                width: 26,
                height: 24,
                alignItems: "center",
                justifyContent: "center",
                borderRadius: 3,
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
                height: 24,
                alignItems: "center",
                justifyContent: "center",
                borderRadius: 3,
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
          ],
        },
        // Dead-Center: Iconic Unity 6 Segmented Play / Pause / Step Cluster
        {
          id: "tb-center-transport",
          kind: "box",
          style: {
            flexDirection: "row",
            alignItems: "center",
            gap: 1,
            padding: 1,
            borderRadius: 4,
            backgroundColor: theme.bgCanvas,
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
                borderRadius: 3,
                backgroundColor: inPlaySession ? theme.bgSelected : theme.bgSurface,
                hoverBackgroundColor: inPlaySession ? theme.accent : theme.bgHover,
              },
              children: [
                buildIcon(
                  "editor-ic-play",
                  "play",
                  inPlaySession ? [1, 1, 1, 1] : theme.textPrimary,
                  11,
                ),
              ],
              onClick: () => togglePlayMode(w, state),
            },
            {
              id: "editor-btn-pause",
              kind: "button",
              style: {
                width: 30,
                height: 22,
                alignItems: "center",
                justifyContent: "center",
                borderRadius: 3,
                backgroundColor: state.playMode === "paused" ? theme.bgSelected : theme.bgSurface,
                hoverBackgroundColor: state.playMode === "paused" ? theme.accent : theme.bgHover,
              },
              children: [
                buildIcon(
                  "editor-ic-pause",
                  "pause",
                  state.playMode === "paused" ? [1, 1, 1, 1] : theme.textSecondary,
                  11,
                ),
              ],
              onClick: togglePauseMode,
            },
            {
              id: "editor-btn-step",
              kind: "button",
              style: {
                width: 30,
                height: 22,
                alignItems: "center",
                justifyContent: "center",
                borderRadius: 3,
                backgroundColor: theme.bgSurface,
                hoverBackgroundColor: theme.bgHover,
              },
              children: [buildIcon("editor-ic-step", "stepForward", theme.textSecondary, 11)],
              onClick: requestSingleStep,
            },
          ],
        },
        // Right: Quiet Upscaler Dropdown | UI Scale Dropdown | Maximize | Theme
        {
          id: "tb-right",
          kind: "box",
          style: { flexDirection: "row", alignItems: "center", gap: 4 },
          children: [
            {
              id: "editor-btn-upscale-menu",
              kind: "button",
              style: {
                height: 24,
                padding: [0, 8],
                gap: 4,
                flexDirection: "row",
                alignItems: "center",
                borderRadius: 3,
                backgroundColor:
                  state.openPopover === "upscale" || state.upscaleBackend !== "none"
                    ? theme.bgSelected
                    : theme.bgSurface,
                hoverBackgroundColor:
                  state.openPopover === "upscale" || state.upscaleBackend !== "none"
                    ? theme.accent
                    : theme.bgHover,
              },
              children: [
                {
                  id: "editor-lbl-upscale-menu",
                  kind: "text",
                  text: upscaleTriggerText,
                  style: {
                    fontSize: theme.fontSizeXs + 1,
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
                borderRadius: 3,
                backgroundColor:
                  state.openPopover === "scale" || uiScalePct !== 100
                    ? theme.bgSelected
                    : theme.bgSurface,
                hoverBackgroundColor:
                  state.openPopover === "scale" || uiScalePct !== 100
                    ? theme.accent
                    : theme.bgHover,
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
                borderRadius: 3,
                backgroundColor: state.zenMode ? theme.bgSelected : theme.bgSurface,
                hoverBackgroundColor: state.zenMode ? theme.accent : theme.bgHover,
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
                borderRadius: 3,
                backgroundColor: theme.bgSurface,
                hoverBackgroundColor: theme.bgHover,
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
      // ── 3a. Hierarchy ──
      if (tabId === "hierarchy") {
        const subBarH = 28;
        const filterH = 22;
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
              backgroundColor: theme.bgSubtle,
              flexShrink: 0,
            },
            children: [
              {
                id: "hier-btn-spawn",
                kind: "button",
                style: {
                  width: 20,
                  height: 20,
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: 3,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: theme.bgHover,
                  flexShrink: 0,
                },
                children: [buildIcon("hier-ic-plus", "plus", theme.textSecondary, 11)],
                onClick: () => spawnNewEntity(w, state),
              },
              {
                id: "hier-search-wrap",
                kind: "box",
                style: {
                  flexGrow: 1,
                  height: 20,
                  padding: [0, 7],
                  gap: 5,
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
                    placeholder: "搜索",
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
              position: "relative",
              width: rect.width,
              height: filterH,
              padding: [0, 6],
              gap: 2,
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
              backgroundColor: theme.bgSubtle,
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
              {
                id: "hier-sep-line",
                kind: "box",
                style: {
                  position: "absolute",
                  left: 0,
                  bottom: 0,
                  width: "100%",
                  height: 1,
                  backgroundColor: theme.border,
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
            theme,
          }),
        ];
      }

      // ── 3b. Scene / Game Viewport with Unity 6 Floating Overlays + Scene Camera Nav + Axis Compass ──
      if (tabId === "viewport" || tabId === "game") {
        const sceneNodes: UiNode[] = [];

        // Interactive Scene Camera orbit / pan / dolly-zoom layer (active in Edit Mode)
        if (tabId === "viewport" && main3d) {
          const camEntity = main3d.camera;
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
              cursor: state.sceneTool === "view" ? "grab" : "default",
              zIndex: 10,
            },
            onDrag: (ev) => {
              if (state.playMode === "playing") return;
              const tx = w.get(camEntity, Transform);
              if (!tx) return;
              const isPan = ev.button === 1 || (ev.modifiers & 1) !== 0;
              const isOrbit =
                ev.button === 2 || (ev.modifiers & 4) !== 0 || state.sceneTool === "view";
              if (isPan) {
                const right = rotateVecByQuat(tx.rotation, [1, 0, 0]);
                const up = rotateVecByQuat(tx.rotation, [0, 1, 0]);
                const speed = 0.03;
                w.insert(camEntity, Transform, {
                  ...tx,
                  translation: [
                    tx.translation[0] - right[0] * ev.dx * speed + up[0] * ev.dy * speed,
                    tx.translation[1] - right[1] * ev.dx * speed + up[1] * ev.dy * speed,
                    tx.translation[2] - right[2] * ev.dx * speed + up[2] * ev.dy * speed,
                  ],
                });
                state.dirty = true;
              } else if (isOrbit) {
                const yaw = -ev.dx * 0.0055;
                const pitch = -ev.dy * 0.0045;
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
                const nextRot = mulQuat(mulQuat(qYaw, tx.rotation), qPitch);
                w.insert(camEntity, Transform, { ...tx, rotation: nextRot });
                state.dirty = true;
              }
            },
            onWheel: (ev) => {
              if (state.playMode === "playing") return;
              const tx = w.get(camEntity, Transform);
              if (!tx) return;
              const forward = rotateVecByQuat(tx.rotation, [0, 0, -1]);
              const step = ev.dy * 0.85;
              w.insert(camEntity, Transform, {
                ...tx,
                translation: [
                  tx.translation[0] + forward[0] * step,
                  tx.translation[1] + forward[1] * step,
                  tx.translation[2] + forward[2] * step,
                ],
              });
              state.dirty = true;
            },
          });
        }

        // 3D Transform Gizmo (visible in Scene tab when Gizmos enabled & entity selected)
        if (
          tabId === "viewport" &&
          state.showGizmos &&
          main3d &&
          state.selectedEntity !== null &&
          w.alive(state.selectedEntity)
        ) {
          const selEntity = state.selectedEntity;
          const selTx = w.get(selEntity, Transform);
          if (selTx) {
            sceneNodes.push(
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

        // Unity 6 Floating Scene Overlays (compact & unobtrusive)
        if (tabId === "viewport") {
          const overlayBg: UiColor =
            theme.name === "icicle-dark" ? [0.155, 0.155, 0.155, 0.9] : [0.85, 0.85, 0.85, 0.92];
          const toolButtons: readonly {
            readonly id: EditorSceneTool;
            readonly icon: EditorIconName;
          }[] = [
            { id: "view", icon: "hand" },
            { id: "translate", icon: "move" },
            { id: "rotate", icon: "rotate" },
            { id: "scale", icon: "scale" },
          ];
          // Left Vertical Unity 6 Tools Overlay
          sceneNodes.push({
            id: "vp-tools-overlay",
            kind: "box",
            style: {
              position: "absolute",
              left: 10,
              top: 10,
              width: 30,
              padding: 3,
              gap: 2,
              flexDirection: "column",
              alignItems: "center",
              borderRadius: 5,
              backgroundColor: overlayBg,
              borderColor: theme.border,
              borderWidth: 1,
              shadowBlur: 10,
              shadowOffsetY: 3,
              shadowColor: theme.shadowColor,
              zIndex: 80,
            },
            children: toolButtons.map((t): UiNode => {
              const active = state.sceneTool === t.id;
              return {
                id: `editor-gizmo-${t.id}`,
                kind: "button",
                style: {
                  width: 24,
                  height: 24,
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: 3,
                  backgroundColor: active ? theme.bgSelected : [0, 0, 0, 0],
                  hoverBackgroundColor: active ? theme.accent : theme.bgHover,
                },
                children: [
                  buildIcon(
                    `editor-gizmo-ic-${t.id}`,
                    t.icon,
                    active ? [1, 1, 1, 1] : theme.textSecondary,
                    12,
                  ),
                ],
                onClick: () => {
                  state.sceneTool = t.id;
                  if (t.id !== "view") state.gizmoMode = t.id;
                  state.dirty = true;
                },
              };
            }),
          });

          // Top-Right Compact Scene View Overlay Pill
          sceneNodes.push({
            id: "vp-scene-toolbar",
            kind: "box",
            style: {
              position: "absolute",
              right: 10,
              top: 10,
              height: 26,
              padding: [0, 6],
              gap: 6,
              flexDirection: "row",
              alignItems: "center",
              borderRadius: 5,
              backgroundColor: overlayBg,
              borderColor: theme.border,
              borderWidth: 1,
              shadowBlur: 10,
              shadowOffsetY: 3,
              shadowColor: theme.shadowColor,
              zIndex: 80,
            },
            children: [
              {
                id: "vp-viewmode-btn",
                kind: "button",
                text: `${state.viewMode.toUpperCase()} ▾`,
                style: {
                  height: 18,
                  padding: [0, 6],
                  borderRadius: 3,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: theme.bgHover,
                  color: theme.textPrimary,
                  fontSize: theme.fontSizeXs,
                  fontFamily: "mono",
                },
                onClick: () => {
                  const idx = editorViewModes.indexOf(state.viewMode);
                  state.viewMode =
                    editorViewModes[(idx + 1) % Math.min(4, editorViewModes.length)] ?? "lit";
                  views?.setMode(windowId, state.viewMode, main3d?.camera);
                  state.dirty = true;
                },
              },
              {
                id: "vp-sep-1",
                kind: "box",
                style: { width: 1, height: 12, backgroundColor: theme.border },
              },
              {
                id: "vp-btn-gizmos",
                kind: "button",
                style: {
                  width: 20,
                  height: 18,
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: 3,
                  backgroundColor: state.showGizmos ? theme.bgSelected : [0, 0, 0, 0],
                  hoverBackgroundColor: state.showGizmos ? theme.accent : theme.bgHover,
                },
                children: [
                  buildIcon(
                    "vp-ic-gizmos",
                    "grid",
                    state.showGizmos ? [1, 1, 1, 1] : theme.textMuted,
                    11,
                  ),
                ],
                onClick: () => {
                  state.showGizmos = !state.showGizmos;
                  state.dirty = true;
                },
              },
              {
                id: "vp-sep-2",
                kind: "box",
                style: { width: 1, height: 12, backgroundColor: theme.border },
              },
              {
                id: "vp-fps-badge",
                kind: "text",
                text: `${fps} FPS`,
                style: {
                  fontSize: theme.fontSizeXs,
                  fontFamily: "mono",
                  color: theme.textSecondary,
                },
              },
            ],
          });

          // Live 3D Orientation Axis Compass (Unity Scene Gizmo)
          if (main3d) {
            sceneNodes.push(buildSceneAxisCompass(main3d, theme));
          }
        }

        return sceneNodes;
      }

      // ── 3c. Unity Two-Column Project Browser (Borderless Tiles) ──
      if (tabId === "assets") {
        const folderW = Math.min(160, Math.max(120, Math.round(rect.width * 0.19)));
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
        const tileW = 86;
        const tileGap = 10;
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
              const shortName = fileName.length > 12 ? `${fileName.slice(0, 10)}…` : fileName;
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
                  height: 76,
                  padding: 4,
                  gap: 5,
                  flexDirection: "column",
                  alignItems: "center",
                  justifyContent: "center",
                  borderRadius: 4,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: theme.bgHover,
                  flexShrink: 0,
                },
                children: [
                  {
                    id: `asset-emblem-${start + idx}`,
                    kind: "box",
                    style: {
                      width: 44,
                      height: 44,
                      borderRadius: 4,
                      backgroundColor: theme.bgInput,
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
                        18,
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
                  padding: [4, 0],
                  flexDirection: "column",
                  backgroundColor: theme.bgSubtle,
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
                        11,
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
              {
                id: "proj-vdiv",
                kind: "box",
                style: {
                  width: 1,
                  height: rect.height,
                  backgroundColor: theme.border,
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
                      height: 22,
                      padding: [0, 10],
                      flexDirection: "row",
                      alignItems: "center",
                      justifyContent: "space-between",
                      backgroundColor: theme.bgSubtle,
                      flexShrink: 0,
                    },
                    children: [
                      {
                        id: "proj-crumb-txt",
                        kind: "text",
                        text:
                          state.assetFolder === "all" ? "Assets" : `Assets › ${activeFolderLabel}`,
                        style: { fontSize: theme.fontSizeXs + 1, color: theme.textSecondary },
                      },
                      {
                        id: "proj-crumb-cnt",
                        kind: "text",
                        text: `${visibleAssets.length}`,
                        style: {
                          fontSize: theme.fontSizeXs,
                          fontFamily: "mono",
                          color: theme.textMuted,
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
                          backgroundColor: theme.border,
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
              backgroundColor: theme.bgSubtle,
              flexShrink: 0,
            },
            children: [
              {
                id: "console-btn-clear",
                kind: "button",
                text: "清空",
                style: {
                  height: 18,
                  padding: [0, 8],
                  borderRadius: 2,
                  backgroundColor: theme.bgSurface,
                  hoverBackgroundColor: theme.bgHover,
                  color: theme.textPrimary,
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
                text: `${state.logs.length}`,
                style: { fontSize: theme.fontSizeXs, fontFamily: "mono", color: theme.textMuted },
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
                  backgroundColor: theme.border,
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
                fontSize: theme.fontSizeXs + 1,
                fontFamily: "mono",
                color: line.startsWith("[Error]")
                  ? theme.danger
                  : line.startsWith("[Play]")
                    ? theme.accentHover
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
          theme,
          onMutate: () => {
            state.dirty = true;
          },
        });
      }

      // ── 3g. Profiler ──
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
                  borderRadius: 3,
                  backgroundColor: theme.bgInput,
                },
                children: sparkBars,
              },
              buildProfilerBar({
                id: "prof-frame",
                label: "帧耗时",
                valueMs: state.lastDtMs,
                budgetMs: 16.67,
                theme,
              }),
              buildProfilerBar({
                id: "prof-ui",
                label: "界面渲染",
                valueMs: Math.min(state.lastDtMs * 0.1, 1.5),
                budgetMs: 16.67,
                theme,
              }),
              buildProfilerBar({
                id: "prof-entities",
                label: `对象 (${totalEntities})`,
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

      // ── 3i. Pure Unity Entity Inspector (Selected Object Components ONLY + Bottom Material Preview) ──
      const previewH = rect.height > 320 ? 102 : 0;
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
              text: "未选择对象",
              style: { fontSize: theme.fontSizeSm, color: theme.textMuted },
            },
          ],
        });
      } else {
        const camComp = w.get(sel, Camera);
        const projComp = w.get(sel, Projection);
        const meshComp = w.get(sel, MeshRenderer);
        const isCam = camComp !== undefined;
        const isMesh = meshComp !== undefined;

        // Unity Object Header
        sections.push({
          id: "insp-entity-card",
          kind: "box",
          style: {
            width: "100%",
            padding: [8, 10],
            gap: 6,
            flexDirection: "column",
            backgroundColor: theme.bgSubtle,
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
                        flexDirection: "row",
                        alignItems: "center",
                        borderRadius: 3,
                        backgroundColor: theme.bgInput,
                        borderColor: theme.border,
                        borderWidth: 1,
                      },
                      children: [
                        {
                          id: "insp-entity-title",
                          kind: "text",
                          text: `${isCam ? "Camera" : isMesh ? "Mesh" : "Object"} #${sel}`,
                          style: {
                            fontSize: theme.fontSizeSm - 0.5,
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
                  style: { flexDirection: "row", alignItems: "center", gap: 2 },
                  children: [
                    {
                      id: "insp-btn-reset",
                      kind: "button",
                      style: {
                        width: 22,
                        height: 22,
                        alignItems: "center",
                        justifyContent: "center",
                        borderRadius: 3,
                        backgroundColor: [0, 0, 0, 0],
                        hoverBackgroundColor: theme.bgHover,
                      },
                      children: [buildIcon("insp-ic-reset", "reset", theme.textSecondary, 11)],
                      onClick: () => {
                        mutateTransformUndoable(sel, "重置变换", `reset-${sel}`, {
                          translation: [0, 0, 0],
                          rotation: [0, 0, 0, 1],
                          scale: [1, 1, 1],
                        });
                      },
                    },
                    {
                      id: "insp-btn-delete",
                      kind: "button",
                      style: {
                        width: 22,
                        height: 22,
                        alignItems: "center",
                        justifyContent: "center",
                        borderRadius: 3,
                        backgroundColor: [0, 0, 0, 0],
                        hoverBackgroundColor: theme.danger,
                      },
                      children: [buildIcon("insp-ic-del", "trash", theme.textSecondary, 11)],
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
                  style: { fontSize: theme.fontSizeXs, color: theme.textMuted },
                },
                {
                  id: "insp-layer-lbl",
                  kind: "text",
                  text: "Layer  Default",
                  style: { fontSize: theme.fontSizeXs, color: theme.textMuted },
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
              icon: "move",
              iconColor: theme.accentHover,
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
                    mutateTransformUndoable(sel, "移动", `insp-pos-${sel}`, {
                      translation: [next[0], next[1], next[2]],
                    });
                  },
                  theme,
                }),
                buildVec3Field({
                  id: "insp-rot",
                  label: "旋转",
                  value: euler,
                  step: 1,
                  precision: 1,
                  onChange: (next) => {
                    mutateTransformUndoable(sel, "旋转", `insp-rot-${sel}`, {
                      rotation: eulerDegToQuat(next),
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
                    mutateTransformUndoable(sel, "缩放", `insp-scale-${sel}`, {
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

        // MeshRenderer Component (dynamic — only when entity has MeshRenderer)
        if (meshComp) {
          const propRow = (
            id: string,
            label: string,
            val: string,
            onClick?: () => void,
          ): UiNode => ({
            id,
            kind: "box",
            style: {
              width: "100%",
              height: 22,
              flexDirection: "row",
              alignItems: "center",
              justifyContent: "space-between",
              gap: 8,
            },
            children: [
              {
                id: `${id}-l`,
                kind: "text",
                text: label,
                style: { width: 52, fontSize: theme.fontSizeSm - 0.5, color: theme.textSecondary },
              },
              {
                id: `${id}-v`,
                kind: onClick ? "button" : "box",
                style: {
                  flexGrow: 1,
                  height: 20,
                  padding: [0, 7],
                  flexDirection: "row",
                  alignItems: "center",
                  borderRadius: 3,
                  backgroundColor: theme.bgInput,
                  hoverBackgroundColor: onClick ? theme.bgHover : theme.bgInput,
                  borderColor: theme.border,
                  borderWidth: 1,
                },
                children: [
                  {
                    id: `${id}-t`,
                    kind: "text",
                    text: val,
                    style: {
                      fontSize: theme.fontSizeXs + 1,
                      fontFamily: "mono",
                      color: onClick ? theme.accentHover : theme.textPrimary,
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
              icon: "mesh",
              iconColor: theme.entityMesh,
              expanded: state.rendererExpanded,
              onToggle: () => {
                state.rendererExpanded = !state.rendererExpanded;
                state.dirty = true;
              },
              theme,
              children: [
                propRow("insp-mesh-slot", "网格", `MeshAsset #${sel}`),
                propRow("insp-mat-slot", "材质", state.material.name, () =>
                  activateRightTab("material"),
                ),
                buildCheckbox({
                  id: "insp-visible",
                  label: "可见",
                  checked: w.get(sel, Visibility)?.mode !== "hidden",
                  onChange: (checked) => {
                    w.insert(sel, Visibility, { mode: checked ? "inherited" : "hidden" });
                    state.dirty = true;
                  },
                  theme,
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
              icon: "camera",
              iconColor: theme.entityCam,
              expanded: state.cameraExpanded,
              onToggle: () => {
                state.cameraExpanded = !state.cameraExpanded;
                state.dirty = true;
              },
              theme,
              children: [
                buildDragNumber({
                  id: "insp-cam-fov",
                  label: "视野",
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
                  theme,
                }),
                buildDragNumber({
                  id: "insp-cam-near",
                  label: "近裁剪",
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
                  theme,
                }),
              ],
            }),
          );
        }

        // Classic Unity centered "Add Component" button + live ECS component picker
        const addableComponents: {
          readonly id: string;
          readonly label: string;
          readonly add: () => void;
        }[] = [];
        if (!tx) {
          addableComponents.push({
            id: "transform",
            label: "Transform",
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
            text: "添加组件",
            style: {
              width: "100%",
              height: 24,
              borderRadius: 3,
              backgroundColor:
                state.openPopover === "add-component" ? theme.bgSelected : theme.bgSurface,
              hoverBackgroundColor:
                state.openPopover === "add-component" ? theme.accent : theme.bgHover,
              borderColor: theme.border,
              borderWidth: 1,
              color: state.openPopover === "add-component" ? [1, 1, 1, 1] : theme.textPrimary,
              fontSize: theme.fontSizeSm - 0.5,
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
              borderRadius: 3,
              backgroundColor: theme.bgElevated,
              borderColor: theme.border,
              borderWidth: 1,
            },
            children:
              addableComponents.length > 0
                ? addableComponents.map(
                    (comp): UiNode => ({
                      id: `insp-add-comp-${comp.id}`,
                      kind: "button",
                      text: comp.label,
                      style: {
                        width: "100%",
                        height: 22,
                        padding: [0, 8],
                        borderRadius: 2,
                        backgroundColor: [0, 0, 0, 0],
                        hoverBackgroundColor: theme.bgSelected,
                        color: theme.textPrimary,
                        fontSize: theme.fontSizeSm - 0.5,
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
                      text: "无可添加组件",
                      style: {
                        padding: [4, 8],
                        fontSize: theme.fontSizeXs + 1,
                        color: theme.textMuted,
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
            flexShrink: 0,
          },
          children: [
            {
              id: "insp-preview-top-line",
              kind: "box",
              style: { width: "100%", height: 1, backgroundColor: theme.border },
            },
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
                  text: "材质",
                  style: {
                    height: 16,
                    padding: [0, 6],
                    borderRadius: 2,
                    backgroundColor: [0, 0, 0, 0],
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
                    width: 60,
                    height: 60,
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
                      text: `M ${state.material.metallic.toFixed(2)}  R ${state.material.roughness.toFixed(2)}`,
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
          tabs: [{ id: "viewport", title: "场景", icon: "mesh" }],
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
        }
        state.dirty = true;
      },
    });

    const vpRect =
      dockLayout.contentRects.get("viewport") ?? dockLayout.contentRects.get("game") ?? dockBounds;
    state.viewportRect = vpRect;
    syncSceneCameraViewport(w, state, vpRect, windowId);

    // ─── 4. Quiet Minimal Unity Status Bar (20px) ───
    const latestLog = state.logs[state.logs.length - 1] ?? "就绪";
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
        backgroundColor: theme.bgCanvas,
        zIndex: 120,
      },
      children: [
        {
          id: "status-log-btn",
          kind: "button",
          style: {
            height: 16,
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
                width: 5,
                height: 5,
                borderRadius: 3,
                backgroundColor: latestLog.startsWith("[Error]")
                  ? theme.danger
                  : inPlaySession
                    ? theme.accent
                    : theme.textMuted,
              },
            },
            {
              id: "status-log-txt",
              kind: "text",
              text: latestLog.length > 72 ? `${latestLog.slice(0, 70)}…` : latestLog,
              style: { fontSize: theme.fontSizeXs, fontFamily: "mono", color: theme.textMuted },
            },
          ],
          onClick: () => activateBottomTab("console"),
        },
        {
          id: "status-right-txt",
          kind: "text",
          text: `${totalEntities} 对象`,
          style: { fontSize: theme.fontSizeXs, fontFamily: "mono", color: theme.textMuted },
        },
      ],
    };

    // ─── 5. Clean Popovers (Upscaler & UI Scale — Zero Explanatory Bloat) ───
    const popW = Math.max(236, Math.min(276, Math.round(state.width * 0.22)));
    let activePopoverNode: Optional<UiNode>;
    if (state.openPopover === "upscale") {
      activePopoverNode = {
        id: "editor-upscale-popover",
        kind: "box",
        style: {
          position: "absolute",
          right: 6,
          top: topChromeH + 2,
          width: popW,
          padding: 10,
          gap: 7,
          flexDirection: "column",
          backgroundColor: theme.bgElevated,
          borderColor: theme.border,
          borderWidth: 1,
          borderRadius: 4,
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
                text: "超采样",
                style: {
                  fontSize: theme.fontSizeSm - 0.5,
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
                  height: 25,
                  padding: [0, 8],
                  flexDirection: "row",
                  alignItems: "center",
                  justifyContent: "space-between",
                  borderRadius: 3,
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
                          width: 5,
                          height: 5,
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
            id: "upscale-quality-row",
            kind: "box",
            style: {
              width: "100%",
              padding: 2,
              gap: 2,
              flexDirection: "row",
              borderRadius: 3,
              backgroundColor: theme.bgInput,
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
          {
            id: "upscale-res-footer",
            kind: "text",
            text: main3d?.upscaling
              ? `3D ${main3d.renderSize?.[0]}×${main3d.renderSize?.[1]} → ${main3d.viewport[2]}×${main3d.viewport[3]}`
              : `3D ${main3d?.viewport[2] ?? state.physicalWidth}×${main3d?.viewport[3] ?? state.physicalHeight}`,
            style: { fontSize: theme.fontSizeXs, fontFamily: "mono", color: theme.textMuted },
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
          right: 6,
          top: topChromeH + 2,
          width: Math.min(232, popW),
          padding: 10,
          gap: 7,
          flexDirection: "column",
          backgroundColor: theme.bgElevated,
          borderColor: theme.border,
          borderWidth: 1,
          borderRadius: 4,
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
                text: "界面缩放",
                style: {
                  fontSize: theme.fontSizeSm - 0.5,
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
              borderRadius: 3,
              backgroundColor: theme.bgInput,
            },
            children: [
              {
                id: "editor-scale-dec",
                kind: "button",
                text: "−",
                style: {
                  width: 32,
                  height: 22,
                  borderRadius: 2,
                  backgroundColor: theme.bgSurface,
                  hoverBackgroundColor: theme.bgHover,
                  color: theme.textPrimary,
                  fontSize: theme.fontSizeSm,
                  textAlign: "center",
                },
                onClick: () => setUiScale(state, state.uiScale - 0.1),
              },
              {
                id: "editor-scale-reset",
                kind: "button",
                text: `${uiScalePct}%`,
                style: {
                  flexGrow: 1,
                  height: 22,
                  borderRadius: 2,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: theme.bgHover,
                  color: theme.textPrimary,
                  fontSize: theme.fontSizeSm - 0.5,
                  fontFamily: "mono",
                  fontWeight: "semibold",
                  textAlign: "center",
                },
                onClick: () => setUiScale(state, 1.0),
              },
              {
                id: "editor-scale-inc",
                kind: "button",
                text: "+",
                style: {
                  width: 32,
                  height: 22,
                  borderRadius: 2,
                  backgroundColor: theme.bgSurface,
                  hoverBackgroundColor: theme.bgHover,
                  color: theme.textPrimary,
                  fontSize: theme.fontSizeSm,
                  textAlign: "center",
                },
                onClick: () => setUiScale(state, state.uiScale + 0.1),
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
                    borderRadius: 3,
                    backgroundColor: active ? theme.bgSelected : theme.bgSurface,
                    hoverBackgroundColor: active ? theme.accent : theme.bgHover,
                    color: active ? [1, 1, 1, 1] : theme.textPrimary,
                    fontSize: theme.fontSizeXs + 1,
                    fontFamily: "mono",
                    textAlign: "center",
                  },
                  onClick: () => setUiScale(state, preset),
                };
              }),
            }),
          ),
        ],
      };
    }

    // ─── 6. Centered Ctrl+K Command Palette ───
    const paletteActions: readonly {
      readonly id: string;
      readonly label: string;
      readonly shortcut: string;
      readonly icon: EditorIconName;
      readonly run: () => void;
    }[] = [
      {
        id: "spawn",
        label: "新建对象",
        shortcut: "Ctrl+N",
        icon: "plus",
        run: () => spawnNewEntity(w, state),
      },
      {
        id: "play",
        label: state.playMode === "edit" ? "运行场景" : "停止运行",
        shortcut: "F5",
        icon: "play",
        run: () => togglePlayMode(w, state),
      },
      {
        id: "theme",
        label: theme.name === "icicle-dark" ? "切换浅色主题" : "切换深色主题",
        shortcut: "Theme",
        icon: theme.name === "icicle-dark" ? "sun" : "moon",
        run: () => {
          state.theme = state.theme.name === "icicle-dark" ? lightEditorTheme : darkEditorTheme;
        },
      },
      {
        id: "zen",
        label: state.zenMode ? "恢复布局" : "最大化场景",
        shortcut: "F11",
        icon: "focus",
        run: () => {
          state.zenMode = !state.zenMode;
        },
      },
      {
        id: "zoom-in",
        label: "放大界面 (+10%)",
        shortcut: "Ctrl+=",
        icon: "plus",
        run: () => setUiScale(state, state.uiScale + 0.1),
      },
      {
        id: "zoom-reset",
        label: "重置界面缩放",
        shortcut: "Ctrl+0",
        icon: "reset",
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
            backgroundColor: theme.bgElevated,
            borderColor: theme.border,
            borderWidth: 1,
            borderRadius: 4,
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
                height: 26,
                padding: [0, 8],
                flexDirection: "row",
                alignItems: "center",
                justifyContent: "space-between",
                borderRadius: 3,
                backgroundColor: theme.bgInput,
                margin: [0, 0, 4, 0],
              },
              children: [
                {
                  id: "cmd-hdr-left",
                  kind: "box",
                  style: { flexDirection: "row", alignItems: "center", gap: 6 },
                  children: [
                    buildIcon("cmd-hdr-ic", "search", theme.textMuted, 11),
                    {
                      id: "cmd-hdr-title",
                      kind: "text",
                      text: "快捷命令",
                      style: { fontSize: theme.fontSizeSm - 0.5, color: theme.textSecondary },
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
                  height: 25,
                  padding: [0, 8],
                  flexDirection: "row",
                  alignItems: "center",
                  justifyContent: "space-between",
                  borderRadius: 3,
                  backgroundColor: [0, 0, 0, 0],
                  hoverBackgroundColor: theme.bgSelected,
                },
                children: [
                  {
                    id: `cmd-left-${act.id}`,
                    kind: "box",
                    style: { flexDirection: "row", alignItems: "center", gap: 7 },
                    children: [
                      buildIcon(`cmd-ic-${act.id}`, act.icon, theme.textSecondary, 11),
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
    const toastW = Math.min(420, Math.max(260, state.width - 24));
    const errorNode: Optional<UiNode> = state.errorBanner
      ? {
          id: "editor-error-banner",
          kind: "button",
          style: {
            position: "absolute",
            left: Math.max(12, Math.round((state.width - toastW) * 0.5)),
            top: topChromeH + 38,
            width: toastW,
            padding: [8, 12, 8, 14],
            gap: 10,
            flexDirection: "row",
            alignItems: "start",
            justifyContent: "space-between",
            backgroundColor: theme.bgElevated,
            borderColor: theme.danger,
            borderWidth: 1,
            borderRadius: 4,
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
                width: 3,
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
                  text: "超采样不可用",
                  style: {
                    fontSize: theme.fontSizeSm - 0.5,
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
            buildIcon("editor-error-close", "close", theme.textMuted, 10),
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

  // Runs in PostUpdate so it executes identically in Edit Mode (`app.redraw()`) and Play Mode (`app.step()`).
  const editorSyncSystem = defineSystem({
    id: "icicle.gpuEditor.sync",
    on: PostUpdate,
    params: { w: world() },
    run({ w }) {
      const state = w.resource(GpuEditorStateResource);
      if (!state) return;
      const now = state.hostNow?.();
      const frameDtMs =
        now !== undefined && state.lastHostNowMs !== undefined
          ? Math.max(0.5, Math.min(100, now - state.lastHostNowMs))
          : 16.67;
      if (now !== undefined) state.lastHostNowMs = now;
      state.frameCount += 1;
      state.lastDtMs = frameDtMs;
      state.frameHistoryMs.push(frameDtMs);
      if (state.frameHistoryMs.length > 40) state.frameHistoryMs.shift();

      if (state.timeline.playing) {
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

      const main3d = views?.views.find((v) => v.window === windowId && v.path.id !== "icicle.ui");
      if (main3d) {
        const externalBackend = main3d.upscaling?.backend ?? "none";
        const externalQuality = main3d.upscaling?.quality;
        if (
          state.frameCount <= 2 &&
          externalBackend !== state.upscaleBackend &&
          state.errorBanner === undefined
        ) {
          state.upscaleBackend = externalBackend;
          if (externalQuality) state.upscaleQuality = externalQuality;
          state.dirty = true;
        }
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
    start({ world: w, host }) {
      const views = w.resource(RenderViews);
      const winSize = views?.targets.windows.get(windowId);
      const physicalWidth = winSize?.width ?? 1280;
      const physicalHeight = winSize?.height ?? 720;
      const uiScale =
        Math.round(Math.max(0.75, Math.min(1.75, options.uiScale ?? 1.0)) * 100) / 100;
      const width = Math.max(320, Math.round(physicalWidth / uiScale));
      const height = Math.max(200, Math.round(physicalHeight / uiScale));
      const hostNow = host.now?.bind(host);

      const state: GpuEditorState = {
        dock: createDefaultEditorDock(),
        theme: options.theme === "light" ? lightEditorTheme : darkEditorTheme,
        playMode: "edit",
        stepOnceRequested: false,
        editSnapshot: new Map(),
        assetFolder: "all",
        openPopover: null,
        uiScale,
        physicalWidth,
        physicalHeight,
        zenMode: false,
        showGizmos: true,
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
        errorBanner: undefined,
        logs: ["就绪"],
        frameHistoryMs: Array.from({ length: 40 }, () => 8.4),
        viewportRect: { x: 0, y: 0, width, height },
        lastSyncedCamViewport: "",
        lastMain3dViewportKey: "",
        lastHostNowMs: hostNow?.(),
        hostNow,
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

      const frameSelected = () => {
        if (state.selectedEntity === null || !w.alive(state.selectedEntity)) return;
        const targetTx = w.get(state.selectedEntity, Transform);
        const main3d = w
          .resource(RenderViews)
          ?.views.find((v) => v.window === windowId && v.path.id !== "icicle.ui");
        if (!targetTx || !main3d) return;
        const camTx = w.get(main3d.camera, Transform);
        if (!camTx) return;
        const p = targetTx.translation;
        const eye: [number, number, number] = [p[0] + 4.5, p[1] + 3.2, p[2] + 6.5];
        w.insert(main3d.camera, Transform, {
          ...camTx,
          translation: eye,
          rotation: lookAtQuat(eye, p),
        });
        state.dirty = true;
      };

      const ui = w.resource(UiRuntime);
      if (ui) {
        const surface = ui.setWindowUi(windowId, state.tree);
        const ctrl = surface.controller;
        ctrl?.registerShortcut("Q", () => {
          state.sceneTool = "view";
          state.dirty = true;
        });
        ctrl?.registerShortcut("W", () => {
          state.sceneTool = "translate";
          state.gizmoMode = "translate";
          state.dirty = true;
        });
        ctrl?.registerShortcut("E", () => {
          state.sceneTool = "rotate";
          state.gizmoMode = "rotate";
          state.dirty = true;
        });
        ctrl?.registerShortcut("R", () => {
          state.sceneTool = "scale";
          state.gizmoMode = "scale";
          state.dirty = true;
        });
        ctrl?.registerShortcut("F", frameSelected);
        ctrl?.registerShortcut("Ctrl+N", () => spawnNewEntity(w, state));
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
        ctrl?.registerShortcut("Ctrl+=", () => setUiScale(state, state.uiScale + 0.1));
        ctrl?.registerShortcut("Ctrl++", () => setUiScale(state, state.uiScale + 0.1));
        ctrl?.registerShortcut("Ctrl+-", () => setUiScale(state, state.uiScale - 0.1));
        ctrl?.registerShortcut("Ctrl+0", () => setUiScale(state, 1.0));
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
        ctrl?.registerShortcut("F5", () => togglePlayMode(w, state));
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
        ctrl?.registerShortcut("Delete", () => deleteSelectedEntity(w, state));
      }

      rebuildEditorUi(w, state);
    },
  });
}
