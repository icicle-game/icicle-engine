import { randomUUID } from "node:crypto";
import { closeSync, openSync, readdirSync, readFileSync, readSync, statSync } from "node:fs";
import {
  lstat,
  mkdir,
  readdir,
  readFile,
  realpath,
  rename,
  rm,
  rmdir,
  writeFile,
} from "node:fs/promises";
import { dirname, isAbsolute, join, relative, resolve, sep } from "node:path";
import {
  ASSET_ID_HEAD,
  assetIdsIn,
  isPassedOver,
  mayHoldAssetId,
  NotFoundError,
  type Optional,
} from "@icicle-engine/core";

/** Matches temporary files created by `writeWhole` before they are renamed into place. */
const writeTemp = /\.[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.tmp$/;

/** Whether `path` names a temporary file created by `writeWhole`. */
export function isWriteTemp(path: string): boolean {
  return writeTemp.test(path);
}

/**
 * A file the Editor keeps of the Project at `dir` in `.icicle/editor/`, such as its Layout,
 * `layout.toml`, or the recovery save of an unsaved Scene, `recovery.json`.
 */
export function projectEditorFile(
  dir: string,
  name: string,
): {
  /** The file's text; nothing when there is no file yet. */
  read(): Promise<Optional<string>>;
  write(text: string): Promise<void>;
  /** Deletes the file, if there is one. */
  remove(): Promise<void>;
} {
  const file = join(dir, ".icicle", "editor", name);
  return {
    read: () =>
      readFile(file, "utf8").catch((e: NodeJS.ErrnoException) => {
        if (e.code === "ENOENT") return undefined;
        throw e;
      }),
    write: (text) => writeWhole(file, new TextEncoder().encode(text)),
    remove: () => rm(file, { force: true }),
  };
}

/**
 * Writes `bytes` to `file` whole or not at all, creating its parent directories first: writes to a
 * temporary file beside `file` and renames it into place so concurrent readers never see a partial
 * or mixed file.
 */
export async function writeWhole(file: string, bytes: Uint8Array): Promise<void> {
  await mkdir(dirname(file), { recursive: true });
  const temp = `${file}.${randomUUID()}.tmp`;
  try {
    await writeFile(temp, bytes);
    await rename(temp, file);
  } catch (e) {
    await rm(temp, { force: true });
    throw e;
  }
}

function within(root: string, path: string): boolean {
  const rel = relative(root, path);
  return rel !== ".." && !rel.startsWith(`..${sep}`) && !isAbsolute(rel);
}

/** Removes `dir` and each empty parent up to, and not including, the one of `stops` it is in. */
async function pruneEmpty(stops: readonly string[], dir: string): Promise<void> {
  const top = stops.map((stop) => resolve(stop)).find((stop) => within(stop, dir));
  for (let d = dir; top !== undefined && d !== top; d = dirname(d)) {
    const removed = await rmdir(d).then(
      () => true,
      () => false,
    );
    if (!removed) return;
  }
}

/**
 * Finds the Asset Ids of the files in the directories `dirs` of `root`, all of it by default, by
 * their path from `root`, as an Asset Source's `ids` gives them. Each call looks at every file, but
 * reads only the starts of those that may hold an id by their ending, `authored` or of a file beside
 * another, and that changed since the last one; it passes over dot directories and `node_modules`.
 */
export function assetIdScanner(
  root: string,
  dirs: readonly string[] = [""],
): (authored: readonly string[]) => (readonly [path: string, id: string])[] {
  /** The start of each file that may hold an id, as of its change time and size. */
  let heads = new Map<string, { readonly stamp: string; readonly text: string }>();
  const head = (path: string): string => {
    const fd = openSync(join(root, path), "r");
    try {
      const bytes = new Uint8Array(ASSET_ID_HEAD);
      const length = readSync(fd, bytes, 0, bytes.length, 0);
      const text = new TextDecoder("utf-8", { ignoreBOM: true }).decode(bytes.subarray(0, length));
      // Comments may push the id further down.
      const whole = length === bytes.length && endsInComment(text);
      return whole ? readFileSync(fd, "utf8") : text;
    } finally {
      closeSync(fd);
    }
  };
  return (authored) => {
    const found = new Map<string, { readonly stamp: string; readonly text: string }>();
    const walk = (dir: string): void => {
      let entries: ReturnType<typeof readdirNamed>;
      try {
        entries = readdirNamed(join(root, dir));
      } catch {
        return;
      }
      for (const entry of entries) {
        const path = `${dir}${entry.name}`;
        if (entry.isDirectory()) {
          if (!isPassedOver(entry.name)) walk(`${path}/`);
          continue;
        }
        if (!entry.isFile() || !mayHoldAssetId(path, authored)) continue;
        try {
          const { mtimeMs, ctimeMs, size } = statSync(join(root, path));
          const stamp = `${mtimeMs} ${ctimeMs} ${size}`;
          const known = heads.get(path);
          found.set(path, known?.stamp === stamp ? known : { stamp, text: head(path) });
        } catch {
          // Gone, or unreadable, since the directory was listed: it has no id to find.
        }
      }
    };
    for (const dir of dirs) walk(dir === "" ? "" : `${dir}/`);
    heads = found;
    return [...assetIdsIn(found, authored, ({ text }) => text)];
  };
}

/** Whether a TOML file's start holds only comments, blank lines and the start of its first line of another kind. */
const endsInComment = (text: string) => /^\uFEFF?(?:[ \t]*(?:#[^\n]*)?\r?\n)*[^\n]*$/.test(text);

const readdirNamed = (dir: string) =>
  readdirSync(dir, { withFileTypes: true }).sort((a, b) => (a.name < b.name ? -1 : 1));

export interface RootFsOptions {
  /** Name for the root directory used in out-of-root error messages; `"root"` by default. */
  readonly label?: string;
  /** Directories up to which `move` and `remove` prune empty parents; `root` by default. */
  readonly pruneStop?: () => readonly string[];
}

export interface RootFs {
  /** The absolute path of `path`, which neither it nor a link on its way leads out of the root. */
  inside(path: string): Promise<string>;
  read(path: string): Promise<Uint8Array>;
  write(path: string, bytes: Uint8Array): Promise<void>;
  list(dir?: string): Promise<string[]>;
  move(from: string, to: string): Promise<void>;
  remove(path: string): Promise<void>;
}

/**
 * Root-confined filesystem operations under `root`: rejects path traversal and symlink escapes,
 * writes atomically via `writeWhole`, sorts `list` results with forward slashes, leaving out those in
 * dot directories and `node_modules` below the directory listed, and prunes empty directories left by
 * `move` and `remove`.
 */
export function rootFs(root: string, options: RootFsOptions = {}): RootFs {
  const top = resolve(root);
  const label = options.label ?? "root";
  const stop = options.pruneStop ?? (() => [top]);

  const inside = async (path: string): Promise<string> => {
    const target = resolve(top, path);
    const outside = new RangeError(`"${path}" is outside the ${label}.`);
    if (target === top || !within(top, target)) throw outside;
    const topStat = await lstat(top).catch(() => undefined);
    if (topStat !== undefined) {
      const realRoot = await realpath(top).catch(() => undefined);
      if (realRoot === undefined) throw outside;
      // The nearest existing prefix of `target`, resolved through symlinks, must remain inside.
      let existing = target;
      while (existing !== top && !(await lstat(existing).catch(() => undefined))) {
        existing = dirname(existing);
      }
      const real = await realpath(existing).catch(() => undefined);
      if (real === undefined || !within(realRoot, real)) throw outside;
    }
    return target;
  };

  return {
    inside,
    async read(path) {
      const file = await inside(path);
      return new Uint8Array(
        await readFile(file).catch((e: NodeJS.ErrnoException) => {
          throw e.code === "ENOENT" ? new NotFoundError(`No file "${path}".`, { cause: e }) : e;
        }),
      );
    },
    async write(path, bytes) {
      await writeWhole(await inside(path), bytes);
    },
    async list(dir = "") {
      const target = resolve(top, dir);
      const outside = new RangeError(`"${dir}" is outside the ${label}.`);
      if (target !== top && !within(top, target)) throw outside;
      const real = await realpath(target).catch(() => undefined);
      if (real === undefined) return [];
      const realRoot = await realpath(top).catch(() => undefined);
      if (realRoot === undefined || (real !== realRoot && !within(realRoot, real))) throw outside;
      const found: string[] = [];
      const walk = async (under: string): Promise<void> => {
        for (const entry of await readdir(join(real, under), { withFileTypes: true })) {
          const path = `${under}${entry.name}`;
          if (entry.isFile()) found.push(path);
          else if (entry.isDirectory() && !isPassedOver(entry.name)) await walk(`${path}/`);
        }
      };
      await walk("");
      return found.sort();
    },
    async move(from, to) {
      const [source, target] = [await inside(from), await inside(to)];
      // shortcut: a file created at `to` between this check and rename is replaced; link + unlink if that race matters.
      if (await lstat(target).catch(() => undefined)) throw new Error(`"${to}" already exists.`);
      await mkdir(dirname(target), { recursive: true });
      await rename(source, target).catch((e: NodeJS.ErrnoException) => {
        throw e.code === "ENOENT" ? new NotFoundError(`No file "${from}".`, { cause: e }) : e;
      });
      await pruneEmpty(stop(), dirname(source));
    },
    async remove(path) {
      const file = await inside(path);
      await rm(file).catch((e: NodeJS.ErrnoException) => {
        throw e.code === "ENOENT" ? new NotFoundError(`No file "${path}".`, { cause: e }) : e;
      });
      await pruneEmpty(stop(), dirname(file));
    },
  };
}
