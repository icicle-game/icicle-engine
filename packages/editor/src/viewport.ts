import type { EntityRef } from "@icicle-engine/core/protocol-client";
import { effect } from "@preact/signals";
import {
  cameraFromView,
  type EditorCamera,
  focus,
  orbit,
  pan,
  type ViewInfo,
  viewOverride,
  zoom,
} from "./editor-camera.ts";
import { alongAxis, type Gizmo, gizmoShapes, hitAxis, translateGizmo } from "./gizmo.ts";
import type { Session } from "./panels.tsx";

type View = ViewInfo & { readonly target: "window" | "image"; readonly override: boolean };

/** Radians the camera turns for a pointer moved one pixel. */
const turn = 0.01;

/**
 * Makes `canvas`, where the Edit App presents, the Editor's viewport, through Inspection Methods
 * alone. A click picks the Selection, which is outlined and carries the translate Gizmo; dragging a
 * Gizmo handle moves the Selection along that axis as one Undo Group. The right button orbits the
 * editor camera, the middle button pans it, the wheel zooms it and F focuses it on the Selection.
 * The window is sized to the canvas. On a new build of the App, set it up again with the editor
 * camera it returns, to send that camera and the rest of the render-side state to the new App.
 */
export function controlViewport(
  session: Session,
  canvas: HTMLCanvasElement,
  carried?: EditorCamera,
): () => EditorCamera | undefined {
  const { client, inspect, undo, report } = session;
  /** The View the editor camera looks through, as the last read of `render.view_info` had it. */
  let view: View | undefined;
  let camera = carried;
  /** The window size in pixels. */
  let size = [canvas.width, canvas.height];

  const selectedRef = (): EntityRef | undefined => {
    const s = inspect.selected.value;
    return s && (s.sceneId ?? s.entity);
  };
  const translation = () =>
    (inspect.components.value["icicle.Transform"] as { translation: number[] } | undefined)
      ?.translation;
  /** The Gizmo on the Selection, if it has a Transform: at its world position. */
  const gizmo = (): Gizmo | undefined => {
    const global = inspect.components.value["icicle.GlobalTransform"] as
      | { matrix: number[] }
      | undefined;
    const m = global?.matrix;
    return view && m && translation() && translateGizmo(view, [m[3], m[7], m[11]] as number[]);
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
  const drawGizmo = latest(async () => {
    const { views } = (await client.call("render.view_info")) as { views: View[] };
    view = views.find((v) => v.override) ?? views.find((v) => v.target === "window");
    const g = gizmo();
    await client.call("render.debug_draw", {
      layer: "editor.gizmo",
      shapes: g ? gizmoShapes(g) : null,
    });
  });
  const sendCamera = latest(async () => {
    await client.call("render.set_view_override", { override: camera && viewOverride(camera) });
    drawGizmo();
  });
  const moveCamera = (move: (camera: EditorCamera) => EditorCamera) => {
    if (!view) return;
    camera = move(camera ?? cameraFromView(view));
    sendCamera();
  };

  if (camera) sendCamera();
  effect(() => {
    const s = inspect.selected.value;
    client.call("render.set_highlight", { entities: s ? [s.entity] : [] }).catch(report);
  });
  effect(() => {
    void inspect.components.value;
    drawGizmo();
  });
  let resizing: ReturnType<typeof setTimeout> | undefined;
  new ResizeObserver(() => {
    clearTimeout(resizing);
    resizing = setTimeout(() => resize().catch(report), 100);
  }).observe(canvas);
  async function resize(): Promise<void> {
    const [width, height] = [canvas.clientWidth, canvas.clientHeight].map((v) =>
      Math.round(v * devicePixelRatio),
    ) as [number, number];
    if (width < 1 || height < 1) return;
    await client.call("render.set_window_size", { width, height });
    size = [width, height];
    // The next Step resizes the View, and the Gizmo's handles must keep their length in it.
    setTimeout(drawGizmo, 100);
  }

  /** The window pixel under a pointer. */
  const pixel = (e: MouseEvent) => [
    (e.offsetX * (size[0] as number)) / canvas.clientWidth,
    (e.offsetY * (size[1] as number)) / canvas.clientHeight,
  ];

  canvas.tabIndex = 0;
  canvas.addEventListener("contextmenu", (e) => e.preventDefault());
  canvas.addEventListener("pointerdown", (down) => {
    canvas.setPointerCapture(down.pointerId);
    const from = pixel(down);
    const [grabbed, dragView] = [gizmo(), view];
    const axis = down.button === 0 && grabbed && dragView ? hitAxis(dragView, grabbed, from) : -1;
    const start = translation();
    const entity = selectedRef();
    let last = down;
    let moved = false;
    // The latest position of a drag, written once a frame as one gesture.
    let to: number[] = [];
    const gesture = {};
    const write = latest(() =>
      undo.apply(
        [
          {
            op: "mutate",
            entity: entity as EntityRef,
            components: { "icicle.Transform": { translation: to } },
          },
        ],
        gesture,
      ),
    );
    const move = (e: PointerEvent) => {
      const [dx, dy] = [e.clientX - last.clientX, e.clientY - last.clientY];
      last = e;
      moved ||= Math.hypot(e.clientX - down.clientX, e.clientY - down.clientY) >= 3;
      if (!moved) return;
      if (down.button === 2) moveCamera((c) => orbit(c, -dx * turn, -dy * turn));
      if (down.button === 1) moveCamera((c) => pan(c, dx, dy, canvas.clientHeight));
      if (axis >= 0 && grabbed && dragView && start) {
        // shortcut: adds world-axis meters to the local translation, which is exact only without a
        // rotated or scaled parent; map through the parent's GlobalTransform once Gizmos have local axes.
        const along = (p: number[]) => alongAxis(dragView, grabbed, axis, p);
        to = start.map((v, i) => (i === axis ? v + along(pixel(e)) - along(from) : v));
        write();
      }
    };
    const up = () => {
      canvas.removeEventListener("pointermove", move);
      canvas.removeEventListener("pointerup", up);
      if (down.button === 0 && !moved) pick(from).catch(report);
    };
    canvas.addEventListener("pointermove", move);
    canvas.addEventListener("pointerup", up);
  });
  canvas.addEventListener(
    "wheel",
    (e) => {
      e.preventDefault();
      moveCamera((c) => zoom(c, Math.exp(e.deltaY * 0.001)));
    },
    { passive: false },
  );
  canvas.addEventListener("keydown", (e) => {
    if (e.key === "f") focusSelection().catch(report);
  });

  return () => camera;

  async function pick([x, y]: number[]): Promise<void> {
    const picked = (await client.call("render.pick", {
      x: Math.floor(x as number),
      y: Math.floor(y as number),
    })) as { entity: number | null } | null;
    await inspect.select(picked?.entity ?? undefined);
  }

  async function focusSelection(): Promise<void> {
    const entity = selectedRef();
    if (entity === undefined) return;
    const box = (await client.call("render.bounds", { entities: [entity] })) as {
      min: number[];
      max: number[];
    } | null;
    if (box) moveCamera((c) => focus(c, box));
  }
}
