import type { Optional } from "@icicle-engine/types";

/** Minimal embedded-file shape exposed on `Bun.embeddedFiles` in compiled executables. */
export interface EmbeddedByteFile {
  readonly name?: Optional<string>;
  arrayBuffer(): Promise<ArrayBuffer>;
}

/** Internal/test seam for `readBundledBytes`. */
export interface BundledBytesOptions {
  readonly embeddedFiles?: Optional<readonly EmbeddedByteFile[]>;
  readonly readFile?: Optional<(url: URL) => Promise<Uint8Array<ArrayBuffer>>>;
  readonly fetch?: Optional<typeof fetch>;
}

async function readNodeFile(url: URL): Promise<Uint8Array<ArrayBuffer>> {
  const mod = "node:fs/promises";
  const fs = (await import(/* @vite-ignore */ mod)) as {
    readFile(path: URL): Promise<Uint8Array<ArrayBuffer>>;
  };
  return fs.readFile(url);
}

function embeddedFilesOf(
  override: Optional<readonly EmbeddedByteFile[]>,
): Optional<readonly EmbeddedByteFile[]> {
  if (override !== undefined) return override;
  return (globalThis as { Bun?: { embeddedFiles?: readonly EmbeddedByteFile[] } }).Bun
    ?.embeddedFiles;
}

function findEmbedded(
  url: URL,
  files: Optional<readonly EmbeddedByteFile[]>,
): Optional<EmbeddedByteFile> {
  if (!files || files.length === 0) return undefined;
  const raw = url.pathname.split("/").pop();
  if (!raw) return undefined;
  let base: string;
  try {
    base = decodeURIComponent(raw);
  } catch {
    base = raw;
  }
  return files.find((f) => f.name === base);
}

/**
 * Reads bytes referenced by `new URL("...", import.meta.url)` across every Host:
 * - Browser Host (`http:` / `https:` / `blob:`): `fetch(url)`
 * - Node / Desktop Host (`file:`): prefers real disk files, falling back to `Bun.embeddedFiles`
 *   on `ENOENT` or directly when resolved inside `/$bunfs/`.
 */
export async function readBundledBytes(
  url: URL,
  options: BundledBytesOptions = {},
): Promise<Uint8Array<ArrayBuffer>> {
  if (url.protocol === "file:") {
    const embedded = embeddedFilesOf(options.embeddedFiles);
    const readFile = options.readFile ?? readNodeFile;
    if (url.pathname.startsWith("/$bunfs/")) {
      const hit = findEmbedded(url, embedded);
      if (hit) return new Uint8Array(await hit.arrayBuffer());
      return readFile(url);
    }
    try {
      return await readFile(url);
    } catch (error) {
      if ((error as { code?: unknown })?.code === "ENOENT") {
        const hit = findEmbedded(url, embedded);
        if (hit) return new Uint8Array(await hit.arrayBuffer());
      }
      throw error;
    }
  }
  const fetchFn = options.fetch ?? fetch;
  const response = await fetchFn(url);
  if (!response.ok) throw new Error(`Failed to load ${url.href}: HTTP ${response.status}.`);
  return new Uint8Array(await response.arrayBuffer());
}
