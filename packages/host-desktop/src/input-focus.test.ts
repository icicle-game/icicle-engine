import type { HostInput, HostInputEvent } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { createInputRouter } from "./input-focus.ts";

/** A router whose native window logs each output it is given. */
function setup() {
  const calls: string[] = [];
  const native: HostInput = {
    drain: () => [],
    setCursor: (_, cursor) => calls.push(cursor),
    setImeState: (_, state) => calls.push(state ? `ime ${state.text}` : "ime off"),
    setPointerLock: (_, locked) => calls.push(locked ? "lock" : "unlock"),
  };
  const router = createInputRouter("editor", native, () => undefined);
  const took = () => calls.splice(0);
  const play = { appId: "play", window: "main" };
  const home = { appId: "editor", window: "main" };
  return {
    router,
    took,
    play,
    home,
    editorApp: router.input("editor"),
    playApp: router.input("play"),
  };
}

const ime = (text: string) => ({ rect: [0, 0, 1, 16] as const, text });
const focus = (focused: boolean): HostInputEvent => ({ kind: "focus", window: "main", focused });

test("the native window shows what the App with the Input Focus last asked for", () => {
  const { router, took, play, home, editorApp, playApp } = setup();
  editorApp.setCursor?.("main", "text");
  editorApp.setImeState?.("main", ime("editor"));
  expect(took()).toEqual(["text", "ime editor"]);

  // Asked for before the Play App has the input.
  playApp.setCursor?.("main", "crosshair");
  playApp.setPointerLock?.("main", true);
  expect(took()).toEqual([]);
  router.setFocus(play);
  expect(took()).toEqual(["ime off", "lock", "crosshair"]);

  playApp.setImeState?.("main", ime("play"));
  editorApp.setCursor?.("main", "pointer");
  expect(took()).toEqual(["ime play"]);
  // A composition into the Play App ends before the Editor's field has the IME again.
  router.setFocus(home);
  expect(took()).toEqual(["ime off", "unlock", "pointer", "ime editor"]);
});

test("an App that asked for nothing, or is gone, leaves the window as it comes", () => {
  const { router, took, play, home, editorApp, playApp } = setup();
  router.setFocus(play);
  playApp.setCursor?.("main", "crosshair");
  playApp.setImeState?.("main", ime("play"));
  playApp.setPointerLock?.("main", true);
  took();
  router.retain([{ appId: "editor", instance: "1" }]);
  expect(took()).toEqual(["ime off", "unlock", "default"]);
  expect(editorApp.drain()).toEqual([focus(false), focus(true)]);
  // Another App of that name starts with nothing asked for.
  router.setFocus(play);
  router.setFocus(home);
  expect(took()).toEqual([]);
});

test("an App gets the focus only while the native window has the system's", () => {
  const { router, play, editorApp, playApp } = setup();
  router.route([focus(false)]);
  router.setFocus(play);
  expect([editorApp.drain(), playApp.drain()]).toEqual([[focus(false)], []]);
  router.route([focus(true)]);
  expect([editorApp.drain(), playApp.drain()]).toEqual([[], [focus(true)]]);
});

test("an App has the clipboard whether or not it has the input, when the native window has one", async () => {
  let clipboard = "";
  const native: HostInput = {
    drain: () => [],
    readClipboard: async () => clipboard,
    async writeClipboard(text) {
      clipboard = text;
    },
  };
  const { input } = createInputRouter("editor", native, () => undefined);
  await input("play").writeClipboard?.("copied");
  expect(await input("editor").readClipboard?.()).toBe("copied");
  expect(setup().playApp.readClipboard).toBeUndefined();
});
