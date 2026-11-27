import { readdir, readFile, rm, writeFile } from "node:fs/promises";
import { dirname, join, relative, sep } from "node:path";
import { isDeepStrictEqual } from "node:util";
import {
  AssetKindKind,
  createApp,
  ImporterKind,
  importSettingsSuffix,
  type JsonObject,
  type JsonValue,
  longestClaim,
  type Optional,
  type ProjectManifest,
  parseDocument,
  parseProjectManifest,
  parseToml,
  projectManifestFile,
  projectManifestOf,
  projectText,
  type Registry,
  readRunScript,
  rewriteStrings,
  runScriptText,
  tomlText,
} from "@icicle-engine/core";
import { loadGame } from "./headless.ts";

/** The Project Manifest's file name when it was JSON. */
const oldManifestFile = "icicle.json";
/** The old suffix of a Scene or Material file, at the end of a path or before its `#` name. */
const oldSuffix = /\.(scene|material)\.json(?=#|$)/;
/** A string naming an old Scene or Material file, as a path or a reference, renamed to its new file. */
const renamed = (s: string): string => s.replace(oldSuffix, ".i$1");
/** The old suffix of an Import Settings file. */
const oldImportSuffix = ".import.json";
/** The old file names that Game code may mention. */
const oldNames = /icicle\.json|\.(scene|material|import|run)\.json/;
/** The old suffix of a Run Script file. */
const oldRunScript = /\.run\.json$/;

/** A line of Game code that mentions an old file name. */
export interface Mention {
  /** Relative to the Project root, with `/` separators. */
  readonly file: string;
  /** 1-based. */
  readonly line: number;
  readonly text: string;
}

export interface Migration {
  /**
   * Each file converted, as `[old, new]` paths relative to the Project root; a file whose
   * references were renamed in place is both.
   */
  readonly moved: readonly (readonly [string, string])[];
  /** Lines of Game code that mention an old file name; they are left as they are. */
  readonly mentions: readonly Mention[];
}

/**
 * Converts the Project at `dir` from its JSON files to TOML ones, renaming the references to the
 * old files in each file it writes, and its Project Manifest to the current format. Each new file
 * is read back and compared before its old file goes; the first file that fails throws, keeping
 * its old file.
 */
export async function migrateProject(dir: string): Promise<Migration> {
  const moved: [string, string][] = [];
  const old = await readFile(join(dir, oldManifestFile), "utf8").catch(() => undefined);
  let manifest: ProjectManifest;
  if (old === undefined) {
    const text = await readFile(join(dir, projectManifestFile), "utf8").catch(() => undefined);
    if (text === undefined)
      throw new Error(`"${dir}" has neither ${projectManifestFile} nor ${oldManifestFile}.`);
    const rewritten = rewriteStrings(text, renamed);
    const upgraded = upgradeManifest(rewritten ?? text, parseToml);
    manifest = upgraded ?? projectManifestOf(text);
    // Only renamed references are rewritten in place, so its comments and layout stay.
    const out = upgraded ? projectText(upgraded) : rewritten;
    if (out !== undefined) {
      await writeFile(join(dir, projectManifestFile), out);
      moved.push([projectManifestFile, projectManifestFile]);
    }
  } else {
    manifest = await convertManifest(dir, old);
    moved.push([oldManifestFile, projectManifestFile]);
  }
  let registry: Optional<Registry>;
  for await (const path of projectFiles(dir, oldSuffix)) {
    const from = relative(dir, path).split(sep).join("/");
    const to = renamed(from);
    registry ??= await gameRegistry(join(dir, manifest.game));
    await convertAsset(dir, from, to, registry);
    moved.push([from, to]);
  }
  for await (const path of projectFiles(dir, /\.import\.json$/)) {
    const from = relative(dir, path).split(sep).join("/");
    const to = from.slice(0, -oldImportSuffix.length) + importSettingsSuffix;
    registry ??= await gameRegistry(join(dir, manifest.game));
    await convertImportSettings(dir, from, to, registry);
    moved.push([from, to]);
  }
  for await (const path of projectFiles(dir, oldRunScript)) {
    const from = relative(dir, path).split(sep).join("/");
    const to = from.replace(oldRunScript, ".irun");
    await convertRunScript(dir, from, to);
    moved.push([from, to]);
  }
  return { moved, mentions: await mentions(dir, dirname(join(dir, manifest.game))) };
}

/** The Game's Registry, from an App built and never started. */
async function gameRegistry(game: string): Promise<Registry> {
  const app = createApp({ plugins: [await loadGame(game)] });
  await app.dispose();
  return app.registry;
}

async function convertManifest(dir: string, old: string): Promise<ProjectManifest> {
  let manifest: ProjectManifest;
  try {
    const text = rewriteStrings(old, renamed) ?? old;
    manifest = upgradeManifest(text, JSON.parse) ?? parseProjectManifest(JSON.parse(text));
  } catch (e) {
    throw new Error(`Cannot convert ${oldManifestFile}: ${(e as Error).message}`);
  }
  const text = projectText(manifest);
  await replace(dir, oldManifestFile, projectManifestFile, text, manifest, projectManifestOf);
  return manifest;
}

/**
 * The Project Manifest in `text` in the current format when it is in the older one, whose start
 * Scene is a Project path: that path, under the asset root, becomes an Asset reference. Undefined
 * for any other `text`, also one that does not parse.
 */
function upgradeManifest(
  text: string,
  parse: (text: string) => unknown,
): Optional<ProjectManifest> {
  let json: { format?: unknown; assets?: unknown; startScene?: unknown };
  try {
    json = parse(text) as typeof json;
  } catch {
    return undefined;
  }
  if (json?.format !== "icicle.project@1") return undefined;
  const { startScene, ...rest } = json;
  const under = `${json.assets}/`;
  if (
    startScene !== undefined &&
    !(
      typeof startScene === "string" &&
      startScene.startsWith(under) &&
      startScene.endsWith(".iscene")
    )
  ) {
    const why = `is not an .iscene file under the asset root ${JSON.stringify(json.assets)}`;
    throw new Error(
      `"startScene" ${JSON.stringify(startScene)} ${why}; move it there or remove the field.`,
    );
  }
  return parseProjectManifest({
    ...rest,
    format: "icicle.project@2",
    ...(startScene !== undefined && {
      startScene: `icicle.scene:${startScene.slice(under.length)}`,
    }),
  });
}

/** Converts a Scene or Material file, written as the Asset Kind that claims its new name writes. */
async function convertAsset(dir: string, from: string, to: string, registry: Registry) {
  let json: JsonValue;
  let text: string;
  try {
    const old = await readFile(join(dir, from), "utf8");
    json = parseDocument(rewriteStrings(old, renamed) ?? old);
    const kind = registry
      .entries(AssetKindKind)
      .find((e) => e.enabled && e.value.extensions?.some((x) => to.endsWith(x)))?.value;
    text = kind?.author
      ? new TextDecoder().decode(kind.author(json, registry))
      : tomlText(json as never);
  } catch (e) {
    throw new Error(`Cannot convert ${from}: ${(e as Error).message}`);
  }
  await replace(dir, from, to, text, json, parseDocument);
}

/** Converts an Import Settings file, ordered and typed by the settings schema of the Importer claiming its file. */
async function convertImportSettings(dir: string, from: string, to: string, registry: Registry) {
  let json: JsonObject;
  let text: string;
  try {
    const old = await readFile(join(dir, from), "utf8");
    json = JSON.parse(rewriteStrings(old, renamed) ?? old);
    const importers = registry
      .entries(ImporterKind)
      .filter((e) => e.enabled)
      .map((e) => e.value);
    const importer = longestClaim(importers, to.slice(0, -importSettingsSuffix.length));
    text = tomlText(json, importer?.settings.json);
  } catch (e) {
    throw new Error(`Cannot convert ${from}: ${(e as Error).message}`);
  }
  await replace(dir, from, to, text, json, parseToml);
}

async function convertRunScript(dir: string, from: string, to: string) {
  let json: unknown;
  let text: string;
  try {
    const old = await readFile(join(dir, from), "utf8");
    const script = readRunScript(rewriteStrings(old, renamed) ?? old);
    json = nullsMarked(script);
    text = runScriptText(script);
  } catch (e) {
    throw new Error(`Cannot convert ${from}: ${(e as Error).message}`);
  }
  // A Run Script's null is meant (an expect that demands null), so compare it, not left out.
  await replace(dir, from, to, text, json, (t) => nullsMarked(readRunScript(t)));
}

const nullsMarked = (value: unknown): unknown =>
  JSON.parse(JSON.stringify(value), (_, v) => (v === null ? { $null: true } : v));

/** Writes `text` as `to`, then deletes `from` once `to` reads back as `expected`. */
async function replace(
  dir: string,
  from: string,
  to: string,
  text: string,
  expected: unknown,
  read: (text: string) => unknown,
): Promise<void> {
  const file = join(dir, to);
  // Never over an existing one: it may hold edits made since.
  await writeFile(file, text, { flag: "wx" });
  let back: unknown;
  try {
    back = read(text);
  } catch {}
  if (!isDeepStrictEqual(plain(back), plain(expected))) {
    await rm(file);
    throw new Error(`${to} does not read back as ${from}; kept ${from}.`);
  }
  await rm(join(dir, from));
}

/** `value` as plain JSON as TOML holds it: null members left out, null array items `""`. */
const plain = (value: unknown): unknown =>
  JSON.parse(JSON.stringify(value) ?? "null", function (_, v) {
    return v !== null ? v : Array.isArray(this) ? "" : undefined;
  });

/** The lines of the code files under `code` that mention an old file name, by paths relative to `root`. */
async function mentions(root: string, code: string): Promise<Mention[]> {
  const found: Mention[] = [];
  for await (const path of projectFiles(code, /\.(ts|tsx|js|mjs)$/)) {
    const lines = (await readFile(path, "utf8")).split("\n");
    lines.forEach((text, i) => {
      if (oldNames.test(text))
        found.push({
          file: relative(root, path).split(sep).join("/"),
          line: i + 1,
          text: text.trim(),
        });
    });
  }
  return found;
}

/** The files under `dir` whose names match `name`, outside dot directories, node_modules and dist. */
async function* projectFiles(dir: string, name: RegExp): AsyncGenerator<string> {
  const entries = await readdir(dir, { withFileTypes: true }).catch(() => []);
  entries.sort((a, b) => (a.name < b.name ? -1 : 1));
  for (const entry of entries) {
    const path = join(dir, entry.name);
    if (entry.isDirectory()) {
      if (!entry.name.startsWith(".") && entry.name !== "node_modules" && entry.name !== "dist")
        yield* projectFiles(path, name);
    } else if (name.test(entry.name)) yield path;
  }
}
