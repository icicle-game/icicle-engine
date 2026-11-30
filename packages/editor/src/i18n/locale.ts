import type { Optional } from "@icicle-engine/core";
import { enUS, type Messages } from "./en-US/index.ts";
import { pseudoLocalize } from "./pseudo.ts";
import { zhCN, zhCNName } from "./zh-CN/index.ts";

/** The locales the Editor's text can be in; `en-XA` is the pseudo-locale for testing. */
export type Locale = "en-US" | "zh-CN" | "en-XA";

/** The locales a language tag can reach by language and script; en-XA only by its exact tag. */
export type PublishedLocale = Exclude<Locale, "en-XA">;

/** The language the user picks: a published locale, or the system's. */
export type LanguagePreference = "system" | PublishedLocale;

export const LOCALES: readonly Locale[] = ["en-US", "zh-CN", "en-XA"];

export const PUBLISHED: readonly PublishedLocale[] = ["en-US", "zh-CN"];

/** What each published language calls itself, whatever the Editor's locale. */
export const LANGUAGE_NAMES: Readonly<Record<PublishedLocale, string>> = {
  "en-US": "English (US)",
  "zh-CN": zhCNName,
};

const languageAndScript = (tag: string) => {
  const { language, script } = new Intl.Locale(tag).maximize();
  return `${language}-${script}`;
};

/**
 * The first tag that names a locale exactly (ignoring case) or shares a published one's language
 * and script; en-US when none does.
 */
export function matchLocale(tags: readonly string[]): Locale {
  for (const tag of tags) {
    const exact = LOCALES.find((l) => l.toLowerCase() === tag.toLowerCase());
    if (exact) return exact;
    let wanted: string;
    try {
      wanted = languageAndScript(tag);
    } catch {
      continue;
    }
    const match = PUBLISHED.find((l) => languageAndScript(l) === wanted);
    if (match) return match;
  }
  return "en-US";
}

let pseudo: Optional<Messages>;

/** The Message Catalog of a locale. */
export function catalog(locale: Locale): Messages {
  if (locale === "en-US") return enUS;
  if (locale === "zh-CN") return zhCN;
  pseudo ??= pseudoLocalize(enUS);
  return pseudo;
}
