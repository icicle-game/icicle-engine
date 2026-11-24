import { createSignal } from "@solidjs/signals";
import { enUS, type Messages } from "./en-US.ts";
import { type Formatters, formatters } from "./format.ts";
import { pseudoLocalize } from "./pseudo.ts";

/** Each locale loads its catalog on first use; en-US is the source and always loaded. */
const catalogs = {
  "en-US": async (): Promise<Messages> => enUS,
  "zh-CN": async (): Promise<Messages> => (await import("./zh-CN.ts")).zhCN,
  "en-XA": async (): Promise<Messages> => pseudoLocalize(enUS),
};

export type Locale = keyof typeof catalogs;

const [active, setActive] = createSignal<{ locale: Locale; messages: Messages }>({
  locale: "en-US",
  messages: enUS,
});
let latest = 0;

/** The active catalog; reading it inside a computation re-runs that computation on a switch. */
export function m(): Messages {
  return active().messages;
}

export function locale(): Locale {
  return active().locale;
}

/** Formatters for the active locale, for numbers and lists outside messages. */
export function fmt(): Formatters {
  return formatters(active().locale === "en-XA" ? "en-US" : active().locale);
}

/** Loads the locale's catalog and switches to it; a later call wins over one still loading. */
export async function setLocale(next: Locale): Promise<void> {
  const ticket = ++latest;
  const messages = await catalogs[next]();
  if (ticket === latest) setActive({ locale: next, messages });
}
