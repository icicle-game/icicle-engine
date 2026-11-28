import { expect, test } from "vitest";
import { enUS } from "./en-US/index.ts";
import { zhCN } from "./zh-CN/index.ts";

/** Messages whose zh-CN text is the en-US text on purpose: key names, units, figures. */
const same = [
  "keys.ctrl",
  "keys.alt",
  "keys.shift",
  "keys.delete",
  "keys.backspace",
  "viewport.stats.fps",
  "viewport.stats.gpu",
  "viewport.stats.cpu",
  "viewport.stats.unavailable",
  "viewport.stats.requested",
  "console.count",
  "console.countCapped",
  "console.repeated",
  "game.sizeAspect",
  "game.sizeFixed",
  "game.scalePercent",
  "profiler.unavailable",
  "profiler.fps",
  "profiler.columns.gpu",
  "profiler.threads.gpu",
  // Step, System, Schedule and Pass are terms kept in English.
  "profiler.historyTooltip",
  "profiler.spanTooltip",
  "profiler.columns.system",
  "profiler.columns.schedule",
  "profiler.columns.pass",
  // Text that Intl formats in the catalog's locale, a file name with the brand, and two names.
  "timeline.timeValue",
  "inspector.expressionPercent",
  "vfx.zoomPercent",
  "vfx.summaryLifetime",
  "shell.windowTitle",
  "viewport.cellLabel",
  // The name of a color space.
  "inspector.srgb",
  // Template names shared across locales.
  "start.template3d",
  "start.template2d",
];

/** Every message by its dotted path; a function stands for its source. */
function flatten(catalog: object, prefix = ""): Map<string, string> {
  const flat = new Map<string, string>();
  for (const [key, value] of Object.entries(catalog)) {
    const path = `${prefix}${key}`;
    if (typeof value === "object") {
      for (const entry of flatten(value, `${path}.`)) flat.set(...entry);
    } else flat.set(path, String(value));
  }
  return flat;
}

const en = flatten(enUS);
const zh = flatten(zhCN);

test("no zh-CN message is its en-US text copied, save the ones listed as the same on purpose", () => {
  expect(zh.size).toBe(en.size);
  expect([...zh].filter(([path, text]) => text === en.get(path) && !same.includes(path))).toEqual(
    [],
  );
});

test("every message listed as the same on purpose exists", () => {
  expect(same.filter((path) => !en.has(path))).toEqual([]);
});
