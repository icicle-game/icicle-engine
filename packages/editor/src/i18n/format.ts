/** Plural forms of a message; `#` stands for the formatted count. */
export type PluralForms = { other: string } & Partial<Record<Intl.LDMLPluralRule, string>>;

export interface Formatters {
  number(value: number, options?: Intl.NumberFormatOptions): string;
  list(items: readonly string[], options?: Intl.ListFormatOptions): string;
  plural(count: number, forms: PluralForms): string;
}

const cache = new Map<string, Formatters>();

/** Locale-bound formatters; a catalog binds its own locale's, so its plural rules are its own. */
export function formatters(locale: string): Formatters {
  let found = cache.get(locale);
  if (found) return found;
  const rules = new Intl.PluralRules(locale);
  const integers = new Intl.NumberFormat(locale);
  found = {
    number: (value, options) => new Intl.NumberFormat(locale, options).format(value),
    list: (items, options) =>
      new Intl.ListFormat(locale, { type: "conjunction", ...options }).format(items),
    plural: (count, forms) =>
      (forms[rules.select(count)] ?? forms.other).replaceAll("#", integers.format(count)),
  };
  cache.set(locale, found);
  return found;
}
