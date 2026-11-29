import { describe, expect, test } from "vitest";
import { initialEditorTokens, setEditorAppearance } from "./editor-workbench.ts";

describe("Editor appearance", () => {
  test("starts on Glacier unless another built-in theme is asked for", () => {
    expect(initialEditorTokens({}).theme.id).toBe("glacier");
    expect(initialEditorTokens({ theme: "basalt", density: "compact" })).toMatchObject({
      theme: { id: "basalt" },
      density: "compact",
    });
  });

  test("a theme change swaps in a new token set and marks the tree for rebuild", () => {
    const state = { tokens: initialEditorTokens({}), dirty: false };
    const before = state.tokens;
    expect(setEditorAppearance(state, { theme: "glacier-light" })).toBe(true);
    expect(state.tokens).not.toBe(before);
    expect(state.tokens.theme.id).toBe("glacier-light");
    expect(state.tokens.color.surface.panel).not.toEqual(before.color.surface.panel);
    expect(state.dirty).toBe(true);
  });

  test("density changes keep the theme", () => {
    const state = { tokens: initialEditorTokens({ theme: "basalt" }), dirty: false };
    setEditorAppearance(state, { density: "compact" });
    expect(state.tokens.theme.id).toBe("basalt");
    expect(state.tokens.size.row).toBe(20);
  });

  test("unknown theme ids are rejected and leave the tokens alone", () => {
    const state = { tokens: initialEditorTokens({}), dirty: false };
    const before = state.tokens;
    expect(setEditorAppearance(state, { theme: "neon" })).toBe(false);
    expect(state.tokens).toBe(before);
    expect(state.dirty).toBe(false);
    expect(() => initialEditorTokens({ theme: "neon" })).toThrow(/unknown theme "neon"/i);
  });
});
