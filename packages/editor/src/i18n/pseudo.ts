const plain = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
const accented = [..."àƀçðéƒĝĥîĵķĺɱñöƥǫŕšţûṽŵẋýžÀƁÇÐÉƑĜĤÎĴĶĹṀÑÖƤǪŔŠŢÛṼŴẊÝŽ"];
const accents = new Map([...plain].map((c, i) => [c, accented[i] as string]));

const accent = (text: string) => [...text].map((c) => accents.get(c) ?? c).join("");
// Han characters, so the pseudo locale also shows CJK font fallback and line height.
const han = "一二三四五六七八九十";
const padding = (text: string) =>
  Array.from(
    { length: Math.max(1, Math.ceil(text.length * 0.4)) },
    (_, i) => han[i % han.length],
  ).join("");

/** Marks a string parameter's place in a message, so the parameter comes back as given. */
const slot = (i: number) => `\uE000${i}\uE000`;

/** A message's string parameters swapped for slots, and a function that puts them back. */
function slotted(args: unknown[]): [unknown[], (text: string) => string] {
  const values: string[] = [];
  const restore = (text: string) =>
    text.replace(/\uE000(\d+)\uE000/g, (_, i: string) => values[Number(i)] as string);
  const param = (v: unknown) => {
    if (typeof v === "string") return slot(values.push(v) - 1);
    // A rich text renderer gets the parameter's own text.
    if (typeof v === "function")
      return (...a: unknown[]) => v(...a.map((x) => (typeof x === "string" ? restore(x) : x)));
    return v;
  };
  const params = args.map((arg) =>
    typeof arg === "object" && arg !== null && !Array.isArray(arg)
      ? Object.fromEntries(Object.entries(arg).map(([k, v]) => [k, param(v)]))
      : arg,
  );
  return [params, restore];
}

function pseudoValue(value: unknown, restore: (text: string) => string = (t) => t): unknown {
  if (typeof value === "string") return restore(`[${accent(value)} ${padding(value)}]`);
  if (Array.isArray(value)) {
    // Rich text: brackets around the whole message, accents on its text parts only.
    const parts = value.map((part) => (typeof part === "string" ? restore(accent(part)) : part));
    return ["[", ...parts, " 一二三]"];
  }
  if (typeof value === "function") {
    return (...args: unknown[]) => {
      const [params, put] = slotted(args);
      return pseudoValue((value as (...a: unknown[]) => unknown)(...params), put);
    };
  }
  if (typeof value === "object" && value !== null)
    return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, pseudoValue(v)]));
  return value;
}

/**
 * A pseudo-localized copy of a catalog, with the same shape: every message accented, about 40%
 * longer and in brackets, which shows text that skips the catalog and layouts that clip. The
 * parameters a message is given keep their text.
 */
export function pseudoLocalize<T>(catalog: T): T {
  return pseudoValue(catalog) as T;
}
