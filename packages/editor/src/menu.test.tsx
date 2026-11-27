import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { createRoot, createSignal, flush, Show } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { AppSessions } from "./app-sessions.ts";
import { CommandPalette } from "./command-palette.tsx";
import { type CommandContext, createEditorCommands } from "./editor-commands.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import type { KeyOverrides } from "./keymap.ts";
import { defaultViewportLayout } from "./layout.ts";
import { CommandButton, type CommandUi, ContextMenu, type MenuAt, MenuBar } from "./menu.tsx";
import { namedLayouts } from "./named-layouts.ts";
import { profiler } from "./profiler.ts";
import { state } from "./state.ts";
import { userFiles } from "./user-files.ts";
import { createUserSettings } from "./user-settings.ts";
import type { ViewMode } from "./viewport.ts";

afterEach(async () => {
  cleanup();
  await setLocale("en-US");
});

/** The Editor's commands with no App open: those that need a Session are disabled. */
function setUp(more: Partial<CommandContext> = {}) {
  const apps: AppSessions = {
    apps: () => [],
    shown: () => "edit",
    session: () => undefined,
    edit: () => undefined,
    playOutdated: () => false,
    open: vi.fn(),
    play: vi.fn(),
    stop: vi.fn(),
    control: vi.fn(),
    addWindow: vi.fn(),
  };
  const ctx: CommandContext = {
    apps,
    dock: {
      showPanel: vi.fn(),
      applyPreset: vi.fn(),
      layout: () => undefined,
      restore: vi.fn(() => true),
      toggleMaximize: vi.fn(),
      maximized: () => false,
      hasActiveGroup: () => true,
      togglePopout: vi.fn(),
      popped: () => false,
      canPopOut: () => true,
    },
    axes: state<"world" | "local">("local"),
    gizmo: state<"none" | "translate" | "rotate" | "scale">("translate"),
    stats: state(false),
    viewMode: state<ViewMode>("lit"),
    viewportLayout: state(defaultViewportLayout),
    viewport: () => undefined,
    console: { entries: () => [], clear: vi.fn(), clearOnPlay: state(true) },
    profiler: createRoot(() => profiler(() => undefined)),
    saveFile: vi.fn(),
    palette: { open: vi.fn() },
    quickPick: { open: vi.fn() },
    layouts: namedLayouts(userFiles({ load: async () => undefined, save: vi.fn() }, vi.fn())),
    notify: vi.fn(),
    menuBar: { focus: vi.fn() },
    mac: false,
    keyOverrides: state<KeyOverrides>({}),
    settings: createUserSettings(
      userFiles({ load: async () => undefined, save: vi.fn() }, vi.fn()),
    ),
    clipboard: {} as never,
    focusedComponent: () => undefined,
    focusedMaterial: () => undefined,
    report: vi.fn(),
    ...more,
  };
  const commands = createEditorCommands(ctx);
  const ran: string[] = [];
  const execute = commands.execute;
  const ui: CommandUi = {
    commands: {
      ...commands,
      execute: (id) => {
        ran.push(id);
        execute(id);
      },
    },
    mac: false,
  };
  return { ctx, ui, ran };
}

/** A button outside the menus, which has the focus first. */
function outside(): HTMLButtonElement {
  const before = document.createElement("button");
  before.textContent = "before";
  document.body.append(before);
  before.focus();
  return before;
}

const key = (target: Element, key: string, init: KeyboardEventInit = {}) => {
  fireEvent.keyDown(target, { key, ...init });
  flush();
};

const item = (name: string) => screen.getByRole("menuitem", { name: new RegExp(`^${name}`) });

test("a menu item, a button and the palette show the chord the user bound, following each change", () => {
  const keyOverrides = state<KeyOverrides>({ "scene.save": ["Mod+Alt+S"] });
  const { ui } = setUp({ keyOverrides, pickScene: vi.fn() });
  render(() => (
    <>
      <MenuBar ui={ui} />
      <CommandButton ui={ui} id="scene.save">
        <svg />
      </CommandButton>
      <CommandPalette ui={ui} onClose={() => {}} />
    </>
  ));
  fireEvent.click(screen.getByRole("menuitem", { name: "File" }));
  flush();
  const save = screen.getByRole("menuitem", { name: "Save Scene" });
  expect(save.getAttribute("aria-keyshortcuts")).toBe("Control+Alt+S");
  expect(save.textContent).toContain("Ctrl+Alt+S");
  const button = screen.getByRole("button", { name: "Save Scene" });
  expect(button.title).toBe("Save Scene (Ctrl+Alt+S)");
  expect(button.getAttribute("aria-keyshortcuts")).toBe("Control+Alt+S");
  const option = screen
    .getAllByRole("option")
    .find((o) => o.firstElementChild?.textContent === "File: Save Scene") as HTMLElement;
  expect(option.textContent).toContain("Ctrl+Alt+S");
  keyOverrides.set({});
  flush();
  expect(save.getAttribute("aria-keyshortcuts")).toBe("Control+S");
  expect(button.title).toBe("Save Scene (Ctrl+S)");
  expect(option.textContent).toContain("Ctrl+S");
});

test("a menu shows its commands with their shortcuts, greyed out while disabled, checked where on", () => {
  const { ui } = setUp();
  render(() => <MenuBar ui={ui} />);
  fireEvent.click(screen.getByRole("menuitem", { name: "Edit" }));
  flush();
  const undo = item("Undo");
  expect(undo.getAttribute("aria-disabled")).toBe("true");
  expect(undo.getAttribute("aria-keyshortcuts")).toBe("Control+Z");
  expect(undo.textContent).toContain("Ctrl+Z");
  fireEvent.click(screen.getByRole("menuitem", { name: "View" }));
  flush();
  const local = screen.getByRole("menuitemcheckbox", { name: /^Local Gizmo Axes/ });
  expect(local.getAttribute("aria-checked")).toBe("true");
  expect(item("Reset Layout").getAttribute("aria-disabled")).toBeNull();
});

test("hidden commands leave no item, no doubled separator and no empty menu", () => {
  const { ui } = setUp();
  render(() => <MenuBar ui={ui} />);
  const bar = screen.getByRole("menubar", { name: "Main menu" });
  expect(within(bar).queryByRole("menuitem", { name: "Help" })).toBeNull();
  fireEvent.click(screen.getByRole("menuitem", { name: "File" }));
  flush();
  const file = screen.getByRole("menu", { name: "File" });
  expect([...file.children].map((c) => c.getAttribute("role") ?? c.localName)).toEqual([
    "menuitem",
    "hr",
    "menuitem",
  ]);
});

test("the menu bar works by keys: → to the next menu, ↓ into it, Enter runs, and focus goes back", () => {
  const { ui, ctx, ran } = setUp();
  const before = outside();
  render(() => <MenuBar ui={ui} />);
  const file = screen.getByRole("menuitem", { name: "File" });
  file.focus();
  key(file, "ArrowRight");
  const edit = screen.getByRole("menuitem", { name: "Edit" });
  expect(document.activeElement).toBe(edit);
  key(edit, "ArrowRight");
  key(document.activeElement as Element, "ArrowDown");
  expect(document.activeElement).toBe(item("Command Palette…"));
  key(document.activeElement as Element, "ArrowDown");
  expect(document.activeElement).toBe(item("Entities"));
  key(document.activeElement as Element, "Enter");
  expect(ran).toEqual(["view.showPanel.tree"]);
  expect(ctx.dock.showPanel).toHaveBeenCalledWith("tree");
  expect(screen.queryByRole("menu")).toBeNull();
  expect(document.activeElement).toBe(before);
});

test("Esc closes a menu and gives the focus back to its menu bar item; a disabled item does not run", () => {
  const { ui, ran } = setUp();
  render(() => <MenuBar ui={ui} />);
  const edit = screen.getByRole("menuitem", { name: "Edit" });
  fireEvent.click(edit);
  flush();
  fireEvent.click(item("Undo"));
  flush();
  key(item("Undo"), "Enter");
  expect(ran).toEqual([]);
  key(item("Undo"), "Escape");
  expect(screen.queryByRole("menu")).toBeNull();
  expect(document.activeElement).toBe(edit);
});

test("Esc on the menu bar itself leaves it, giving the focus back to where it was before", () => {
  const { ui } = setUp();
  const before = outside();
  render(() => <MenuBar ui={ui} />);
  const file = screen.getByRole("menuitem", { name: "File" });
  file.focus();
  key(file, "ArrowDown");
  key(document.activeElement as Element, "Escape");
  expect(document.activeElement).toBe(file);
  key(file, "Escape");
  expect(document.activeElement).toBe(before);
});

test("a command button is named by its command's title, shows its shortcut, and runs it", () => {
  const { ui, ran } = setUp();
  render(() => (
    <>
      <CommandButton ui={ui} id="palette.open">
        <svg />
      </CommandButton>
      <CommandButton ui={ui} id="view.localAxes">
        <svg />
      </CommandButton>
      <CommandButton ui={ui} id="edit.undo">
        <svg />
      </CommandButton>
      <CommandButton ui={ui} id="help.toggleDevTools">
        <svg />
      </CommandButton>
    </>
  ));
  const palette = screen.getByRole("button", { name: "Command Palette…" });
  expect(palette.title).toBe("Command Palette… (Ctrl+Shift+P)");
  expect(palette.dataset.command).toBe("palette.open");
  fireEvent.click(palette);
  expect(
    screen.getByRole("button", { name: "Local Gizmo Axes" }).getAttribute("aria-pressed"),
  ).toBe("true");
  const undo = screen.getByRole("button", { name: "Undo" });
  expect(undo.getAttribute("aria-disabled")).toBe("true");
  fireEvent.click(undo);
  expect(ran).toEqual(["palette.open", "edit.undo"]);
  // Hidden without a Shell.
  expect(screen.queryByRole("button", { name: "Toggle Developer Tools" })).toBeNull();
});

test("the button of a command that works in Edit mode only says so in its tooltip during Play", () => {
  const { ui } = setUp({
    apps: { ...setUp().ctx.apps, shown: () => "play" },
  });
  render(() => (
    <CommandButton ui={ui} id="view.split.2">
      <svg />
    </CommandButton>
  ));
  const split = screen.getByRole("button", { name: "Two Viewports" });
  expect(split.getAttribute("aria-disabled")).toBe("true");
  expect(split.title).toBe("Two Viewports — Available in Edit mode");
});

test("a busy command's button says so", () => {
  const { ui } = setUp();
  const run = ui.commands.get("run.toggle");
  const busy = { ...ui, commands: { ...ui.commands, get: () => ({ ...run, busy: () => true }) } };
  render(() => (
    <CommandButton ui={busy} id="run.toggle">
      <svg />
    </CommandButton>
  ));
  expect(screen.getByRole("button", { name: "Run" }).getAttribute("aria-busy")).toBe("true");
});

/** A context menu opened by `open`, which gives the focus back to `back`. */
function contextMenu(ui: CommandUi, items: MenuAt["items"]) {
  const back = outside();
  const [at, setAt] = createSignal<MenuAt>();
  render(() => (
    <ContextMenu ui={ui} label="Entity actions" at={at()} onClose={() => setAt(undefined)} />
  ));
  const open = () => {
    setAt({ items, x: 10, y: 20, back });
    flush();
  };
  return { back, open };
}

test("a context menu opens on its first item, runs one, and gives the focus back", () => {
  const { ui, ran } = setUp();
  const { back, open } = contextMenu(ui, ["-", "palette.open", "-", "-", "view.resetLayout", "-"]);
  open();
  const menu = screen.getByRole("menu", { name: "Entity actions" });
  expect([...menu.children].map((c) => c.getAttribute("role") ?? c.localName)).toEqual([
    "menuitem",
    "hr",
    "menuitem",
  ]);
  expect(document.activeElement).toBe(item("Command Palette…"));
  key(document.activeElement as Element, "ArrowUp");
  key(document.activeElement as Element, "Enter");
  expect(ran).toEqual(["view.resetLayout"]);
  expect(screen.queryByRole("menu")).toBeNull();
  expect(document.activeElement).toBe(back);
});

test("a context menu closes on Esc, focus back where it was, and when the focus leaves it", () => {
  const { ui, ran } = setUp();
  const { back, open } = contextMenu(ui, ["palette.open"]);
  open();
  key(item("Command Palette…"), "Escape");
  expect(screen.queryByRole("menu")).toBeNull();
  expect(document.activeElement).toBe(back);
  open();
  const elsewhere = document.createElement("input");
  document.body.append(elsewhere);
  elsewhere.focus();
  flush();
  expect(screen.queryByRole("menu")).toBeNull();
  expect(document.activeElement).toBe(elsewhere);
  expect(ran).toEqual([]);
});

/** The Command Palette, open until it closes. */
function palette(ui: CommandUi) {
  const before = outside();
  const [open, setOpen] = createSignal(true);
  render(() => (
    <Show when={open()}>
      <CommandPalette ui={ui} onClose={() => setOpen(false)} />
    </Show>
  ));
  flush();
  const input = screen.getByRole("combobox") as HTMLInputElement;
  const type = (text: string) => {
    input.value = text;
    fireEvent.input(input);
    flush();
  };
  const options = () => screen.queryAllByRole("option").map((o) => o.textContent);
  return { before, input, type, options, open };
}

test("the Command Palette lists the commands matching what is typed, and Enter runs the first", () => {
  const { ui, ran, ctx } = setUp();
  const { before, input, type, options, open } = palette(ui);
  expect(screen.getByRole("dialog", { name: "Command Palette" })).toBeTruthy();
  expect(document.activeElement).toBe(input);
  type("reset lay");
  expect(options()).toEqual(["View: Reset Layout"]);
  key(input, "Enter");
  expect(ran).toEqual(["view.resetLayout"]);
  expect(ctx.dock.applyPreset).toHaveBeenCalledOnce();
  expect(open()).toBe(false);
  expect(document.activeElement).toBe(before);
});

test("the Command Palette moves by arrows and runs no disabled command", () => {
  const { ui, ran } = setUp();
  const { input, type } = palette(ui);
  type("undo");
  const undo = screen.getByRole("option", { name: /Undo/ });
  expect(undo.getAttribute("aria-disabled")).toBe("true");
  expect(input.getAttribute("aria-activedescendant")).toBe(undo.id);
  key(input, "Enter");
  expect(ran).toEqual([]);
  type("view showpanel");
  key(input, "ArrowDown");
  key(input, "Enter");
  expect(ran).toEqual(["view.showPanel.viewport"]);
});

test("the Command Palette says when nothing matches, and closes on Esc or when the focus leaves", () => {
  const { ui } = setUp();
  let p = palette(ui);
  p.type("zzz");
  expect(screen.getByText("No matching commands")).toBeTruthy();
  key(p.input, "Escape");
  expect(p.open()).toBe(false);
  expect(document.activeElement).toBe(p.before);
  cleanup();
  p = palette(ui);
  p.before.focus();
  flush();
  expect(p.open()).toBe(false);
});

test("in the pseudo locale the menus, buttons and palette take every text from the catalog", async () => {
  await setLocale("en-XA");
  const { ui } = setUp({ shell: { toggleDevTools: vi.fn() } });
  const { container } = render(() => (
    <>
      <MenuBar ui={ui} />
      <CommandButton ui={ui} id="run.toggle">
        <svg />
      </CommandButton>
      <CommandPalette ui={ui} onClose={() => {}} />
    </>
  ));
  flush();
  fireEvent.click(within(screen.getByRole("menubar")).getAllByRole("menuitem")[2] as HTMLElement);
  flush();
  expect(screen.getAllByRole("menuitem").length).toBeGreaterThan(5);
  expect(untranslated(container)).toEqual([]);
});

test("Language: 简体中文 in the View menu turns the menus Chinese in place, the page kept", async () => {
  const save = vi.fn(async () => {});
  const settings = createUserSettings(userFiles({ load: async () => undefined, save }, vi.fn()), {
    systemLocales: ["en-US"],
  });
  const { ui } = setUp({ settings });
  const { container } = render(() => <MenuBar ui={ui} />);
  const bar = screen.getByRole("menubar");
  fireEvent.click(screen.getByRole("menuitem", { name: "View" }));
  flush();
  fireEvent.click(screen.getByRole("menuitemradio", { name: /^Language: 简体中文/ }));
  await vi.waitFor(() => expect(save).toHaveBeenCalledWith("settings.toml", 'locale = "zh-CN"\n'));
  flush();
  expect(within(bar).getByRole("menuitem", { name: "文件" })).toBeDefined();
  expect(container.contains(bar)).toBe(true);
});
