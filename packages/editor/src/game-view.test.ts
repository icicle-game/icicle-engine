import { createMemo, createRoot, flush } from "solid-js";
import { expect, test, vi } from "vitest";
import { fitGame, type GameSettings, gameFrame } from "./game-view.ts";
import { type State, state } from "./state.ts";

const panel = { width: 800, height: 600 };
const fit = (size: GameSettings["size"]): GameSettings => ({ size, scale: "fit" });

test.each([
  ["free fills the panel", panel, 1, fit("free"), [800, 600], [800, 600], 100],
  [
    "free renders at device pixels, rounded",
    { width: 333, height: 201 },
    1.5,
    fit("free"),
    [500, 302],
    [333, 201],
    100,
  ],
  ["16:9 in a 4:3 panel takes its width", panel, 1, fit("16:9"), [800, 450], [800, 450], 100],
  [
    "an aspect ratio rounds down to CSS px, and renders at device pixels",
    { width: 801, height: 600 },
    1.5,
    fit("16:9"),
    [1202, 675],
    [801, 450],
    100,
  ],
  ["9:16 takes the panel's height", panel, 1, fit("9:16"), [337, 600], [337, 600], 100],
  [
    "a fixed resolution fits the panel at the scale it shows",
    panel,
    1,
    fit("1920x1080"),
    [1920, 1080],
    [800, 450],
    42,
  ],
  [
    "fit counts device pixels in its percent",
    panel,
    2,
    fit("1920x1080"),
    [1920, 1080],
    [800, 450],
    83,
  ],
  ["50%", panel, 1, { size: "1920x1080", scale: "0.5" }, [1920, 1080], [960, 540], 50],
  [
    "100% is a rendered pixel to a device pixel",
    panel,
    1.5,
    { size: "1920x1080", scale: "1" },
    [1920, 1080],
    [1280, 720],
    100,
  ],
  ["200%", panel, 1, { size: "1920x1080", scale: "2" }, [1920, 1080], [3840, 2160], 200],
  ["an empty panel, free", { width: 0, height: 0 }, 1, fit("free"), [0, 0], [0, 0], 100],
  ["an empty panel, aspect", { width: 0, height: 0 }, 1, fit("16:9"), [0, 0], [0, 0], 100],
  [
    "an empty panel, fixed at fit",
    { width: 0, height: 0 },
    1,
    fit("1280x720"),
    [1280, 720],
    [0, 0],
    0,
  ],
] as const)("%s", (_, size, dpr, settings, render, css, percent) => {
  expect(gameFrame(size, dpr, settings)).toEqual({ render, css, percent });
});

test("fitGame sizes the canvas at once and after each change, and, when its render size changes, the Play App's main Window, a moment after the settings change", async () => {
  vi.useFakeTimers();
  const host = document.createElement("div");
  Object.defineProperties(host, {
    clientWidth: { get: () => 800 },
    clientHeight: { get: () => 600 },
  });
  const canvas = host.appendChild(document.createElement("canvas"));
  const calls: unknown[] = [];
  const client = { call: async (_: string, params: unknown) => void calls.push(params) };
  const settings = state<GameSettings>({ size: "1920x1080", scale: "fit" });
  let percent = 0;
  const dispose = createRoot((d) => {
    fitGame(
      client as never,
      host,
      canvas,
      settings.get,
      (e) => expect.unreachable(e.message),
      (p) => {
        percent = p;
      },
    );
    return d;
  });
  // The canvas is sized at once, with no scrollbar from its default size meanwhile.
  expect([canvas.style.width, canvas.style.height]).toEqual(["800px", "450px"]);
  flush();
  expect(calls).toEqual([]);
  await vi.advanceTimersByTimeAsync(100);
  expect(calls).toEqual([{ window: "main", width: 1920, height: 1080 }]);
  expect([canvas.style.width, canvas.style.height, percent]).toEqual(["800px", "450px", 42]);

  settings.set({ size: "1920x1080", scale: "0.5" });
  flush();
  await vi.advanceTimersByTimeAsync(50);
  expect(canvas.style.width).toBe("800px");
  await vi.advanceTimersByTimeAsync(50);
  expect([canvas.style.width, canvas.style.height, percent]).toEqual(["960px", "540px", 50]);
  expect(calls).toHaveLength(1);

  settings.set({ size: "free", scale: "0.5" });
  flush();
  await vi.advanceTimersByTimeAsync(100);
  expect(calls.at(-1)).toEqual({ window: "main", width: 800, height: 600 });
  dispose();
  vi.useRealTimers();
});

/** Starts fitGame the way the Editor does: inside a memo, with `percent` a state's setter. */
function startedInMemo(settings: State<GameSettings>) {
  const host = document.createElement("div");
  Object.defineProperties(host, {
    clientWidth: { get: () => 800 },
    clientHeight: { get: () => 600 },
  });
  const canvas = host.appendChild(document.createElement("canvas"));
  const calls: unknown[] = [];
  const client = { call: async (_: string, params: unknown) => void calls.push(params) };
  const percent = state(100);
  const dispose = createRoot((d) => {
    createMemo(() =>
      fitGame(
        client as never,
        host,
        canvas,
        settings.get,
        (e) => expect.unreachable(e.message),
        percent.set,
      ),
    );
    return d;
  });
  return { canvas, calls, dispose, percent };
}

test("fitGame started inside a memo, as the Editor starts it, resizes the Play App's main Window after the settings change, and not again while the render size stays", async () => {
  vi.useFakeTimers();
  const settings = state<GameSettings>({ size: "free", scale: "fit" });
  const { canvas, calls, dispose, percent } = startedInMemo(settings);
  flush();
  await vi.advanceTimersByTimeAsync(100);
  settings.set({ size: "1920x1080", scale: "fit" });
  flush();
  await vi.advanceTimersByTimeAsync(100);
  expect(calls.at(-1)).toEqual({ window: "main", width: 1920, height: 1080 });
  expect([canvas.style.width, canvas.style.height, percent.get()]).toEqual(["800px", "450px", 42]);
  // The scale alone: the canvas and the percent change, the Window's size does not.
  settings.set({ size: "1920x1080", scale: "0.5" });
  flush();
  await vi.advanceTimersByTimeAsync(100);
  expect(calls).toHaveLength(2);
  expect([canvas.style.width, canvas.style.height, percent.get()]).toEqual(["960px", "540px", 50]);
  dispose();
  vi.useRealTimers();
});

test("fitGame started inside a memo with a fixed resolution already chosen sizes the canvas at once and the Play App's main Window a moment later", async () => {
  vi.useFakeTimers();
  const settings = state<GameSettings>({ size: "1920x1080", scale: "fit" });
  const { canvas, calls, dispose, percent } = startedInMemo(settings);
  expect([canvas.style.width, canvas.style.height]).toEqual(["800px", "450px"]);
  expect(percent.get()).toBe(100);
  flush();
  await vi.advanceTimersByTimeAsync(100);
  expect(calls).toEqual([{ window: "main", width: 1920, height: 1080 }]);
  expect(percent.get()).toBe(42);
  dispose();
  vi.useRealTimers();
});
