const accents: Record<string, string> = Object.fromEntries(
  [..."abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ"].map((c, i) => [
    c,
    [..."àƀçðéƒĝĥîĵķĺɱñöƥǫŕšţûṽŵẋýžÀƁÇÐÉƑĜĤÎĴĶĹṀÑÖƤǪŔŠŢÛṼŴẊÝŽ"][i] ?? c,
  ]),
);

/** Accented, about 40% longer and bracketed: shows untranslated text and clipped layouts. */
function pseudoText(text: string): string {
  const accented = [...text].map((c) => accents[c] ?? c).join("");
  return `[${accented} ${"~".repeat(Math.max(1, Math.ceil(text.length * 0.4)))}]`;
}

function pseudoValue(value: unknown): unknown {
  if (typeof value === "string") return pseudoText(value);
  if (Array.isArray(value)) {
    // Rich text: brackets around the whole message, accents on the text parts only.
    const parts = value.map((part) =>
      typeof part === "string" ? [...part].map((c) => accents[c] ?? c).join("") : part,
    );
    return ["[", ...parts, " ~~~]"];
  }
  if (typeof value === "function")
    return (...args: unknown[]) => pseudoValue((value as (...a: unknown[]) => unknown)(...args));
  if (typeof value === "object" && value !== null)
    return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, pseudoValue(v)]));
  return value;
}

/** A pseudo-localized copy of a catalog, with the same shape. */
export function pseudoLocalize<T>(catalog: T): T {
  return pseudoValue(catalog) as T;
}
