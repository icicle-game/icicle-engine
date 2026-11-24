import { expect, test } from "vitest";
import { onScreen, popoutOpen } from "./popout-window.ts";

const editor = new URL("http://127.0.0.1:5173/__icicle/editor/?scene=a.json");

test("the Editor page opens its popout page on its own dev server, and no other window", () => {
  expect(popoutOpen("http://127.0.0.1:5173/__icicle/editor/popout.html", editor)).toEqual({
    action: "allow",
    overrideBrowserWindowOptions: { minWidth: 320, minHeight: 200, title: "icicle editor" },
  });
  for (const url of [
    "http://127.0.0.1:5174/__icicle/editor/popout.html",
    "http://localhost:5173/__icicle/editor/popout.html",
    "http://127.0.0.1:5173/popout.html",
    "http://127.0.0.1:5173/__icicle/editor/",
    "https://example.com/__icicle/editor/popout.html",
    "about:blank",
    "not a url",
  ]) {
    expect(popoutOpen(url, editor), url).toEqual({ action: "deny" });
  }
});

const displays = [
  { x: 0, y: 0, width: 1920, height: 1040 },
  { x: 1920, y: 0, width: 1280, height: 1024 },
];
const main = { x: 2000, y: 100, width: 1000, height: 700 };

test("a popout window wholly off every display goes to the middle of the main window's display", () => {
  expect(onScreen({ x: 5000, y: 3000, width: 400, height: 300 }, displays, main)).toEqual({
    x: 2360,
    y: 362,
    width: 400,
    height: 300,
  });
  // Showing less than 64×64 of itself counts as off.
  const onFirst = { x: 100, y: 100, width: 800, height: 600 };
  expect(onScreen({ x: -360, y: 500, width: 400, height: 300 }, displays, onFirst)).toEqual({
    x: 760,
    y: 370,
    width: 400,
    height: 300,
  });
});

test("a popout window partly on a display stays where it is", () => {
  const partly = { x: -300, y: 900, width: 400, height: 300 };
  expect(onScreen(partly, displays, main)).toEqual(partly);
  const across = { x: 1800, y: 200, width: 400, height: 300 };
  expect(onScreen(across, displays, main)).toEqual(across);
});
