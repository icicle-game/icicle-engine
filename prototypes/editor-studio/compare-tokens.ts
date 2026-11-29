// PROTOTYPE: cross-checks the prototype's derived colours against packages/ui's deriveColorTokens.
// Run: node prototypes/editor-studio/compare-tokens.ts
import { readFileSync } from "node:fs";
import { deriveColorTokens } from "../../packages/ui/src/tokens/derive.ts";
import { BUILTIN_THEMES } from "../../packages/ui/src/tokens/theme.ts";

const mine = JSON.parse(readFileSync(new URL("tokens.json", import.meta.url), "utf8"));
const hex = (c: readonly number[]) => `#${c.slice(0, 3).map((v) => Math.round(v * 255).toString(16).padStart(2, "0")).join("").toUpperCase()}`;
let diffs = 0;
for (const theme of BUILTIN_THEMES) {
  const { color } = deriveColorTokens(theme.seeds, theme.overrides);
  const p = mine.find((t: { id: string }) => t.id === theme.id);
  const pairs: [string, string][] = [
    ["surface-app", hex(color.surface.app)], ["surface-input", hex(color.surface.input)], ["surface-panel", hex(color.surface.panel)],
    ["surface-raised", hex(color.surface.raised)], ["surface-control", hex(color.surface.control)], ["accent-base", hex(color.accent.base)],
    ["accent-text", hex(color.accent.text)], ["accent-solid", hex(color.accent.solid)], ["status-danger", hex(color.status.danger)],
    ["status-warning", hex(color.status.warning)], ["axis-x", hex(color.axis.x)], ["viewport-selection", hex(color.viewport.selection)],
  ];
  for (const [k, v] of pairs) {
    const ok = p.vars[k] === v;
    if (!ok) diffs++;
    console.log(`${theme.id} ${k} prototype ${p.vars[k]} engine ${v}${ok ? "" : "  <-- differs"}`);
  }
}
console.log(`${diffs} differences`);
