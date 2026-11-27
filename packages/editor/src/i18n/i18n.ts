/**
 * The Editor's UI text: `m().<section>.<key>` reads the active locale's message catalog.
 *
 * - Never destructure `m()`, keep `m().x` in a variable, or index it with a computed key: the
 *   unused-message test finds messages by their `.section.key` in the source. To pick a message by
 *   a state, write a table of selectors, `{ loading: (msg) => msg.x.loading }`.
 * - Never keep a message in a module-level constant: it would stay in the locale of start-up.
 * - Logic modules expose state as data that components turn into messages; text made when
 *   something happens (an error shown to the user) may read `m()` then.
 */
import type { Nullable, Optional } from "@icicle-engine/core/protocol-client";
import { createSignal, flush } from "solid-js";
import { enUS, type Messages } from "./en-US/index.ts";
import { type Formatters, formatters } from "./format.ts";

/** Each locale loads its catalog on first use; en-US is the source and always loaded. */
const catalogs = {
  "en-US": async (): Promise<Messages> => enUS,
  "zh-CN": async (): Promise<Messages> => (await import("./zh-CN/index.ts")).zhCN,
  "en-XA": async (): Promise<Messages> => (await import("./pseudo.ts")).pseudoLocalize(enUS),
};

export type Locale = keyof typeof catalogs;

const locales: readonly Locale[] = Object.keys(catalogs) as Locale[];

/** Never matched by language alone: only asked for by name. */
const PSEUDO: Locale = "en-XA";

const [active, setActive] = createSignal<{ locale: Locale; messages: Messages }>({
  locale: "en-US",
  messages: enUS,
});
let latest = 0;

/** The active catalog; a computation reading it runs again when the locale changes. */
export function m(): Messages {
  return active().messages;
}

export function locale(): Locale {
  return active().locale;
}

/** What the user picked: a shipped real locale, or the system's languages. */
export type LanguagePreference = "system" | Exclude<Locale, "en-XA">;

export const languagePreferences: readonly LanguagePreference[] = ["system", "en-US", "zh-CN"];

/** A stored value read back: anything not offered, `en-XA` included, is "system". */
export function parseLanguagePreference(value: unknown): LanguagePreference {
  return languagePreferences.find((p) => p === value) ?? "system";
}

/** Formatters for the active locale, for numbers outside messages. */
export function fmt(): Formatters {
  return formatters(locale() === PSEUDO ? "en-US" : locale());
}

/** A tag's language and script, `zh-Hans` for `zh-SG`; undefined for a malformed tag. */
function script(tag: string): Optional<string> {
  try {
    const { language, script } = new Intl.Locale(tag).maximize();
    return `${language}-${script}`;
  } catch {
    return undefined;
  }
}

/**
 * The locale to show for tags in order of preference: the first tag shipped, or else the first
 * real locale in the language and script of a tag, so `zh-TW` (Traditional) skips zh-CN.
 */
export function matchLocale(requested: readonly Optional<Nullable<string>>[]): Locale {
  for (const tag of requested) {
    if (!tag) continue;
    const lower = tag.toLowerCase();
    const exact = locales.find((l) => l.toLowerCase() === lower);
    if (exact) return exact;
    const wanted = script(tag);
    const near = wanted && locales.find((l) => l !== PSEUDO && script(l) === wanted);
    if (near) return near;
  }
  return "en-US";
}

/**
 * Loads the locale's catalog and switches to it; once it resolves, `m()` and what reads it show
 * the new locale. A later call wins over one still loading. Call it from start-up code or an event
 * handler, never from an effect or a component.
 */
export async function setLocale(next: Locale): Promise<void> {
  const ticket = ++latest;
  const messages = await catalogs[next]();
  if (ticket === latest) flush(() => setActive({ locale: next, messages }));
}
