import type { Optional } from "@icicle-engine/types";
import { parse, TomlError } from "smol-toml";
import type { JsonObject, JsonValue } from "./protocol-client.ts";

/** Text that is not TOML, at a 1-based `line` and `column`. */
export class TomlSyntaxError extends SyntaxError {
  readonly line: number;
  readonly column: number;
  constructor(line: number, column: number, message: string) {
    super(`line ${line}, column ${column}: ${message}`);
    this.name = "TomlSyntaxError";
    this.line = line;
    this.column = column;
  }
}

/** TOML 1.1 as plain values (null-prototype objects). */
export function parseToml(text: string): JsonObject {
  try {
    return parse(text) as JsonObject;
  } catch (e) {
    if (!(e instanceof TomlError)) throw e;
    const first = (e.message.split("\n")[0] ?? "").replace(/^Invalid TOML document: /, "");
    throw new TomlSyntaxError(e.line, e.column, first);
  }
}

/** JSON when the text starts with "{" after whitespace, TOML otherwise. */
export function parseDocument(text: string): JsonValue {
  return text.trimStart().startsWith("{") ? (JSON.parse(text) as JsonValue) : parseToml(text);
}

/** A value the canonical TOML text cannot hold, at `path` (like `entities[3].components.game.Foo.items[2]`). */
export class TomlValueError extends RangeError {
  readonly path: string;
  constructor(path: string, message: string) {
    super(`${path}: ${message}`);
    this.name = "TomlValueError";
    this.path = path;
  }
}

type Schema = Optional<JsonObject>;

const isTable = (v: unknown): v is JsonObject =>
  typeof v === "object" && v !== null && !Array.isArray(v);
const own = (o: Optional<JsonValue>, k: string): Schema =>
  isTable(o) && Object.hasOwn(o, k) && isTable(o[k]) ? o[k] : undefined;
const types = (s: Schema): readonly JsonValue[] =>
  s?.type === undefined ? [] : Array.isArray(s.type) ? s.type : [s.type];

const jsonType = (v: JsonValue): string =>
  v === null ? "null" : Array.isArray(v) ? "array" : typeof v;
/** The first `anyOf` / `oneOf` branch whose `type` takes the value; the schema itself without them. */
function pick(s: Schema, v: JsonValue): Schema {
  const branches = s?.anyOf ?? s?.oneOf;
  if (!Array.isArray(branches)) return s;
  const t = jsonType(v);
  return branches.filter(isTable).find((b) => {
    const bt = types(b);
    return bt.includes(t) || (t === "number" && Number.isInteger(v) && bt.includes("integer"));
  });
}
const child = (s: Schema, k: string): Schema =>
  own(s?.properties, k) ?? (isTable(s?.additionalProperties) ? s.additionalProperties : undefined);
const itemsOf = (s: Schema): Schema => (isTable(s?.items) ? s.items : undefined);

/** Schema-declared keys first, then the rest in the object's order; null members are left out. */
function keysOf(t: JsonObject, s: Schema): string[] {
  const declared = isTable(s?.properties) ? Object.keys(s.properties) : [];
  return [
    ...declared.filter((k) => Object.hasOwn(t, k)),
    ...Object.keys(t).filter((k) => !declared.includes(k)),
  ].filter((k) => t[k] !== null);
}
const at = (path: string, k: string): string => (path === "" ? k : `${path}.${k}`);
const isOperator = (v: JsonValue): boolean => {
  if (!isTable(v)) return false;
  const ks = Object.keys(v);
  return ks.length > 0 && ks.every((k) => k.startsWith("$"));
};

const escapes: Record<string, string> = {
  '"': '\\"',
  "\\": "\\\\",
  "\b": "\\b",
  "\t": "\\t",
  "\n": "\\n",
  "\f": "\\f",
  "\r": "\\r",
};
function str(s: string, path: string): string {
  let out = '"';
  for (const ch of s) {
    const c = ch.codePointAt(0) ?? 0;
    if (c >= 0xd800 && c <= 0xdfff)
      throw new TomlValueError(path, "a lone surrogate has no TOML form");
    out +=
      escapes[ch] ??
      (c < 0x20 || c === 0x7f ? `\\u${c.toString(16).toUpperCase().padStart(4, "0")}` : ch);
  }
  return `${out}"`;
}
const key = (k: string, path: string): string => (/^[A-Za-z0-9_-]+$/.test(k) ? k : str(k, path));

function number(x: number, s: Schema): string {
  if (Number.isNaN(x)) return "nan";
  if (!Number.isFinite(x)) return x > 0 ? "inf" : "-inf";
  if (Object.is(x, -0)) return "-0.0";
  const t = String(x);
  // A TOML integer is at most 64 bits and must be exact, so larger whole numbers go out as floats.
  if (Number.isSafeInteger(x) && !types(s).includes("number")) return t;
  return /^-?\d+$/.test(t) ? `${t}.0` : t;
}

function inline(v: JsonValue, schema: Schema, path: string, nested: boolean): string {
  const s = pick(schema, v);
  if (typeof v === "string") return str(v, path);
  if (typeof v === "boolean") return String(v);
  if (typeof v === "number") return number(v, s);
  if (v === null) throw new TomlValueError(path, "null has no TOML form here");
  if (Array.isArray(v)) {
    const items = v.map((x: JsonValue, i) => {
      const is = pick(itemsOf(s), x);
      const p = `${path}[${i}]`;
      if (x !== null) return inline(x, is, p, true);
      const t = types(is);
      if (t.includes("string") && t.includes("null")) return '""';
      throw new TomlValueError(p, "null has no TOML form in this array");
    });
    return !nested && v.some((x) => isTable(x) && !isOperator(x))
      ? `[\n${items.map((x) => `  ${x},\n`).join("")}]`
      : `[${items.join(", ")}]`;
  }
  const t = v as JsonObject;
  const ks = keysOf(t, s);
  if (ks.length === 0) return "{}";
  const members = ks.map((k) => {
    const p = at(path, k);
    return `${key(k, p)} = ${inline(t[k] as JsonValue, child(s, k), p, true)}`;
  });
  return `{ ${members.join(", ")} }`;
}

/** Canonical TOML 1.0 text of `doc`: ordered and typed by `schema` where it says, by value elsewhere. */
export function tomlText(doc: JsonObject, schema?: JsonObject): string {
  const lines: string[] = [];
  const table = (t: JsonObject, s: Schema, path: string, name: string, header?: string): void => {
    const ks = keysOf(t, s);
    const plain: string[] = [];
    const tables: string[] = [];
    const arrays: string[] = [];
    for (const k of ks) {
      const v = t[k] as JsonValue;
      if (isTable(v) && !isOperator(v)) tables.push(k);
      else if (
        Array.isArray(v) &&
        v.length > 0 &&
        v.every(isTable) &&
        itemsOf(pick(child(s, k), v))?.type === "object"
      )
        arrays.push(k);
      else plain.push(k);
    }
    // A table holding only tables is defined by their headers; an empty one still needs its own.
    if (header !== undefined && (header.startsWith("[[") || plain.length > 0 || ks.length === 0)) {
      if (lines.length > 0) lines.push("");
      lines.push(header);
    }
    for (const k of plain) {
      const p = at(path, k);
      lines.push(`${key(k, p)} = ${inline(t[k] as JsonValue, child(s, k), p, false)}`);
    }
    for (const k of ks.filter((k) => !plain.includes(k))) {
      const p = at(path, k);
      const n = name === "" ? key(k, p) : `${name}.${key(k, p)}`;
      const v = t[k] as JsonValue;
      const cs = pick(child(s, k), v);
      if (Array.isArray(v)) {
        for (const [i, e] of v.entries())
          table(e as JsonObject, itemsOf(cs), `${p}[${i}]`, n, `[[${n}]]`);
      } else table(v as JsonObject, cs, p, n, `[${n}]`);
    }
  };
  table(doc, schema, "", "");
  return `${lines.join("\n")}\n`;
}
