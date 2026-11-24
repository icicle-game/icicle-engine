import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { parse } from "smol-toml";
import { flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import type { EditorCommand, EditorCommands } from "./editor-commands.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import { attachKeymap, chordsOf, userKeymap } from "./keymap.ts";
import { KeymapActions, KeymapPanel } from "./keymap-panel.tsx";
import { state } from "./state.ts";
import { userFiles } from "./user-files.ts";

let detach = () => {};
afterEach(async () => {
  detach();
  cleanup();
  await setLocale("en-US");
});

const list: EditorCommand[] = [
  {
    id: "scene.save",
    title: (msg) => msg.commands.sceneSave,
    keys: ["Mod+S"],
    scope: "global",
    run: () => {},
  },
  { id: "edit.undo", title: (msg) => msg.commands.editUndo, keys: ["Mod+Z"], run: () => {} },
  {
    id: "entity.duplicate",
    title: (msg) => msg.commands.entityDuplicate,
    keys: ["Mod+D"],
    run: () => {},
  },
  {
    id: "entity.despawn",
    title: (msg) => msg.commands.entityDespawn,
    keys: ["Delete"],
    scope: ["tree", "viewport"],
    run: () => {},
  },
  {
    id: "palette.open",
    title: (msg) => msg.commands.paletteOpen,
    keys: ["Mod+Shift+P"],
    scope: "global",
    run: () => {},
  },
  {
    id: "run.step",
    title: (msg) => msg.commands.runStep,
    keys: ["F7"],
    scope: "global",
    run: () => {},
  },
];

/** The panel over keymap.toml holding `text`, with the Editor's keys attached to the page. */
function setUp(text?: string) {
  const file = { text, saves: 0 };
  const keymap = userKeymap(
    userFiles(
      {
        load: async () => file.text,
        save: async (_, text) => {
          file.text = text;
          file.saves++;
        },
      },
      vi.fn(),
    ),
    false,
    vi.fn(),
  );
  const get = (id: string) => list.find((c) => c.id === id) as EditorCommand;
  const ran: string[] = [];
  const commands: EditorCommands = {
    list,
    get,
    chords: (id) => chordsOf(get(id), false, keymap.overrides.get()),
    execute: (id) => void ran.push(id),
  };
  const ui = { commands, mac: false };
  detach = attachKeymap(document, commands, false, () => "edit");
  const confirming = state(false);
  const { container } = render(() => (
    <>
      <div data-testid="actions">
        <KeymapActions confirming={confirming} />
      </div>
      <KeymapPanel ui={ui} keymap={keymap} confirming={confirming} />
    </>
  ));
  const row = (id: string) =>
    within(container.querySelector(`[data-command="${id}"]`) as HTMLElement);
  /** The file's bindings, once every write is done. */
  const bindings = async () => {
    await new Promise((resolve) => setTimeout(resolve));
    flush();
    return file.text === undefined ? undefined : (parse(file.text).bindings ?? {});
  };
  return { container, keymap, ran, file, row, bindings };
}

/** Presses a chord on the element with the focus. */
function press(key: string, init: KeyboardEventInit = {}): KeyboardEvent {
  const code = /^[a-z]$/i.test(key) ? `Key${key.toUpperCase()}` : key;
  const event = new KeyboardEvent("keydown", {
    key,
    code,
    bubbles: true,
    cancelable: true,
    ...init,
  });
  (document.activeElement as HTMLElement).dispatchEvent(event);
  flush();
  return event;
}

const record = (row: ReturnType<ReturnType<typeof setUp>["row"]>, title: string) => {
  fireEvent.click(row.getByRole("button", { name: `Add a shortcut for ${title}` }));
  flush();
};

test("each command shows its title, where its keys work, and its chords", async () => {
  const { row } = setUp();
  await new Promise((resolve) => setTimeout(resolve));
  flush();
  const save = row("scene.save");
  expect(save.getByText("Anywhere")).toBeTruthy();
  expect(save.getByText("Ctrl+S")).toBeTruthy();
  expect(row("entity.duplicate").getByText("Editor")).toBeTruthy();
  expect(row("entity.despawn").getByText("In Entities and Viewport")).toBeTruthy();
  expect(
    row("edit.undo").getByText(
      "Acts on the material editor while it has the focus, else on the World",
    ),
  ).toBeTruthy();
  expect(save.queryByText("Changed")).toBeNull();
});

test("while recording, a chord binds to the command and runs nothing; a modifier alone records nothing", async () => {
  const { row, ran, bindings } = setUp();
  record(row("run.step"), "Step");
  expect(row("run.step").getByText("Press a key combination. Esc cancels.")).toBeTruthy();
  press("Shift", { shiftKey: true });
  expect(row("run.step").getByText("Press a key combination. Esc cancels.")).toBeTruthy();
  const event = press("F8");
  expect(event.defaultPrevented).toBe(true);
  expect(row("run.step").getByText("F8")).toBeTruthy();
  expect(row("run.step").getByText("Changed")).toBeTruthy();
  expect(await bindings()).toEqual({ "run.step": ["F7", "F8"] });
  expect(ran).toEqual([]);
});

test("recording Ctrl+Shift+P takes it and does not open the Command Palette", async () => {
  const { row, ran } = setUp();
  record(row("entity.duplicate"), "Duplicate Entity");
  press("P", { ctrlKey: true, shiftKey: true });
  expect(ran).toEqual([]);
  expect(
    row("entity.duplicate").getByText(
      "Ctrl+Shift+P is also bound to “Command Palette…” (Anywhere).",
    ),
  ).toBeTruthy();
});

test("Esc and leaving the recording cancel it", async () => {
  const { row, file } = setUp();
  record(row("edit.undo"), "Undo");
  press("Escape");
  expect(row("edit.undo").queryByText("Press a key combination. Esc cancels.")).toBeNull();
  record(row("edit.undo"), "Undo");
  (document.activeElement as HTMLElement).blur();
  flush();
  expect(row("edit.undo").queryByText("Press a key combination. Esc cancels.")).toBeNull();
  await new Promise((resolve) => setTimeout(resolve));
  expect(file.saves).toBe(0);
});

test("a chord bound elsewhere asks first: bind anyway keeps both, bind and remove takes it from the other", async () => {
  const { row, bindings } = setUp();
  record(row("entity.duplicate"), "Duplicate Entity");
  press("s", { ctrlKey: true });
  const duplicate = row("entity.duplicate");
  expect(duplicate.getByText("Ctrl+S is also bound to “Save Scene” (Anywhere).")).toBeTruthy();
  expect(duplicate.getByText("The command listed later won't run on this key.")).toBeTruthy();
  fireEvent.click(duplicate.getByRole("button", { name: "Bind Anyway" }));
  expect(await bindings()).toEqual({ "entity.duplicate": ["Mod+D", "Mod+S"] });
  expect(row("scene.save").getByText("Ctrl+S")).toBeTruthy();

  fireEvent.click(duplicate.getByRole("button", { name: "Reset" }));
  record(duplicate, "Duplicate Entity");
  press("s", { ctrlKey: true });
  fireEvent.click(duplicate.getByRole("button", { name: "Bind and Remove from Others" }));
  expect(await bindings()).toEqual({ "entity.duplicate": ["Mod+D", "Mod+S"], "scene.save": [] });
  expect(row("scene.save").getByText("No shortcut")).toBeTruthy();

  record(row("edit.undo"), "Undo");
  press("d", { ctrlKey: true });
  fireEvent.click(row("edit.undo").getByRole("button", { name: "Cancel" }));
  flush();
  expect(row("edit.undo").queryByRole("button", { name: "Cancel" })).toBeNull();
  expect(await bindings()).toEqual({ "entity.duplicate": ["Mod+D", "Mod+S"], "scene.save": [] });
});

test("a command that works anywhere takes no chord without Ctrl, Alt or a function key", async () => {
  const { row, file } = setUp();
  record(row("scene.save"), "Save Scene");
  press("s");
  expect(
    row("scene.save").getByText("A command that works anywhere needs Ctrl, Alt or a function key."),
  ).toBeTruthy();
  await new Promise((resolve) => setTimeout(resolve));
  expect(file.saves).toBe(0);
});

test("removing a chord, and resetting the command, each write its entry alone", async () => {
  const { row, bindings } = setUp('[bindings]\n"future.command" = ["Mod+K"]\n');
  await bindings();
  const save = row("scene.save");
  fireEvent.click(save.getByRole("button", { name: "Remove Ctrl+S" }));
  expect(await bindings()).toEqual({ "future.command": ["Mod+K"], "scene.save": [] });
  expect(save.getByText("No shortcut")).toBeTruthy();
  fireEvent.click(save.getByRole("button", { name: "Reset" }));
  expect(await bindings()).toEqual({ "future.command": ["Mod+K"] });
  expect(save.getByText("Ctrl+S")).toBeTruthy();
});

test("Reset All asks first, then gives every command its defaults", async () => {
  const { container, row, file, bindings } = setUp('[bindings]\n"scene.save" = ["Mod+Alt+S"]\n');
  await bindings();
  const actions = within(screen.getByTestId("actions"));
  fireEvent.click(actions.getByRole("button", { name: "Reset All…" }));
  flush();
  const panel = within(container.querySelector(".icicle-keymap") as HTMLElement);
  expect(panel.getByText("Reset every shortcut to its default?")).toBeTruthy();
  fireEvent.click(within(panel.getByRole("alertdialog")).getByRole("button", { name: "Cancel" }));
  flush();
  expect(panel.queryByText("Reset every shortcut to its default?")).toBeNull();
  fireEvent.click(actions.getByRole("button", { name: "Reset All…" }));
  flush();
  fireEvent.click(within(panel.getByRole("alertdialog")).getByRole("button", { name: "Reset" }));
  await bindings();
  expect(parse(file.text as string)).toEqual({});
  expect(row("scene.save").getByText("Ctrl+S")).toBeTruthy();
});

test("searching by a chord as shown or as written finds the commands bound to it", async () => {
  const { container } = setUp();
  const shown = () =>
    [...container.querySelectorAll("[data-command]")].map((e) => e.getAttribute("data-command"));
  const search = screen.getByRole("searchbox", { name: "Search commands or keys" });
  fireEvent.input(search, { target: { value: "ctrl+d" } });
  flush();
  expect(shown()).toEqual(["entity.duplicate"]);
  fireEvent.input(search, { target: { value: "MOD+D" } });
  flush();
  expect(shown()).toEqual(["entity.duplicate"]);
  fireEvent.input(search, { target: { value: "save" } });
  flush();
  expect(shown()).toEqual(["scene.save"]);
});

test("every control is a button or field, every icon button is named, and the pseudo locale reaches all text", async () => {
  await setLocale("en-XA");
  const { container } = setUp('[bindings]\n"scene.save" = ["Mod+Alt+S"]\n');
  await new Promise((resolve) => setTimeout(resolve));
  flush();
  fireEvent.click(within(screen.getByTestId("actions")).getAllByRole("button")[0] as HTMLElement);
  flush();
  const duplicate = within(
    container.querySelector('[data-command="entity.duplicate"]') as HTMLElement,
  );
  fireEvent.click(duplicate.getAllByRole("button").at(-1) as HTMLElement);
  flush();
  press("z", { ctrlKey: true });
  for (const button of container.querySelectorAll("button")) {
    expect(button.getAttribute("aria-label") ?? button.textContent?.trim()).toBeTruthy();
  }
  expect(untranslated(container)).toEqual([]);
});
