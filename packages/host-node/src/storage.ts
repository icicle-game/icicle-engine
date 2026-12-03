import { mkdir, readdir, readFile, rm } from "node:fs/promises";
import { homedir } from "node:os";
import { join, resolve } from "node:path";
import type { HostStorage, Optional } from "@icicle-engine/core";
import { writeWhole } from "@icicle-engine/node-io";

/** Resolves the OS user-data directory for `appName`. */
export function defaultStorageDir(
  appName = "icicle",
  env: Readonly<Record<string, Optional<string>>> = process.env,
  platform: NodeJS.Platform = process.platform,
  home: string = homedir(),
): string {
  const safe = appName.replace(/[^a-zA-Z0-9._-]/g, "_") || "icicle";
  if (platform === "win32") {
    const base = env.APPDATA || join(home, "AppData", "Roaming");
    return join(base, "icicle", safe);
  }
  if (platform === "darwin") {
    return join(home, "Library", "Application Support", "icicle", safe);
  }
  const base = env.XDG_DATA_HOME || join(home, ".local", "share");
  return join(base, "icicle", safe);
}

function encodeKey(key: string): string {
  return `${Buffer.from(key, "utf8").toString("base64url")}.json`;
}

function decodeFilename(file: string): Optional<string> {
  if (!file.endsWith(".json")) return undefined;
  try {
    return Buffer.from(file.slice(0, -5), "base64url").toString("utf8");
  } catch {
    return undefined;
  }
}

export interface NodeStorageOptions {
  /** Override storage directory (defaults to OS user-data directory for `appName`). */
  readonly dir?: Optional<string>;
  readonly appName?: Optional<string>;
}

/**
 * Atomic disk-backed `HostStorage` storing each key as a UTF-8 file written atomically via
 * `writeWhole` so abrupt process termination never leaves half-written save files.
 */
export function createNodeStorage(options: NodeStorageOptions = {}): HostStorage {
  const root = resolve(options.dir ?? defaultStorageDir(options.appName ?? "icicle"));
  const pathOf = (key: string) => join(root, encodeKey(key));

  return {
    backend: "node-fs",
    async get(key) {
      try {
        return await readFile(pathOf(key), "utf8");
      } catch (e) {
        if ((e as NodeJS.ErrnoException)?.code === "ENOENT") return undefined;
        throw e;
      }
    },
    async set(key, value) {
      await mkdir(root, { recursive: true });
      await writeWhole(pathOf(key), Buffer.from(value, "utf8"));
    },
    async remove(key) {
      await rm(pathOf(key), { force: true });
    },
    async keys(prefix = "") {
      try {
        const files = await readdir(root);
        const out: string[] = [];
        for (const f of files) {
          const decoded = decodeFilename(f);
          if (decoded?.startsWith(prefix)) out.push(decoded);
        }
        out.sort();
        return out;
      } catch (e) {
        if ((e as NodeJS.ErrnoException)?.code === "ENOENT") return [];
        throw e;
      }
    },
  };
}
