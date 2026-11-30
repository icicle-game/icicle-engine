import type { JsonObject } from "@icicle-engine/core";
import { builtinTheme, resolveDesignTokens, type ThemeDefinition } from "@icicle-engine/ui";
import { expect, test } from "vitest";
import { headerYield } from "./header.ts";
import { projectEditor } from "./project-editor.fixture.ts";
import { size } from "./shell.fixture.ts";

const rectOf = (n: { rect: object }) => n.rect;

test("a narrower window shrinks the Palette entry to an icon below 1440, the Layout switcher below 1200, then cuts the Scene name to 120 and then the Project name", () => {
  const short = { project: 60, scene: 70 };
  expect(headerYield(1600, 52, short)).toEqual({
    paletteIcon: false,
    layoutIcon: false,
    sceneMax: 240,
    projectMax: 200,
  });
  expect(headerYield(1400, 52, short)).toMatchObject({ paletteIcon: true, layoutIcon: false });
  expect(headerYield(1100, 52, short)).toMatchObject({ paletteIcon: true, layoutIcon: true });
  expect(headerYield(960, 52, short)).toMatchObject({ sceneMax: 240, projectMax: 200 });
  expect(headerYield(960, 52, { project: 100, scene: 230 })).toMatchObject({
    sceneMax: 120,
    projectMax: 200,
  });
  expect(headerYield(960, 52, { project: 200, scene: 240 })).toMatchObject({
    sceneMax: 120,
    projectMax: 120,
  });
});

test("the header is one 48 px row: the Main Menu button, Project / Scene, the Play control centered on the window, the Palette entry and the right-hand buttons", async () => {
  const { find, nodes } = await projectEditor();
  expect(rectOf(await find("button", "Main Menu"))).toEqual({ x: 0, y: 0, width: 48, height: 48 });
  const project = await find("button", "my-game");
  const scene = await find("button", "main.scene.toml");
  expect(project.rect).toMatchObject({ x: 52, y: 10, height: 28 });
  expect(scene.rect.x).toBeGreaterThan(project.rect.x + project.rect.width);
  for (const [name, x] of [
    ["Play", 752],
    ["Pause", 784],
    ["Step", 816],
  ] as const) {
    expect(rectOf(await find("button", name)), name).toEqual({ x, y: 10, width: 32, height: 28 });
  }
  expect(await find("button", "Pause")).toMatchObject({
    states: ["disabled"],
    tooltip: { title: "Pause", shortcut: "F7", reason: "Available while playing" },
  });
  expect((await find("button", "Step")).tooltip).toMatchObject({ shortcut: "F8" });
  expect((await find("button", "Play")).tooltip).toMatchObject({ shortcut: "F5" });
  expect((await find("button", "Search commands")).rect).toMatchObject({
    y: 10,
    width: 240,
    height: 28,
  });
  expect((await find("button", "Change Theme…")).rect).toMatchObject({ width: 28, height: 28 });
  expect(await find("button", "Settings")).toMatchObject({
    states: [],
    tooltip: { title: "Settings", shortcut: "Ctrl+," },
  });
  // A Host without a native window has no window controls.
  expect((await nodes()).filter((n) => n.name === "Minimize")).toEqual([]);
});

test("the Scene name carries a dot while it has unsaved changes", async () => {
  const { run, frames, tree } = await projectEditor();
  expect(tree.findKey("dirty")).toBeUndefined();
  await run("entity.create-empty");
  await frames();
  expect(tree.findKey("dirty")).toBeDefined();
  await run("scene.save");
  await frames();
  expect(tree.findKey("dirty")).toBeUndefined();
});

test("the Main Menu button opens the Main Menu below it, whose File menu lists the Scene commands", async () => {
  const { find, click, nodes, run, frames } = await projectEditor();
  await click(await find("button", "Main Menu"));
  const menus = (await nodes()).filter((n) => n.role === "menu");
  expect(menus).toHaveLength(1);
  // Below the button, kept 8 px inside the window.
  expect(menus[0]?.rect).toMatchObject({ x: 8, y: size.header + 4 });
  await run("menu.open", { path: ["file"] });
  await frames(8);
  const items = (await nodes())
    .filter((n) => n.role === "menuitem")
    .map((n) => n.name)
    .slice(6);
  expect(items).toEqual([
    "New Scene",
    "Open Scene…",
    "Save Scene",
    "Save Scene As…",
    "Revert Scene",
    "Quit",
  ]);
});

test("the header's buttons open the Palette, the Scene and Theme Quick Picks and the Layouts", async () => {
  for (const [name, popup] of [
    ["Search commands", "palette"],
    ["main.scene.toml", "quick-pick"],
    ["Change Theme…", "quick-pick"],
    ["Default", "quick-pick"],
  ] as const) {
    const { find, click, state } = await projectEditor();
    await click(await find("button", name));
    expect((await state()).focus.popup, name).toBe(popup);
  }
});

test("the Scene, Theme and Layout Quick Picks open below their header button, at least 320 wide and 8 inside the window", async () => {
  for (const name of ["main.scene.toml", "Change Theme…", "Default"]) {
    const { find, click, nodes } = await projectEditor();
    const button = await find("button", name);
    await click(button);
    const width = Math.max(button.rect.width, 320);
    const box = (await nodes()).find((n) => n.id === "shell/palette/box");
    expect(box?.rect, name).toMatchObject({
      x: Math.min(button.rect.x, 1600 - 8 - width),
      y: button.rect.y + button.rect.height + 4,
      width,
    });
  }
});

test("below 1440 px the Palette entry is a search icon with a Tooltip", async () => {
  const { find } = await projectEditor({}, {}, 1280);
  expect(await find("button", "Search commands")).toMatchObject({
    rect: { width: 28, height: 28 },
    tooltip: { title: "Show All Commands", shortcut: "Ctrl+K" },
  });
});

test("on a Host with a native window the header has its controls, is a drag handle, and a double click maximizes", async () => {
  const sent: JsonObject[] = [];
  let maximized = false;
  const { find, click, frames, agent } = await projectEditor(
    {},
    {
      "host.window": () => ({
        width: 1600,
        height: 900,
        scaleFactor: 1,
        maximized,
        minimized: false,
        fullscreen: false,
        focused: true,
      }),
      "host.window_control": (params) => {
        sent.push(params);
        if (params.action === "maximize") maximized = true;
        return { done: true };
      },
    },
  );
  await frames();
  const close = await find("button", "Close");
  expect(close.rect).toEqual({ x: 1554, y: 0, width: 46, height: size.header });
  expect(rectOf(await find("button", "Minimize"))).toMatchObject({ x: 1462, width: 46 });
  // At 1600 the right-hand side starts at 1026, as the shell's layout puts it.
  expect(rectOf(await find("button", "Search commands"))).toMatchObject({ x: 1026, width: 240 });
  expect(rectOf(await find("button", "Default"))).toMatchObject({ x: 1274, width: 112 });
  expect(rectOf(await find("button", "Change Theme…"))).toMatchObject({ x: 1394 });
  expect(rectOf(await find("button", "Settings"))).toMatchObject({ x: 1426 });
  await click(await find("button", "Maximize"));
  expect(sent).toEqual([{ action: "maximize" }]);
  await frames();
  expect(rectOf(await find("button", "Restore"))).toMatchObject({ x: 1508 });

  sent.length = 0;
  const blank = { x: 600, y: 20 };
  await agent.call("editor.input", {
    events: [
      { kind: "pointer", phase: "down", ...blank },
      { kind: "pointer", phase: "move", x: 620, y: 24, buttons: 1 },
    ],
  });
  await frames();
  expect(sent).toEqual([{ action: "start_move" }]);
  await agent.call("editor.input", { events: [{ kind: "pointer", phase: "up", x: 620, y: 24 }] });
  await frames(30, 0.05);

  sent.length = 0;
  await click({ rect: { ...blank, width: 0, height: 0 } } as never, 2);
  expect(sent).toEqual([{ action: "restore" }]);
});

test("off a maximized native window, its edges and corners show a resize cursor and a press there starts resizing from that edge", async () => {
  const sent: JsonObject[] = [];
  let maximized = false;
  const { find, click, frames, agent, cursor } = await projectEditor(
    {},
    {
      "host.window": () => ({
        width: 1600,
        height: 900,
        scaleFactor: 1,
        maximized,
        minimized: false,
        fullscreen: false,
        focused: true,
      }),
      "host.window_control": (params) => {
        sent.push(params);
        if (params.action === "maximize") maximized = true;
        return { done: true };
      },
    },
  );
  await frames();
  const press = async (x: number, y: number) => {
    sent.length = 0;
    await agent.call("editor.input", {
      events: [
        { kind: "pointer", phase: "move", x, y },
        { kind: "pointer", phase: "down", x, y },
      ],
    });
    await frames();
    const shown = cursor();
    await agent.call("editor.input", { events: [{ kind: "pointer", phase: "up", x, y }] });
    await frames(30, 0.05);
    return { sent: [...sent], cursor: shown };
  };
  for (const [x, y, edge, shape] of [
    [800, 1, "n", "ns-resize"],
    [800, 898, "s", "ns-resize"],
    [1, 450, "w", "ew-resize"],
    [1598, 450, "e", "ew-resize"],
    [2, 2, "nw", "nwse-resize"],
    [1597, 897, "se", "nwse-resize"],
    [1597, 2, "ne", "nesw-resize"],
    [2, 897, "sw", "nesw-resize"],
  ] as const) {
    expect(await press(x, y), edge).toEqual({
      sent: [{ action: "start_resize", edge }],
      cursor: shape,
    });
  }
  // Just inside the narrow edges a press is the Panel's again.
  expect(await press(1590, 450)).toMatchObject({ sent: [] });
  expect((await press(1590, 450)).cursor).not.toBe("ew-resize");

  await click(await find("button", "Maximize"));
  await frames();
  expect(await press(1598, 450)).toMatchObject({ sent: [] });
  expect((await press(1598, 450)).cursor).not.toBe("ew-resize");
  expect(await press(800, 1)).toMatchObject({ sent: [] });
});

test("in a light Theme the Play control sits on the panel surface, which stands out from the header", async () => {
  const { run, frames, tree } = await projectEditor();
  await run("view.theme", { theme: "glacier-light", persist: false });
  await frames();
  const t = resolveDesignTokens({
    theme: builtinTheme("glacier-light") as ThemeDefinition,
    density: "default",
    reduceMotion: false,
  });
  expect(tree.findKey("play")?.node.style?.background).toEqual(t.component.header.controlBg);
  expect(t.component.header.controlBg).not.toEqual(t.color.surface.app);
});

test("F11 shows the native window full screen and F11 again restores it; a full-screen window has no edges to resize it by", async () => {
  const sent: JsonObject[] = [];
  let fullscreen = false;
  const { frames, agent, cursor, run } = await projectEditor(
    {},
    {
      "host.window": () => ({ maximized: false, fullscreen }),
      "host.window_control": (params) => {
        sent.push(params);
        fullscreen = params.action === "fullscreen";
        return { done: true };
      },
    },
  );
  await frames();
  const command = async () =>
    (await agent.call("editor.commands")).find((c) => c.id === "window.toggle-fullscreen");
  const press = async () => {
    await agent.call("editor.input", { events: [{ kind: "key", key: "F11" }] });
    await frames(4);
  };
  const atEdge = async () => {
    await agent.call("editor.input", {
      events: [{ kind: "pointer", phase: "move", x: 1, y: 450 }],
    });
    await frames();
    return cursor();
  };
  expect(await atEdge()).toBe("ew-resize");
  await press();
  expect((await command())?.checked).toBe(true);
  expect(await atEdge()).not.toBe("ew-resize");
  await press();
  expect((await command())?.checked).toBe(false);
  // Another client may have changed it since; the command reads what it is.
  fullscreen = true;
  await run("window.toggle-fullscreen");
  expect(sent).toEqual([{ action: "fullscreen" }, { action: "restore" }, { action: "restore" }]);
});

test("on a Host without a native window, Full Screen is disabled with its reason", async () => {
  const { agent } = await projectEditor();
  const commands = await agent.call("editor.commands");
  expect(commands.find((c) => c.id === "window.toggle-fullscreen")?.disabledReason).toBe(
    "Requires a native window",
  );
});
