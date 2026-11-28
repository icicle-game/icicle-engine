import type { Optional } from "@icicle-engine/types";
import {
  type Importer,
  type ImportResult,
  importAsset,
  importKey,
  importSettings,
  type MaterialMapper,
  sha256,
} from "./importer.ts";
import type { HostFiles } from "./plugin.ts";

const FORMAT = "icicle.importCache@1";

/** A record's first line, ended by `\n`; the Baked Data of `assets` follows, in their order. */
interface Header {
  readonly format: string;
  readonly path: string;
  readonly key: string;
  readonly importer: string;
  readonly settings: unknown;
  readonly reads: readonly string[];
  readonly assets: readonly (readonly [name: string, size: number])[];
  readonly chunks?: Optional<readonly string[]>;
  readonly warnings: readonly string[];
}

/** What an import through the Import Cache needs besides the source file's path. */
export interface ImportCacheInputs {
  readonly importer: Importer<unknown>;
  readonly read: (path: string) => Promise<Uint8Array>;
  readonly materialMappers: readonly MaterialMapper[];
  /** The Baked Data version of an Asset Kind. */
  readonly bakedVersion: (kind: string) => number;
  /** Where the Import Cache lives, `.icicle/cache/imports/` under the Project root; none caches nothing. */
  readonly files?: HostFiles;
  /** Told when the record could not be written; the import still counts. */
  readonly warn: (message: string) => void;
}

const utf8 = new TextEncoder();

function encodeChunkName(chunkId: string): string {
  return chunkId.replace(
    /[^A-Za-z0-9._-]/g,
    (ch) => `%${ch.charCodeAt(0).toString(16).padStart(2, "0")}`,
  );
}

async function cachePrefix(path: string): Promise<Optional<string>> {
  const hash = await sha256(utf8.encode(path));
  return hash?.slice(0, 32);
}

function chunkFilePath(prefix: string, chunkId: string): string {
  return `.icicle/cache/imports/${prefix}.chunks/${encodeChunkName(chunkId)}.bin`;
}

/** Reads a single cached chunk file for `path` without touching the main record; undefined on miss. */
export async function readCachedChunk(
  path: string,
  chunkId: string,
  files: HostFiles,
): Promise<Optional<Uint8Array>> {
  const prefix = await cachePrefix(path);
  if (!prefix) return undefined;
  return files.read(chunkFilePath(prefix, chunkId)).catch(() => undefined);
}

/**
 * Imports the source file `path`, or takes its Baked Data from the Import Cache when its record
 * there has the Import Key the current inputs give. A successful import overwrites the record;
 * a failed one leaves it. Without Host files or WebCrypto it always imports.
 */
export async function importCached(
  path: string,
  inputs: ImportCacheInputs,
): Promise<{ readonly result: ImportResult; readonly cached: boolean }> {
  const { importer, read, materialMappers, bakedVersion, files, warn } = inputs;
  const prefix = files && (await cachePrefix(path));
  // One record per source file, named by a hash so case-insensitive file systems and long paths
  // do no harm; each import overwrites it.
  // shortcut: records of moved or deleted source files stay behind; sweep them when the cache's size matters.
  const record = prefix && `.icicle/cache/imports/${prefix}.bin`;
  if (files && record) {
    const hit = await files.read(record).then(
      (bytes) => fromRecord(bytes, path, inputs),
      () => undefined,
    );
    if (hit) return { result: hit, cached: true };
  }
  const result = await importAsset(importer, path, read, materialMappers, bakedVersion);
  if (files && prefix && record && result.key !== "") {
    await writeRecordAndChunks(path, prefix, record, importer, result, files, warn);
  }
  return { result, cached: false };
}

/** Re-imports `path` unconditionally and refreshes its Import Cache record and chunk files. */
export async function reimportToCache(
  path: string,
  inputs: ImportCacheInputs,
): Promise<ImportResult> {
  const { importer, read, materialMappers, bakedVersion, files, warn } = inputs;
  const result = await importAsset(importer, path, read, materialMappers, bakedVersion);
  const prefix = files && (await cachePrefix(path));
  if (files && prefix && result.key !== "") {
    const record = `.icicle/cache/imports/${prefix}.bin`;
    await writeRecordAndChunks(path, prefix, record, importer, result, files, warn);
  }
  return result;
}

async function writeRecordAndChunks(
  path: string,
  prefix: string,
  record: string,
  importer: Importer<unknown>,
  result: ImportResult,
  files: HostFiles,
  warn: (message: string) => void,
): Promise<void> {
  await files
    .write(record, toRecord(path, importer, result))
    .catch((e) =>
      warn(`The Import Cache record of "${path}" could not be written: ${(e as Error).message}`),
    );
  if (result.chunks) {
    await Promise.all(
      Object.entries(result.chunks).map(([chunkId, bytes]) =>
        files
          .write(chunkFilePath(prefix, chunkId), bytes)
          .catch((e) =>
            warn(
              `The Import Cache chunk "${chunkId}" of "${path}" could not be written: ${(e as Error).message}`,
            ),
          ),
      ),
    );
  }
}

function toRecord(path: string, importer: Importer<unknown>, result: ImportResult): Uint8Array {
  const baked = Object.entries(result.assets);
  const chunkIds = result.chunkIds;
  const header: Header = {
    format: FORMAT,
    path,
    key: result.key,
    importer: `${importer.id}@${importer.version}`,
    settings: result.settings,
    reads: result.reads,
    assets: baked.map(([name, bytes]) => [name, bytes.length]),
    ...(chunkIds && chunkIds.length > 0 && { chunks: chunkIds }),
    warnings: result.warnings,
  };
  const head = utf8.encode(`${JSON.stringify(header)}\n`);
  const out = new Uint8Array(head.length + baked.reduce((n, [, b]) => n + b.length, 0));
  out.set(head);
  let at = head.length;
  for (const [, bytes] of baked) {
    out.set(bytes, at);
    at += bytes.length;
  }
  return out;
}

/** The import a record holds, when it is whole and its Import Key matches the current inputs. */
async function fromRecord(
  bytes: Uint8Array,
  path: string,
  { importer, read, materialMappers, bakedVersion }: ImportCacheInputs,
): Promise<Optional<ImportResult>> {
  try {
    const end = bytes.indexOf(10);
    if (end < 0) return undefined;
    const header = JSON.parse(new TextDecoder().decode(bytes.subarray(0, end))) as Header;
    if (header.format !== FORMAT || header.path !== path) return undefined;
    const assets: Record<string, Uint8Array> = {};
    let at = end + 1;
    for (const [name, size] of header.assets) {
      if (!Number.isInteger(size) || size < 0 || at + size > bytes.length) return undefined;
      assets[name] = bytes.slice(at, at + size);
      at += size;
    }
    if (at !== bytes.length) return undefined;
    const [settings, files] = await Promise.all([
      importSettings(importer, path, read),
      Promise.all(header.reads.map(async (r) => [r, await read(r)] as const)),
    ]);
    const key = await importKey(importer, settings, materialMappers, bakedVersion, files);
    if (key !== header.key) return undefined;
    return {
      key,
      reads: header.reads,
      settings,
      assets,
      ...(header.chunks && header.chunks.length > 0 && { chunkIds: header.chunks }),
      warnings: header.warnings,
    };
  } catch {
    // Unreadable, or a file it read is gone: import afresh, which reports what is wrong.
    return undefined;
  }
}
