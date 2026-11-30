import { expect, test } from "vitest";
import { enUS } from "./en-US/index.ts";
import { zhCN } from "./zh-CN/index.ts";

type Section = Record<string, unknown>;

/** Every parameter reads as "1", enough to render any function message. */
const anyParams = new Proxy({}, { get: () => "1" });
const render = (message: unknown): string =>
  typeof message === "function" ? message(anyParams) : String(message);

const entries = (catalog: unknown) =>
  Object.entries(catalog as Record<string, Section>).flatMap(([section, messages]) =>
    Object.entries(messages).map(([key, message]) => ({ at: `${section}.${key}`, message })),
  );
const en = new Map(entries(enUS).map(({ at, message }) => [at, message]));
const zh = entries(zhCN).map(({ at, message }) => ({ at, text: render(message) }));

/** Messages that read the same in both languages: only numbers, units and data. */
const sameOnPurpose = new Set([
  "assetTypes.icicle.vrm",
  "assets.where",
  "assets.inFolder",
  "timeline.track",
  "timeline.clip",
  "shell.frame",
  "shell.upscaling",
  "shell.count",
  "dnd.more",
  "shell.gpu",
  "shell.gpuTitle",
  "shell.uiScale",
  "shell.pathSeparator",
  "shell.layoutVfx",
  "shell.layoutModified",
  "settings.diagnosticAt",
  "console.repeated",
  "viewport.meters",
  "viewport.degrees",
  "viewport.cellLabel",
  "viewport.statsFrame",
  "viewport.statsGpu",
  "viewport.statsCpu",
  "viewport.gameAspect",
  "viewport.gameResolution",
  "viewport.gameRatio",
  "fields.lightness",
  "fields.chroma",
  "fields.hue",
  "themeEditor.minimum",
  "start.brand",
  "start.template3d",
  "start.template2d",
]);

/**
 * Latin words zh-CN keeps: unit symbols, key names, the keys and values of Theme files, and names
 * that are not translated.
 */
const keptLatin = new Set([
  "fps",
  "ms",
  "m",
  "GPU",
  "CPU",
  "GI",
  "SDF",
  "UV",
  "WASD",
  "Gizmo",
  "VFX",
  "VRM",
  // 2D and 3D.
  "D",
  "icicle",
  // Component and Asset type names.
  "Animation",
  "Player",
  "Clip",
  "Ctrl",
  "Shift",
  "Alt",
  // F1 and the other function keys.
  "F",
  "TOML",
  "mode",
  "dark",
  "light",
  "extends",
  "rgb",
  "rrggbb",
  "rrggbbaa",
  "oklch",
  // OKLCH channels.
  "L",
  "C",
  "H",
]);

const han = "\\p{Script=Han}";
const fullWidth = "，。：；、“”（）…";

/** What breaks the zh-CN voice in a text: half-width punctuation, missing or extra spaces. */
function punctuationFaults(text: string): string[] {
  const faults = [
    // A mark between digits writes a number or a clock (1,204 · 00:12.4).
    [/[;?()"']|(?<!\d)[,.:]|[,.:](?!\d)/, "half-width punctuation"],
    [new RegExp(`${han}[A-Za-z0-9]|[A-Za-z0-9]${han}`, "u"), "no space between Han and Latin"],
    [new RegExp(`[${fullWidth}] | [${fullWidth}]`, "u"), "a space beside full-width punctuation"],
    [/请|您|点击|！/, "a word or mark the voice avoids"],
  ] as const;
  return faults.filter(([pattern]) => pattern.test(text)).map(([, fault]) => fault);
}

test("punctuationFaults finds half-width marks, unspaced Latin and spaced full-width marks", () => {
  expect(punctuationFaults("无法保存“1”。检查该文件夹是否可写。")).toEqual([]);
  expect(punctuationFaults("无法保存场景.")).toEqual(["half-width punctuation"]);
  expect(punctuationFaults("已选 3 个 · 12 个实体")).toEqual([]);
  expect(punctuationFaults("主题：Basalt")).toEqual([]);
  expect(punctuationFaults("运行中 · 00:12.4 · 1,204 个实体")).toEqual([]);
  expect(punctuationFaults("已选3个")).toEqual(["no space between Han and Latin"]);
  expect(punctuationFaults("主题: 冰川")).toEqual(["half-width punctuation"]);
  expect(punctuationFaults("没有项目 。")).toEqual(["a space beside full-width punctuation"]);
  expect(punctuationFaults("请点击保存")).toEqual(["a word or mark the voice avoids"]);
});

test("zh-CN translates every en-US message, each a string or a function as in en-US", () => {
  expect(zh.map(({ at }) => at)).toEqual([...en.keys()]);
  for (const { at, message } of entries(zhCN)) {
    expect(typeof message, at).toBe(typeof en.get(at));
  }
});

test("a zh-CN message reads differently from en-US unless it is only numbers, units and data", () => {
  expect(
    zh.filter(({ at, text }) => text === render(en.get(at)) && !sameOnPurpose.has(at)),
  ).toEqual([]);
  expect([...sameOnPurpose].filter((at) => !en.has(at))).toEqual([]);
});

test("zh-CN keeps Latin words only for unit symbols, key names and untranslated names", () => {
  expect(
    zh.flatMap(({ at, text }) =>
      [...text.matchAll(/[A-Za-z]+/g)]
        .filter(([w]) => !keptLatin.has(w))
        .map(([w]) => `${at}: ${w}`),
    ),
  ).toEqual([]);
});

test("zh-CN writes full-width punctuation, spaces Han from Latin and digits, and avoids 请, 您 and 点击", () => {
  expect(
    zh.flatMap(({ at, text }) => punctuationFaults(text).map((fault) => `${at}: ${fault}`)),
  ).toEqual([]);
});

test("a zh-CN sentence ends with 。 and a title asking for input with …, as in en-US", () => {
  const ending = (text: string) => (/[.。]$/.test(text) ? "." : text.endsWith("…") ? "…" : "");
  expect(zh.filter(({ at, text }) => ending(text) !== ending(render(en.get(at))))).toEqual([]);
  expect(zh.filter(({ text }) => text.endsWith("."))).toEqual([]);
});

test("a zh-CN wrong-type diagnostic names the TOML type in Chinese", () => {
  const wrongType = zhCN.themeDiagnostics["wrong-type"];
  expect(wrongType({ expected: "string" })).toBe("必须是字符串。");
  expect(wrongType({ expected: "number" })).toBe("必须是数字。");
  expect(wrongType({ expected: "table" })).toBe("必须是表。");
});
