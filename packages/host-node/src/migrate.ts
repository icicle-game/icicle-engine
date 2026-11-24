import { readdir, readFile, rm, writeFile } from "node:fs/promises";
import { dirname, join, relative, sep } from "node:path";
import { isDeepStrictEqual } from "node:util";
import {
  type ProjectManifest,
  parseProjectManifest,
  projectManifestFile,
  projectManifestOf,
  projectText,
} from "@icicle-engine/core";

/** The Project Manifest's file name when it was JSON. */
const oldManifestFile = "icicle.json";
/** The old file names that Game code may mention. */
const oldNames = /icicle\.json/;

/** A line of Game code that mentions an old file name. */
export interface Mention {
  /** Relative to the Project root, with `/` separators. */
  readonly file: string;
  /** 1-based. */
  readonly line: number;
  readonly text: string;
}

export interface Migration {
  /** Each file converted, as `[old, new]` paths relative to the Project root. */
  readonly moved: readonly (readonly [string, string])[];
  /** Lines of Game code that mention an old file name; they are left as they are. */
  readonly mentions: readonly Mention[];
}

/**
 * Converts the Project at `dir` from its JSON files to TOML ones. Each new file is read back and
 * compared before its old file goes; the first file that fails throws, keeping its old file.
 */
export async function migrateProject(dir: string): Promise<Migration> {
  const moved: [string, string][] = [];
  const old = await readFile(join(dir, oldManifestFile), "utf8").catch(() => undefined);
  let manifest: ProjectManifest;
  if (old === undefined) {
    const text = await readFile(join(dir, projectManifestFile), "utf8").catch(() => undefined);
    if (text === undefined)
      throw new Error(`"${dir}" has neither ${projectManifestFile} nor ${oldManifestFile}.`);
    manifest = projectManifestOf(text);
  } else {
    manifest = await convertManifest(dir, old);
    moved.push([oldManifestFile, projectManifestFile]);
  }
  return { moved, mentions: await mentions(dir, dirname(join(dir, manifest.game))) };
}

async function convertManifest(dir: string, old: string): Promise<ProjectManifest> {
  let manifest: ProjectManifest;
  try {
    manifest = parseProjectManifest(JSON.parse(old));
  } catch (e) {
    throw new Error(`Cannot convert ${oldManifestFile}: ${(e as Error).message}`);
  }
  const text = projectText(manifest);
  const file = join(dir, projectManifestFile);
  // Never over an existing one: it may hold edits made since.
  await writeFile(file, text, { flag: "wx" });
  if (!isDeepStrictEqual(plain(projectManifestOf(text)), plain(manifest))) {
    await rm(file);
    throw new Error(`${projectManifestFile} does not read back as ${oldManifestFile}; kept it.`);
  }
  await rm(join(dir, oldManifestFile));
  return manifest;
}

/** `value` as plain JSON without the nulls TOML cannot hold. */
const plain = (value: unknown): unknown =>
  JSON.parse(JSON.stringify(value), (_, v) => (v === null ? undefined : v));

/** The lines of the code files under `code` that mention an old file name, by paths relative to `root`. */
async function mentions(root: string, code: string): Promise<Mention[]> {
  const found: Mention[] = [];
  for await (const path of codeFiles(code)) {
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

async function* codeFiles(dir: string): AsyncGenerator<string> {
  const entries = await readdir(dir, { withFileTypes: true }).catch(() => []);
  entries.sort((a, b) => (a.name < b.name ? -1 : 1));
  for (const entry of entries) {
    const path = join(dir, entry.name);
    if (entry.isDirectory()) {
      if (!entry.name.startsWith(".") && entry.name !== "node_modules" && entry.name !== "dist")
        yield* codeFiles(path);
    } else if (/\.(ts|tsx|js|mjs)$/.test(entry.name)) yield path;
  }
}
