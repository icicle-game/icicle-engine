import {
  InputModifier,
  type JsonObject,
  type JsonValue,
  type Optional,
  schema,
} from "@icicle-engine/core";
import {
  type DesignTokens,
  type IconName,
  linearColor,
  snapRect,
  type UiColor,
  type UiDragEvent,
  type UiDrop,
  type UiNode,
  type UiPointerEvent,
  type UiStyle,
  type UiSurface,
} from "@icicle-engine/ui";
import { type AppSession, type Call, STATS_MS } from "../app-session.ts";
import type { BuildContext } from "../build-context.ts";
import type { CommandRegistry } from "../commands/registry.ts";
import { type ChromeButton, chromeButton, chromeGroup, textStyle } from "../controls/controls.ts";
import { groundPoint } from "../dnd/drop-point.ts";
import type { Messages } from "../i18n/en-US/index.ts";
import { verbatim } from "../i18n/pseudo.ts";
import type { UserPreferenceStore } from "../preferences.ts";
import type { EditorState } from "../protocol.ts";
import { selectionId } from "../selection/ids.ts";
import { boxed, clicked, type Selection } from "../selection/selection.ts";
import type { StatusFeed } from "../status-feed.ts";
import type { UndoGesture, UndoLabel } from "../undo.ts";
import {
  type Box,
  cameraFromPose,
  cameraFromView,
  dolly,
  dollyToward,
  type EditorCamera,
  fly,
  forwardOf,
  frame,
  look,
  orbit,
  type PresetView,
  pan,
  presetOf,
  presetView,
  type Vec3,
  viewOverride,
} from "./camera.ts";
import { COMPASS, createFrameStats, screenLayout } from "./frame-stats.ts";
import {
  type Affine,
  applyChange,
  type Change,
  type Drag,
  dragChange,
  type Gizmo,
  gizmoShapes,
  type Handle,
  hitGizmo,
  type Lens,
  type Pose,
  placeGizmo,
  startDrag,
  type Target,
} from "./gizmo.ts";
import { volumeGizmoShapes } from "./volume-gizmo.ts";

/** The Windows of the edited App that the Viewport's cells show, in order. */
export const WINDOWS = ["main", "viewport-2", "viewport-3", "viewport-4"] as const;
/** The Play App's Window the Viewport's one cell shows while playing; its main is the Game View's. */
const PLAY_WINDOWS = ["viewport"] as const;
const CELL_COUNTS = [1, 2, 4] as const;
type CellCount = (typeof CELL_COUNTS)[number];
/** What a new cell after the first looks along. */
const CELL_PRESETS: readonly PresetView[] = ["top", "front", "right"];

const TOOLS = ["select", "move", "rotate", "scale"] as const;
export type ViewportTool = (typeof TOOLS)[number];
type Text = (m: Messages) => string;
const TOOL_INFO: Readonly<Record<ViewportTool, { icon: IconName; title: Text; hint: Text }>> = {
  select: {
    icon: "select",
    title: (m) => m.viewport.toolSelect,
    hint: (m) => m.viewport.toolSelectHint,
  },
  move: {
    icon: "translate",
    title: (m) => m.viewport.toolMove,
    hint: (m) => m.viewport.toolMoveHint,
  },
  rotate: {
    icon: "rotate",
    title: (m) => m.viewport.toolRotate,
    hint: (m) => m.viewport.toolRotateHint,
  },
  scale: {
    icon: "scale",
    title: (m) => m.viewport.toolScale,
    hint: (m) => m.viewport.toolScaleHint,
  },
};

const VIEWS: Readonly<Record<PresetView, { title: Text; command: Text }>> = {
  top: { title: (m) => m.viewport.top, command: (m) => m.viewport.viewTop },
  bottom: { title: (m) => m.viewport.bottom, command: (m) => m.viewport.viewBottom },
  front: { title: (m) => m.viewport.front, command: (m) => m.viewport.viewFront },
  back: { title: (m) => m.viewport.back, command: (m) => m.viewport.viewBack },
  right: { title: (m) => m.viewport.right, command: (m) => m.viewport.viewRight },
  left: { title: (m) => m.viewport.left, command: (m) => m.viewport.viewLeft },
};

/** Every View Mode of `render.set_view_mode`, in menu order. */
export const VIEW_MODES = {
  lit: (m: Messages): string => m.viewport.modeLit,
  unlit: (m: Messages): string => m.viewport.modeUnlit,
  lighting: (m: Messages): string => m.viewport.modeLighting,
  wireframe: (m: Messages): string => m.viewport.modeWireframe,
  litWireframe: (m: Messages): string => m.viewport.modeLitWireframe,
  normals: (m: Messages): string => m.viewport.modeNormals,
  depth: (m: Messages): string => m.viewport.modeDepth,
  instances: (m: Messages): string => m.viewport.modeInstances,
  clusters: (m: Messages): string => m.viewport.modeClusters,
  lod: (m: Messages): string => m.viewport.modeLod,
  triangles: (m: Messages): string => m.viewport.modeTriangles,
  giIrradiance: (m: Messages): string => m.viewport.modeGiIrradiance,
  giProbes: (m: Messages): string => m.viewport.modeGiProbes,
  globalSdf: (m: Messages): string => m.viewport.modeGlobalSdf,
  lightmap: (m: Messages): string => m.viewport.modeLightmap,
  lightmapDensity: (m: Messages): string => m.viewport.modeLightmapDensity,
  motionVectors: (m: Messages): string => m.viewport.modeMotionVectors,
  reactiveMask: (m: Messages): string => m.viewport.modeReactiveMask,
} as const;
export type ViewMode = keyof typeof VIEW_MODES;

export const SNAP_STEPS: readonly number[] = [0.01, 0.1, 0.25, 0.5, 1, 2, 5, 10];
export const ANGLE_STEPS: readonly number[] = [1, 5, 10, 15, 30, 45, 90];
export const SHOW = ["grid", "gizmos", "outline", "stats"] as const;
export type ShowFlag = (typeof SHOW)[number];
export const SHOW_TITLES: Readonly<Record<ShowFlag, Text>> = {
  grid: (m) => m.viewport.showGrid,
  gizmos: (m) => m.viewport.showGizmos,
  outline: (m) => m.viewport.showOutline,
  stats: (m) => m.viewport.showStats,
};

/** Radians a logical pixel of pointer motion turns the camera. */
const TURN = 0.004;
const SPEED_RANGE = [0.05, 200] as const;
/** The meters a second a camera flies at until the user sets another. */
export const DEFAULT_SPEED = 4;
/** Logical pixels a press moves before it is a drag rather than a click. */
const CLICK_SLOP = 4;
/** Cell sizes, in logical pixels, below which the tool groups fold into overflow buttons. */
const NARROW = 640;
const NARROWER = 520;
const SHORT = 400;
/** The letters on the axis compass, which sit on the axis colors in every Theme. */
const COMPASS_INK: UiColor = [0.063, 0.071, 0.082, 1];
/** The Gizmo's center handle, a light neutral on the 3D picture in every Theme. */
const GIZMO_CENTER: UiColor = [0.88, 0.89, 0.91, 1];
const IDENTITY: Affine = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0];

const { Shift: SHIFT, Control: CTRL, Alt: ALT } = InputModifier;

/** What `editor.state` tells of the Viewport. */
export type ViewportState = Pick<
  EditorState,
  "tool" | "space" | "pivot" | "snap" | "show" | "focusedCell" | "viewports"
>;

export interface ViewportOptions {
  readonly main: AppSession;
  readonly game: AppSession;
  /** The Selection, by Scene Id. */
  readonly selection: () => Selection;
  /** The Editor's UI, once started. */
  readonly surface: () => Optional<UiSurface>;
  readonly rebuild: () => void;
  readonly requestFrame: () => void;
  /** What a drag over cell `i` can drop there. */
  readonly drop?: Optional<(cell: number) => UiDrop>;
  /**
   * Whether the Play App runs: while it does the Viewport shows its viewport Window, and draws the
   * Play edge around the picture.
   */
  readonly play: () => EditorState["play"];
  /** What the warning markers tell of: main's GPU and its upscaler. */
  readonly feed: Pick<StatusFeed, "gpu" | "missingUpscaler">;
  /** Where the `[viewport]` defaults are kept: View Mode, Camera Speed and what shows. */
  readonly preferences?: Optional<UserPreferenceStore>;
}

interface Cell {
  camera: Optional<EditorCamera>;
  /** The perspective camera a preset view replaced, which Perspective goes back to. */
  perspective: Optional<EditorCamera>;
  mode: ViewMode;
}

type GestureKind = "fly" | "orbit" | "pan" | "dolly" | "box";
interface Gesture {
  readonly kind: GestureKind;
  readonly cell: number;
  readonly start: readonly [number, number];
  readonly modifiers: number;
  at: readonly [number, number];
  moved: boolean;
  /** What an orbit turns about: the middle of the Selection's box once read, else the camera's pivot. */
  pivot?: Optional<Vec3>;
}

const middleOf = (box: Box): Vec3 =>
  [0, 1, 2].map((k) => ((box.min[k] ?? 0) + (box.max[k] ?? 0)) / 2) as unknown as Vec3;

/** The Selection's ids with the Active Entity last, the order the Gizmo takes them in. */
const activeLast = ({ ids, active }: Selection) =>
  active === null ? [...ids] : [...ids.filter((id) => id !== active), active];

/**
 * A selected entity the Gizmo transforms, by Scene Id; `nested` when an ancestor is selected too,
 * which carries it, so the drag does not write it.
 */
type Selected = Target & { readonly id: string; readonly nested: boolean };

/** A drag of a Gizmo handle: one Undo Group from the press to the release. */
interface Grab {
  readonly cell: number;
  readonly drag: Drag;
  /** The App it writes. */
  readonly app: AppSession;
  /** What its Undo Group is called. */
  readonly title: UndoLabel;
  readonly group: UndoGesture;
  /** What the drag moves as it started: the selected entities, or a Shift drag's copies of them. */
  starts: readonly Selected[];
  /** The change the pointer asks for that the App has not been sent yet. */
  pending: Optional<Change>;
  last: Optional<Change>;
  /** The writes under way. */
  busy: Optional<Promise<void>>;
  state: "dragging" | "released" | "cancelled";
}

interface Picked {
  readonly entity: number | null;
  readonly sceneId?: Optional<string>;
  /** The world point hit. */
  readonly point?: Optional<Vec3>;
  readonly stale?: Optional<true>;
}

/**
 * The Viewport: a cell per Window of the edited App, the Editor's own camera for each, picking,
 * the highlight layers and ground grid, and the floating tool groups over the picture.
 */
export function createViewport(options: ViewportOptions) {
  const { main, game } = options;
  /** The App the cells show: the edited App, or the Play App while playing. */
  let app = main;
  const call: Call = (method, ...params) => app.call(method, ...params);
  let registry: Optional<CommandRegistry>;
  let theme: Optional<DesignTokens>;
  let tool: ViewportTool = "move";
  let space: "world" | "local" = "world";
  let pivot: "center" | "active" = "center";
  /** The selected entities as main last told, the Active Entity last. */
  let targets: readonly Selected[] = [];
  /** The middle of the selected entities' world box, as main's renderer last told it. */
  let boxCenter: Optional<Vec3>;
  let readingSelected = false;
  /** Counts the shown App's changes, so the selected entities are read again only after one. */
  let changes = 0;
  /** What the selected entities were last read for: the App, the Selection, the pivot and `changes`. */
  let readFor = "";
  /** Counts Gizmo writes, so a read that started before one is dropped. */
  let writes = 0;
  /** The Gizmo handle under the pointer. */
  let hot: Optional<{ readonly cell: number; readonly handle: Handle }>;
  let grab: Optional<Grab>;
  /** A press on the Gizmo, whose release is not a click. */
  let pressedGizmo = false;
  const snap = { enabled: false, step: 0.5 };
  const angleSnap = { enabled: false, step: 15 };
  const show: Record<ShowFlag, boolean> = { grid: true, gizmos: true, outline: true, stats: true };
  let cachedVolumes: readonly import("@icicle-engine/core").VolumeInfo[] = [];
  let cachedEntityIndex: Optional<import("../selection/entities.ts").EntityIndex>;
  let volumesAvailable = true;
  let readingVolumes = false;
  let volumesDrawn = false;
  let volumesFrame = -1;
  let frameTick = 0;
  /** The View Mode a new cell takes and the speed a camera read from main flies at. */
  let defaultMode: ViewMode = "lit";
  let defaultSpeed = DEFAULT_SPEED;
  /** The `[viewport]` table as last read or written, so a reload applies only what an edit changed. */
  let stored: JsonObject = {};
  const remember = (key: string, value: JsonValue) => {
    stored = { ...stored, [key]: value };
    void options.preferences?.writeSetting("viewport", key, value).catch(() => {});
  };
  const clampSpeed = (speed: number) => Math.min(SPEED_RANGE[1], Math.max(SPEED_RANGE[0], speed));
  let count: CellCount = 1;
  let focused = 0;
  const cells: Cell[] = WINDOWS.map(() => ({
    camera: undefined,
    perspective: undefined,
    mode: "lit",
  }));
  let gesture: Optional<Gesture>;
  /** Where the pointer rests on a picture, for the hover highlight. */
  let hoverAt: Optional<{ readonly cell: number; readonly x: number; readonly y: number }>;
  let hovered: readonly number[] = [];
  let hoverPicking = false;
  let lastHover = "";
  /** A click waiting for its pick; one stale answer retries on the next frame. */
  let click: Optional<{
    cell: number;
    x: number;
    y: number;
    modifiers: number;
    count: number;
    retried: boolean;
  }>;
  /** The Scene Instance a double-click drilled into, whose Entities a click then selects as they are. */
  let drilled: Optional<number>;
  let picking = false;
  const mainStats = createFrameStats(main, "editor.viewport.stats");
  const gameStats = createFrameStats(game, "editor.viewport.stats");
  /** The language the Viewport was last built in. */
  let msg: Optional<Messages>;
  /** Counts the Apps shown, so a read of one before is dropped. */
  let reads = 0;
  /** The size class of the focused cell last laid out. */
  let fold = { narrow: 0, short: false };
  /** The edited App's cells while playing, which Stop puts back. */
  let editing: Optional<{ cells: Cell[]; count: CellCount; focused: number }>;

  const appWindows = (): readonly string[] => (app === main ? WINDOWS : PLAY_WINDOWS);
  const windowOf = (i: number) => appWindows()[i] as string;
  const windows = () => appWindows().slice(0, count);
  /** Whether `of` has the Window: each has main, and one the Viewport added was sent its size. */
  const has = (of: AppSession, window: string) => window === "main" || of.synced(`size:${window}`);
  const run = (id: string, args?: JsonValue) => void registry?.run(id, args, "button", true);
  const focusCamera = () => cells[focused]?.camera;
  const setCamera = (i: number, camera: EditorCamera) => {
    const cell = cells[i] as Cell;
    cell.camera = camera;
    options.requestFrame();
    options.rebuild();
  };
  const updateFocused = (change: (c: EditorCamera) => EditorCamera) => {
    const camera = focusCamera();
    if (camera) setCamera(focused, change(camera));
  };

  /**
   * Follows Play: the cells switch to the Play App's viewport Window from the focused cell's camera,
   * main's Windows stop drawing meanwhile, and Stop puts main's cells back as they were.
   */
  function follow() {
    const next = options.play() === "stopped" ? main : game;
    if (next === app) return;
    if (next === game) {
      const from = cells[focused] as Cell;
      editing = { cells: cells.map((c) => ({ ...c })), count, focused };
      cells[0] = { camera: from.camera, perspective: from.perspective, mode: from.mode };
      count = 1;
      focused = 0;
    } else {
      if (editing) {
        editing.cells.forEach((c, i) => {
          cells[i] = c;
        });
        count = editing.count;
        focused = editing.focused;
      }
      editing = undefined;
    }
    app = next;
    forget();
    options.rebuild();
  }
  /** Forgets what was read of the App shown, which is another one now. */
  function forget() {
    reads++;
    targets = [];
    boxCenter = undefined;
    readFor = "";
    hot = undefined;
    grab = undefined;
    gesture = undefined;
    hoverAt = undefined;
    hovered = [];
    lastHover = "";
    click = undefined;
    drilled = undefined;
    cachedVolumes = [];
    cachedEntityIndex = undefined;
    volumesAvailable = true;
    readingVolumes = false;
    volumesFrame = -1;
  }
  for (const shown of [main, game]) {
    shown.onReplaced(() => {
      if (shown === app) forget();
    });
  }

  /** The cell's picture in the window, in logical pixels, and the window's scale. */
  const pictureOf = (i: number) => {
    const s = options.surface();
    const entry = s?.tree.findKey(`viewport-cell-${i}`);
    return s && entry ? { entry, scale: s.tree.scale } : undefined;
  };
  /** A window point as a pixel of the cell's Window; nothing outside its picture. */
  function pixelOf(i: number, x: number, y: number): Optional<[number, number]> {
    const p = pictureOf(i);
    if (!p) return undefined;
    const { entry, scale } = p;
    const [, , width, height] = snapRect(entry.x, entry.y, entry.width, entry.height, scale);
    const px = Math.floor((x - entry.x) * scale);
    const py = Math.floor((y - entry.y) * scale);
    return px >= 0 && py >= 0 && px < width && py < height ? [px, py] : undefined;
  }
  /** Meters a logical pixel spans at the pivot of the cell's camera. */
  function metersPerPixel(i: number, camera: EditorCamera): number {
    const height = pictureOf(i)?.entry.height ?? 600;
    return (2 * camera.distance * Math.tan(camera.fovY / 2)) / Math.max(height, 1);
  }

  async function select(next: Selection) {
    if (next === options.selection()) return;
    const { ids, active } = next;
    await registry?.run(
      "selection.set",
      { entities: [...ids], ...(active !== null && { active }) },
      "button",
      false,
    );
  }

  /** The cell's camera and picture size, and a window point as a pixel of its picture. */
  function lensOf(i: number) {
    const p = pictureOf(i);
    const camera = cells[i]?.camera;
    if (!p || !camera) return undefined;
    const { entry, scale } = p;
    const [, , width, height] = snapRect(entry.x, entry.y, entry.width, entry.height, scale);
    if (width <= 0 || height <= 0) return undefined;
    const lens: Lens = { camera, width, height };
    const at = (x: number, y: number) => [(x - entry.x) * scale, (y - entry.y) * scale] as const;
    return { lens, scale, at };
  }

  /** The Gizmo of the tool on the selected entities as main last told them, moving with a drag. */
  function gizmo(): Optional<Gizmo> {
    if (grab) {
      const { drag, last } = grab;
      const [x, y, z] = drag.gizmo.origin;
      const [dx, dy, dz] = last?.kind === "move" ? last.delta : [0, 0, 0];
      return { ...drag.gizmo, origin: [x + dx, y + dy, z + dz] };
    }
    const { active } = options.selection();
    if (tool === "select" || !show.gizmos || targets.at(-1)?.id !== active) return undefined;
    return placeGizmo(tool, space, pivot, targets, boxCenter);
  }

  /** Reads the selected entities' Transforms and their parents' world matrices from main. */
  async function readSelected() {
    if (readingSelected || grab || tool === "select") return;
    const { ids: chosen, active: chosenActive } = options.selection();
    const key = JSON.stringify([app.id, chosen, chosenActive, pivot, changes]);
    if (key === readFor) return;
    readFor = key;
    readingSelected = true;
    const since = writes;
    const read = async (entity: string | number, components: string[]) =>
      (await call("world.get_components", { entity, components })).components;
    const ids = activeLast(options.selection());
    /** Whether an ancestor of `id` is selected too. */
    const nested = async (id: string) => {
      const index = await app.index().catch(() => undefined);
      const e = index?.entityOf(id);
      for (
        let a = e === undefined ? e : index?.parentOf(e);
        a !== undefined;
        a = index?.parentOf(a)
      ) {
        if (index && ids.includes(index.idOf(a))) return true;
      }
      return false;
    };
    const [box, found] = await Promise.all([
      pivot === "center" && ids.length > 0
        ? call("render.bounds", { entities: ids }).catch(() => undefined)
        : undefined,
      Promise.all(
        ids.map(async (id): Promise<Optional<Selected>> => {
          try {
            const own = await read(id, ["icicle.Transform", "icicle.ChildOf"]);
            const local = own["icicle.Transform"] as unknown as Optional<Pose>;
            const parent = (own["icicle.ChildOf"] as Optional<{ parent: number }>)?.parent;
            if (!local) return undefined;
            if (parent === undefined) return { id, nested: false, parent: IDENTITY, local };
            const [global, under] = await Promise.all([
              read(parent, ["icicle.GlobalTransform"]),
              nested(id),
            ]);
            const { matrix } = global["icicle.GlobalTransform"] as unknown as { matrix: number[] };
            return { id, nested: under, parent: matrix, local };
          } catch {
            return undefined;
          }
        }),
      ),
    ]);
    readingSelected = false;
    if (since !== writes || grab) {
      readFor = "";
      return;
    }
    const next = found.filter((s) => s !== undefined);
    const center = box?.min && box.max ? middleOf(box) : undefined;
    if (JSON.stringify([next, center]) === JSON.stringify([targets, boxCenter])) return;
    targets = next;
    boxCenter = center;
    options.requestFrame();
  }

  /** The Gizmo handle under a window point of cell `i`. */
  function handleAt(i: number, x: number, y: number): Optional<Handle> {
    const g = gizmo();
    const view = lensOf(i);
    if (!g || !view) return undefined;
    return hitGizmo(g, view.lens, ...view.at(x, y), view.scale);
  }

  /** Starts dragging the Gizmo handle at a window point of cell `i`, if there is one. */
  function beginGrab(i: number, x: number, y: number, modifiers: number): boolean {
    const shown = gizmo();
    const view = lensOf(i);
    const handle = handleAt(i, x, y);
    if (grab || !shown || !view || !handle || !registry) return false;
    const drag = startDrag(shown, handle, view.lens, ...view.at(x, y), view.scale);
    if (!drag) return false;
    // Play just started or stopped, and the cells still show the other App.
    if (registry.context("button", true).world !== app.id) return false;
    const { title } = TOOL_INFO[tool];
    const g: Grab = {
      cell: i,
      drag,
      app,
      title,
      group: app.undo.begin(title, {
        async stop() {
          g.state = "cancelled";
          await g.busy;
          writes++;
          if (grab === g) grab = undefined;
          options.requestFrame();
        },
      }),
      starts: targets,
      pending: undefined,
      last: undefined,
      busy: undefined,
      state: "dragging",
    };
    grab = g;
    if ((modifiers & SHIFT) !== 0) g.busy = busyWith(g, duplicate(g));
    hoverAt = undefined;
    options.requestFrame();
    return true;
  }

  /**
   * Duplicates what the drag moves inside its Undo Group, selects the copies and drags them
   * instead; a failure cancels the drag. A selected Entity under another selected one is copied
   * with it, and its copy is selected too.
   */
  async function duplicate(g: Grab) {
    try {
      const index = await g.app.index();
      const subtree = (e: number): number[] => [e, ...index.childrenOf(e).flatMap(subtree)];
      const nested = g.starts.filter((s) => s.nested);
      const copyOf = new Map<string, string>();
      for (const t of g.starts.filter((s) => !s.nested)) {
        const copy = await g.app.call("world.duplicate", { entity: t.id });
        g.group.record(copy);
        copyOf.set(t.id, selectionId(copy.entity, copy.sceneId));
        const root = index.entityOf(t.id);
        if (nested.length === 0 || root === undefined) continue;
        // The copy's subtree lies in Hierarchy order as the original's does.
        const original = subtree(root);
        const { order } = await g.app.call("world.hierarchy", {});
        const at = order.indexOf(copy.entity);
        for (const n of nested) {
          const k = original.indexOf(index.entityOf(n.id) ?? -1);
          const e = order[at + k];
          if (k <= 0 || at < 0 || e === undefined) continue;
          const { sceneId } = await g.app.call("world.get_components", {
            entity: e,
            components: [],
          });
          copyOf.set(n.id, selectionId(e, sceneId));
        }
      }
      g.starts = g.starts.flatMap((t) => {
        const id = copyOf.get(t.id);
        return id === undefined ? [] : [{ ...t, id }];
      });
      const ids = g.starts.map((c) => c.id);
      if (g.state !== "cancelled") await select({ ids, active: ids.at(-1) ?? null });
    } catch (e) {
      failed(g, e);
      g.state = "cancelled";
      void g.group.cancel();
    }
  }

  /** Ends the Gizmo drag, putting back what it changed. */
  function cancelGrab() {
    if (grab?.state === "dragging") void grab.group.cancel();
  }

  function dragGrab(x: number, y: number, modifiers: number) {
    const g = grab;
    const view = g && lensOf(g.cell);
    if (!g || !view || g.state !== "dragging") return;
    // Ctrl turns snapping the other way while it is held.
    const flip = (modifiers & CTRL) !== 0;
    g.pending = dragChange(
      g.drag,
      view.lens,
      ...view.at(x, y),
      {
        move: snap.enabled !== flip ? snap.step : undefined,
        angle: angleSnap.enabled !== flip ? angleSnap.step : undefined,
      },
      view.scale,
    );
    g.last = g.pending;
    options.requestFrame();
  }

  function failed(g: Grab, e: unknown) {
    // A write cut off by what cancelled the drag, such as its App stopping, is no news.
    if (g.state === "cancelled") return;
    registry?.context("button", true).toast({
      kind: "error",
      text: (m) => m.commands.failed({ title: g.title(m) }),
      detail: e instanceof Error ? e.message : String(e),
    });
  }
  /** Writes the App the latest change the drag asks for, if it has not been sent. */
  async function sendChange(g: Grab): Promise<void> {
    const change = g.pending;
    if (!change || g.state === "cancelled") return;
    g.pending = undefined;
    writes++;
    const ops = g.starts
      .filter((t) => !t.nested)
      .map((t) => {
        const { translation, rotation, scale } = applyChange(change, t);
        return {
          op: "mutate" as const,
          entity: t.id,
          components: {
            "icicle.Transform": {
              translation: [...translation],
              rotation: [...rotation],
              scale: [...scale],
            },
          },
        };
      });
    await g.app
      .call("world.apply", { ops })
      .then(g.group.record)
      .catch((e) => failed(g, e));
  }
  const busyWith = (g: Grab, work: Promise<void>): Promise<void> =>
    work.finally(() => {
      g.busy = undefined;
    });
  /** Once a frame, sends the drag's change unless a write is under way. */
  function pump() {
    const g = grab;
    if (g?.pending && !g.busy && g.state === "dragging") g.busy = busyWith(g, sendChange(g));
  }

  /** Ends the drag: its last change is written before its Undo Group closes. */
  async function releaseGrab(g: Grab): Promise<void> {
    g.state = "released";
    const written = (async () => {
      await g.busy;
      await sendChange(g);
    })();
    g.group.end(written);
    await written;
    if (grab !== g) return;
    if (g.state === "released") {
      const { last } = g;
      targets = last
        ? g.starts.map((t) => (t.nested ? t : { ...t, local: applyChange(last, t) }))
        : g.starts;
      // The box moved with the drag; a turn or scale about its middle keeps that where it was.
      if (boxCenter && last?.kind === "move") {
        boxCenter = boxCenter.map((v, k) => v + (last.delta[k] ?? 0)) as unknown as Vec3;
      }
    }
    writes++;
    grab = undefined;
    options.requestFrame();
  }

  /**
   * The Scene Ids of what a pick hit, each raised to the Scene Instance whose subtree it is in but
   * inside the one drilled into; `drill` drills into the instance of the first hit. `unnamed`
   * selects one without a Scene Id too.
   */
  async function selected(
    hits: readonly Picked[],
    drill = false,
    unnamed = false,
  ): Promise<string[]> {
    const index = await app.index().catch(() => undefined);
    const first = hits[0]?.entity;
    if (drill && index && typeof first === "number" && index.promoted(first) !== first) {
      drilled = index.promoted(first);
    }
    const ids = hits.flatMap((hit) => {
      let root = hit.entity === null ? undefined : index?.promoted(hit.entity);
      if (root === drilled) root = undefined;
      const own = root === undefined || root === hit.entity;
      const id = own ? hit.sceneId : index?.sceneIdOf(root as number);
      const entity = own ? hit.entity : root;
      if (id !== undefined) return [id];
      return unnamed && typeof entity === "number" ? [selectionId(entity, id)] : [];
    });
    return [...new Set(ids)];
  }
  /** The Entities to outline or frame for `ids`: each, and the subtree of a Scene Instance. */
  function drawn(ids: readonly string[]): (string | number)[] {
    const index = app.lastIndex;
    return ids.flatMap((id) => {
      const entity = index?.entityOf(id);
      return [id, ...(entity === undefined ? [] : (index?.derived(entity) ?? []))];
    });
  }

  /** What cell `i` shows at its pixel `x`, `y`; nothing when the App cannot tell. */
  const pick = (i: number, [x, y]: readonly [number, number]): Promise<Optional<Picked>> =>
    call("render.pick", { window: windowOf(i), x, y }).then(
      (hit) => hit ?? undefined,
      () => undefined,
    );
  async function pickAt(i: number, x: number, y: number): Promise<Optional<Picked>> {
    const at = pixelOf(i, x, y);
    return at && pick(i, at);
  }

  /**
   * The world point a drop at window point `(x, y)` of cell `i` lands on: what a pick there hits,
   * else where the view ray meets the ground, else 10 m ahead.
   */
  async function dropPoint(i: number, x: number, y: number): Promise<Vec3> {
    const hit = await pickAt(i, x, y);
    if (hit?.point) return hit.point;
    const camera = cells[i]?.camera;
    const entry = pictureOf(i)?.entry;
    if (!camera || !entry || entry.width === 0 || entry.height === 0) return [0, 0, 0];
    const u = ((x - entry.x) / entry.width) * 2 - 1;
    const v = 1 - ((y - entry.y) / entry.height) * 2;
    return groundPoint(camera, u, v, entry.width / entry.height);
  }

  async function pickClick() {
    const pending = click;
    if (!pending || picking) return;
    const at = pixelOf(pending.cell, pending.x, pending.y);
    if (!at) {
      click = undefined;
      return;
    }
    picking = true;
    const hit = await pick(pending.cell, at);
    picking = false;
    if (hit?.stale && !pending.retried) {
      pending.retried = true;
      options.requestFrame();
      return;
    }
    click = undefined;
    const [id = null] = hit ? await selected([hit], pending.count >= 2, true) : [];
    await select(clicked(options.selection(), id, pending.modifiers));
  }

  async function pickBox(g: Gesture) {
    const a = pixelOf(g.cell, Math.min(g.start[0], g.at[0]), Math.min(g.start[1], g.at[1]));
    const p = pictureOf(g.cell);
    if (!a || !p) return;
    const width = Math.max(1, Math.round(Math.abs(g.at[0] - g.start[0]) * p.scale));
    const height = Math.max(1, Math.round(Math.abs(g.at[1] - g.start[1]) * p.scale));
    const found = await call("render.pick_rect", {
      window: windowOf(g.cell),
      x: a[0],
      y: a[1],
      width,
      height,
    }).catch(() => undefined);
    if (!found) return;
    await select(boxed(options.selection(), await selected(found.entities), g.modifiers));
  }

  async function pickHover() {
    if (hoverPicking) return;
    const key = JSON.stringify(hoverAt ?? null);
    if (key === lastHover) return;
    lastHover = key;
    const at = hoverAt && pixelOf(hoverAt.cell, hoverAt.x, hoverAt.y);
    if (!hoverAt || !at) {
      hovered = [];
      return;
    }
    hoverPicking = true;
    const hit = await pick(hoverAt.cell, at);
    hoverPicking = false;
    // Outlines what a click there selects: the Scene Instance the hit is in, unless drilled into.
    const index = app.lastIndex;
    const e = hit?.entity;
    let root = typeof e === "number" ? (index?.promoted(e) ?? e) : undefined;
    if (root === drilled) root = e ?? undefined;
    hovered = root === undefined ? [] : [root, ...(index?.derived(root) ?? [])];
    options.requestFrame();
  }

  /** Prints the frame stats in the focused cell of the App shown, and in no other App. */
  function printStats(now: number) {
    for (const [of, stats] of [
      [main, mainStats],
      [game, gameStats],
    ] as const) {
      const window = windowOf(focused);
      if (of !== app || !show.stats || !msg || !has(of, window)) stats.hide();
      else stats.frame(now, { window, short: fold.short, msg });
    }
  }

  /** Moves the flying camera by the keys held, WASD across and along, Q and E down and up. */
  function flyFrame(dt: number) {
    const s = options.surface();
    const camera = gesture?.kind === "fly" ? cells[gesture.cell]?.camera : undefined;
    if (!s || !camera || !gesture) return;
    const keys = s.state.pressedKeys;
    const held = (...codes: string[]) => (codes.some((c) => keys.has(c)) ? 1 : 0);
    const axis = (minus: string, plus: string) => held(plus) - held(minus);
    const move: Vec3 = [axis("KeyA", "KeyD"), axis("KeyQ", "KeyE"), axis("KeyS", "KeyW")];
    if (move.every((v) => v === 0)) return;
    const boost =
      (held("ShiftLeft", "ShiftRight") ? 3 : 1) * (held("ControlLeft", "ControlRight") ? 0.25 : 1);
    const step = camera.speed * boost * dt;
    setCamera(gesture.cell, fly(camera, move.map((v) => v * step) as unknown as Vec3));
  }

  let viewAt = -Infinity;
  let reading = false;
  /**
   * Reads the camera main's main Window shows, until main has rendered one; at most every quarter
   * second.
   */
  async function readMain(now: number) {
    if (reading || now - viewAt < STATS_MS) return;
    reading = true;
    viewAt = now;
    const at = reads;
    const info = await call("render.view_info").catch(() => undefined);
    reading = false;
    const view = info?.views.find((v) => v.window === "main");
    if (!view || cells[0]?.camera || at !== reads) return;
    adopt(0, { ...cameraFromView(view.view, view.projection), speed: defaultSpeed });
    options.rebuild();
  }

  /** Sends what changed of the render-side state each cell needs: sizes, cameras, modes, grid, highlights. */
  function syncRender() {
    const s = options.surface();
    const t = theme;
    if (!s || !t) return;
    const shown = windows();
    // main draws nothing meanwhile, nor does an App that takes its place.
    if (app !== main) {
      for (const window of WINDOWS) {
        if (!has(main, window)) continue;
        main.sync(`enabled:${window}`, "render.set_enabled", { window, enabled: false });
      }
    }
    appWindows().forEach((window, i) => {
      const entry = s.tree.findKey(`viewport-cell-${i}`);
      const visible = i < count && entry !== undefined;
      if (visible) {
        const [, , width, height] = snapRect(
          entry.x,
          entry.y,
          entry.width,
          entry.height,
          s.tree.scale,
        );
        if (width > 0 && height > 0) {
          const size = { window, width, height };
          if (!has(app, window)) {
            app.assume(`size:${window}`, size);
            app.sync(`add:${window}`, "render.add_window", size);
          }
          app.sync(`size:${window}`, "render.set_window_size", size);
        }
      }
      if (!has(app, window)) return;
      // main's main Window draws whether its cell shows or not; only Play disabled it.
      const enabled = `enabled:${window}`;
      if (window !== "main" || app.synced(enabled))
        app.sync(enabled, "render.set_enabled", { window, enabled: window === "main" || visible });
      const cell = cells[i] as Cell;
      if (cell.camera) {
        app.sync(`camera:${window}`, "render.set_view_override", {
          window,
          override: viewOverride(cell.camera),
        });
      }
      app.sync(`mode:${window}`, "render.set_view_mode", { window, mode: cell.mode });
      app.sync(
        `screen:${window}`,
        "render.set_screen_layout",
        screenLayout(t, s.tree.scale, window, COMPASS),
      );
      app.sync(`grid:${window}`, "render.set_grid", {
        window,
        grid: show.grid ? { plane: "xz" } : null,
      });
    });
    const g = gizmo();
    const colors = {
      x: [...t.color.gizmo.x],
      y: [...t.color.gizmo.y],
      z: [...t.color.gizmo.z],
      hover: [...t.color.gizmo.hover],
      center: [...GIZMO_CENTER],
    };
    appWindows().forEach((window, i) => {
      if (!has(app, window)) return;
      const view = g && i < count ? lensOf(i) : undefined;
      const handle = grab ? grab.drag.handle : hot?.cell === i ? hot.handle : undefined;
      app.sync(`gizmo:${window}`, "render.debug_draw", {
        layer: `editor.gizmo:${window}`,
        shapes:
          g && view ? gizmoShapes(g, view.lens, view.scale, colors, handle, grab?.drag) : null,
        windows: [window],
      });
    });
    // Refresh and render Volume wireframes via protocol only when the App provides `volume.list`.
    frameTick++;
    if (show.gizmos && volumesAvailable && !readingVolumes && frameTick - volumesFrame >= 4) {
      readingVolumes = true;
      volumesFrame = frameTick;
      const targetApp = app;
      void Promise.all([
        targetApp.call("volume.list", {}),
        targetApp.index().catch(() => undefined),
      ])
        .then(([res, idx]) => {
          if (targetApp !== app) return;
          const prev = cachedVolumes.length;
          cachedVolumes = res.volumes;
          cachedEntityIndex = idx;
          if (res.volumes.length > 0 || prev > 0) options.requestFrame();
        })
        .catch(() => {
          if (targetApp === app) {
            volumesAvailable = false;
            cachedVolumes = [];
            cachedEntityIndex = undefined;
          }
        })
        .finally(() => {
          readingVolumes = false;
        });
    }
    if ((show.gizmos && cachedVolumes.length > 0) || volumesDrawn) {
      const selectedIds = options.selection().ids;
      const selectedSet = new Set<number>();
      for (const id of selectedIds) {
        const num = cachedEntityIndex?.entityOf(id);
        if (num !== undefined) selectedSet.add(num);
      }
      const shapes = show.gizmos ? volumeGizmoShapes(cachedVolumes, selectedSet) : [];
      const activeShapes = shapes.length > 0 ? shapes : null;
      volumesDrawn = activeShapes !== null;
      appWindows().forEach((window) => {
        if (!has(app, window)) return;
        app.sync(`volumes:${window}`, "render.debug_draw", {
          layer: `editor.volumes:${window}`,
          shapes: activeShapes,
          windows: [window],
        });
      });
    }
    // Tokens are sRGB; main writes outline colors into its linear target as they come.
    const color = t.color.viewport;
    const { ids, active } = options.selection();
    const outlined = (of: readonly string[]) => (show.outline ? drawn(of) : []);
    app.sync("highlight:hover", "render.set_highlight", {
      entities: [...hovered],
      layer: "hover",
      order: 0,
      color: [...linearColor(color.hover)],
      windows: shown,
    });
    app.sync("highlight:selection", "render.set_highlight", {
      entities: outlined(ids),
      layer: "selection",
      order: 1,
      color: [...linearColor(color.selection)],
      windows: shown,
    });
    app.sync("highlight:active", "render.set_highlight", {
      entities: outlined(active === null ? [] : [active]),
      layer: "active",
      order: 2,
      color: [...linearColor(color.active)],
      windows: shown,
    });
  }

  /** The cell's camera as it is before a call changes it, so its first change shows. */
  function adopt(i: number, camera: EditorCamera) {
    const window = windowOf(i);
    app.assume(`camera:${window}`, { window, override: viewOverride(camera) });
    (cells[i] as Cell).camera = camera;
  }

  async function frameBox(entities: readonly (string | number)[]): Promise<undefined> {
    const bounds = await call("render.bounds", { entities: [...entities] });
    if (!bounds) throw new Error("Nothing in it draws a box to frame.");
    updateFocused((c) => frame(c, bounds));
    return undefined;
  }

  function setView(view: PresetView | "perspective") {
    const cell = cells[focused] as Cell;
    const camera = cell.camera;
    if (!camera) return;
    if (view === "perspective") {
      if (camera.projection === "perspective") return;
      setCamera(focused, cell.perspective ?? { ...camera, projection: "perspective" });
      cell.perspective = undefined;
      return;
    }
    if (camera.projection === "perspective") cell.perspective = camera;
    setCamera(focused, presetView(camera, view));
  }

  function setCells(next: CellCount) {
    const first = cells[0]?.camera;
    for (let i = 1; i < next; i++) {
      const cell = cells[i] as Cell;
      if (!cell.camera && first) {
        cell.camera = presetView(first, CELL_PRESETS[i - 1] as PresetView);
        cell.mode = defaultMode;
      }
    }
    count = next;
    if (focused >= count) focused = 0;
    options.rebuild();
  }

  /** Lets the user pick one of `ids` from a Quick Pick and runs it. */
  async function pickCommand(ids: readonly string[], placeholder: Text) {
    if (!registry) return;
    const reg = registry;
    const ctx = reg.context("button", true);
    const items = ids.flatMap((id) => {
      const command = reg.get(id);
      return command ? [{ id, label: command.title, value: id }] : [];
    });
    const chosen = await ctx.quickPick({ placeholder, items });
    if (chosen !== undefined) await reg.run(chosen, undefined, "menu", true);
  }

  // ---- UI ----

  const tokens = () => theme as DesignTokens;

  const group = (key: string, name: string, children: readonly UiNode[]) =>
    chromeGroup(tokens(), key, name, children);
  const button = (spec: ChromeButton) => chromeButton(tokens(), spec);
  /** A button that runs the Editor Command `id`. */
  const commandButton = (
    ctx: BuildContext,
    id: string,
    spec: Omit<ChromeButton, "tooltip" | "onClick">,
  ) => button({ ...spec, tooltip: ctx.commandTooltip(id), onClick: () => run(id) });

  const viewTitle = (m: Messages, camera: Optional<EditorCamera>) => {
    const preset = camera && camera.projection === "orthographic" ? presetOf(camera) : undefined;
    if (preset) return VIEWS[preset].title(m);
    return camera?.projection === "orthographic" ? m.viewport.orthographic : m.viewport.perspective;
  };

  function toolsGroup(ctx: BuildContext, more: boolean): UiNode {
    const { msg } = ctx;
    return group("tools", msg.viewport.groupTools, [
      ...TOOLS.map((id) =>
        commandButton(ctx, `tool.${id}`, {
          key: `tool-${id}`,
          icon: TOOL_INFO[id].icon,
          on: tool === id,
        }),
      ),
      ...(more
        ? [
            button({
              key: "more",
              icon: "more",
              tooltip: { title: msg.viewport.more },
              onClick: () =>
                void pickCommand(
                  [
                    "viewport.toggle-space",
                    "viewport.toggle-snap",
                    "viewport.snap-step",
                    "viewport.toggle-angle-snap",
                    "viewport.angle-snap-step",
                  ],
                  (m) => m.viewport.searchCommands,
                ),
            }),
          ]
        : []),
    ]);
  }

  function snappingGroup(ctx: BuildContext): UiNode {
    const { msg } = ctx;
    const local = space === "local";
    return group("snapping", msg.viewport.groupSnapping, [
      commandButton(ctx, "viewport.toggle-space", {
        key: "space",
        icon: local ? "space-local" : "space-world",
        label: local ? msg.viewport.local : msg.viewport.world,
      }),
      commandButton(ctx, "viewport.toggle-snap", {
        key: "snap",
        padding: [0, 2, 0, 8],
        icon: "snap",
        on: snap.enabled,
      }),
      commandButton(ctx, "viewport.snap-step", {
        key: "snap-step",
        padding: [0, 6, 0, 2],
        label: msg.viewport.meters({ value: snap.step }),
        chevron: true,
      }),
      commandButton(ctx, "viewport.toggle-angle-snap", {
        key: "angle-snap",
        padding: [0, 2, 0, 8],
        icon: "snap-angle",
        on: angleSnap.enabled,
      }),
      commandButton(ctx, "viewport.angle-snap-step", {
        key: "angle-step",
        padding: [0, 6, 0, 2],
        label: msg.viewport.degrees({ value: angleSnap.step }),
        chevron: true,
      }),
    ]);
  }

  function cameraGroup(ctx: BuildContext): UiNode {
    const { msg } = ctx;
    return group("camera", msg.viewport.groupCamera, [
      commandButton(ctx, "viewport.view", {
        key: "view",
        label: viewTitle(msg, focusCamera()),
        chevron: true,
      }),
    ]);
  }

  function displayGroup(ctx: BuildContext): UiNode {
    const { msg } = ctx;
    const mode = (cells[focused] as Cell).mode;
    return group("display", msg.viewport.groupDisplay, [
      commandButton(ctx, "viewport.view-mode", {
        key: "view-mode",
        label: VIEW_MODES[mode](msg),
        chevron: true,
      }),
      button({
        key: "show",
        icon: "show-flags",
        chevron: true,
        tooltip: { title: msg.viewport.show },
        onClick: () =>
          void pickCommand(
            SHOW.map((flag) => `viewport.toggle-${flag}`),
            (m) => m.viewport.searchCommands,
          ),
      }),
      commandButton(ctx, "viewport.cells", {
        key: "cells",
        icon: "viewport-cells",
        chevron: true,
      }),
    ]);
  }

  /** Markers of degraded rendering of main. */
  function warningMarkers({ msg }: BuildContext): UiNode[] {
    const t = tokens();
    const { gpu, missingUpscaler } = options.feed;
    const marks = [
      ...(gpu?.software
        ? [
            {
              key: "software",
              title: msg.viewport.softwareTitle,
              hint: msg.viewport.softwareHint({ name: gpu.name }),
            },
          ]
        : []),
      ...(missingUpscaler !== undefined
        ? [
            {
              key: "upscaler",
              title: msg.viewport.upscalerTitle,
              hint: msg.viewport.upscalerHint({ name: missingUpscaler.toUpperCase() }),
            },
          ]
        : []),
    ];
    if (marks.length === 0) return [];
    return [
      group(
        "warnings",
        msg.viewport.groupWarnings,
        marks.map((m) =>
          button({
            key: m.key,
            icon: "warning",
            color: t.color.status.warning,
            tooltip: { title: m.title, description: m.hint },
            onClick: () => {},
          }),
        ),
      ),
    ];
  }

  /** The axis compass: positive axes solid with their letter, negative hollow; a click looks along one. */
  function compass({ msg }: BuildContext, camera: Optional<EditorCamera>): UiNode[] {
    const t = tokens();
    if (!camera) return [];
    const size = fold.short ? 48 : COMPASS;
    const c = size / 2;
    const r = c - 10;
    const f = forwardOf(camera);
    const right: Vec3 = [Math.cos(camera.yaw), 0, -Math.sin(camera.yaw)];
    const up: Vec3 = [
      right[1] * f[2] - right[2] * f[1],
      right[2] * f[0] - right[0] * f[2],
      right[0] * f[1] - right[1] * f[0],
    ];
    const dot = (a: Vec3, b: Vec3) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    const axes = [
      { letter: "X", v: [1, 0, 0] as Vec3, color: t.color.gizmo.x, views: ["right", "left"] },
      { letter: "Y", v: [0, 1, 0] as Vec3, color: t.color.gizmo.y, views: ["top", "bottom"] },
      { letter: "Z", v: [0, 0, 1] as Vec3, color: t.color.gizmo.z, views: ["front", "back"] },
    ] as const;
    const ends = axes.flatMap((a) =>
      [1, -1].map((sign) => ({
        ...a,
        positive: sign > 0,
        x: c + sign * dot(a.v, right) * r,
        y: c - sign * dot(a.v, up) * r,
        // Axes toward the viewer draw last.
        depth: -sign * dot(a.v, f),
        view: a.views[sign > 0 ? 0 : 1] as PresetView,
      })),
    );
    ends.sort((a, b) => a.depth - b.depth);
    // A drag anywhere on it orbits the camera about its pivot; a click on an axis looks along it.
    const turn = (e: UiDragEvent) => {
      const at = cells[focused]?.camera;
      if (at) setCamera(focused, orbit(at, -e.dx * TURN, -e.dy * TURN));
    };
    const lines = ends
      .filter((e) => e.positive)
      .map((e) => ({
        points: [
          [c, c],
          [c + (e.x - c) * 0.7, c + (e.y - c) * 0.7],
        ] as const,
        width: 2,
        color: e.color,
      }));
    return [
      {
        key: "compass",
        style: { position: "absolute", right: 8, bottom: 8, width: size, height: size },
        onDrag: turn,
        vectorPaths: lines,
        children: ends.map((e) => {
          const radius = e.positive ? 7.5 : 5;
          return {
            key: `${e.positive ? "" : "-"}${e.letter}`,
            role: "button" as const,
            name: VIEWS[e.view].command(msg),
            onClick: () => run(`viewport.view-${e.view}`),
            onDrag: turn,
            style: {
              position: "absolute" as const,
              left: e.x - radius,
              top: e.y - radius,
              width: radius * 2,
              height: radius * 2,
              radius,
              alignItems: "center" as const,
              justifyContent: "center" as const,
              color: COMPASS_INK,
              ...(e.positive
                ? { background: e.color }
                : { border: { width: 1.5, color: e.color } }),
            },
            children: e.positive
              ? [
                  {
                    key: "letter",
                    // The axis letters are names in every language.
                    text: verbatim({
                      content: e.letter,
                      style: { family: "ui", size: 11, lineHeight: 12, weight: 600 },
                    }),
                  },
                ]
              : [],
          };
        }),
      },
    ];
  }

  function cellUi(ctx: BuildContext, i: number): UiNode {
    const t = tokens();
    const { msg } = ctx;
    const cell = cells[i] as Cell;
    const isFocused = i === focused;
    const overlays: UiNode[] = [];
    if (isFocused) {
      const narrow = fold.narrow;
      overlays.push({
        key: "top-left",
        style: { position: "absolute", left: 8, top: 8, flexDirection: "row", gap: 4 },
        children: [
          toolsGroup(ctx, narrow >= 1),
          ...(narrow === 0 ? [snappingGroup(ctx)] : []),
          ...(narrow < 2 ? [cameraGroup(ctx)] : []),
        ],
      });
      overlays.push({
        key: "top-right",
        style: { position: "absolute", right: 8, top: 8, flexDirection: "row", gap: 4 },
        children: [
          ...warningMarkers(ctx),
          narrow < 2
            ? displayGroup(ctx)
            : group("display", msg.viewport.groupDisplay, [
                button({
                  key: "more",
                  icon: "more",
                  tooltip: { title: msg.viewport.more },
                  onClick: () =>
                    void pickCommand(
                      [
                        "viewport.view",
                        "viewport.frame-selection",
                        "viewport.view-mode",
                        ...SHOW.map((flag) => `viewport.toggle-${flag}`),
                        "viewport.cells",
                      ],
                      (m) => m.viewport.searchCommands,
                    ),
                }),
              ]),
        ],
      });
      overlays.push(...compass(ctx, cell.camera));
      if (gesture?.kind === "fly" && gesture.cell === i) {
        overlays.push({
          key: "fly-hint",
          pointerEvents: "none",
          style: {
            position: "absolute",
            left: 0,
            right: 0,
            bottom: 16,
            alignItems: "center",
          },
          children: [
            {
              key: "hint",
              style: {
                padding: [4, 8],
                radius: t.radius.sm,
                background: t.color.viewport.chrome,
                backdropBlur: t.blur.viewportChrome,
                color: t.color.text.primary,
              },
              children: [
                {
                  key: "text",
                  text: {
                    content: msg.viewport.flyHint,
                    style: textStyle(t.type.caption),
                  },
                },
              ],
            },
          ],
        });
      }
      const g = gesture;
      if (g?.kind === "box" && g.cell === i && g.moved) {
        const p = pictureOf(i);
        const ox = p?.entry.x ?? 0;
        const oy = p?.entry.y ?? 0;
        overlays.push({
          key: "marquee",
          pointerEvents: "none",
          style: {
            position: "absolute",
            left: Math.min(g.start[0], g.at[0]) - ox,
            top: Math.min(g.start[1], g.at[1]) - oy,
            width: Math.abs(g.at[0] - g.start[0]),
            height: Math.abs(g.at[1] - g.start[1]),
            background: t.color.accent.muted,
            border: { width: t.stroke.hairline, color: t.color.accent.base },
          },
        });
      }
    } else {
      overlays.push({
        key: "top-left",
        style: { position: "absolute", left: 8, top: 8 },
        children: [
          group("label", msg.viewport.groupCamera, [
            button({
              key: "focus",
              name: msg.viewport.cellLabel({
                view: viewTitle(msg, cell.camera),
                mode: VIEW_MODES[cell.mode](msg),
              }),
              label: msg.viewport.cellLabel({
                view: viewTitle(msg, cell.camera),
                mode: VIEW_MODES[cell.mode](msg),
              }),
              tooltip: { title: msg.panels.viewport },
              onClick: () => focusCell(i),
            }),
          ]),
        ],
      });
    }
    return {
      key: `viewport-cell-${i}`,
      role: "image",
      name: msg.panels.viewport,
      focusable: true,
      ...(isFocused && { defaultFocus: true }),
      // `cover` keeps the picture filling its box while a new Window size is on its way.
      image: {
        source: { windowTexture: { app: app.id, window: windowOf(i) } },
        fit: "cover",
      },
      style: {
        position: "relative",
        flexGrow: 1,
        flexBasis: 0,
        minWidth: 0,
        minHeight: 0,
        radius: t.size.island.radius,
        overflow: "clip",
        ...(count > 1 &&
          isFocused && { border: { width: t.stroke.hairline, color: t.color.border.strong } }),
        ...playEdge(t, options.play()),
      },
      // A picture that fills its island draws the ring inside its edge.
      variants: {
        focusVisible: {
          outline: { width: t.stroke.focus, offset: -t.stroke.focus, color: t.color.focus.ring },
        },
      },
      // A drop places into main, which the Play App's picture does not show.
      ...(options.drop && app === main && { drop: options.drop(i) }),
      onPointerDown: (e) => pointerDown(i, e),
      onDrag: (e) => (grab ? dragGrab(e.x, e.y, e.modifiers) : drag(e.x, e.y, e.dx, e.dy)),
      onPointerUp: () => pointerUp(),
      onPointerCancel: () => {
        cancelGrab();
        gesture = undefined;
        options.rebuild();
      },
      // A right press during a Gizmo drag cancels it, as Esc does.
      onCapturePress: (e) => {
        if (e.button === 2) cancelGrab();
      },
      onClick(e) {
        if (pressedGizmo || e.button !== 0 || e.modifiers & ALT) return;
        click = {
          cell: i,
          x: e.x,
          y: e.y,
          modifiers: e.modifiers,
          count: e.clickCount,
          retried: false,
        };
        options.requestFrame();
      },
      onPointerMove(e) {
        if (gesture || grab) return;
        const over = e.targetId === e.nodeId;
        const handle = over ? handleAt(i, e.x, e.y) : undefined;
        hot = handle ? { cell: i, handle } : undefined;
        // The pointer on the Gizmo outlines nothing under it.
        hoverAt = over && !handle ? { cell: i, x: e.x, y: e.y } : undefined;
        options.requestFrame();
      },
      onPointerLeave() {
        hoverAt = undefined;
        hot = undefined;
        options.requestFrame();
      },
      onWheel(e) {
        e.stop();
        const camera = cells[i]?.camera;
        if (!camera || e.dy === 0) return;
        const ticks = -Math.sign(e.dy);
        if (gesture?.kind === "fly") {
          const speed = camera.speed * 1.2 ** ticks;
          setCamera(i, { ...camera, speed: clampSpeed(speed) });
          return;
        }
        const step = ticks * Math.max(camera.distance * 0.1, 0.01);
        const entry = pictureOf(i)?.entry;
        if (!entry || entry.width === 0 || entry.height === 0) {
          setCamera(i, dolly(camera, step));
          return;
        }
        const u = ((e.x - entry.x) / entry.width) * 2 - 1;
        const v = 1 - ((e.y - entry.y) / entry.height) * 2;
        setCamera(i, dollyToward(camera, u, v, entry.width / entry.height, step));
      },
      children: overlays,
    };
  }

  function focusCell(i: number) {
    if (focused === i) return;
    focused = i;
    options.rebuild();
  }

  function pointerDown(i: number, e: UiPointerEvent) {
    if (e.pressedId !== e.nodeId) return;
    focusCell(i);
    const alt = (e.modifiers & ALT) !== 0;
    pressedGizmo = e.button === 0 && !alt && beginGrab(i, e.x, e.y, e.modifiers);
    if (pressedGizmo) return;
    const kind: GestureKind =
      e.button === 2
        ? alt
          ? "dolly"
          : "fly"
        : e.button === 1 || (alt && e.modifiers & SHIFT)
          ? "pan"
          : alt
            ? "orbit"
            : "box";
    gesture = {
      kind,
      cell: i,
      start: [e.x, e.y],
      at: [e.x, e.y],
      modifiers: e.modifiers,
      moved: false,
    };
    hoverAt = undefined;
    const { ids } = options.selection();
    if (kind === "orbit" && ids.length > 0) {
      const g = gesture;
      void call("render.bounds", { entities: drawn(ids) })
        .then((box) => {
          if (box) g.pivot = middleOf(box);
        })
        .catch(() => {});
    }
    if (kind === "fly") {
      e.capture({ pointerLock: true });
      options.rebuild();
    }
    options.requestFrame();
  }

  function drag(x: number, y: number, dx: number, dy: number) {
    const g = gesture;
    if (!g) return;
    g.at = [x, y];
    const camera = cells[g.cell]?.camera;
    switch (g.kind) {
      case "box": {
        const moved = Math.hypot(x - g.start[0], y - g.start[1]) > CLICK_SLOP;
        if (moved || g.moved) {
          g.moved = true;
          options.rebuild();
        }
        return;
      }
      case "fly":
        if (camera) setCamera(g.cell, look(camera, -dx * TURN, -dy * TURN));
        return;
      case "orbit":
        if (camera) setCamera(g.cell, orbit(camera, -dx * TURN, -dy * TURN, g.pivot));
        return;
      case "pan":
        if (camera) {
          const m = metersPerPixel(g.cell, camera);
          setCamera(g.cell, pan(camera, -dx * m, dy * m));
        }
        return;
      case "dolly":
        if (camera) setCamera(g.cell, dolly(camera, -dy * metersPerPixel(g.cell, camera) * 2));
        return;
    }
  }

  function pointerUp() {
    if (grab) {
      if (grab.state === "dragging") void releaseGrab(grab);
      return;
    }
    const g = gesture;
    gesture = undefined;
    if (g?.kind === "box" && g.moved) void pickBox(g);
    // The speed the wheel set while flying is the next session's too.
    const flown = g?.kind === "fly" ? cells[g.cell]?.camera?.speed : undefined;
    if (flown !== undefined && flown !== defaultSpeed) {
      defaultSpeed = flown;
      remember("cameraSpeed", flown);
    }
    if (g?.kind === "fly" || g?.kind === "box") options.rebuild();
  }

  /** The cell size class from the last layout; a change rebuilds with the groups folded or not. */
  function refold() {
    const entry = pictureOf(focused)?.entry;
    if (!entry || entry.width === 0) return;
    const next = {
      narrow: entry.width < NARROWER ? 2 : entry.width < NARROW ? 1 : 0,
      short: entry.height < SHORT,
    };
    if (next.narrow === fold.narrow && next.short === fold.short) return;
    fold = next;
    options.rebuild();
  }

  return {
    /**
     * Takes the stored defaults from the settings' `[viewport]` table, at start and on each edit of
     * it, only the keys that changed since the last read or write; a wrong value is left out, and
     * a deleted key goes back to its default.
     */
    configure(settings: JsonObject): void {
      const table = (settings.viewport ?? {}) as JsonObject;
      const before = stored;
      const changed = (key: string) => JSON.stringify(table[key]) !== JSON.stringify(before[key]);
      stored = table;
      for (const flag of SHOW) {
        const on = table[flag] ?? true;
        if (changed(flag) && typeof on === "boolean") show[flag] = on;
      }
      const mode = table.viewMode ?? "lit";
      if (changed("viewMode") && typeof mode === "string" && mode in VIEW_MODES) {
        defaultMode = mode as ViewMode;
        for (const cell of cells) cell.mode = defaultMode;
      }
      const speed = table.cameraSpeed ?? DEFAULT_SPEED;
      if (changed("cameraSpeed") && typeof speed === "number" && speed > 0) {
        defaultSpeed = clampSpeed(speed);
        for (const cell of cells) {
          if (cell.camera) cell.camera = { ...cell.camera, speed: defaultSpeed };
        }
      }
      options.requestFrame();
      options.rebuild();
    },

    /** The shown App changed, so what the Gizmo read of the selected entities may be out of date. */
    stale(): void {
      changes++;
      options.requestFrame();
    },

    /** Forgets main's cameras, for another Project's. */
    opened(): void {
      for (const cell of [...cells, ...(editing?.cells ?? [])]) cell.camera = undefined;
      viewAt = -Infinity;
    },

    /** Once a frame, after the UI is laid out: flies, picks, and sends what changed to main. */
    frame(dt: number, now: number): void {
      follow();
      // A Selection with nothing inside the drilled instance, as after Escape or a click outside, leaves it.
      if (drilled !== undefined) {
        const index = app.lastIndex;
        const inside = options.selection().ids.some((id) => {
          const e = index?.entityOf(id);
          return e !== undefined && index?.promoted(e) === drilled;
        });
        if (!inside) drilled = undefined;
      }
      refold();
      flyFrame(dt);
      if (gesture?.kind === "fly") options.requestFrame();
      void pickClick();
      if (!gesture && !grab) void pickHover();
      void readSelected();
      pump();
      printStats(now);
      if (!cells[0]?.camera) void readMain(now);
      syncRender();
    },

    /** What a pick at window point `(x, y)` of cell `i` hits; nothing outside its picture. */
    pickAt: (i: number, x: number, y: number): Promise<Optional<Picked>> => pickAt(i, x, y),

    /** The world point a drop at window point `(x, y)` of cell `i` lands on. */
    dropPoint: (i: number, x: number, y: number): Promise<Vec3> => dropPoint(i, x, y),

    /**
     * Where a menu of things to add opens, in window logical pixels, and the world point a drop
     * there lands on: at the pointer over a picture, else in the middle of the focused one. With
     * no picture shown it is the pointer, or the middle of the window while there is none.
     */
    async addPoint(): Promise<{ anchor: readonly [number, number]; at: Vec3 }> {
      const s = options.surface();
      const { pointerX = 0, pointerY = 0 } = s?.state ?? {};
      const pointed = Number.isFinite(pointerX) && Number.isFinite(pointerY);
      const over = windows().findIndex((_, i) => pixelOf(i, pointerX, pointerY) !== undefined);
      const entry = pictureOf(focused)?.entry;
      const middle = entry ?? {
        x: 0,
        y: 0,
        width: s?.tree.width ?? 0,
        height: s?.tree.height ?? 0,
      };
      const anchor: [number, number] =
        over >= 0 || (!entry && pointed)
          ? [pointerX, pointerY]
          : [middle.x + middle.width / 2, middle.y + middle.height / 2];
      return { anchor, at: await dropPoint(over >= 0 ? over : focused, ...anchor) };
    },

    build(ctx: BuildContext): UiNode {
      follow();
      theme = ctx.t;
      msg = ctx.msg;
      const shown = windows().map((_, i) => cellUi(ctx, i));
      const gap = ctx.t.size.island.gap;
      const row = (children: UiNode[], key: string): UiNode => ({
        key,
        style: { flexDirection: "row", gap, flexGrow: 1, flexBasis: 0, minHeight: 0 },
        children,
      });
      return {
        key: "viewport",
        style: { flexDirection: "column", gap, flexGrow: 1, minHeight: 0 },
        children:
          count === 4
            ? [row(shown.slice(0, 2), "row-0"), row(shown.slice(2), "row-1")]
            : [row(shown, "row-0")],
      };
    },

    /** The Context Keys of the Viewport's When Clauses. */
    contextKeys: (): { flying: boolean; viewportTool: ViewportTool } => ({
      flying: gesture?.kind === "fly",
      viewportTool: tool,
    }),

    /** What `editor.state` tells of the Viewport. */
    state(): ViewportState {
      follow();
      return {
        tool,
        space,
        pivot,
        snap: { move: { ...snap }, rotate: { ...angleSnap } },
        show: { ...show },
        focusedCell: focused,
        viewports: windows().map((window, i) => {
          const camera = cells[i]?.camera;
          return {
            app: app.id,
            window,
            mode: (cells[i] as Cell).mode,
            camera: camera
              ? {
                  ...viewOverride(camera),
                  view: camera.projection === "orthographic" ? (presetOf(camera) ?? null) : null,
                  distance: camera.distance,
                  speed: camera.speed,
                }
              : null,
          };
        }),
      };
    },

    register(commands: CommandRegistry): void {
      registry = commands;
      for (const id of TOOLS) {
        const info = TOOL_INFO[id];
        commands.register({
          id: `tool.${id}`,
          title: info.title,
          icon: info.icon,
          description: info.hint,
          checked: () => tool === id,
          run() {
            tool = id;
            options.rebuild();
          },
        });
      }
      commands.register({
        id: "viewport.toggle-space",
        title: (m) => m.viewport.useLocalSpace,
        params: schema.object({ space: schema.optional(schema.enum("world", "local")) }),
        checked: () => space === "local",
        run(_ctx, args: { space?: Optional<"world" | "local"> } = {}) {
          space = args.space ?? (space === "local" ? "world" : "local");
          options.rebuild();
        },
      });
      commands.register({
        id: "viewport.toggle-pivot",
        title: (m) => m.viewport.pivotActive,
        params: schema.object({ active: schema.optional(schema.boolean()) }),
        checked: () => pivot === "active",
        run(_ctx, { active }: { active?: Optional<boolean> }) {
          pivot = (active ?? pivot !== "active") ? "active" : "center";
          options.requestFrame();
        },
      });
      const toggle = (id: string, title: Text, target: { enabled: boolean }) =>
        commands.register({
          id,
          title,
          params: schema.object({ enabled: schema.optional(schema.boolean()) }),
          checked: () => target.enabled,
          run(_ctx, { enabled }: { enabled?: Optional<boolean> }) {
            target.enabled = enabled ?? !target.enabled;
            options.rebuild();
          },
        });
      toggle("viewport.toggle-snap", (m) => m.viewport.snap, snap);
      toggle("viewport.toggle-angle-snap", (m) => m.viewport.angleSnap, angleSnap);
      const stepCommand = (
        id: string,
        title: Text,
        target: { step: number },
        steps: readonly number[],
        label: (m: Messages, value: number) => string,
      ) =>
        commands.register({
          id,
          title,
          params: schema.object({ step: schema.number() }),
          ask: (ctx) =>
            ctx.quickPick({
              placeholder: (m) => m.viewport.searchSteps,
              activeId: String(target.step),
              items: steps.map((step) => ({
                id: String(step),
                label: (m: Messages) => label(m, step),
                value: { step },
              })),
            }),
          run(_ctx, { step }: { step: number }) {
            if (!(step > 0)) throw new Error(`The step must be above 0, not ${step}.`);
            target.step = step;
            options.rebuild();
          },
        });
      stepCommand(
        "viewport.snap-step",
        (m) => m.viewport.snapStep,
        snap,
        SNAP_STEPS,
        (m, value) => m.viewport.meters({ value }),
      );
      stepCommand(
        "viewport.angle-snap-step",
        (m) => m.viewport.angleSnapStep,
        angleSnap,
        ANGLE_STEPS,
        (m, value) => m.viewport.degrees({ value }),
      );

      const viewNames = ["perspective", ...Object.keys(VIEWS)] as const;
      commands.register({
        id: "viewport.view",
        title: (m) => m.viewport.setView,
        params: schema.object({ view: schema.enum(...viewNames) }),
        ask: (ctx) =>
          ctx.quickPick({
            placeholder: (m) => m.viewport.searchViews,
            items: viewNames.map((view) => ({
              id: view,
              label:
                view === "perspective"
                  ? (m: Messages) => m.viewport.perspective
                  : VIEWS[view as PresetView].title,
              value: { view },
            })),
          }),
        run(_ctx, { view }: { view: PresetView | "perspective" }) {
          setView(view);
        },
      });
      for (const [view, info] of Object.entries(VIEWS) as [
        PresetView,
        (typeof VIEWS)[PresetView],
      ][]) {
        commands.register({
          id: `viewport.view-${view}`,
          title: info.command,
          run() {
            setView(view);
          },
        });
      }
      commands.register({
        id: "viewport.toggle-projection",
        title: (m) => m.viewport.toggleProjection,
        checked: () => focusCamera()?.projection === "orthographic",
        run() {
          updateFocused((c) => ({
            ...c,
            projection: c.projection === "perspective" ? "orthographic" : "perspective",
          }));
        },
      });
      commands.register({
        id: "viewport.frame-selection",
        title: (m) => m.viewport.frameSelection,
        run: () => frameBox(drawn(options.selection().ids)),
      });
      commands.register({
        id: "viewport.frame-all",
        title: (m) => m.viewport.frameAll,
        run: () => frameBox(app.cache.hierarchy),
      });
      commands.register({
        id: "viewport.set-camera",
        title: (m) => m.viewport.setCamera,
        params: schema.object({
          cell: schema.optional(schema.integer()),
          translation: schema.array(schema.number()),
          rotation: schema.optional(schema.array(schema.number())),
          projection: schema.optional(schema.enum("perspective", "orthographic")),
          fovY: schema.optional(schema.number()),
          distance: schema.optional(schema.number()),
          speed: schema.optional(schema.number()),
        }),
        run(
          _ctx,
          args: {
            cell?: Optional<number>;
            translation: number[];
            rotation?: Optional<number[]>;
            projection?: Optional<"perspective" | "orthographic">;
            fovY?: Optional<number>;
            distance?: Optional<number>;
            speed?: Optional<number>;
          },
        ) {
          if (args.translation.length !== 3 || (args.rotation && args.rotation.length !== 4)) {
            throw new Error("translation takes 3 numbers and rotation 4.");
          }
          const i = args.cell ?? focused;
          const camera = cells[i]?.camera;
          if (i < 0 || i >= count) throw new Error(`The Viewport has no cell ${i}.`);
          if (!camera) throw new Error("The Viewport has not read main's camera yet.");
          const posed = cameraFromPose(
            camera,
            args.translation as unknown as Vec3,
            args.rotation ?? viewOverride(camera).transform.rotation,
          );
          setCamera(i, {
            ...posed,
            ...(args.projection !== undefined && { projection: args.projection }),
            ...(args.fovY !== undefined && { fovY: args.fovY }),
            ...(args.distance !== undefined && { distance: args.distance }),
            ...(args.speed !== undefined && { speed: args.speed }),
          });
        },
      });

      commands.register({
        id: "viewport.view-mode",
        title: (m) => m.viewport.viewMode,
        params: schema.object({ mode: schema.enum(...(Object.keys(VIEW_MODES) as ViewMode[])) }),
        ask: (ctx) =>
          ctx.quickPick({
            placeholder: (m) => m.viewport.searchViewModes,
            activeId: (cells[focused] as Cell).mode,
            items: (Object.keys(VIEW_MODES) as ViewMode[]).map((mode) => ({
              id: mode,
              label: VIEW_MODES[mode],
              value: { mode },
            })),
          }),
        run(_ctx, { mode }: { mode: ViewMode }) {
          (cells[focused] as Cell).mode = mode;
          defaultMode = mode;
          remember("viewMode", mode);
          options.rebuild();
        },
      });
      for (const flag of SHOW) {
        commands.register({
          id: `viewport.toggle-${flag}`,
          title: SHOW_TITLES[flag],
          params: schema.object({ visible: schema.optional(schema.boolean()) }),
          checked: () => show[flag],
          run(_ctx, { visible }: { visible?: Optional<boolean> }) {
            show[flag] = visible ?? !show[flag];
            remember(flag, show[flag]);
            options.rebuild();
          },
        });
      }
      commands.register({
        id: "viewport.camera-speed",
        title: (m) => m.viewport.setCameraSpeed,
        palette: false,
        params: schema.object({ speed: schema.number() }),
        run(_ctx, { speed }: { speed: number }) {
          if (!(speed > 0)) throw new Error(`The speed must be above 0, not ${speed}.`);
          defaultSpeed = clampSpeed(speed);
          cells.forEach((cell, i) => {
            if (cell.camera) setCamera(i, { ...cell.camera, speed: defaultSpeed });
          });
          remember("cameraSpeed", defaultSpeed);
          options.rebuild();
        },
      });
      commands.register({
        id: "viewport.cells",
        title: (m) => m.viewport.cells,
        params: schema.object({ count: schema.enum(...CELL_COUNTS) }),
        ask: (ctx) =>
          ctx.quickPick({
            placeholder: (m) => m.viewport.searchViews,
            activeId: String(count),
            items: CELL_COUNTS.map((n) => ({
              id: String(n),
              label: (m: Messages) => m.viewport.cellCount({ count: n }),
              value: { count: n },
            })),
          }),
        run(_ctx, { count: next }: { count: CellCount }) {
          setCells(next);
        },
      });
      commands.register({
        id: "viewport.focus-cell",
        title: (m) => m.viewport.focusCell,
        palette: false,
        params: schema.object({ cell: schema.integer(0) }),
        run(_ctx, { cell }: { cell: number }) {
          if (cell < 0 || cell >= count) throw new Error(`The Viewport has no cell ${cell}.`);
          focused = cell;
          options.rebuild();
        },
      });
    },
  };
}

/** The 1 px edge a picture of a Game App has while Play runs or is paused, inside its rounded box. */
export function playEdge(t: DesignTokens, play: EditorState["play"]): Pick<UiStyle, "outline"> {
  if (play === "stopped") return {};
  const width = t.stroke.playEdge;
  return {
    outline: {
      width,
      offset: -width,
      color: play === "running" ? t.color.play.running : t.color.play.paused,
    },
  };
}
