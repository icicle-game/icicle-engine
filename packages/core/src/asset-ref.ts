import type { Optional } from "@icicle-engine/types";
import type { JsonValue } from "./protocol-client.ts";
import { parseToml } from "./toml.ts";

/**
 * The canonical form of an Asset Path: `.` and empty segments dropped. Throws for `..`, `:`, `"`,
 * control characters, backslashes, absolute and empty paths.
 */
export function assetPath(path: string): string {
  const hash = path.indexOf("#");
  const file = hash < 0 ? path : path.slice(0, hash);
  const name = hash < 0 ? "" : path.slice(hash);
  const bad = (why: string) => new RangeError(`Asset Path "${path}" ${why}.`);
  if (path.includes("\\")) throw bad("must use forward slashes");
  if (path.includes(":")) throw bad('cannot contain ":"');
  // Engine text formats hold references as strings with nothing escaped, so they can be rewritten in place.
  // biome-ignore lint/suspicious/noControlCharactersInRegex: control characters are what it rejects
  if (/["\u0000-\u001f\u007f]/.test(path)) throw bad('cannot contain "\\"" or control characters');
  if (file.startsWith("/")) throw bad("must be relative");
  const segments = file.split("/").filter((s) => s !== "" && s !== ".");
  if (segments.includes("..")) throw bad('cannot contain ".."');
  if (segments.length === 0) throw bad("names no file");
  if (name === "#" || name.indexOf("#", 1) > 0) throw bad('needs one name after "#"');
  return segments.join("/") + name;
}

/**
 * Splits `"<Asset Kind>:<Asset Id>"` or `"<Asset Kind>:<Asset Path>"`, canonicalizing the path;
 * `path` is the id or path with its `#` name. An anonymous Asset's is `#<name>`, with no file.
 */
export function parseAssetRef(ref: string): { readonly kind: string; readonly path: string } {
  const colon = ref.indexOf(":");
  if (colon < 1) {
    throw new RangeError(`"${ref}" is not "<Asset Kind>:<Asset Id or Asset Path>".`);
  }
  const kind = ref.slice(0, colon);
  const path = ref.slice(colon + 1);
  // An anonymous name is checked as the name after a file would be.
  if (path.startsWith("#")) return { kind, path: assetPath(`_${path}`).slice(1) };
  return { kind, path: assetPath(path) };
}

/** A path as its file, `""` for an anonymous Asset's, and its `#` name, with the `#`, or `""`. */
export function splitName(path: string): readonly [file: string, name: string] {
  const hash = path.indexOf("#");
  return hash < 0 ? [path, ""] : [path.slice(0, hash), path.slice(hash)];
}

/** A namespaced Asset Kind id and a colon, as every reference string starts. */
const refStart = /^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)+:/;

export interface AssetRefParts {
  readonly kind: string;
  /** The Asset Id of the file, or its canonical Asset Path. */
  readonly target: string;
  /** With its `#`, or `""`. */
  readonly name: string;
}

/** The parts of a reference string to a file's Asset; undefined for any other string, anonymous references included. */
export function refParts(s: string): Optional<AssetRefParts> {
  if (!refStart.test(s)) return undefined;
  try {
    const { kind, path } = parseAssetRef(s);
    if (path.startsWith("#")) return undefined;
    const [target, name] = splitName(path);
    return { kind, target, name };
  } catch {
    return undefined;
  }
}

export function collectStrings(value: JsonValue, found: Set<string>): void {
  if (typeof value === "string") found.add(value);
  else if (Array.isArray(value)) for (const v of value) collectStrings(v, found);
  else if (value !== null && typeof value === "object") {
    for (const v of Object.values(value)) collectStrings(v, found);
  }
}

/** `value` with each string replaced by what `to` gives for it. */
export function mapStrings(value: JsonValue, to: (s: string) => string): JsonValue {
  if (typeof value === "string") return to(value);
  if (Array.isArray(value)) return value.map((v) => mapStrings(v, to));
  if (value !== null && typeof value === "object") {
    return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, mapStrings(v, to)]));
  }
  return value;
}

/** `json` with each reference to a file's Asset in the form `canonical` gives; one it refuses stays. */
export const withCanonicalRefs = <T extends JsonValue>(
  json: T,
  canonical: (ref: string) => string,
): T =>
  mapStrings(json, (s) => {
    if (refParts(s) === undefined) return s;
    try {
      return canonical(s);
    } catch {
      return s;
    }
  }) as T;

/**
 * The document with each string value that `to` maps replaced, quoted tokens in the text itself so
 * formatting and comments stay; undefined when none changed. Throws when the text does not parse,
 * or when the replacement would change other values too.
 */
export function rewriteStrings(
  text: string,
  to: (s: string) => Optional<string>,
): Optional<string> {
  const before = parseToml(text);
  const found = new Set<string>();
  collectStrings(before, found);
  const map = new Map<string, string>();
  for (const s of found) {
    const into = to(s);
    if (into !== undefined && into !== s) map.set(s, into);
  }
  if (map.size === 0) return undefined;
  let after = text;
  for (const [from, into] of map) {
    for (const q of ['"', "'"]) after = after.split(`${q}${from}${q}`).join(`${q}${into}${q}`);
  }
  const expected = JSON.stringify(mapStrings(before, (s) => map.get(s) ?? s));
  if (JSON.stringify(parseToml(after)) !== expected) {
    throw new Error("replacing its references would change other values");
  }
  return after;
}
