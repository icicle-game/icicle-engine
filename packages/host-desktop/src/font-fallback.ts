import { execFile } from "node:child_process";
import { readFile } from "node:fs/promises";
import { win32 } from "node:path";
import type { HostFontFile, Optional } from "@icicle-engine/core";
import { sfntCovers, sfntFontCount } from "@icicle-engine/text";

/** System fonts tried in order on Windows (in `%WINDIR%\Fonts`) and macOS, by family name. */
const candidates = {
  win32: [
    ["msyh.ttc", "Microsoft YaHei"],
    ["msjh.ttc", "Microsoft JhengHei"],
    ["YuGothR.ttc", "Yu Gothic"],
    ["malgun.ttf", "Malgun Gothic"],
    ["seguisym.ttf", "Segoe UI Symbol"],
  ],
  darwin: [
    ["/System/Library/Fonts/PingFang.ttc", "PingFang SC"],
    ["/System/Library/Fonts/Hiragino Sans GB.ttc", "Hiragino Sans GB"],
    ["/System/Library/Fonts/AppleSDGothicNeo.ttc", "Apple SD Gothic Neo"],
    ["/System/Library/Fonts/Apple Symbols.ttf", "Apple Symbols"],
  ],
} as const;

export interface SystemFontFallbackOptions {
  /** `process.platform` by default. */
  readonly platform?: Optional<NodeJS.Platform>;
  readonly readFile?: Optional<(path: string) => Promise<Uint8Array>>;
  /** Where `WINDIR` is read; `process.env` by default. */
  readonly env?: Optional<Readonly<Record<string, Optional<string>>>>;
}

const fcMatch = (cp: number): Promise<string> =>
  new Promise((resolve) => {
    const pattern = `sans-serif:charset=${cp.toString(16)}`;
    execFile("fc-match", ["-f", "%{file}\n%{index}\n%{family[0]}", pattern], (error, out) =>
      resolve(error ? "" : out),
    );
  });

/**
 * The Desktop Host's `fontFallback`: on Linux the font fontconfig matches for the code point, on
 * Windows and macOS the first of a fixed list of CJK and symbol fonts that has it.
 */
export function systemFontFallback(
  options: SystemFontFallbackOptions = {},
): (codePoint: number) => Promise<Optional<HostFontFile>> {
  const { platform = process.platform, env = process.env } = options;
  const read = options.readFile ?? readFile;
  const open = async (path: string, name: string, index: number) => {
    try {
      return { bytes: new Uint8Array(await read(path)), index, name, path };
    } catch {
      return undefined;
    }
  };

  if (platform === "win32" || platform === "darwin") {
    const fonts = win32.join(env.WINDIR ?? "C:\\Windows", "Fonts");
    const list = candidates[platform].map(([file, name]) => ({
      path: platform === "win32" ? win32.join(fonts, file) : file,
      name,
    }));
    return async (cp) => {
      for (const { path, name } of list) {
        const file = await open(path, name, 0);
        if (!file) continue;
        for (let index = 0; index < sfntFontCount(file.bytes); index++) {
          if (sfntCovers(file.bytes, index, cp)) return { ...file, index };
        }
      }
      return undefined;
    };
  }

  return async (cp) => {
    const [path = "", index = "0", name = ""] = (await fcMatch(cp)).split("\n");
    if (path === "") return undefined;
    const file = await open(path, name, Number(index));
    // fontconfig answers with its best match even when no font has the code point.
    return file && sfntCovers(file.bytes, file.index, cp) ? file : undefined;
  };
}
