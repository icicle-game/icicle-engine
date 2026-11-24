/** Plural forms of a message; `#` stands for the formatted count. */
export type PluralForms = { other: string } & Partial<Record<Intl.LDMLPluralRule, string>>;

export interface Formatters {
  number(value: number, options?: Intl.NumberFormatOptions): string;
  list(items: readonly string[], options?: Intl.ListFormatOptions): string;
  plural(count: number, forms: PluralForms): string;
  /** A value with a unit such as `second` or `pixel`, short (`3 ms`) unless `unitDisplay` says. */
  unit(value: number, unit: string, options?: Intl.NumberFormatOptions): string;
}

const cache = new Map<string, Formatters>();

/** Locale-bound formatters; a catalog binds its own locale's, so its plural rules are its own. */
export function formatters(locale: string): Formatters {
  let found = cache.get(locale);
  if (found) return found;
  const made = new Map<string, Intl.NumberFormat>();
  const numbers = (options: Intl.NumberFormatOptions = {}) => {
    const key = JSON.stringify(options);
    let format = made.get(key);
    if (!format) {
      format = new Intl.NumberFormat(locale, options);
      made.set(key, format);
    }
    return format;
  };
  const rules = new Intl.PluralRules(locale);
  const lists = new Map<string, Intl.ListFormat>();
  found = {
    number: (value, options) => numbers(options).format(value),
    list(items, options = {}) {
      const key = JSON.stringify(options);
      let format = lists.get(key);
      if (!format) {
        format = new Intl.ListFormat(locale, { type: "conjunction", ...options });
        lists.set(key, format);
      }
      return format.format(items);
    },
    plural: (count, forms) =>
      (forms[rules.select(count)] ?? forms.other).replaceAll("#", numbers().format(count)),
    unit: (value, unit, options) =>
      numbers({ style: "unit", unit, unitDisplay: "short", ...options }).format(value),
  };
  cache.set(locale, found);
  return found;
}
