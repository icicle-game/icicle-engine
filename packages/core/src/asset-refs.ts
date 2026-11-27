import type { Optional } from "@icicle-engine/types";
import { type AssetStore, parseAssetRef } from "./asset.ts";
import { importSettingsSuffix } from "./importer.ts";
import type { HostFiles } from "./plugin.ts";
import { projectManifestFile } from "./project.ts";
import type { JsonValue } from "./protocol-client.ts";
import { parseDocument } from "./toml.ts";

/** A namespaced Asset Kind id and a colon, as every reference string starts. */
const refStart = /^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)+:/;

/**
 * A reference string to a file's Asset as its kind, its file's canonical Asset Path, and its `#`
 * name (with the `#`, or `""`); undefined for any other string, anonymous references included.
 */
export function refParts(s: string): Optional<{ kind: string; file: string; name: string }> {
  if (!refStart.test(s)) return undefined;
  try {
    const { kind, path } = parseAssetRef(s);
    if (path.startsWith("#")) return undefined;
    const hash = path.indexOf("#");
    return hash < 0
      ? { kind, file: path, name: "" }
      : { kind, file: path.slice(0, hash), name: path.slice(hash) };
  } catch {
    return undefined;
  }
}

function strings(value: JsonValue, found: Set<string>): void {
  if (typeof value === "string") found.add(value);
  else if (Array.isArray(value)) for (const v of value) strings(v, found);
  else if (value !== null && typeof value === "object") {
    for (const v of Object.values(value)) strings(v, found);
  }
}

/**
 * The reference strings among a document's values, each once in the order first found: TOML, or
 * JSON when it starts with "{". Throws when the text is neither.
 */
export function documentRefs(text: string): string[] {
  const found = new Set<string>();
  strings(parseDocument(text), found);
  return [...found].filter((s) => refParts(s) !== undefined);
}

/** `value` with each string `to` maps replaced. */
function mapStrings(value: JsonValue, to: ReadonlyMap<string, string>): JsonValue {
  if (typeof value === "string") return to.get(value) ?? value;
  if (Array.isArray(value)) return value.map((v) => mapStrings(v, to));
  if (value !== null && typeof value === "object") {
    return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, mapStrings(v, to)]));
  }
  return value;
}

/**
 * The document with each reference to a file that `moved` maps rewritten to the new file, quoted
 * tokens replaced in the text itself so formatting and comments stay; undefined when none changed.
 * Throws when the text does not parse, or when the replacement would change other values too.
 */
export function rewriteRefs(
  text: string,
  moved: (file: string) => Optional<string>,
): Optional<string> {
  return rewriteStrings(text, (s) => {
    const ref = refParts(s);
    const file = ref && moved(ref.file);
    return ref && file !== undefined ? `${ref.kind}:${file}${ref.name}` : undefined;
  });
}

/**
 * The document with each reference that `to` maps (given its parts) replaced by the reference it
 * returns, as {@link rewriteStrings} replaces strings; undefined when none changed.
 */
export function replaceRefs(
  text: string,
  to: (ref: NonNullable<ReturnType<typeof refParts>>) => Optional<string>,
): Optional<string> {
  return rewriteStrings(text, (s) => {
    const ref = refParts(s);
    return ref && to(ref);
  });
}

/**
 * The document with each string value that `to` maps replaced, as {@link replaceRefs} replaces
 * references; undefined when none changed.
 */
export function rewriteStrings(
  text: string,
  to: (s: string) => Optional<string>,
): Optional<string> {
  const before = parseDocument(text);
  const found = new Set<string>();
  strings(before, found);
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
  const expected = JSON.stringify(mapStrings(before, map));
  if (JSON.stringify(parseDocument(after)) !== expected) {
    throw new Error("replacing its references would change other values");
  }
  return after;
}

/** A file that may hold references, with its text and the references in it. */
export interface RefHolder {
  /** Its Asset Path, or the Project Manifest's file name. */
  readonly file: string;
  /** Whether it is the Project Manifest, read through the Host's files. */
  readonly project?: true;
  readonly text: string;
  readonly refs: readonly string[];
}

const decoder = new TextDecoder();

/**
 * The files references live in, under `prefix` if given: the Project Manifest (only without a
 * prefix), then by Asset Path every authored Asset file and Import Settings file. Files that do
 * not exist are left out; one that does not parse holds no reference one could find, and
 * rewriting it throws. Rejects when an Asset Source cannot read a file.
 */
export async function refHolders(
  store: AssetStore,
  files: Optional<HostFiles>,
  prefix = "",
): Promise<RefHolder[]> {
  const holder = async (file: string, read: () => Promise<Uint8Array>, project?: true) => {
    let text: string;
    try {
      text = decoder.decode(await read());
    } catch (e) {
      // The Host's files promise no NotFoundError, so a Project Manifest that cannot be read is none.
      if (project || (e as Optional<Error>)?.name === "NotFoundError") return undefined;
      throw e;
    }
    let refs: string[] = [];
    try {
      refs = documentRefs(text);
    } catch {
      // It does not parse: it keeps no references, and rewriting it throws.
    }
    return { file, ...(project && { project }), text, refs };
  };
  const paths = (await store.list(prefix)).filter(
    (p) => p.endsWith(importSettingsSuffix) || store.authoredKind(p) !== undefined,
  );
  const held = await Promise.all([
    ...(prefix === "" && files
      ? [holder(projectManifestFile, () => files.read(projectManifestFile), true)]
      : []),
    ...paths.map((p) => holder(p, () => store.read(p))),
  ]);
  return held.filter((h) => h !== undefined);
}

/**
 * Each reference in the holders, in their order: only those whose file is in `only` when given,
 * as for finding what deleting those files would break.
 */
export function scanRefs(
  holders: readonly RefHolder[],
  only?: ReadonlySet<string>,
): { file: string; ref: string }[] {
  return holders.flatMap(({ file, refs }) =>
    refs
      .filter((ref) => !only || only.has(refParts(ref)?.file as string))
      .map((ref) => ({ file, ref })),
  );
}

const gameCode = /\.(ts|tsx|js|mjs)$/;

/**
 * The lines of the Game's code that mention any of `paths`: in the `.ts`, `.tsx`, `.js` and
 * `.mjs` files under the directory of the Project Manifest's `game`, by Project path and 1-based
 * line. None without the Host's files or a Project Manifest naming the Game.
 */
export async function gameMentions(
  files: Optional<HostFiles>,
  paths: readonly string[],
): Promise<{ file: string; line: number }[]> {
  if (!files || paths.length === 0) return [];
  let game: unknown;
  try {
    const manifest = parseDocument(decoder.decode(await files.read(projectManifestFile)));
    game = (manifest as { game?: unknown }).game;
  } catch {
    return [];
  }
  if (typeof game !== "string") return [];
  const dir = game.includes("/") ? game.slice(0, game.lastIndexOf("/")) : "";
  const code = (await files.list(dir))
    .filter((p) => gameCode.test(p) && !p.split("/").includes("node_modules"))
    .sort()
    .map((p) => (dir === "" ? p : `${dir}/${p}`));
  const mentions: { file: string; line: number }[] = [];
  for (const file of code) {
    const lines = decoder.decode(await files.read(file)).split("\n");
    for (const [i, line] of lines.entries()) {
      if (paths.some((p) => line.includes(p))) mentions.push({ file, line: i + 1 });
    }
  }
  return mentions;
}
