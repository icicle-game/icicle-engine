import type { JsonObject } from "@icicle-engine/core";
import { expect, test } from "vitest";
import { gameFit } from "./game-view.ts";
import type { UserPreferenceStore } from "./preferences.ts";
import { projectEditor } from "./project-editor.fixture.ts";

test("Free fills the box at a Window pixel per device pixel, an aspect fits in it, a resolution keeps its pixels, and the scale magnifies", () => {
  const box = { width: 1000, height: 580 };
  expect(gameFit("free", 1, box, 1.5)).toEqual({ window: [1500, 870], picture: [1000, 580] });
  expect(gameFit("free", 2, box, 1)).toEqual({ window: [500, 290], picture: [1000, 580] });
  expect(gameFit("16:9", 1, box, 1)).toEqual({ window: [1000, 562], picture: [1000, 562] });
  expect(gameFit("4:3", 1, box, 2)).toEqual({ window: [1546, 1160], picture: [773, 580] });
  expect(gameFit("1280x720", 0.5, box, 1)).toEqual({ window: [1280, 720], picture: [640, 360] });
});

test("before Play the Game tab says so, and its Play button starts Play with Game in front; Stop brings the Viewport back", async () => {
  const h = await projectEditor();
  await h.run("panel.focus.game");
  await h.frames();
  expect(await h.find("group", "Not playing.")).toBeDefined();
  const play = (await h.nodes()).find(
    (n) => n.role === "button" && n.name === "Play" && n.rect.y > 40,
  );
  expect(play?.tooltip).toMatchObject({ shortcut: "F5" });
  await h.run("panel.focus.viewport");
  await h.frames();
  await h.run("play.toggle");
  await h.frames();
  expect(h.tree.findKey("game-picture")).toBeDefined();
  expect(h.tree.findKey("viewport-cell-0")).toBeUndefined();
  expect((await h.state()).focus.panel).toBe("game");
  await h.run("play.toggle");
  await h.frames();
  expect(h.tree.findKey("viewport-cell-0")).toBeDefined();
  expect((await h.state()).focus.panel).toBe("viewport");

  await h.run("panel.focus.game");
  await h.frames();
  await h.click(play as NonNullable<typeof play>);
  expect((await h.state()).play).toBe("running");
});

test("Game shows the Play App's main Window pixel for pixel; game.size and game.scale change its size", async () => {
  const h = await projectEditor();
  await h.run("play.toggle");
  await h.frames(3);
  const picture = h.tree.findKey("game-picture");
  expect(picture?.node.image?.source).toEqual({ windowTexture: { app: "play", window: "main" } });
  const sizes = () =>
    h.sent
      .filter((s) => s.appId === "play" && s.method === "render.set_window_size")
      .map((s) => s.params);
  expect(sizes().at(-1)).toEqual({
    window: "main",
    width: Math.floor((picture?.width ?? 0) * h.tree.scale),
    height: Math.floor((picture?.height ?? 0) * h.tree.scale),
  });

  await h.run("game.size", { size: "1280x720" });
  await h.run("game.scale", { scale: 0.5 });
  await h.frames(3);
  expect(sizes().at(-1)).toEqual({ window: "main", width: 1280, height: 720 });
  expect(h.tree.findKey("game-picture")).toMatchObject({ width: 640, height: 360 });
  expect(await h.find("button", "Game Size")).toBeDefined();
});

test("a press on the playing Game hands the input to the Play App's main Window until the Host gives it back", async () => {
  let focus = { appId: "editor", window: "main" };
  const handed: JsonObject[] = [];
  const h = await projectEditor(
    {},
    {
      "host.set_input_focus": (params) => {
        handed.push(params);
        focus = { appId: params.appId as string, window: params.window as string };
        return null;
      },
      "host.window": () => ({
        width: 1600,
        height: 900,
        scaleFactor: 1,
        maximized: false,
        minimized: false,
        fullscreen: false,
        focused: true,
        inputFocus: focus,
      }),
    },
  );
  await h.run("play.toggle");
  await h.frames(3);
  const picture = (await h.nodes()).find((n) => n.role === "image" && n.name === "Game");
  if (!picture) throw new Error("No Game picture.");
  await h.click(picture);
  const { x, y, width, height } = picture.rect;
  const s = h.tree.scale;
  expect(handed).toEqual([
    {
      appId: "play",
      window: "main",
      rect: { x: x * s, y: y * s, width: width * s, height: height * s },
    },
  ]);
  expect(await h.find("group", "Shift+F1 to release")).toBeDefined();

  focus = { appId: "editor", window: "main" };
  await h.frames(20);
  expect((await h.nodes()).some((n) => n.name === "Shift+F1 to release")).toBe(false);
});

test("the Stats button at Game's top right shows the Play App's frame rate and GPU time until it is pressed again", async () => {
  const h = await projectEditor(
    {},
    { "render.frame_stats": () => ({ completedFps: 50, gpuFrameMs: 9.8, tier: 2 }) },
  );
  await h.run("play.toggle");
  await h.frames(3);
  const play = h.endpoint("play");
  const hud = async () =>
    (await play.call("screen.read", {})).messages.filter((m) => m.key === "editor.game.stats");
  const stats = await h.find("button", "Show Stats");
  expect(stats.states).not.toContain("checked");
  expect(await hud()).toEqual([]);

  await h.click(stats);
  await h.frames(3);
  expect((await h.find("button", "Show Stats")).states).toContain("checked");
  expect(await hud()).toMatchObject([
    { window: "main", text: "50 fps · 20.0 ms\nGPU 9.8 ms", remaining: null },
  ]);
  expect(
    h.sent.find(
      (m) =>
        m.method === "render.set_screen_layout" && m.appId === "play" && m.params.window === "main",
    )?.params,
  ).toEqual({
    window: "main",
    scale: 1,
    inset: { top: 8 + 32 + 8 },
  });
  expect(h.sent.filter((m) => m.method === "render.frame_stats").at(-1)?.appId).toBe("play");

  await h.run("game.toggle-stats");
  await h.frames(2);
  expect(await hud()).toEqual([]);
});

test("with play.focusGameView off Play leaves the Viewport in front, and play.toggle-focus-game-view writes the setting", async () => {
  const written: [string, string, unknown][] = [];
  const preferences: UserPreferenceStore = {
    readSettings: async () => ({ play: { focusGameView: false } }),
    writeSetting: async (table, key, value) => {
      written.push([table, key, value]);
      return true;
    },
    writeSettings: async () => true,
    listThemes: async () => [],
    writeTheme: async () => "",
    deleteTheme: async () => {},
  };
  const h = await projectEditor({ preferences });
  await h.run("panel.focus.viewport");
  await h.frames();
  await h.run("play.toggle");
  await h.frames();
  expect(h.tree.findKey("viewport-cell-0")).toBeDefined();
  expect(h.tree.findKey("game-picture")).toBeUndefined();
  await h.run("play.toggle");

  await h.run("play.toggle-focus-game-view");
  expect(written).toEqual([["play", "focusGameView", true]]);
  await h.run("play.toggle");
  await h.frames();
  expect(h.tree.findKey("game-picture")).toBeDefined();
});
