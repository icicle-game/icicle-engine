import { execFileSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { win32 } from "node:path";
import { fontsUrl, loadTextEngine, sfntCovers } from "@icicle-engine/text";
import { expect, test } from "vitest";
import { systemFontFallback } from "./font-fallback.ts";

const bundled = (file: string) => new Uint8Array(readFileSync(new URL(file, fontsUrl)));
const ben = 0x7287; // 犇: outside GB2312, so outside the Bundled Noto Sans SC subset

/** The font file fontconfig picks for the code point when it has the code point, else "". */
function fcMatchFile(cp: number): string {
  try {
    const [file = "", index = "0"] = execFileSync(
      "fc-match",
      ["-f", "%{file}\n%{index}", `sans-serif:charset=${cp.toString(16)}`],
      { encoding: "utf8" },
    ).split("\n");
    return sfntCovers(new Uint8Array(readFileSync(file)), Number(index), cp) ? file : "";
  } catch {
    return "";
  }
}

test("on Windows the first candidate font that has the code point is read", async () => {
  const fonts = win32.join("C:\\Windows", "Fonts");
  const files = new Map([
    [win32.join(fonts, "msyh.ttc"), bundled("Inter.ttf")],
    [win32.join(fonts, "malgun.ttf"), bundled("JetBrainsMono.ttf")],
  ]);
  const read = async (path: string) => {
    const bytes = files.get(path);
    if (!bytes) throw Object.assign(new Error(`ENOENT: ${path}`), { code: "ENOENT" });
    return bytes;
  };
  const fallback = systemFontFallback({ platform: "win32", readFile: read, env: {} });
  expect(await fallback(0x41)).toMatchObject({ name: "Microsoft YaHei", index: 0 });
  expect(await fallback(0x2591)).toEqual({
    bytes: files.get(win32.join(fonts, "malgun.ttf")),
    index: 0,
    name: "Malgun Gothic",
    path: win32.join(fonts, "malgun.ttf"),
  });
  expect(await fallback(0x25e2)).toBeUndefined();
});

test("on macOS the candidates are the system's CJK and symbol fonts", async () => {
  const asked: string[] = [];
  const fallback = systemFontFallback({
    platform: "darwin",
    readFile: async (path) => {
      asked.push(path);
      throw new Error("ENOENT");
    },
  });
  expect(await fallback(ben)).toBeUndefined();
  expect(asked).toEqual([
    "/System/Library/Fonts/PingFang.ttc",
    "/System/Library/Fonts/Hiragino Sans GB.ttc",
    "/System/Library/Fonts/AppleSDGothicNeo.ttc",
    "/System/Library/Fonts/Apple Symbols.ttf",
  ]);
});

test.skipIf(process.platform !== "linux" || fcMatchFile(ben) === "")(
  "on Linux a hanzi outside GB2312 is drawn with the font fontconfig finds for it",
  async () => {
    const fallback = systemFontFallback();
    const file = await fallback(ben);
    expect(file?.path).toBe(fcMatchFile(ben));
    const engine = await loadTextEngine();
    const style = { family: "ui", size: 13, lineHeight: 16 };
    expect(engine.layout("犇", style).glyphs[0]?.glyph).toBe(0);
    engine.useFallback(fallback);
    await engine.settled();
    expect(engine.layout("犇", style).glyphs[0]?.glyph).not.toBe(0);
    const faces = (await engine.report()).faces;
    expect(faces.at(-1)).toMatchObject({ source: "system", path: file?.path, family: file?.name });
  },
);
