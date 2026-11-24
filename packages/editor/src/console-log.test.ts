import { expect, test } from "vitest";
import { type ConsoleEntry, type ConsoleView, consoleLog } from "./console-log.ts";

type Pushed = Omit<ConsoleEntry, "seq" | "at">;

test("entries from the Edit App, the Play App and the Editor are kept in the order they came, numbered and timed, with their data", () => {
  let now = 100;
  const log = consoleLog(() => now++);
  log.push({ app: "edit", level: "info", source: "fixture.spin", message: "spun", frame: 3 });
  log.push(
    { app: "play", level: "warn", source: "physics", message: "slow", frame: 1, data: { ms: 40 } },
    { level: "error", source: "editor", message: "save failed" },
  );
  expect(log.entries()).toEqual([
    {
      seq: 0,
      at: 100,
      app: "edit",
      level: "info",
      source: "fixture.spin",
      message: "spun",
      frame: 3,
    },
    {
      seq: 1,
      at: 101,
      app: "play",
      level: "warn",
      source: "physics",
      message: "slow",
      frame: 1,
      data: { ms: 40 },
    },
    { seq: 2, at: 102, level: "error", source: "editor", message: "save failed" },
  ]);
});

const many = (n: number, level: Pushed["level"], from = 0): Pushed[] =>
  Array.from({ length: n }, (_, i) => ({ level, source: "s", message: `${from + i}` }));

test("only the newest 1000 entries of other levels are kept", () => {
  const log = consoleLog();
  log.push(...many(999, "info"));
  log.push(...many(3, "warn", 999));
  expect(log.entries()).toHaveLength(1000);
  expect(log.entries()[0]?.message).toBe("2");
  expect(log.entries().at(-1)?.message).toBe("1001");
});

test("debug entries are kept 1000 apart from the rest, so a flood of them pushes out no error", () => {
  const log = consoleLog();
  log.push(...many(5, "error"));
  log.push(...many(1500, "debug"));
  log.push(...many(5, "error", 5));
  const messages = (level: Pushed["level"]) =>
    log
      .entries()
      .filter((e) => e.level === level)
      .map((e) => e.message);
  expect(messages("error")).toEqual(["0", "1", "2", "3", "4", "5", "6", "7", "8", "9"]);
  expect(messages("debug")).toHaveLength(1000);
  expect(messages("debug")[0]).toBe("500");
  expect(messages("debug").at(-1)).toBe("1499");
});

/** The message of each row, with its count where it stands for more than one entry. */
const shown = (log: ReturnType<typeof consoleLog>) =>
  log.rows().map((r) => (r.count > 1 ? `${r.first.message}×${r.count}` : r.first.message));

const view = (log: ReturnType<typeof consoleLog>, change: Partial<ConsoleView>) =>
  log.view.set({ ...log.view.get(), ...change });

test("the level toggles show any mix of levels, debug off at first; counts are of every entry kept", () => {
  const log = consoleLog();
  log.push(
    { level: "debug", source: "s", message: "d" },
    { level: "info", source: "s", message: "i" },
    { level: "warn", source: "s", message: "w" },
    { level: "error", source: "s", message: "e" },
    { level: "error", source: "s", message: "e2" },
  );
  expect(shown(log)).toEqual(["i", "w", "e", "e2"]);
  view(log, { levels: { debug: true, info: false, warn: false, error: true } });
  expect(shown(log)).toEqual(["d", "e", "e2"]);
  view(log, { levels: { debug: false, info: false, warn: true, error: false } });
  expect(shown(log)).toEqual(["w"]);
  expect(log.counts()).toEqual({ debug: 1, info: 1, warn: 1, error: 2 });
});

test("From narrows to one App or one source, and lists the Apps and sources seen in the order they came", () => {
  const log = consoleLog();
  log.push(
    { app: "edit", level: "info", source: "game.spin", message: "a" },
    { app: "play", level: "info", source: "icicle.physics", message: "b" },
    { level: "error", source: "editor", message: "c" },
    { app: "play", level: "info", source: "game.spin", message: "d" },
  );
  expect(log.origins()).toEqual({
    apps: ["edit", "play"],
    sources: ["game.spin", "icicle.physics", "editor"],
  });
  view(log, { from: "app:play" });
  expect(shown(log)).toEqual(["b", "d"]);
  view(log, { from: "source:game.spin" });
  expect(shown(log)).toEqual(["a", "d"]);
  view(log, { from: "all" });
  expect(shown(log)).toEqual(["a", "b", "c", "d"]);
});

test("search matches the message or the source, whatever the case", () => {
  const log = consoleLog();
  log.push(
    { level: "info", source: "icicle.physics", message: "stepped" },
    { level: "info", source: "game.spin", message: "Body asleep" },
    { level: "info", source: "game.spin", message: "spun" },
  );
  view(log, { search: "BODY" });
  expect(shown(log)).toEqual(["Body asleep"]);
  view(log, { search: "Physics" });
  expect(shown(log)).toEqual(["stepped"]);
});

test("repeats in a row fold into one row from the first to the last, also across entries filtered out, never across other data", () => {
  const log = consoleLog();
  const again = (frame: number, data?: Pushed["data"]): Pushed => ({
    app: "play",
    level: "warn",
    source: "s",
    message: "slow",
    frame,
    ...(data === undefined ? {} : { data }),
  });
  log.push(
    again(1),
    again(2),
    { app: "play", level: "debug", source: "s", message: "hidden" },
    again(3),
    { app: "edit", level: "warn", source: "s", message: "slow" },
    again(4, { ms: 1 }),
    again(5, { ms: 2 }),
  );
  expect(shown(log)).toEqual(["slow×3", "slow", "slow", "slow"]);
  const [row] = log.rows();
  expect([row?.first.frame, row?.last.frame, row?.count]).toEqual([1, 3, 3]);

  view(log, { collapse: false });
  expect(shown(log)).toEqual(["slow", "slow", "slow", "slow", "slow", "slow"]);
});

test("clearing empties the log; numbering goes on", () => {
  const log = consoleLog();
  log.push({ level: "info", source: "s", message: "a" });
  log.clear();
  expect(log.entries()).toEqual([]);
  expect(log.counts()).toEqual({ debug: 0, info: 0, warn: 0, error: 0 });
  log.push({ level: "info", source: "s", message: "b" });
  expect(log.entries()[0]?.seq).toBe(1);
});

test("Play starting clears the log while Clear on Play is on, which it is at first", () => {
  const log = consoleLog();
  log.push({ level: "info", source: "s", message: "a" });
  log.playStarted();
  expect(log.entries()).toEqual([]);
  log.clearOnPlay.set(false);
  log.push({ level: "info", source: "s", message: "b" });
  log.playStarted();
  expect(log.entries().map((e) => e.message)).toEqual(["b"]);
});

test("the kept settings are the level toggles, folding and Clear on Play; setting them leaves From and search alone", () => {
  const log = consoleLog();
  expect(log.prefs.get()).toEqual({
    levels: { debug: false, info: true, warn: true, error: true },
    collapse: true,
    clearOnPlay: true,
  });
  view(log, { from: "app:play", search: "x" });
  const levels = { debug: true, info: true, warn: false, error: true };
  log.prefs.set({ levels, collapse: false, clearOnPlay: false });
  expect(log.view.get()).toEqual({ levels, collapse: false, from: "app:play", search: "x" });
  expect(log.clearOnPlay.get()).toBe(false);
});
