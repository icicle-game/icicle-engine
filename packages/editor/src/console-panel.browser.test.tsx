// The Console laid out by Chromium: a new message scrolls into view; the header and rows as seen.
import { cleanup, render, screen, within } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test } from "vitest";
import { type ConsoleLog, consoleLog } from "./console-log.ts";
import { ConsoleActions, ConsolePanel } from "./console-panel.tsx";
import type { EditorCommand } from "./editor-commands.ts";
import type { CommandUi } from "./menu.tsx";

afterEach(cleanup);

const bottom = (element: Element) => element.getBoundingClientRect().bottom;

test("a new message scrolls the list to its end", async () => {
  const log = consoleLog();
  render(() => (
    <div style={{ height: "120px" }}>
      <ConsolePanel log={log} />
    </div>
  ));
  const add = (n: number) =>
    log.push(
      ...Array.from({ length: n }, (_, i) => ({
        level: "info" as const,
        source: "s",
        message: `m${i}`,
      })),
    );
  add(1);
  flush();
  const list = screen.getByRole("log");
  for (let i = 0; i < 3; i++) {
    add(20);
    flush();
    await new Promise(requestAnimationFrame);
    const rows = list.querySelectorAll("[data-level]");
    expect(list.scrollHeight).toBeGreaterThan(list.clientHeight);
    expect(bottom(rows[rows.length - 1] as Element)).toBeLessThanOrEqual(bottom(list) + 1);
  }
});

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
  const log = consoleLog();
  render(() => (
    <div style={{ height: "300px" }}>
      <div data-testid="actions">
        <ConsoleActions log={log} ui={commandUi(log)} />
      </div>
      <ConsolePanel log={log} />
    </div>
  ));
  return { log, actions: within(screen.getByTestId("actions")) };
}

test("each level toggle says whether it is on and how many messages it has, 999+ from 1000", () => {
  const { log, actions } = setUp();
  log.push(
    ...Array.from({ length: 1000 }, () => ({ level: "debug" as const, source: "s", message: "d" })),
    { level: "warn", source: "s", message: "w" },
  );
  flush();
  const debug = actions.getByRole("button", { name: "Debug: 1,000" });
  expect(debug.getAttribute("aria-pressed")).toBe("false");
  expect(debug.textContent).toBe("999+");
  const warnings = actions.getByRole("button", { name: "Warnings: 1" });
  expect(warnings.getAttribute("aria-pressed")).toBe("true");
  expect(warnings.textContent).toBe("1");
  expect(actions.getByRole("button", { name: "Errors: 0" }).textContent).toBe("0");
});

test("repeats fold into a row marked ×N whose tooltip gives the frames; a row with data opens to show it", () => {
  const { log } = setUp();
  const slow = {
    app: "play",
    level: "warn",
    source: "s",
    message: "slow",
    data: { ms: 40 },
  } as const;
  log.push(
    { ...slow, frame: 120 },
    { ...slow, frame: 150 },
    {
      ...slow,
      frame: 180,
    },
  );
  flush();
  const badge = screen.getByText("×3");
  expect(badge.getAttribute("title")).toBe("Frames 120–180");

  const toggle = screen.getByRole("button", { name: "Show data" });
  expect(toggle.getAttribute("aria-expanded")).toBe("false");
  toggle.click();
  flush();
  expect(toggle.getAttribute("aria-expanded")).toBe("true");
  expect(toggle.getAttribute("aria-label")).toBe("Hide data");
  const data = screen.getByRole("log").querySelector("pre");
  expect(data?.textContent).toBe('{\n  "ms": 40\n}');
  expect(data?.getBoundingClientRect().height).toBeGreaterThan(0);
  toggle.click();
  flush();
  expect(screen.getByRole("log").querySelector("pre")).toBeNull();
});

test("with messages all filtered out, the Console says none match", () => {
  const { log } = setUp();
  log.push({ level: "info", source: "s", message: "i" });
  log.view.set({ ...log.view.get(), search: "nothing like it" });
  flush();
  expect(screen.getByText("No messages match.")).toBeTruthy();
  expect(screen.queryByRole("log")).toBeNull();
});
