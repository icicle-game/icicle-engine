import type { Optional } from "@icicle-engine/core";
import type { Messages } from "../i18n/en-US/index.ts";
import type { MenuEntry } from "../menus/menu.ts";
import type { ShownAsset } from "./catalogue.ts";

/** The context menu entries that copy what the reference `ref` names. */
export function assetEntries(asset: ShownAsset, ref: string): MenuEntry[] {
  const entry = (command: string, reason: Optional<(m: Messages) => string>): MenuEntry => ({
    command,
    args: { ref },
    keyless: true,
    ...(reason && { disabledReason: reason }),
  });
  return [
    entry("assets.copy-id", asset.id === undefined ? (m) => m.assets.requiresId : undefined),
    entry("assets.copy-reference", undefined),
    entry("assets.copy-path", asset.path === undefined ? (m) => m.assets.requiresFile : undefined),
  ];
}
