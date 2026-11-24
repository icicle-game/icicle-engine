import type { JsonObject } from "./protocol-client.ts";
import {
  AppBuildError,
  type BuildIssue,
  defineKind,
  type Kind,
  type Registry,
} from "./registry.ts";
import type { Schema } from "./schema.ts";

/** Everything an Importer may read. */
export interface ImportContext<S> {
  /** The source file's Asset Path. */
  readonly path: string;
  /** The Importer's defaults overlaid with the source file's `<file>.import.json`. */
  readonly settings: S;
  /** Reads a file by Asset Path, the source file included, and records it as a dependency. */
  read(path: string): Promise<Uint8Array>;
  /** Records something the import lost or approximated; the Asset still loads. */
  warn(message: string): void;
  /** The enabled Material Mappers, for Importers of formats that carry materials. */
  readonly materialMappers: readonly MaterialMapper[];
}

/** What a Material Mapper may use while it translates one material. */
export interface MaterialMapContext {
  /**
   * The Texture reference string for a texture reference of the source format, read in the
   * color space the Mapper chooses; undefined when there is none.
   */
  texture(source: unknown, colorSpace: "srgb" | "linear"): string | undefined;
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

export const MaterialMapperKind: Kind<MaterialMapper> = defineKind<MaterialMapper>(
  "icicle.materialMapper",
  { verbs: ["add", "replace", "disable"] },
);

/**
 * Turns a source file, its Import Settings and the files it reads into Baked Data. Must be
 * deterministic: no clock, no randomness, no Host decoders.
 */
export interface Importer<S = unknown> {
  readonly id: string;
  readonly version: number;
  /** File name endings it claims, like `".png"`; the longest matching ending wins. */
  readonly extensions: readonly string[];
  /** The Asset Kinds loaded through it; other kinds get the file's bytes as they are. */
  readonly produces: readonly string[];
  /** The Asset Kind of the Asset it imports by the name after `#`; the first it produces by default. */
  kindOf?(name: string): string;
  readonly settings: Schema<S>;
  readonly defaults: S;
  /** Baked Data by the name after `#`; `""` is the source file's own Asset. */
  import(ctx: ImportContext<S>): Promise<Readonly<Record<string, Uint8Array>>>;
}

export const ImporterKind: Kind<Importer<unknown>> = defineKind<Importer<unknown>>(
  "icicle.importer",
  {
    verbs: ["add", "replace", "disable"],
    checkReplace: (old, next) =>
      old.produces.join() === next.produces.join()
        ? undefined
        : `it must produce the same Asset Kinds (${old.produces.join(", ")})`,
  },
);

/** The enabled Importers; throws AppBuildError when two claim one extension. */
export function claimedImporters(registry: Registry): Importer<unknown>[] {
  const enabled = registry.entries(ImporterKind).filter((e) => e.enabled);
  const claims = new Map<string, (typeof enabled)[number]>();
  const issues: BuildIssue[] = [];
  for (const e of enabled) {
    for (const ext of e.value.extensions) {
      const first = claims.get(ext);
      if (!first) {
        claims.set(ext, e);
        continue;
      }
      issues.push({
        code: "asset/extension-claimed",
        kind: ImporterKind.id,
        id: e.id,
        plugins: [first.plugin, e.plugin],
        message: `Importers "${first.id}" (Plugin "${first.plugin}") and "${e.id}" (Plugin "${e.plugin}") both claim "${ext}".`,
        hint: "Replace or disable one of them in a Plugin that requires the other.",
      });
    }
  }
  if (issues.length > 0) throw new AppBuildError(issues);
  return enabled.map((e) => e.value);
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
  /** What the import lost or approximated, in the order it warned. */
  readonly warnings: readonly string[];
}

/** A source file's Import Settings: the Importer's defaults overlaid with its `.import.json`, unchecked. */
export async function importSettings<S>(
  importer: Importer<S>,
  path: string,
  read: (path: string) => Promise<Uint8Array>,
): Promise<S> {
  const sidecar = `${path}.import.json`;
  let given: Record<string, unknown> = {};
  const json = await read(sidecar).then(
    (bytes) => new TextDecoder().decode(bytes),
    (e) => {
      if ((e as Error | undefined)?.name === "NotFoundError") return undefined;
      throw new Error(`"${sidecar}" could not be read: ${e instanceof Error ? e.message : e}`);
    },
  );
  if (json !== undefined) {
    try {
      given = JSON.parse(json);
    } catch (e) {
      throw new Error(`"${sidecar}" is not JSON: ${e instanceof Error ? e.message : e}`);
    }
  }
  // Names the Importer for whoever reads the file; the extension already chose it.
  const { importer: _, ...overrides } = given;
  return { ...importer.defaults, ...overrides } as S;
}

/** The SHA-256 of the bytes as 64 hex digits; undefined where the Host lacks WebCrypto, as off a secure context. */
export async function sha256(bytes: Uint8Array): Promise<string | undefined> {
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
): Promise<string | undefined> {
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
  return { key: key ?? "", reads, settings, assets, warnings };
}
