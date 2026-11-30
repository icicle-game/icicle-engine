import type { Locale } from "./locale.ts";

/** Unit symbols, written the same in every language. */
export type Unit = "ms" | "s" | "fps" | "m" | "px" | "KB" | "MB" | "GB" | "°" | "%";

/** The forms of a message by CLDR plural category; `#` stands for the count. */
export type PluralForms = Partial<Record<Intl.LDMLPluralRule, string>> & { readonly other: string };

/** How one locale writes the numbers the Editor shows; editable number fields do not use it. */
export interface Formatters {
  /** Rounded, grouped by thousands: `1,204`. */
  integer(n: number): string;
  /** Exactly `digits` fraction digits: `16.6`. */
  decimal(n: number, digits: number): string;
  /** A ratio as a whole percentage: `67%`. */
  percent(ratio: number): string;
  /** The number, a space and the unit symbol (`16.6 ms`); `°` and `%` take no space. */
  quantity(n: number, unit: Unit, digits?: number): string;
  plural(count: number, forms: PluralForms): string;
  /** Seconds as the Play clock `mm:ss.t`, truncated to the tenth: `00:12.4`. */
  clock(seconds: number): string;
  /**
   * When `time` was, as of `now` (both epoch milliseconds): `2h ago` within seven days, at least a
   * minute ago; `Nov 12, 2026` before that.
   */
  ago(time: number, now: number): string;
}

const AGO_UNITS = [
  ["day", 86_400_000],
  ["hour", 3_600_000],
  ["minute", 60_000],
] as const;

export function formatters(locale: Locale): Formatters {
  const integer = new Intl.NumberFormat(locale, { maximumFractionDigits: 0 });
  const count = new Intl.NumberFormat(locale);
  const percent = new Intl.NumberFormat(locale, { style: "percent", maximumFractionDigits: 0 });
  const rules = new Intl.PluralRules(locale);
  const relative = new Intl.RelativeTimeFormat(locale, { style: "narrow" });
  const date = new Intl.DateTimeFormat(locale, { dateStyle: "medium" });
  const decimal = (n: number, digits: number) =>
    n.toLocaleString(locale, { minimumFractionDigits: digits, maximumFractionDigits: digits });
  return {
    integer: (n) => integer.format(n),
    decimal,
    percent: (ratio) => percent.format(ratio),
    quantity: (n, unit, digits = 0) =>
      `${decimal(n, digits)}${unit === "°" || unit === "%" ? "" : " "}${unit}`,
    plural: (n, forms) => (forms[rules.select(n)] ?? forms.other).replaceAll("#", count.format(n)),
    clock(seconds) {
      // Rounding to milliseconds first keeps 2.3 s from reading as 00:02.2.
      const tenths = Math.floor(Math.round(seconds * 1000) / 100);
      const pad = (v: number) => String(v).padStart(2, "0");
      return `${pad(Math.floor(tenths / 600))}:${pad(Math.floor(tenths / 10) % 60)}.${tenths % 10}`;
    },
    ago(time, now) {
      const since = now - time;
      if (since >= 7 * 86_400_000) return date.format(time);
      const [unit, ms] = AGO_UNITS.find(([, ms]) => since >= ms) ?? AGO_UNITS[2];
      return relative.format(-Math.max(1, Math.floor(since / ms)), unit);
    },
  };
}
