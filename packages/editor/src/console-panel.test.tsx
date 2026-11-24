import { cleanup, fireEvent, render, screen, within } from "@solidjs/testing-library";
import { flush } from "solid-js";
import { afterEach, expect, test } from "vitest";
import { consoleLog } from "./console-log.ts";
import { ConsoleActions, ConsolePanel } from "./console-panel.tsx";
import { setLocale } from "./i18n/i18n.ts";
import { untranslated } from "./i18n/untranslated.ts";

afterEach(async () => {
  cleanup();
  await setLocale("en-US");
});

/** 13:04:05 local time. */
const at = new Date(2026, 0, 1, 13, 4, 5).getTime();

function setUp() {
  const log = consoleLog(() => at);
  const { container } = render(() => (
    <>
      <div data-testid="actions">
        <ConsoleActions log={log} />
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

test("the header's level filter narrows the messages, and Clear empties them", () => {
  const { log, rows, actions } = setUp();
  log.push(
    { level: "info", source: "s", message: "i" },
    { level: "warn", source: "s", message: "w" },
    { level: "error", source: "s", message: "e" },
  );
  flush();
  const filter = actions.getByRole("combobox", { name: "Show" }) as HTMLSelectElement;
  fireEvent.change(filter, { target: { value: "warn" } });
  flush();
  expect(rows().map((r) => r.at(-1))).toEqual(["w", "e"]);
  fireEvent.change(filter, { target: { value: "error" } });
  flush();
  expect(rows().map((r) => r.at(-1))).toEqual(["e"]);

  fireEvent.click(actions.getByRole("button", { name: "Clear Console" }));
  flush();
  expect(log.entries()).toEqual([]);
  expect(screen.getByText("No messages.")).toBeTruthy();
});

test("a new message scrolls the list to its end", () => {
  const { log, container } = setUp();
  log.push({ level: "info", source: "s", message: "a" });
  flush();
  const list = container.querySelector("[role=log]") as HTMLElement;
  Object.defineProperty(list, "scrollHeight", { get: () => 500 });
  log.push({ level: "info", source: "s", message: "b" });
  flush();
  expect(list.scrollTop).toBe(500);
});

test("in another locale the Console's own words change and the messages stay as they are", async () => {
  const { log, container } = setUp();
  log.push({ app: "edit", level: "info", source: "fixture.spin", message: "spun" });
  await setLocale("en-XA");
  flush();
  expect(untranslated(container)).toEqual([]);
  expect(container.textContent).toContain("spun");
});
