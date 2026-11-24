import { expect, test } from "vitest";
import { consoleLog } from "./console-log.ts";

test("entries from the Edit App, the Play App and the Editor are kept in the order they came, numbered and timed", () => {
  let now = 100;
  const log = consoleLog(() => now++);
  log.push({ app: "edit", level: "info", source: "fixture.spin", message: "spun", frame: 3 });
  log.push(
    { app: "play", level: "warn", source: "physics", message: "slow", frame: 1 },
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
    { seq: 1, at: 101, app: "play", level: "warn", source: "physics", message: "slow", frame: 1 },
    { seq: 2, at: 102, level: "error", source: "editor", message: "save failed" },
  ]);
});

test("only the newest 1000 entries are kept", () => {
  const log = consoleLog();
  const many = (n: number, from: number) =>
    Array.from({ length: n }, (_, i) => ({
      level: "info" as const,
      source: "s",
      message: `${from + i}`,
    }));
  log.push(...many(999, 0));
  log.push(...many(3, 999));
  expect(log.entries()).toHaveLength(1000);
  expect(log.entries()[0]?.message).toBe("2");
  expect(log.entries().at(-1)?.message).toBe("1001");
});

test("the level filter shows all, warnings and errors, or errors alone; counts are of every entry", () => {
  const log = consoleLog();
  log.push(
    { level: "debug", source: "s", message: "d" },
    { level: "info", source: "s", message: "i" },
    { level: "warn", source: "s", message: "w" },
    { level: "error", source: "s", message: "e" },
  );
  const shown = () => log.shown().map((e) => e.message);
  expect(shown()).toEqual(["d", "i", "w", "e"]);
  log.filter.set("warn");
  expect(shown()).toEqual(["w", "e"]);
  log.filter.set("error");
  expect(shown()).toEqual(["e"]);
  expect(log.counts()).toEqual({ error: 1, warn: 1 });
});

test("clearing empties the log; numbering goes on", () => {
  const log = consoleLog();
  log.push({ level: "info", source: "s", message: "a" });
  log.clear();
  expect(log.entries()).toEqual([]);
  expect(log.counts()).toEqual({ error: 0, warn: 0 });
  log.push({ level: "info", source: "s", message: "b" });
  expect(log.entries()[0]?.seq).toBe(1);
});
