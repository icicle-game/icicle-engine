import { randomUUID } from "node:crypto";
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
import { NotFoundError, type Optional } from "@icicle-engine/core";

/** Matches temporary files created by `writeWhole` before they are renamed into place. */
const writeTemp = /\.[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\.tmp$/;

/** Whether `path` names a temporary file created by `writeWhole`. */
export function isWriteTemp(path: string): boolean {
  return writeTemp.test(path);
}

/**
 * A file the Editor keeps of the Project at `dir` in `.icicle/editor/`, such as its Layout,
 * `layout.toml`, or the recovery save of an unsaved Scene, `recovery.iscene`.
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

/** Removes `dir` and each empty parent up to, and not including, `stop`; never leaves `stop`. */
async function pruneEmpty(stop: string, dir: string): Promise<void> {
  const top = resolve(stop);
  for (let d = dir; d !== top && within(top, d); d = dirname(d)) {
    const removed = await rmdir(d).then(
      () => true,
      () => false,
    );
    if (!removed) return;
  }
}

export interface RootFsOptions {
  /** Name for the root directory used in out-of-root error messages; `"root"` by default. */
  readonly label?: string;
  /** Directory up to which `move` and `remove` prune empty parents; `root` by default. */
  readonly pruneStop?: () => string;
}

export interface RootFs {
  read(path: string): Promise<Uint8Array>;
  write(path: string, bytes: Uint8Array): Promise<void>;
  list(dir?: string): Promise<string[]>;
  move(from: string, to: string): Promise<void>;
  remove(path: string): Promise<void>;
}

/**
 * Root-confined filesystem operations under `root`: rejects path traversal and symlink escapes,
 * writes atomically via `writeWhole`, sorts `list` results with forward slashes, and prunes empty
 * directories left by `move` and `remove`.
 */
export function rootFs(root: string, options: RootFsOptions = {}): RootFs {
  const top = resolve(root);
  const label = options.label ?? "root";
  const stop = options.pruneStop ?? (() => top);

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
      return (await readdir(real, { recursive: true, withFileTypes: true }))
        .filter((e) => e.isFile())
        .map((e) => relative(real, join(e.parentPath, e.name)).split(sep).join("/"))
        .sort();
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
