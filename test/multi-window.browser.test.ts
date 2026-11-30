import { createInspectionClient } from "@icicle-engine/core/protocol-client";
import { connect, openProject } from "@icicle-engine/host-browser";
import { beforeAll, expect, test } from "vitest";
import { page } from "vitest/browser";

const added = ["viewport-2", "viewport-3", "viewport-4"];
const all = ["main", ...added];
/** Where the page puts each Window's canvas, as an Editor's viewport Panel does. */
const frames = document.createElement("div");
const host = createInspectionClient(connect());
let edit: ReturnType<typeof createInspectionClient>;

const canvasOf = (window: string) =>
  frames.querySelector(`canvas[data-window="${window}"]`) as HTMLCanvasElement;

/** The canvas's pixels as the page shows them, and how many distinct colors they hold. */
async function shown(window: string): Promise<{ pixels: string; colors: number }> {
  const base64 = await page.screenshot({ element: canvasOf(window), save: false });
  const png = Uint8Array.from(atob(base64), (c) => c.charCodeAt(0));
  const image = await createImageBitmap(new Blob([png], { type: "image/png" }));
  const context = new OffscreenCanvas(image.width, image.height).getContext("2d");
  context?.drawImage(image, 0, 0);
  const data = context?.getImageData(0, 0, image.width, image.height).data ?? [];
  const seen = new Set<string>();
  for (let i = 0; i < data.length; i += 4) seen.add(data.slice(i, i + 3).join());
  return { pixels: data.join(), colors: seen.size };
}

/** Looks down -Z from 3 m, `x` meters to the side. */
const from = (x: number) => ({
  transform: { translation: [x, 0, 3], rotation: [0, 0, 0, 1] },
  projection: { kind: "perspective" as const, near: 0.1, far: 100 },
});

/** A red square and a green diagonal at the origin, drawn in every Window. */
const mark = () =>
  edit.call("render.debug_draw", {
    layer: "acme.marks",
    shapes: [
      {
        kind: "polyline",
        points: [
          [-1, -1, 0],
          [1, -1, 0],
          [1, 1, 0],
          [-1, 1, 0],
        ],
        closed: true,
        color: [1, 0, 0, 1],
      },
      {
        kind: "polyline",
        points: [
          [-1, -1, 0],
          [1, 1, 0],
        ],
        color: [0, 1, 0, 1],
      },
    ],
  });

beforeAll(async () => {
  document.body.append(frames);
  await openProject({
    root: "/test/windows-project/",
    // A new canvas for each Window, in place of the one it had, as an Editor's viewport makes them.
    canvas(_, window) {
      canvasOf(window)?.remove();
      const canvas = Object.assign(document.createElement("canvas"), { width: 32, height: 24 });
      canvas.dataset.window = window;
      frames.append(canvas);
      return canvas;
    },
  });
  await host.call("host.create_app", { appId: "edit", mode: "edit" });
  edit = createInspectionClient(connect("edit"));
  await mark();
});

test("host.add_window gives the App a canvas per Window: four Views on four canvases, each its own and none blank", async () => {
  for (const window of added) {
    expect(await host.call("host.add_window", { appId: "edit", window })).toBe(null);
  }
  expect(await host.call("host.add_window", { appId: "edit", window: "viewport-2" })).toBe(null);
  expect(frames.querySelectorAll("canvas")).toHaveLength(4);
  for (const [i, window] of all.entries()) {
    await edit.call("render.set_view_override", { window, override: from(i * 0.4) });
  }
  expect((await edit.call("render.view_info", {})).windows).toEqual(
    all.map((id) => ({
      id,
      size: [32, 24],
      enabled: true,
      presented: true,
      grid: null,
      upscaling: { enabled: false, backend: "auto", quality: "quality", sharpness: 0 },
    })),
  );
  await expect
    .poll(
      async () => {
        const shots = await Promise.all(all.map(shown));
        return {
          blank: shots.filter((s) => s.colors < 2).length,
          distinct: new Set(shots.map((s) => s.pixels)).size,
        };
      },
      { timeout: 30_000 },
    )
    .toEqual({ blank: 0, distinct: 4 });
});

test("a disabled Window's canvas keeps its last frame while the others go on drawing", async () => {
  const before = Object.fromEntries(
    await Promise.all(all.map(async (w) => [w, (await shown(w)).pixels] as const)),
  );
  await edit.call("render.set_enabled", { window: "viewport-3", enabled: false });
  for (const [i, window] of all.entries()) {
    await edit.call("render.set_view_override", { window, override: from(-i * 0.4 - 0.2) });
  }
  const others = all.filter((w) => w !== "viewport-3");
  await expect
    .poll(
      async () => {
        const now = await Promise.all(others.map(shown));
        return now.filter((s, i) => s.pixels !== before[others[i] as string]).length;
      },
      { timeout: 30_000 },
    )
    .toBe(3);
  expect((await shown("viewport-3")).pixels).toBe(before["viewport-3"]);
});

test("host.rebuild_app carries the Windows over, each presenting to a canvas in its old one's place", async () => {
  await host.call("host.rebuild_app", { appId: "edit" });
  expect((await edit.call("render.view_info", {})).windows.map((w) => [w.id, w.presented])).toEqual(
    all.map((id) => [id, true]),
  );
  expect(frames.querySelectorAll("canvas")).toHaveLength(4);
  for (const window of all) expect(canvasOf(window).parentElement).toBe(frames);
});

test("a fifth Window fails and leaves no canvas behind; host.remove_window frees one, leaving a blank copy", async () => {
  await expect(
    host.call("host.add_window", { appId: "edit", window: "viewport-5" }),
  ).rejects.toMatchObject({ kind: "icicle.bad_state" });
  expect(frames.querySelectorAll("canvas")).toHaveLength(4);
  expect(canvasOf("viewport-5")).toBeNull();

  // A rebuilt App starts with no Debug Draw or View Overrides: the client sends them again.
  await mark();
  await edit.call("render.set_view_override", { window: "viewport-4", override: from(0) });
  await expect
    .poll(async () => (await shown("viewport-4")).colors, { timeout: 30_000 })
    .toBeGreaterThan(1);
  const taken = canvasOf("viewport-4");
  expect(await host.call("host.remove_window", { appId: "edit", window: "viewport-4" })).toBe(null);
  expect((await edit.call("render.view_info", {})).windows.map((w) => w.id)).toEqual(
    all.slice(0, 3),
  );
  expect(taken.isConnected).toBe(false);
  expect((await shown("viewport-4")).colors).toBe(1);
  // The Window can come back, on a new canvas.
  await host.call("host.add_window", { appId: "edit", window: "viewport-4" });
  expect((await edit.call("render.view_info", {})).windows.map((w) => w.id)).toEqual(all);
});

test("a Window removed while a rebuild starts stays removed in the rebuilt App", async () => {
  const removed = host.call("host.remove_window", { appId: "edit", window: "viewport-4" });
  const rebuilt = host.call("host.rebuild_app", { appId: "edit" });
  await Promise.all([removed, rebuilt]);
  expect((await edit.call("render.view_info", {})).windows.map((w) => w.id)).toEqual(
    all.slice(0, 3),
  );
  expect(await host.call("host.add_window", { appId: "edit", window: "viewport-4" })).toBe(null);
  expect((await edit.call("render.view_info", {})).windows.map((w) => w.id)).toEqual(all);
});
