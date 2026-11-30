import type { AssetLook, Optional } from "@icicle-engine/core";
import { type ColorTokens, ICON_NAMES, type IconName } from "@icicle-engine/ui";
import { enUS, type Messages } from "../i18n/en-US/index.ts";
import { componentTitle } from "../inspector/schema.ts";

export type AssetHue = keyof ColorTokens["assetType"];

/** How the Editor shows what is of one Asset Kind, or what one Importer reads. */
export interface KindLook {
  readonly icon: IconName;
  readonly hue: AssetHue;
  readonly label: (msg: Messages) => string;
  /** Whether its Plugin names it, in no language of the Editor's. */
  readonly own: boolean;
  /** Whether `word`, in lowercase, is in its id or its name, in English too. */
  readonly matches: (word: string, msg: Messages) => boolean;
}

/** The hues a look may name; `other` is every other type's. */
const HUES: ReadonlySet<string> = new Set<AssetHue>([
  "scene",
  "mesh",
  "material",
  "texture",
  "animation",
  "audio",
  "vfx",
  "script",
]);
const ICONS: ReadonlySet<string> = new Set(ICON_NAMES);

/** The type `id` is shown as, by the look it declares; `""` is that of a file nothing claims. */
export function kindLook(id: string, look: Optional<AssetLook>): KindLook {
  const { label: named, icon = "", hue = "" } = look ?? {};
  const engine = Object.hasOwn(enUS.assetTypes, id);
  const given = named || componentTitle(id);
  const label = (msg: Messages): string => {
    if (id === "") return msg.assets.file;
    return engine ? msg.assetTypes[id as keyof Messages["assetTypes"]] : given;
  };
  return {
    icon: ICONS.has(icon) ? (icon as IconName) : "file",
    hue: HUES.has(hue) ? (hue as AssetHue) : "other",
    label,
    own: id !== "" && !engine,
    matches: (word, msg) => `${id} ${given} ${label(msg)}`.toLowerCase().includes(word),
  };
}
