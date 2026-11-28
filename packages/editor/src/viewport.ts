import {
  type ComponentValues,
  type EntityInfo,
  type EntityRef,
  IcicleError,
  type InspectionClient,
  type Nullable,
  type Optional,
  type UpscaleQuality,
} from "@icicle-engine/core/protocol-client";
import { createEffect, onCleanup, untrack } from "solid-js";
import type { Session } from "./app-sessions.ts";
import { dropAsset } from "./asset-drop.ts";
import { type DroppedAsset, dragged } from "./drag.ts";
import { dropPoint } from "./drop-point.ts";
import {
  cameraFromView,
  defaultCamera,
  type EditorCamera,
  focus,
  gridPlane,
  orbit,
  type Preset,
  pan,
  presetCamera,
  type ViewInfo,
  viewOverride,
  zoom,
} from "./editor-camera.ts";
import { topmost } from "./entity-tree.ts";
import {
  applyChange,
  type Change,
  dragChange,
  type Gizmo,
  type GizmoAxes,
  type GizmoMode,
  gizmoOn,
  gizmoShapes,
  type Handle,
  hitHandle,
  selectionPivot,
  type Transform,
} from "./gizmo.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import type { SnapSteps } from "./snap.ts";

/** A View as `render.view_info` gives it: on a Window, or none for an image's. */
type View = ViewInfo & {
  readonly window: Nullable<string>;
  readonly override: boolean;
  readonly path: string;
};

/** Each View Mode's title, in the order `render.set_view_mode` lists them. */
export const viewModeTitles = {
  lit: (msg: Messages): string => msg.commands.viewModeLit,
  unlit: (msg: Messages): string => msg.commands.viewModeUnlit,
  lighting: (msg: Messages): string => msg.commands.viewModeLighting,
  wireframe: (msg: Messages): string => msg.commands.viewModeWireframe,
  litWireframe: (msg: Messages): string => msg.commands.viewModeLitWireframe,
  normals: (msg: Messages): string => msg.commands.viewModeNormals,
  depth: (msg: Messages): string => msg.commands.viewModeDepth,
  instances: (msg: Messages): string => msg.commands.viewModeInstances,
  clusters: (msg: Messages): string => msg.commands.viewModeClusters,
  lod: (msg: Messages): string => msg.commands.viewModeLod,
  triangles: (msg: Messages): string => msg.commands.viewModeTriangles,
  giIrradiance: (msg: Messages): string => msg.commands.viewModeGiIrradiance,
  giProbes: (msg: Messages): string => msg.commands.viewModeGiProbes,
  globalSdf: (msg: Messages): string => msg.commands.viewModeGlobalSdf,
  motionVectors: (msg: Messages): string => msg.commands.viewModeMotionVectors,
  reactiveMask: (msg: Messages): string => msg.commands.viewModeReactiveMask,
};

/** What the viewport's View renders instead of its lit image; `lit` is the normal image. */
export type ViewMode = keyof typeof viewModeTitles;

export const viewModes = Object.keys(viewModeTitles) as ViewMode[];

/** Each Upscaling backend option shown in the Viewport header menu. */
export const upscalingBackendTitles = {
  off: (msg: Messages): string => msg.commands.viewUpscalingOff,
  auto: (msg: Messages): string => msg.commands.viewUpscalingAuto,
  wgslFsr: (msg: Messages): string => msg.commands.viewUpscalingWgslFsr,
  wgslFsr1: (msg: Messages): string => msg.commands.viewUpscalingWgslFsr1,
  xess: (msg: Messages): string => msg.commands.viewUpscalingXess,
  dlss: (msg: Messages): string => msg.commands.viewUpscalingDlss,
  fsr4: (msg: Messages): string => msg.commands.viewUpscalingFsr4,
  fsr3: (msg: Messages): string => msg.commands.viewUpscalingFsr3,
  directsr: (msg: Messages): string => msg.commands.viewUpscalingDirectsr,
  metalfx: (msg: Messages): string => msg.commands.viewUpscalingMetalfx,
};

export type UpscalingBackendChoice = keyof typeof upscalingBackendTitles;
export const upscalingBackends = Object.keys(upscalingBackendTitles) as UpscalingBackendChoice[];

const backendRpcName: Readonly<Record<Exclude<UpscalingBackendChoice, "off">, string>> = {
  auto: "auto",
  wgslFsr: "wgsl-fsr",
  wgslFsr1: "wgsl-fsr1",
  xess: "xess",
  dlss: "dlss",
  fsr4: "fsr4",
  fsr3: "fsr3",
  directsr: "directsr",
  metalfx: "metalfx",
};

/** Each Upscaling quality preset shown in the Viewport header menu. */
export const upscalingQualityTitles: Readonly<Record<UpscaleQuality, (msg: Messages) => string>> = {
  nativeAA: (msg: Messages): string => msg.commands.viewUpscalingQualityNativeAA,
  ultraQuality: (msg: Messages): string => msg.commands.viewUpscalingQualityUltraQuality,
  quality: (msg: Messages): string => msg.commands.viewUpscalingQualityQuality,
  balanced: (msg: Messages): string => msg.commands.viewUpscalingQualityBalanced,
  performance: (msg: Messages): string => msg.commands.viewUpscalingQualityPerformance,
  ultraPerformance: (msg: Messages): string => msg.commands.viewUpscalingQualityUltraPerformance,
};

export const upscalingQualities = Object.keys(upscalingQualityTitles) as UpscaleQuality[];

export interface ViewportUpscaling {
  readonly backend: UpscalingBackendChoice;
  readonly quality: UpscaleQuality;
}

export const defaultViewportUpscaling: ViewportUpscaling = {
  backend: "off",
  quality: "quality",
};

export interface ViewportControl {
  /** The editor camera, none until the user first moves it. */
  camera(): Optional<EditorCamera>;
  /** The camera it looks through now: the editor camera, or else its View's. */
  looking(): Optional<EditorCamera>;
  /** The perspective camera the perspective preset goes back to, if it left one. */
  perspective(): Optional<EditorCamera>;
  focusSelection(): Promise<void>;
  /** Drops `asset` at the middle of the window, as a drag let go there does. */
  place(asset: DroppedAsset): Promise<void>;
  /** Hears that the window is now `size` pixels. */
  resized(size: readonly number[]): void;
}

/**
 * Keeps the Window `window` of the App `client` reaches as many device pixels as `canvas` shows,
 * once the canvas has stayed one size for 100 ms; `resized` hears each size sent.
 * Call it under a reactive owner: it stops with that owner.
 */
export function fitWindow(
  client: Pick<InspectionClient, "call">,
  canvas: HTMLCanvasElement,
  window: string,
  report: (error: Error) => void,
  resized?: (size: readonly number[]) => void,
): void {
  let resizing: Optional<ReturnType<typeof setTimeout>>;
  // The canvas's own window, which a panel moved out to a window of its own would change.
  const win = canvas.ownerDocument.defaultView as typeof globalThis;
  const resizes = new win.ResizeObserver(() => {
    clearTimeout(resizing);
    resizing = setTimeout(() => resize().catch(report), 100);
  });
  resizes.observe(canvas);
  onCleanup(() => {
    clearTimeout(resizing);
    resizes.disconnect();
  });
  async function resize(): Promise<void> {
    const size = [canvas.clientWidth, canvas.clientHeight].map((v) =>
      Math.round(v * win.devicePixelRatio),
    ) as [number, number];
    if (size[0] < 1 || size[1] < 1) return;
    await client.call("render.set_window_size", { window, width: size[0], height: size[1] });
    resized?.(size);
  }
}

/** Radians the camera turns for a pointer moved one pixel. */
const turn = 0.01;

/**
 * Keeps the App's Highlight on the Selection, and its Render Hiding on what the Editor hides in
 * the viewport and the tree it applies to, for every Window alike. Given `windows`, as for the
 * Play App, the Highlight shows on those Windows alone and the Render Hiding is left as it is.
 * Call it under a reactive owner: what it watches stops with that owner.
 */
export function showSelection(session: Session, windows?: string[]): void {
  const { client, inspect, hiding, tree, report } = session;
  const error = (e: unknown) => report(e as Error);
  createEffect(inspect.selection, {
    effect: (s) => {
      const entities = s.map((e) => e.entity);
      client
        .call("render.set_highlight", windows ? { entities, windows } : { entities })
        .catch(report);
    },
    error,
  });
  if (windows || !hiding) return;
  let hidden = "";
  createEffect(() => hiding.setHiddenParams(tree.entities()), {
    effect: (params) => {
      const sent = JSON.stringify(params);
      if (sent === hidden) return;
      hidden = sent;
      client.call("render.set_hidden", params).catch((e) => {
        // An Entity despawned before the tree heard of it: the tree's change sends again.
        if (!(e instanceof IcicleError && e.kind === "icicle.no_entity")) report(e);
      });
    },
    error,
  });
}

/**
 * Makes `canvas`, where the Edit App presents its Window `window`, a Viewport, through Inspection
 * Methods alone. A click picks the Selection, and with Shift or Mod adds to it or takes from it; an
 * Asset dragged from the asset browser and let go spawns an Entity where it lands, or gives itself
 * to the Entity under it. The Selection carries the Gizmo in `mode`, none for Select, at the mean
 * of its world positions. Dragging a Gizmo handle moves, turns about that pivot, or scales each
 * selected Entity, one under another selected one going along with it, as one Undo Group, and the
 * handle under the pointer or dragged shows lighter; `axes` says whether the handles run along the
 * world's axes or the Active Entity's own,
 * though scale always runs along its own; a drag goes whole steps of what `snap` gives for the keys
 * held at each move, none for a free drag. The right button orbits the editor camera, or pans an
 * orthographic one, the middle button pans it, the wheel zooms it, and `focusSelection` points it
 * at the Active Entity. The editor camera looks through `preset`, from `carried` where given,
 * or else the Window's Camera or, with none, a default one; on the perspective preset it starts as
 * `carried` is, and a change back to that preset goes back to the last perspective camera,
 * `perspective` at first. The View the editor camera looks through
 * renders in `viewMode`, and draws the ground grid while `grid` is on, across what the preset looks
 * at. On a new build of the App, set it up again with its editor camera as
 * `carried` and its `perspective`, to send that camera and the rest of the Window's render-side
 * state to the new App.
 * Call it under a reactive owner: what it watches stops with that owner.
 */
export function controlViewport(
  session: Session,
  canvas: HTMLCanvasElement,
  {
    window,
    axes,
    mode,
    preset,
    viewMode,
    upscaling,
    onUpscalingApplied,
    onUpscalingError,
    snap,
    grid,
    carried,
    perspective,
    mac,
  }: {
    window: string;
    /** Whether ⌘ rather than Ctrl toggles what a click picks in the Selection. */
    mac: boolean;
    axes: () => GizmoAxes;
    mode: () => GizmoMode;
    preset: () => Preset;
    viewMode: () => ViewMode;
    upscaling?: Optional<() => ViewportUpscaling>;
    onUpscalingApplied?: Optional<() => void>;
    onUpscalingError?: Optional<(previous: ViewportUpscaling, error: Error) => void>;
    snap: (keys: PointerEvent) => Optional<SnapSteps>;
    grid: () => boolean;
    carried?: Optional<EditorCamera>;
    perspective?: Optional<EditorCamera>;
  },
): ViewportControl {
  const { client, inspect, undo, report, tree } = session;
  /** The View the editor camera looks through, as the last read of `render.view_info` had it. */
  let view: Optional<View>;
  let camera = carried;
  /** The window size in pixels. */
  let size: number[] = [canvas.width, canvas.height];

  const selectedRef = (): Optional<EntityRef> => {
    const s = inspect.selected();
    return s && (s.sceneId ?? s.entity);
  };
  const matrixOf = (components: ComponentValues) =>
    (components["icicle.GlobalTransform"] as { matrix: number[] }).matrix;
  /** The selected Entities with a Transform, in Selection order, with their Components. */
  const withTransform = (): { info: EntityInfo; components: ComponentValues }[] => {
    const values = inspect.values();
    return inspect.selection().flatMap((info) => {
      const components = values.get(info.entity);
      return components?.["icicle.Transform"] && components["icicle.GlobalTransform"]
        ? [{ info, components }]
        : [];
    });
  };
  /**
   * Those a Gizmo drag changes: the selected Entities with a Transform, but none under another of
   * them, which it carries along.
   */
  const targets = () => {
    const all = withTransform();
    const moving = new Set(
      topmost(
        all.map((t) => t.info),
        tree.entities(),
      ).map((e) => e.entity),
    );
    return all.filter((t) => moving.has(t.info.entity));
  };
  /**
   * The Gizmo of the Selection, if one has a Transform and the mode has one: at the mean of their
   * world positions, along the axes of the last of them selected.
   */
  const gizmo = (): Optional<Gizmo> => {
    const all = withTransform();
    const [g, last] = [mode(), all.at(-1)];
    return view && last && g !== "none"
      ? gizmoOn(
          g,
          view,
          matrixOf(last.components),
          axes(),
          selectionPivot(all.map((t) => matrixOf(t.components))),
        )
      : undefined;
  };
  /** The handle under the pointer, or the one dragged. */
  let hot: Optional<Handle>;
  /** The GlobalTransform matrix of the parent of an Entity with `of`, or none for a root. */
  const parentMatrix = async (of: ComponentValues): Promise<Optional<number[]>> => {
    const parent = (of["icicle.ChildOf"] as Optional<{ parent: number }>)?.parent;
    if (parent === undefined) return undefined;
    const { components } = await client.call("world.get_components", { entity: parent });
    // A parent without a Transform leaves its child a root.
    return components["icicle.Transform"] ? matrixOf(components) : undefined;
  };

  /**
   * A call made now, or if one is under way, once more after it, however often it was asked for
   * meanwhile. Chromium delivers pointer and wheel events once a frame, so this is at most one call
   * a frame, never a queue of stale ones.
   */
  const latest = (send: () => Promise<unknown>) => {
    let running = false;
    let again = false;
    const run = (): void => {
      if (running) {
        again = true;
        return;
      }
      running = true;
      send()
        .catch(report)
        .finally(() => {
          running = false;
          if (again) {
            again = false;
            run();
          }
        });
    };
    return run;
  };
  /** `from` as `to` looks through it, remembering a perspective camera it leaves. */
  const toPreset = (from: EditorCamera, to: Preset) => {
    if (from.projection.kind === "perspective" && to !== "perspective") perspective = from;
    return presetCamera(from, to, perspective);
  };
  /** The ground grid last sent, as JSON. */
  let gridSent: Optional<string>;
  /** How many times running the Window has been found with no View; a resize starts over. */
  let looks = 0;
  let looking: Optional<ReturnType<typeof setTimeout>>;
  onCleanup(() => clearTimeout(looking));
  /**
   * Reads the Window's View. A Window just shown, or a paused App's before its Redraw, has no View
   * yet: look again, for 5 s, then each second while it is enabled, as its first frame may take
   * long to compile. A disabled Window is looked at again when it next resizes, as it does when it
   * shows.
   */
  const look = async (): Promise<void> => {
    const { views, windows } = (await client.call("render.view_info")) as {
      views: View[];
      windows: { id: string; enabled: boolean }[];
    };
    const mine = views.filter((v) => v.window === window);
    view = mine.find((v) => v.override) ?? mine[0];
    clearTimeout(looking);
    looks = view ? 0 : looks + 1;
    const enabled = windows.some((w) => w.id === window && w.enabled);
    if (!view && (looks <= 50 || enabled)) {
      looking = setTimeout(drawGizmo, looks <= 50 ? 100 : 1000);
    }
  };
  /** The View, looking once more when the last look found none: a drop need not wait for the next. */
  const viewNow = async (): Promise<Optional<View>> => {
    if (view) return view;
    await look();
    if (view) drawGizmo();
    return view;
  };
  // Along with the Gizmo, the grid follows the View: its Render Path and the preset it looks through.
  const drawGizmo = latest(async () => {
    await look();
    if (!camera && (!view || preset() !== "perspective")) {
      // Nothing renders to the window until an editor camera does, nor along an axis.
      camera = toPreset(view ? cameraFromView(view) : defaultCamera, preset());
      sendCamera();
      return;
    }
    const plane = grid() && view && gridPlane(preset(), view.path);
    const wanted = plane ? { plane } : null;
    if (JSON.stringify(wanted) !== gridSent) {
      await client.call("render.set_grid", { window, grid: wanted });
      gridSent = JSON.stringify(wanted);
    }
    const g = gizmo();
    await client.call("render.debug_draw", {
      layer: `editor.gizmo/${window}`,
      windows: [window],
      shapes: g && view ? gizmoShapes(g, view, hot) : null,
    });
  });
  const sendCamera = latest(async () => {
    await client.call("render.set_view_override", {
      window,
      override: camera && viewOverride(camera),
    });
    drawGizmo();
  });
  const moveCamera = (move: (camera: EditorCamera) => EditorCamera) => {
    const from = camera ?? (view && cameraFromView(view));
    if (!from) return;
    camera = move(from);
    sendCamera();
  };

  const error = (e: unknown) => report(e as Error);
  /** The preset the editor camera last looked through; none before the first. */
  let applied: Optional<Preset>;
  createEffect(preset, {
    effect: (to) => {
      const first = applied === undefined;
      applied = to;
      // A carried camera stays as it is in perspective, even one an orthographic Camera left.
      // With no camera yet, the View that drawGizmo reads first decides it.
      if (first && to === "perspective") {
        if (camera) sendCamera();
      } else moveCamera((from) => toPreset(from, to));
    },
    error,
  });
  createEffect(
    () => {
      inspect.values();
      axes();
      mode();
      grid();
    },
    { effect: drawGizmo, error },
  );
  // shortcut: the Editor's View Mode wins; one an agent sets on the Edit App shows in the menu only
  // after the user next picks one. Read render.view_info's mode if that starts to matter.
  createEffect(viewMode, {
    effect: (mode) => {
      client.call("render.set_view_mode", { window, mode }).catch(report);
    },
    error,
  });
  let upscalingTouched = false;
  let lastAppliedUpscaling: ViewportUpscaling = upscaling
    ? untrack(upscaling)
    : defaultViewportUpscaling;
  let revertingUpscaling = false;
  let upscalingSeq = 0;
  if (upscaling) {
    createEffect(upscaling, {
      effect: (setting) => {
        if (revertingUpscaling) {
          revertingUpscaling = false;
          return;
        }
        if (
          setting.backend === lastAppliedUpscaling.backend &&
          setting.quality === lastAppliedUpscaling.quality
        ) {
          return;
        }
        if (!upscalingTouched && setting.backend === "off") return;
        upscalingTouched = true;
        const seq = ++upscalingSeq;
        client
          .call(
            "render.set_upscaling",
            setting.backend === "off"
              ? { window, enabled: false }
              : {
                  window,
                  enabled: true,
                  backend: backendRpcName[setting.backend],
                  quality: setting.quality,
                  sharpness: 0.35,
                },
          )
          .then(
            () => {
              lastAppliedUpscaling = setting;
              if (seq === upscalingSeq) onUpscalingApplied?.();
            },
            (e) => {
              if (seq !== upscalingSeq) return;
              const err = e instanceof Error ? e : new Error(String(e));
              if (onUpscalingError) {
                revertingUpscaling = true;
                onUpscalingError(lastAppliedUpscaling, err);
              } else {
                report(err);
              }
            },
          );
      },
      error,
    });
  }
  let redrawing: Optional<ReturnType<typeof setTimeout>>;
  onCleanup(() => clearTimeout(redrawing));

  /** The window pixel under a pointer. */
  const pixel = (e: MouseEvent) => [
    (e.offsetX * (size[0] as number)) / canvas.clientWidth,
    (e.offsetY * (size[1] as number)) / canvas.clientHeight,
  ];

  canvas.tabIndex = 0;
  canvas.addEventListener("contextmenu", (e) => e.preventDefault());
  /** Lightens the handle under a pointer moved with no button down, if that changed. */
  const hover = (e: PointerEvent) => {
    if (e.buttons) return;
    const [g, v] = [gizmo(), view];
    const under = g && v ? hitHandle(v, g, pixel(e)) : undefined;
    if (JSON.stringify(under) === JSON.stringify(hot)) return;
    hot = under;
    drawGizmo();
  };
  canvas.addEventListener("pointermove", hover);
  canvas.addEventListener("pointerdown", (down) => {
    canvas.setPointerCapture(down.pointerId);
    const from = pixel(down);
    const [grabbed, dragView] = [gizmo(), view];
    const handle =
      down.button === 0 && grabbed && dragView ? hitHandle(dragView, grabbed, from) : undefined;
    if (handle) hot = handle;
    const moving = handle ? targets() : [];
    let last = down;
    let moved = false;
    // What a drag has done to the Selection, written once a frame as one gesture.
    let change: Optional<Change>;
    let parents: Optional<Promise<Optional<number[]>[]>>;
    const gesture = {};
    const write = latest(async () => {
      parents ??= Promise.all(moving.map((t) => parentMatrix(t.components)));
      const matrices = await parents;
      const pivot = (grabbed as Gizmo).origin;
      const ops = moving.map(({ info, components }, i) => {
        const at = matrixOf(components);
        // One Entity turns in place; several turn about their pivot too.
        const fromPivot =
          moving.length > 1
            ? [at[3], at[7], at[11]].map((v, k) => (v as number) - (pivot[k] as number))
            : undefined;
        const start = components["icicle.Transform"] as unknown as Transform;
        const fields = applyChange(start, matrices[i], change as Change, fromPivot);
        return {
          op: "mutate" as const,
          entity: info.sceneId ?? info.entity,
          components: { "icicle.Transform": fields },
        };
      });
      await undo.apply(ops, gesture);
    });
    const move = (e: PointerEvent) => {
      const [dx, dy] = [e.clientX - last.clientX, e.clientY - last.clientY];
      last = e;
      moved ||= Math.hypot(e.clientX - down.clientX, e.clientY - down.clientY) >= 3;
      if (!moved) return;
      if (down.button === 1 || down.button === 2) {
        moveCamera((c) =>
          down.button === 2 && c.projection.kind === "perspective"
            ? orbit(c, -dx * turn, -dy * turn)
            : pan(c, dx, dy, canvas.clientHeight),
        );
      }
      if (handle && grabbed && dragView && moving.length > 0) {
        change = dragChange(dragView, grabbed, handle, from, pixel(e), snap(e));
        write();
      }
    };
    const up = () => {
      canvas.removeEventListener("pointermove", move);
      canvas.removeEventListener("pointerup", up);
      if (handle) {
        hot = undefined;
        drawGizmo();
      }
      const toggle = down.shiftKey || (mac ? down.metaKey : down.ctrlKey);
      if (down.button === 0 && !moved) pick(from, toggle).catch(report);
    };
    canvas.addEventListener("pointermove", move);
    canvas.addEventListener("pointerup", up);
  });
  canvas.addEventListener("dragover", (e) => {
    if (dragged.get()?.kind === "asset") e.preventDefault();
  });
  canvas.addEventListener("drop", (e) => {
    const drag = dragged.get();
    if (drag?.kind !== "asset") return;
    e.preventDefault();
    const at = pixel(e);
    drag.asset.then((asset) => asset && drop(asset, at)).catch(report);
  });
  canvas.addEventListener(
    "wheel",
    (e) => {
      e.preventDefault();
      moveCamera((c) => zoom(c, Math.exp(e.deltaY * 0.001)));
    },
    { passive: false },
  );

  return {
    camera: () => camera,
    looking: () => camera ?? (view && cameraFromView(view)),
    perspective: () => perspective,
    focusSelection,
    async place(asset) {
      const [x = 0, y = 0, w = 0, h = 0] = (await viewNow())?.viewport ?? [];
      await drop(asset, [x + w / 2, y + h / 2]);
    },
    resized(to) {
      size = [...to];
      looks = 0;
      // The next Step resizes the View, and the Gizmo's handles must keep their length in it.
      clearTimeout(redrawing);
      redrawing = setTimeout(drawGizmo, 100);
    },
  };

  /** Selects the Entity at the pixel alone, or with `toggle` adds it to the Selection or takes it out. */
  async function pick([x, y]: number[], toggle: boolean): Promise<void> {
    const picked = (await client.call("render.pick", {
      window,
      x: Math.floor(x as number),
      y: Math.floor(y as number),
    })) as Nullable<{ entity: Nullable<number> }>;
    const entity = picked?.entity ?? undefined;
    if (!toggle) return inspect.select(entity);
    if (entity === undefined) return;
    const was = inspect.selection().map((e) => e.entity);
    await inspect.select(was.includes(entity) ? was.filter((e) => e !== entity) : [...was, entity]);
  }

  /**
   * Drops `asset` at the window pixel: on the Entity there, landing on its surface where the View
   * has depth, else on the ground grid's plane, else at the editor camera's pivot distance.
   */
  async function drop(asset: DroppedAsset, [x, y]: number[]): Promise<void> {
    const v = await viewNow();
    const looks = camera ?? (v && cameraFromView(v));
    if (!v || !looks) return;
    const picked = (await client.call("render.pick", {
      window,
      x: Math.floor(x as number),
      y: Math.floor(y as number),
    })) as Nullable<{ entity: Nullable<number>; point?: number[] }>;
    const at = dropPoint(
      v,
      [x as number, y as number],
      picked?.point,
      gridPlane(preset(), v.path),
      looks.distance,
    );
    await dropAsset(session, asset, { on: picked?.entity ?? undefined, place: { at } });
  }

  async function focusSelection(): Promise<void> {
    const entity = selectedRef();
    if (entity === undefined) return;
    const box = (await client.call("render.bounds", { entities: [entity] })) as Nullable<{
      min: number[];
      max: number[];
    }>;
    if (box) moveCamera((c) => focus(c, box));
  }
}
