import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test, vi } from "vitest";
import { type ConsoleLog, consoleLog } from "./console-log.ts";
import { ConsoleActions, ConsoleCounts, ConsolePanel } from "./console-panel.tsx";
import type { EditorCommand } from "./editor-commands.ts";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";
import type { CommandUi } from "./menu.tsx";

afterEach(async () => {
  cleanup();
  await setLocale("en-US");
});

/** 13:04:05 local time. */
const at = new Date(2026, 0, 1, 13, 4, 5).getTime();

/** The one command the Console's header shows, as the Editor's commands have it. */
function commandUi(log: ConsoleLog): CommandUi {
  const command: EditorCommand = {
    id: "console.clearOnPlay",
    title: (msg) => msg.commands.consoleClearOnPlay,
    checked: log.clearOnPlay.get,
    run: () => log.clearOnPlay.set(!log.clearOnPlay.get()),
  };
  return {
    mac: false,
    commands: {
      list: [command],
      get: () => command,
      execute: () => void command.run(),
      chords: () => [],
    },
  };
}

function setUp() {
  const log = consoleLog(() => at);
  const { container } = render(() => (
    <>
      <div data-testid="actions">
        <ConsoleActions log={log} ui={commandUi(log)} />
      </div>
      <ConsolePanel log={log} />
    </>
  ));
  const rows = () =>
    [...container.querySelectorAll("[role=log] > *")].map((row) =>
      [...row.children].map((cell) => cell.textContent).filter(Boolean),
    );
  return { log, container, rows, actions: within(screen.getByTestId("actions")) };
}

test("each message shows its time, App, source and text; the Editor's own have no App", () => {
  const { log, rows } = setUp();
  expect(screen.getByText("No messages.")).toBeTruthy();
  log.push(
    { app: "edit", level: "info", source: "fixture.spin", message: "spun", frame: 2 },
    { app: "play", level: "warn", source: "physics", message: "slow" },
    { level: "error", source: "editor", message: "save failed" },
  );
  flush();
  expect(rows()).toEqual([
    ["13:04:05", "Edit", "fixture.spin", "spun"],
    ["13:04:05", "Play", "physics", "slow"],
    ["13:04:05", "editor", "save failed"],
  ]);
  expect(screen.queryByText("No messages.")).toBeNull();
});

test("the header's level toggles, search, From and folding narrow the messages; Clear on Play toggles; Clear empties them", () => {
  const { log, rows, actions } = setUp();
  log.push(
    { app: "edit", level: "debug", source: "game.spin", message: "d" },
    { app: "edit", level: "info", source: "game.spin", message: "i" },
    { app: "play", level: "warn", source: "icicle.physics", message: "w" },
    { app: "play", level: "warn", source: "icicle.physics", message: "w" },
    { level: "error", source: "editor", message: "e" },
  );
  flush();
  // The message, and its count where it stands for more.
  const message = () =>
    rows().map((r) => (r.at(-1)?.startsWith("×") ? r.slice(-2).join(" ") : r.at(-1)));
  expect(message()).toEqual(["i", "w ×2", "e"]);

  fireEvent.click(actions.getByRole("button", { name: "Debug: 1" }));
  fireEvent.click(actions.getByRole("button", { name: "Warnings: 2" }));
  flush();
  expect(log.view.get().levels).toEqual({ debug: true, info: true, warn: false, error: true });
  expect(message()).toEqual(["d", "i", "e"]);

  fireEvent.input(actions.getByRole("searchbox", { name: "Filter messages" }), {
    target: { value: "SPIN" },
  });
  flush();
  expect(message()).toEqual(["d", "i"]);
  fireEvent.input(actions.getByRole("searchbox"), { target: { value: "" } });

  const from = actions.getByRole("combobox", { name: "From" }) as HTMLSelectElement;
  expect([...from.options].map((o) => [o.value, o.textContent])).toEqual([
    ["all", "All"],
    ["app:edit", "Edit"],
    ["app:play", "Play"],
    ["source:game.spin", "game.spin"],
    ["source:icicle.physics", "icicle.physics"],
    ["source:editor", "editor"],
  ]);
  fireEvent.change(from, { target: { value: "source:editor" } });
  flush();
  expect(message()).toEqual(["e"]);
  fireEvent.change(from, { target: { value: "app:play" } });
  fireEvent.click(actions.getByRole("button", { name: "Warnings: 2" }));
  fireEvent.click(actions.getByRole("button", { name: "Collapse repeats" }));
  flush();
  expect(message()).toEqual(["w", "w"]);

  const clearOnPlay = actions.getByRole("button", { name: "Clear Console on Play" });
  expect(clearOnPlay.getAttribute("aria-pressed")).toBe("true");
  fireEvent.click(clearOnPlay);
  flush();
  expect(log.clearOnPlay.get()).toBe(false);
  expect(clearOnPlay.getAttribute("aria-pressed")).toBe("false");

  fireEvent.click(actions.getByRole("button", { name: "Clear Console" }));
  flush();
  expect(log.entries()).toEqual([]);
  expect(screen.getByText("No messages.")).toBeTruthy();
});

test("the status bar counts errors and warnings in one button that opens the Console, and shows none of either", () => {
  const log = consoleLog();
  const opened = vi.fn();
  render(() => <ConsoleCounts log={log} onOpen={opened} />);
  expect(screen.queryAllByRole("button")).toEqual([]);
  log.push({ level: "warn", source: "s", message: "w" });
  flush();
  expect(screen.getByRole("button").getAttribute("aria-label")).toBe("1 warning. Show Console");
  log.push(
    { level: "error", source: "s", message: "e1" },
    { level: "error", source: "s", message: "e2" },
  );
  flush();
  const counts = screen.getByRole("button", { name: "2 errors, 1 warning. Show Console" });
  expect(counts.textContent).toBe("21");
  fireEvent.click(counts);
  expect(opened).toHaveBeenCalledTimes(1);
  log.clear();
  flush();
  expect(screen.queryAllByRole("button")).toEqual([]);
});

test("in another locale the Console's own words change and the messages stay as they are", async () => {
  const { log, container } = setUp();
  const slow = {
    app: "play",
    level: "warn",
    source: "physics",
    message: "slow",
    data: { ms: 9 },
  } as const;
  log.push(
    { app: "edit", level: "info", source: "fixture.spin", message: "spun" },
    { ...slow, frame: 1 },
    { ...slow, frame: 2 },
  );
  flush();
  fireEvent.click(screen.getByRole("button", { name: "Show data" }));
  await setLocale("en-XA");
  flush();
  expect(untranslated(container)).toEqual([]);
  expect(container.textContent).toContain("spun");
});
