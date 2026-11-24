import type { Messages } from "../en-US/index.ts";

export const keymap: Messages["keymap"] = {
  invalidEntries: (p) => `keymap.toml 中有 ${p.count} 项不是组合键，已略过。`,
};
