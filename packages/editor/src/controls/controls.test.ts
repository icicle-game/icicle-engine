import {
  builtinTheme,
  composite,
  resolveDesignTokens,
  type ThemeDefinition,
} from "@icicle-engine/ui";
import { expect, test } from "vitest";
import { chromeButton, iconButton, textStyle } from "./controls.ts";

const t = resolveDesignTokens({
  theme: builtinTheme("glacier") as ThemeDefinition,
  density: "default",
  reduceMotion: false,
});
const compact = resolveDesignTokens({
  theme: builtinTheme("glacier") as ThemeDefinition,
  density: "compact",
  reduceMotion: false,
});

test("a type token's text style has its family, size, line height and weight", () => {
  expect(textStyle(t.type.body)).toEqual({ family: "ui", size: 12, lineHeight: 16, weight: 400 });
  expect(textStyle(t.type.heading)).toMatchObject({ family: "ui", size: 13, weight: 600 });
  expect(textStyle(t.type.mono)).toMatchObject({ family: "mono", weight: 400 });
});

test("a button with a reason is disabled: greyed, and neither hovered nor pressed", () => {
  const spec = { key: "b", icon: "add", tooltip: { title: "Add", reason: "Later" } } as const;
  for (const node of [iconButton(t, spec), chromeButton(t, { ...spec, onClick: () => {} })]) {
    expect(node.states).toEqual({ disabled: true });
    expect(node.style?.color).toEqual(t.color.text.disabled);
    expect(node.variants).toEqual({});
  }
});

test("a toggle that is on shows the accent over the pressed color, also hovered", () => {
  const spec = { key: "b", icon: "lock", tooltip: { title: "Lock" }, on: true } as const;
  for (const node of [iconButton(t, spec), chromeButton(t, { ...spec, onClick: () => {} })]) {
    expect(node.states).toEqual({ checked: true });
    expect(node.style).toMatchObject({
      color: t.color.accent.base,
      background: t.color.state.press,
    });
    expect(node.variants?.hover).toEqual({
      color: t.color.accent.base,
      background: composite(t.color.state.hover, t.color.state.press),
    });
  }
});

test("a small icon button keeps a 20 px hit area", () => {
  const tooltip = { title: "Close" };
  const small = { key: "b", icon: "close", tooltip, size: compact.size.controlSm } as const;
  const node = iconButton(compact, small);
  expect(node.style).toMatchObject({ width: 16, height: 16 });
  expect(node.hitSlop).toBe(2);
  expect(iconButton(t, { ...small, size: t.size.controlSm }).hitSlop).toBeUndefined();
});
