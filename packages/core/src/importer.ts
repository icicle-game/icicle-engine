import type { Optional } from "@icicle-engine/types";
import {
  type AssetLook,
  assetIdSuffix,
  importSettingsSuffix,
  type JsonObject,
} from "./protocol-client.ts";
import { type DefinedEntry, defineKind, type Kind } from "./registry.ts";
import type { Schema } from "./schema.ts";
import { parseToml } from "./toml.ts";

export { assetIdSuffix, importSettingsSuffix };

/** Everything an Importer may read. */
export interface ImportContext<S> {
  /** The source file's Asset Path. */
  readonly path: string;
  /** The Importer's defaults overlaid with the source file's `<file>.import.toml`. */
  readonly settings: S;
  /** Reads a file by Asset Path, the source file included, and records it as a dependency. */
  read(path: string): Promise<Uint8Array>;
  /** Records something the import lost or approximated; the Asset still loads. */
  warn(message: string): void;
  /** Emits an auxiliary on-demand binary chunk stored alongside the import, excluded from `assets` and `subAssets`. */
  emitChunk?(id: string, bytes: Uint8Array): void;
  /** The enabled Material Mappers, for Importers of formats that carry materials. */
  readonly materialMappers: readonly MaterialMapper[];
}

/** What a Material Mapper may use while it translates one material. */
export interface MaterialMapContext {
  /**
   * The Texture reference string for a texture reference of the source format, read in the
   * color space the Mapper chooses; undefined when there is none.
   */
  texture(source: unknown, colorSpace: "srgb" | "linear"): Optional<string>;
  warn(message: string): void;
}

/** Translates a source format's material description into Material JSON of some Shading Model. */
export interface MaterialMapper {
  readonly id: string;
  readonly version: number;
  /** The material extension it translates, like `"VRMC_materials_mtoon"`; `""` takes the materials no Mapper claims. */
  readonly extension: string;
  /** Material JSON for one material, given as it is in the source file. */
  map(material: JsonObject, ctx: MaterialMapContext): JsonObject;
}

export const MaterialMapperKind: Kind<MaterialMapper, "add" | "replace" | "disable"> = defineKind<
  MaterialMapper,
  "add" | "replace" | "disable"
>("icicle.materialMapper", { verbs: ["add", "replace", "disable"] });

/**
 * Turns a source file, its Import Settings and the files it reads into Baked Data. Must be
 * deterministic: no clock, no randomness, no Host decoders.
 */
export interface Importer<S = unknown> {
  readonly id: string;
  readonly version: number;
  /** File name endings it claims in any letter case, like `".png"`; the longest matching ending wins. */
  readonly extensions: readonly string[];
  /** The Asset Kinds loaded through it; other kinds get the file's bytes as they are. */
  readonly produces: readonly string[];
  /** How a tool shows its source files; those of an Importer that produces one kind are shown as it. */
  readonly look?: AssetLook;
  /** The Asset Kind of the Asset it imports by the name after `#`; the first it produces by default. */
  kindOf?(name: string): string;
  readonly settings: Schema<S>;
  readonly defaults: S;
  /**
   * The Import Settings JSON Merge Patch after which the import refers to `ref` wherever it referred
   * to its Asset `name`, as asset.extract writes; undefined when it cannot.
   */
  remap?(name: string, ref: string): Optional<JsonObject>;
  /** Baked Data by the name after `#`; `""` is the source file's own Asset. */
  import(ctx: ImportContext<S>): Promise<Readonly<Record<string, Uint8Array>>>;
}

export type DefinedImporter<S = unknown> = Importer<S> &
  DefinedEntry<Importer<unknown>, "add" | "replace" | "disable">;

export const ImporterKind: Kind<Importer<unknown>, "add" | "replace" | "disable"> = defineKind<
  Importer<unknown>,
  "add" | "replace" | "disable"
>("icicle.importer", {
  verbs: ["add", "replace", "disable"],
  checkReplace: (old, next) =>
    old.produces.join() === next.produces.join()
      ? undefined
      : `it must produce the same Asset Kinds (${old.produces.join(", ")})`,
});

/** Defines a self-registering Importer, inferring settings type `S` from its `settings` Schema. */
export function defineImporter<S>(spec: Importer<S>): DefinedImporter<S> {
  return ImporterKind.define(spec as Importer<unknown>) as DefinedImporter<S>;
}

export interface ImportResult {
  /**
   * The Import Key: changes whenever the Importer's id or version, the Import Settings, a Material
   * Mapper's version, the Baked Data version of a kind it produces, or any file read changes. Empty
   * where the Host lacks WebCrypto.
   */
  readonly key: string;
  /** The Asset Paths read, in order. */
  readonly reads: readonly string[];
  /** The Import Settings it ran with. */
  readonly settings: unknown;
  /** Baked Data by the name after `#`. */
  readonly assets: Readonly<Record<string, Uint8Array>>;
  /** Auxiliary on-demand chunks emitted during this import; absent on cache hits where chunks stay on disk. */
  readonly chunks?: Optional<Readonly<Record<string, Uint8Array>>>;
  /** Identifiers of all auxiliary chunks emitted for this import (present on both fresh imports and cache hits). */
  readonly chunkIds?: Optional<readonly string[]>;
  /** What the import lost or approximated, in the order it warned. */
  readonly warnings: readonly string[];
}

/** A source file's Import Settings: the Importer's defaults overlaid with its `.import.toml` (TOML), unchecked. */
export async function importSettings<S>(
  importer: Importer<S>,
  path: string,
  read: (path: string) => Promise<Uint8Array>,
): Promise<S> {
  const sidecar = `${path}${importSettingsSuffix}`;
  let given: Record<string, unknown> = {};
  const toml = await read(sidecar).then(
    (bytes) => new TextDecoder().decode(bytes),
    (e) => {
      if ((e as Optional<Error>)?.name === "NotFoundError") return undefined;
      throw new Error(`"${sidecar}" could not be read: ${e instanceof Error ? e.message : e}`);
    },
  );
  if (toml !== undefined) {
    try {
      given = parseToml(toml);
    } catch (e) {
      throw new Error(`"${sidecar}" is not TOML: ${e instanceof Error ? e.message : e}`);
    }
  }
  // Names the Importer for whoever reads the file; the extension already chose it.
  const { importer: _, ...overrides } = given;
  return { ...importer.defaults, ...overrides } as S;
}

/** The SHA-256 of the bytes as 64 hex digits; undefined where the Host lacks WebCrypto, as off a secure context. */
export async function sha256(bytes: Uint8Array): Promise<Optional<string>> {
  const subtle = globalThis.crypto?.subtle;
  if (!subtle) return undefined;
  const digest = new Uint8Array(await subtle.digest("SHA-256", bytes as Uint8Array<ArrayBuffer>));
  return Array.from(digest, (b) => b.toString(16).padStart(2, "0")).join("");
}

/** The Import Key of an import with these inputs, `files` being the files it read in order; undefined without WebCrypto. */
export async function importKey(
  importer: Importer<unknown>,
  settings: unknown,
  materialMappers: readonly MaterialMapper[],
  bakedVersion: (kind: string) => number,
  files: readonly (readonly [path: string, bytes: Uint8Array])[],
): Promise<Optional<string>> {
  const hashes = await Promise.all(files.map(([, bytes]) => sha256(bytes)));
  if (hashes.includes(undefined)) return undefined;
  const lines = [
    "icicle.importKey@1",
    `${importer.id}@${importer.version}`,
    JSON.stringify(settings),
    ...materialMappers.map((m) => `${m.id}@${m.version}`),
    ...importer.produces.map((kind) => `${kind}@${bakedVersion(kind)}`),
    ...files.map(([path], i) => `${path} ${hashes[i]}`),
  ];
  return sha256(new TextEncoder().encode(lines.join("\n")));
}

/** Runs an Importer on one source file; loading and baking both import through this. */
export async function importAsset<S>(
  importer: Importer<S>,
  path: string,
  read: (path: string) => Promise<Uint8Array>,
  materialMappers: readonly MaterialMapper[] = [],
  bakedVersion: (kind: string) => number = () => 0,
): Promise<ImportResult> {
  const settings = await importSettings(importer, path, read);
  const problem = importer.settings.check(settings, "");
  if (problem) {
    throw new Error(
      `Import Settings of "${path}" are invalid: ${problem.path} ${problem.message}.`,
    );
  }

  const reads: string[] = [];
  const warnings: string[] = [];
  const files: Promise<Uint8Array>[] = [];
  const chunks: Record<string, Uint8Array> = {};
  let hasChunks = false;
  const ctx: ImportContext<S> = {
    path,
    settings,
    read(file) {
      const bytes = read(file);
      // Recorded in call order, so concurrent reads finishing in any order give the same key.
      reads.push(file);
      files.push(bytes);
      return bytes;
    },
    warn: (message) => void warnings.push(message),
    emitChunk(id, bytes) {
      chunks[id] = bytes;
      hasChunks = true;
    },
    materialMappers,
  };
  const assets = await importer.import(ctx);

  const inputs = (await Promise.all(files)).map((bytes, i) => [reads[i] as string, bytes] as const);
  const key = await importKey(
    importer as Importer<unknown>,
    settings,
    materialMappers,
    bakedVersion,
    inputs,
  );
  return {
    key: key ?? "",
    reads,
    settings,
    assets,
    ...(hasChunks ? { chunks, chunkIds: Object.keys(chunks) } : {}),
    warnings,
  };
}
