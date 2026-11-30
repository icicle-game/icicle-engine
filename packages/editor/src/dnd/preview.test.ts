import {
  builtinTheme,
  resolveDesignTokens,
  type ThemeDefinition,
  type UiNode,
} from "@icicle-engine/ui";
import { expect, test } from "vitest";
import { kindLook } from "../assets/looks.ts";
import { enUS } from "../i18n/en-US/index.ts";
import { assetsPayload, entitiesPayload, tabPayload } from "./payloads.ts";
import { dragPreview } from "./preview.ts";

const t = resolveDesignTokens({
  theme: builtinTheme("glacier") as ThemeDefinition,
  density: "default",
  reduceMotion: false,
});
/** The icon each kind declares. */
const ICONS: Readonly<Record<string, string>> = {
  "icicle.scene": "scene",
  "icicle.animationClip": "animation",
};
const assets = { lookOf: (kind: string) => kindLook(kind, { icon: ICONS[kind] }) };
const preview = (p: Parameters<typeof dragPreview>[1]) => dragPreview({ t, msg: enUS }, p, assets);
const texts = (n: UiNode): string[] => [
  ...(typeof n.text?.content === "string" ? [n.text.content] : []),
  ...(n.children ?? []).flatMap(texts),
];
const icons = (n: UiNode): string[] => [
  ...(n.icon ? [n.icon.name] : []),
  ...(n.children ?? []).flatMap(icons),
];

test("a drag preview is a 24 px capsule on the overlay surface with the first item's icon and name", () => {
  const node = preview(tabPayload("console", "Console"));
  expect(node.style).toMatchObject({
    height: 24,
    maxWidth: 240,
    radius: t.radius.sm,
    background: t.color.surface.overlay,
  });
  expect(node.style?.shadows).toHaveLength(t.elevation.low.length);
  expect(icons(node)).toEqual(["console"]);
  expect(texts(node)).toEqual(["Console"]);
});

test("a preview of several items follows the first one's name with +N", () => {
  expect(texts(preview(entitiesPayload(["crate", "lid", "sun"], "crate")))).toEqual([
    "crate",
    "+2",
  ]);
  const assets = preview(
    assetsPayload({ paths: ["models/rock.glb#scene"], kinds: ["icicle.scene"] }, "rock"),
  );
  expect(icons(assets)).toEqual(["scene"]);
  expect(texts(assets)).toEqual(["rock"]);
  const clip = preview(
    assetsPayload({ paths: ["moves.anim.toml"], kinds: ["icicle.animationClip"] }, "moves"),
  );
  expect(icons(clip)).toEqual(["animation"]);
});

test("a drag that copies where it drops, as with Ctrl held, shows a + before the first item's icon", () => {
  const node = dragPreview({ t, msg: enUS }, entitiesPayload(["crate"], "crate"), assets, true);
  expect(icons(node)).toEqual(["add", "entity"]);
  expect(icons(preview(entitiesPayload(["crate"], "crate")))).toEqual(["entity"]);
});
