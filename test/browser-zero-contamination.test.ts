import { execFileSync } from "node:child_process";
import { mkdtempSync, readdirSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, relative, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { describe, expect, test } from "vitest";

const rootDir = fileURLToPath(new URL("..", import.meta.url));

const forbiddenDesktopSymbols = [
  "@icicle-engine/host-desktop",
  "icicle-desktop.node",
  "glfwInit",
  "FT_Init_FreeType",
  "libxess",
  "nvngx_dlss",
  "sl.interposer",
  "amd_fidelityfx_loader",
  "DirectSR.dll",
  "MetalFX.framework",
] as const;

function collectFiles(dir: string): string[] {
  const out: string[] = [];
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const full = join(dir, entry.name);
    if (entry.isDirectory()) {
      out.push(...collectFiles(full));
    } else if (entry.isFile()) {
      out.push(full);
    }
  }
  return out;
}

describe("browser production build zero desktop contamination", () => {
  test("examples/hello Vite production dist/ contains zero desktop-native symbols", () => {
    const outDir = mkdtempSync(join(tmpdir(), "icicle-browser-dist-"));
    try {
      execFileSync(
        "pnpm",
        [
          "--filter",
          "@icicle-engine/example-hello",
          "exec",
          "vite",
          "build",
          "--outDir",
          outDir,
          "--emptyOutDir",
        ],
        { cwd: rootDir, stdio: "pipe" },
      );

      const files = collectFiles(outDir);
      expect(files.some((f) => f.endsWith("index.html"))).toBe(true);
      expect(files.some((f) => f.endsWith(".js"))).toBe(true);

      const violations: string[] = [];
      for (const file of files) {
        const text = readFileSync(file, "utf8");
        const rel = relative(resolve(outDir), file);
        for (const symbol of forbiddenDesktopSymbols) {
          if (text.includes(symbol)) {
            violations.push(`${rel} contains forbidden desktop symbol "${symbol}"`);
          }
        }
      }
      expect(violations).toEqual([]);
    } finally {
      rmSync(outDir, { recursive: true, force: true });
    }
  }, 60_000);
});
