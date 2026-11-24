import fs from "node:fs";
import { createRequire } from "node:module";
import solid from "@solidjs/vite-plugin";
import type { Plugin } from "vite";
import { defineConfig } from "vitest/config";

/**
 * dockview-core 8.9.1 ships no .css file: only its UMD bundle carries the stylesheet,
 * as a string it injects itself. This serves that string as `virtual:dockview.css`.
 */
function dockviewCss(): Plugin {
  const id = "virtual:dockview.css";
  return {
    name: "dockview-css",
    resolveId: (s) => (s === id ? `\0${id}` : undefined),
    load(s) {
      if (s !== `\0${id}`) return;
      const umd = createRequire(import.meta.url).resolve("dockview-core/dist/dockview-core.js");
      const m = fs.readFileSync(umd, "utf8").match(/s\.textContent = ("(?:[^"\\]|\\.)*");/);
      if (!m) throw new Error("dockview-core's UMD bundle no longer embeds its stylesheet.");
      return JSON.parse(m[1]) as string;
    },
  };
}

export default defineConfig({
  plugins: [dockviewCss(), solid({
      // @lucide/solid resolves (via the "solid" export condition) to uncompiled .jsx source,
      // so a narrowed include must name it too, or Vite's own JSX transform emits React calls.
      include: ["src/**/*.tsx", "**/node_modules/@lucide/solid/dist/source/**/*.jsx"],
      performanceTracks: false,
      refresh: false,
    })],
  test: { environment: "happy-dom", include: ["src/**/*.test.tsx"] },
});
