import {
  AppBuildError,
  AssetEvent,
  type AssetHandle,
  type AssetStore,
  AssetsResource,
  assetReferences,
  defineKind,
  defineMethod,
  defineObjectResource,
  definePlugin,
  defineSystem,
  type Entry,
  Extract,
  IcicleError,
  type Kind,
  type Logger,
  logger,
  type ObjectResource,
  type Optional,
  type Plugin,
  RedrawRequest,
  Render,
  readMessages,
  type Schema,
  schema,
  unknownName,
  world,
} from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { PageFeedbackSink } from "../cull/cluster-cull.ts";
import { deformData } from "../deform/deformer.ts";
import type { Material } from "../materials/material.ts";
import type { MaterialTable } from "../materials/material-table.ts";
import type { BakedMesh } from "../pools/baked-mesh.ts";
import { type GeometryMesh, GeometryPool, type MeshData } from "../pools/geometry-pool.ts";
import { GeometryStreamer } from "../pools/geometry-streamer.ts";
import type { InstancePool } from "../pools/instance-pool.ts";
import { MeshSdfPool } from "../pools/mesh-sdf-pool.ts";
import type { AssetPlacement, GeometryStreamingStats, ResidencyReport } from "../protocol.ts";
import type { BakedTexture } from "../textures/baked-texture.ts";
import {
  defaultTexturePageGroups,
  type TexturePageGroupStats,
  type TexturePages,
  texturePageGroupKey,
} from "../textures/texture-pages.ts";
import type { TextureTable, TextureTableEntry } from "../textures/texture-table.ts";
import {
  MaterialAssetKind,
  MeshAssetKind,
  RenderAssetsPlugin,
  TextureAssetKind,
} from "./asset-kinds.ts";
import type { MeshExtractTarget, ResolvedMesh } from "./mesh-renderer.ts";
import { type RenderFeatureContext, RenderPlugin } from "./render-plugin.ts";
import { liveRenderer, Renderer } from "./renderer.ts";
import {
  type AssetEvents,
  type Placement,
  Placements,
  type ResidentKind,
} from "./resident-kinds.ts";

export type { AssetPlacement, GeometryStreamingStats, ResidencyReport };

/** A Mesh as it is resident in the Geometry Pool, and each Section's default Material. */
export interface ResidentMesh {
  readonly mesh: GeometryMesh;
  /** 0 for an anonymous one not created yet. */
  readonly materials: readonly AssetHandle[];
  /** Per-Section descriptor indices in `MeshSdfPool`. */
  readonly sdfIds?: Optional<readonly number[]>;
}

/**
 * Keeps Meshes, Textures and Materials resident on the GPU as their loads take effect, for every
 * Render Path to draw from: Meshes in `geometry`, Textures behind the Renderer's Texture Table,
 * Materials in each Material Table fed to it.
 */
export interface AssetResidency {
  /** The Asset Kinds it makes resident; on a new GPU device, Assets of them are read again. */
  readonly kinds: readonly string[];
  readonly geometry: GeometryPool;
  readonly meshSdf: MeshSdfPool;
  /** Where GPU culling reports which pages of streamed Meshes it needs; without it, none stream in. */
  readonly feedbackSink?: Optional<PageFeedbackSink>;
  /** Undefined while the Mesh is not resident. */
  mesh(mesh: AssetHandle): Optional<ResidentMesh>;
  /** The Texture Handle a Texture samples through, white until it is resident; 0 for none. */
  textureHandle(texture: AssetHandle): number;
  /**
   * Feeds a Render Path's Material Table: each resident Material, now and whenever a load takes
   * effect, goes into it while its Shading Model takes part in one of the table's Material Passes.
   * Returns a Material's slot there, undefined while it has none.
   */
  addMaterialTable(table: MaterialTable): (material: AssetHandle) => Optional<number>;
  /**
   * Runs in each Extract. Makes resident the Assets that took effect this Step, in request order; a
   * released one gives back what it held. One with no room within the device's limits and the
   * Residency Budgets is resident a Size Tier down, in part or not at all, writing a `warn` to
   * `log`; the Asset stays as it is.
   */
  beginFrame(events: AssetEvents, log?: Logger): void;
  /** Runs once the frame's GPU commands are submitted. */
  endFrame?(): void;
  /** Cleans up GPU readback resources (e.g. when replaced on device loss). */
  dispose?(): void;
  /** What it holds, for `render.residency`; without it, that method fails with `icicle.bad_state`. */
  report?(): ResidencyReport;
}

export const AssetResidency: ObjectResource<AssetResidency> = defineObjectResource<AssetResidency>(
  "icicle.AssetResidency",
  { state: false },
);

export interface AssetResidencyOptions {
  readonly session: GpuSession;
  readonly assets: AssetStore;
  readonly pages: TexturePages;
  /** Textures are placed in it by reference string; give it `pages.white` for those not placed yet. */
  readonly textures: TextureTable;
  /** Residency Budgets in bytes: each Texture Page Group's by its `texturePageGroupKey`, the Geometry Pool's as `geometry`. */
  readonly budgets?: Readonly<Record<string, number>>;
  /** Called when asynchronous streaming page work is ready for the next Extract mount. */
  readonly onStreamingWorkReady?: Optional<() => void>;
}

/**
 * The engine's asset residency. A reload replaces what was there under the same handles; a Texture
 * that fails samples as magenta, and one released as white again. Uploading replaces a Mesh's or
 * Texture's data in the Assets with where it now lives, dropping the CPU copy.
 */
export function createAssetResidency(options: AssetResidencyOptions): AssetResidency {
  return new Residency(options);
}

class Meshes implements ResidentKind {
  readonly id = MeshAssetKind.id;
  readonly geometry: GeometryPool;
  readonly sdf: MeshSdfPool;
  readonly streamer: GeometryStreamer;
  readonly resident = new Map<AssetHandle, ResidentMesh>();
  readonly #assets: AssetStore;
  /** The batch's Meshes with their deform streams, computed once. */
  readonly #prepared = new Map<AssetHandle, MeshData>();
  /** The Section Materials of the resident Meshes with one not created yet. */
  readonly #unresolved = new Map<AssetHandle, readonly string[]>();

  constructor({ session, assets, budgets, onStreamingWorkReady }: AssetResidencyOptions) {
    this.#assets = assets;
    this.geometry = new GeometryPool(session, { budget: budgets?.geometry });
    this.sdf = new MeshSdfPool(session);
    this.streamer = new GeometryStreamer({
      session,
      geometry: this.geometry,
      readChunk: (handle, chunkId) => assets.readChunk(handle, chunkId),
      onWorkReady: onStreamingWorkReady,
    });
  }

  /** Runs `place`, growing the Geometry Pool at most once, up front, for the Meshes `events` load. */
  batch(events: AssetEvents, place: () => void): void {
    if (events.length > 0) {
      for (const [asset, refs] of this.#unresolved) {
        const materials = this.#resolve(refs);
        this.resident.set(asset, { ...(this.resident.get(asset) as ResidentMesh), materials });
        if (!materials.includes(0)) this.#unresolved.delete(asset);
      }
    }
    for (const { asset, event } of events) {
      if (event === "released" || event === "failed" || this.#prepared.has(asset)) continue;
      if (!this.#assets.info(asset).ref.startsWith(`${this.id}:`)) continue;
      const baked = this.#assets.get(asset) as Optional<BakedMesh>;
      if (!baked?.positions) continue;
      const deform = deformData(baked);
      this.#prepared.set(asset, deform ? { ...baked, deform } : baked);
    }
    const reserve = this.#prepared.size > 1 ? this.#prepared.values() : undefined;
    try {
      this.geometry.batch(place, { reserve });
    } finally {
      this.#prepared.clear();
    }
  }

  place(asset: AssetHandle, _ref: string, data: unknown): Placement {
    this.remove(asset);
    const baked = data as BakedMesh;
    const refs = baked.sections.map((s) => s.material);
    const materials = this.#resolve(refs);
    const mesh = this.geometry.add(this.#prepared.get(asset) ?? baked);
    if (mesh.streaming) this.streamer.registerMesh(asset, mesh);
    let reason: Optional<string>;
    const sdfIds = baked.sections.map((_, i) => {
      try {
        return this.sdf.add(baked.sdfs?.[i] ?? null, mesh.aabb);
      } catch (error) {
        if (!(error instanceof RangeError)) throw error;
        reason ??= error.message;
        return 0;
      }
    });
    this.resident.set(asset, { mesh, materials, sdfIds });
    if (materials.includes(0)) this.#unresolved.set(asset, refs);
    this.#assets.replace(asset, mesh);
    return { placement: "resident", ...(reason !== undefined && { reason }) };
  }

  remove(asset: AssetHandle): void {
    const old = this.resident.get(asset);
    if (!old) return;
    this.streamer.unregisterMesh(asset);
    this.geometry.release(old.mesh);
    for (const sdfId of old.sdfIds ?? []) this.sdf.release(sdfId);
    this.resident.delete(asset);
    this.#unresolved.delete(asset);
  }

  /** The Materials' Handles, requesting only those never requested: one released stays released. */
  #resolve(refs: readonly string[]): AssetHandle[] {
    return refs.map(
      (ref) => this.#assets.lookup(ref) ?? (ref.includes(":#") ? 0 : this.#assets.load(ref)),
    );
  }
}

class Textures implements ResidentKind {
  readonly id = TextureAssetKind.id;
  /** Where each resident Texture is, which a repack moves. */
  readonly resident = new Map<AssetHandle, TextureTableEntry>();
  readonly #assets: AssetStore;
  readonly #pages: TexturePages;
  readonly #table: TextureTable;

  constructor({ assets, pages, textures, budgets }: AssetResidencyOptions) {
    this.#assets = assets;
    this.#pages = pages;
    this.#table = textures;
    if (budgets) pages.budgets = budgets;
    pages.onRepack = (moves) => {
      textures.move(moves);
      for (const [asset, entry] of this.resident) {
        const to = moves.get(entry);
        if (!to) continue;
        this.resident.set(asset, to);
        assets.replace(asset, to);
      }
    };
  }

  place(asset: AssetHandle, ref: string, data: unknown): Placement {
    this.#free(asset);
    const baked = data as BakedTexture;
    const { entry, size, reason } = this.#add(baked);
    this.#table.place(ref, entry);
    this.resident.set(asset, entry);
    this.#assets.replace(asset, entry);
    if (reason === undefined) return { placement: "resident" };
    return { placement: "downgraded", size, from: baked.width, reason };
  }

  remove(asset: AssetHandle, ref: string, released: boolean): void {
    this.#free(asset);
    this.#table.place(ref, released ? this.#pages.white : this.#pages.magenta);
  }

  #free(asset: AssetHandle): void {
    const old = this.resident.get(asset);
    if (old) this.#pages.remove(old);
    this.resident.delete(asset);
  }

  /** A whole-page Texture that does not fit drops its first mip level, one Size Tier down, until it fits. */
  #add(baked: BakedTexture): { entry: TextureTableEntry; size: number; reason: Optional<string> } {
    let placed = baked;
    let why: Optional<RangeError>;
    for (;;) {
      try {
        const entry = this.#pages.add(placed);
        return { entry, size: placed.width, reason: why?.message };
      } catch (error) {
        if (!(error instanceof RangeError)) throw error;
        why ??= error;
        if (placed.usage !== "wrap" || placed.levels.length < 2) throw why;
        const [width, height] = [placed.width >> 1, placed.height >> 1];
        placed = { ...placed, width, height, levels: placed.levels.slice(1) };
      }
    }
  }
}

class Materials implements ResidentKind {
  readonly id = MaterialAssetKind.id;
  readonly #assets: AssetStore;
  readonly #resident = new Map<AssetHandle, Material>();
  /** Each Material Table's slots by Material. */
  readonly #tables = new Map<MaterialTable, Map<AssetHandle, number>>();

  constructor({ assets }: AssetResidencyOptions) {
    this.#assets = assets;
  }

  addTable(table: MaterialTable): (material: AssetHandle) => Optional<number> {
    const slots = new Map<AssetHandle, number>();
    this.#tables.set(table, slots);
    for (const [asset, material] of this.#resident) this.#write(table, slots, asset, material);
    return (material) => slots.get(material);
  }

  place(asset: AssetHandle, _ref: string, data: unknown): Placement {
    const material = this.#canonical(data as Material);
    this.#resident.set(asset, material);
    for (const [table, slots] of this.#tables) this.#write(table, slots, asset, material);
    return { placement: "resident" };
  }

  remove(asset: AssetHandle): void {
    this.#resident.delete(asset);
    for (const [table, slots] of this.#tables) this.#write(table, slots, asset, undefined);
  }

  /** The Material with its texture params by their canonical reference, as Textures are placed. */
  #canonical(material: Material): Material {
    const params: Record<string, unknown> = { ...material.params };
    for (const [name, value] of Object.entries(params)) {
      if (typeof value === "string" && value.startsWith(`${TextureAssetKind.id}:`)) {
        params[name] = this.#assets.canonical(value);
      }
    }
    return { ...material, params };
  }

  /** Puts the Material in the table if it takes part there, else takes it out. */
  #write(
    table: MaterialTable,
    slots: Map<AssetHandle, number>,
    asset: AssetHandle,
    material: Optional<Material>,
  ): void {
    const slot = slots.get(asset);
    if (material && table.takesPart(material)) {
      if (slot === undefined) slots.set(asset, table.add(material));
      else table.set(slot, material);
    } else if (slot !== undefined) {
      table.remove(slot);
      slots.delete(asset);
    }
  }
}

class Residency implements AssetResidency {
  readonly #options: AssetResidencyOptions;
  readonly #meshes: Meshes;
  readonly #textures: Textures;
  readonly #materials: Materials;
  readonly #placements: Placements;

  constructor(options: AssetResidencyOptions) {
    this.#options = options;
    this.#meshes = new Meshes(options);
    this.#textures = new Textures(options);
    this.#materials = new Materials(options);
    this.#placements = new Placements(options.assets, [
      this.#meshes,
      this.#textures,
      this.#materials,
    ]);
  }

  get kinds(): readonly string[] {
    return this.#placements.kinds;
  }

  get geometry(): GeometryPool {
    return this.#meshes.geometry;
  }

  get meshSdf(): MeshSdfPool {
    return this.#meshes.sdf;
  }

  get feedbackSink(): PageFeedbackSink {
    return this.#meshes.streamer;
  }

  mesh(mesh: AssetHandle): Optional<ResidentMesh> {
    return this.#meshes.resident.get(mesh);
  }

  textureHandle(texture: AssetHandle): number {
    const { assets, textures } = this.#options;
    return texture === 0 ? 0 : textures.handleOf(assets.info(texture).ref);
  }

  addMaterialTable(table: MaterialTable): (material: AssetHandle) => Optional<number> {
    return this.#materials.addTable(table);
  }

  beginFrame(events: AssetEvents, log?: Logger): void {
    this.#meshes.batch(events, () => this.#placements.apply(events, log));
    this.#meshes.streamer.tick();
  }

  endFrame(): void {
    this.#meshes.streamer.onSubmitted();
  }

  dispose(): void {
    this.#meshes.streamer.dispose();
  }

  report(): ResidencyReport {
    const groups = [...this.#options.pages.stats()];
    const assets = [...this.#placements].map(([asset, { ref, placement, ...why }]) => {
      const entry = this.#textures.resident.get(asset);
      if (!entry) return { ref, placement, ...why };
      const group = (groups[entry.group] as TexturePageGroupStats).key;
      return { ref, placement, group, layer: entry.layer, ...why };
    });
    assets.sort((a, b) => (a.ref < b.ref ? -1 : 1));
    const streaming = this.#meshes.streamer.stats();
    return {
      groups,
      geometry: this.geometry.stats(),
      ...(streaming.pages.total > 0 && { streaming }),
      assets,
    };
  }
}

/** Resolves one Section's Material, falling back while its override is not resident. */
export function meshMaterialSlot(
  material: AssetHandle,
  overrides: Parameters<MeshExtractTarget["resolve"]>[2],
  slotOf: (material: AssetHandle) => Optional<number>,
): Optional<number> {
  const i = overrides?.from.indexOf(material) ?? -1;
  return (i < 0 ? undefined : slotOf(overrides?.to[i] ?? 0)) ?? slotOf(material);
}

/**
 * Where Extract puts MeshRenderers for a Render Path that draws them from `instances` with the
 * Materials of `table`, which this fed to the residency. An Entity whose Mesh or a Material is not
 * resident in the table gets no slots.
 */
export function meshExtractTarget(
  session: GpuSession,
  residency: AssetResidency,
  table: MaterialTable,
  instances: InstancePool,
): MeshExtractTarget {
  const slotOf = residency.addMaterialTable(table);
  return {
    session,
    instances,
    resolve(mesh, material, overrides): Optional<ResolvedMesh> {
      const resident = residency.mesh(mesh);
      if (!resident) return undefined;
      const handles = material === 0 ? resident.materials : resident.materials.map(() => material);
      const slots = handles.map((h) => meshMaterialSlot(h, overrides, slotOf));
      if (slots.some((slot) => slot === undefined)) return undefined;
      return { mesh: resident.mesh, materials: slots as number[], sdfIds: resident.sdfIds };
    },
    outlineReach: (slot) => table.outlineReach(slot),
  };
}

/** Makes the asset residency for an App; a Plugin replaces the entry to change how Assets become resident. */
export interface AssetResidencyFactory {
  readonly id: string;
  create(context: RenderFeatureContext): AssetResidency;
}

/** The asset residency AssetResidencyPlugin makes, the entry `icicle.assetResidency`. */
export const AssetResidencyKind: Kind<AssetResidencyFactory, "add" | "replace"> = defineKind<
  AssetResidencyFactory,
  "add" | "replace"
>("icicle.assetResidency", { verbs: ["add", "replace"] });

const applyAssets = defineSystem({
  id: "icicle.assetResidency",
  on: Extract,
  params: { world: world(), loaded: readMessages(AssetEvent), log: logger() },
  run({ world, loaded, log }) {
    const residency = world.resource(AssetResidency);
    const events = [...loaded];
    if (events.length > 0) {
      // Releasing an Asset something still refers to is allowed; the log says so, to find the mistake.
      const released = new Set(events.filter((e) => e.event === "released").map((e) => e.asset));
      if (released.size > 0) {
        const assets = world.resource(AssetsResource) as AssetStore;
        const references = assetReferences(world);
        for (const asset of released) {
          const count = references.get(asset)?.length;
          if (count === undefined) continue;
          const { ref } = assets.info(asset);
          const who = count === 1 ? "1 referrer" : `${count} referrers`;
          log.warn(`${ref} was released while it still has ${who}.`, { ref, referrers: count });
        }
      }
    }
    residency?.beginFrame(events, log);
  },
});

const afterRenderAssets = defineSystem({
  id: "icicle.assetResidency.afterRender",
  on: Render,
  after: ["icicle.render.frame"],
  params: { world: world() },
  run({ world }) {
    world.resource(AssetResidency)?.endFrame?.();
  },
});

/**
 * Makes `residency` hold every Asset that took effect, as on a new GPU device, reading each from its
 * source again since uploads dropped the data.
 */
async function restore(assets: AssetStore, residency: AssetResidency): Promise<void> {
  const took = () =>
    assets
      .entries()
      .flatMap(({ handle, ref }) =>
        residency.kinds.includes(ref.slice(0, ref.indexOf(":"))) &&
        ["ready", "failed"].includes(assets.info(handle).state)
          ? [handle]
          : [],
      );
  const read = new Map<AssetHandle, { readonly was: unknown; readonly data: unknown }>();
  // Loads that take effect while this reads go to the lost device's residency, so they are read too.
  for (
    let stale = took();
    stale.length > 0;
    stale = took().filter((h) => read.get(h)?.was !== assets.get(h) || !read.has(h))
  ) {
    await Promise.all(
      stale.map(async (h) => {
        const was = assets.get(h);
        const ready = assets.info(h).state === "ready";
        read.set(h, {
          was,
          data: ready ? await assets.reread(h).catch(() => undefined) : undefined,
        });
      }),
    );
  }
  const events = took().map((asset) => {
    const { data } = read.get(asset) as { data: unknown };
    if (data === undefined) return { asset, event: "failed" };
    assets.replace(asset, data);
    return { asset, event: "loaded" };
  });
  residency.beginFrame(events);
}

const bytesSchema = schema.object({
  used: schema.integer(),
  capacity: schema.integer(),
  budget: schema.optional(schema.integer()),
});
const streamSchema = schema.object({
  used: schema.integer(),
  capacity: schema.integer(),
  largestFree: schema.integer(),
});

const residencyMethod = defineMethod({
  id: "render.residency",
  summary:
    "What the asset residency holds on the GPU. Each asset Texture Page Group's pages and bytes in use and made, its Residency Budget, and an atlas's hole area in pixels. The Geometry Pool's bytes and budget, and per stream (vertices a Deformer may rewrite, static vertices, Clusters, Cluster vertex slots, Cluster triangle words) how many are in use and made and the largest free run a Mesh fits in without growing, and the exclusive regions of deformed instances: how many, their vertices and bytes. Each Mesh, Texture and Material whose load took effect: resident, with a reason when only in part, downgraded a Size Tier, refused for want of room, or a placeholder; only those of `ref` if given. The Assets themselves stay ready whatever the placement.",
  effect: "read",
  params: schema.object({ ref: schema.optional(schema.string()) }),
  result: schema.object({
    groups: schema.array(
      schema.object({
        key: schema.string(),
        layers: schema.object({ used: schema.integer(), capacity: schema.integer() }),
        bytes: bytesSchema,
        holeArea: schema.optional(schema.integer()),
      }),
    ),
    geometry: schema.object({
      bytes: bytesSchema,
      streams: schema.object({
        vertices: streamSchema,
        staticVertices: streamSchema,
        clusters: streamSchema,
        slots: streamSchema,
        triangleWords: streamSchema,
        deformWords: streamSchema,
        pages: streamSchema,
      }),
      regions: schema.object({
        count: schema.integer(),
        vertices: schema.integer(),
        bytes: schema.integer(),
      }),
    }),
    streaming: schema.optional(
      schema.object({
        pages: schema.object({
          total: schema.integer(),
          resident: schema.integer(),
          pinned: schema.integer(),
          loading: schema.integer(),
          requested: schema.integer(),
        }),
        bytes: schema.object({
          resident: schema.integer(),
          budget: schema.optional(schema.integer()),
        }),
        counters: schema.object({
          loads: schema.integer(),
          evictions: schema.integer(),
          hits: schema.integer(),
        }),
      }),
    ),
    assets: schema.array(
      schema.object({
        ref: schema.string(),
        placement: schema.enum("resident", "downgraded", "refused", "placeholder"),
        group: schema.optional(schema.string()),
        layer: schema.optional(schema.integer()),
        size: schema.optional(schema.integer()),
        from: schema.optional(schema.integer()),
        reason: schema.optional(schema.string()),
      }),
    ),
  }),
  handle({ ref }, app) {
    liveRenderer(app);
    const report = app.world.resource(AssetResidency)?.report?.();
    if (!report) {
      throw new IcicleError(
        "icicle.bad_state",
        "The asset residency does not report what it holds.",
        {
          hint: "The Plugin replacing icicle.assetResidency gives its residency a report(), as createAssetResidency's has.",
        },
      );
    }
    if (ref === undefined) return report;
    const assets = app.world.resource(AssetsResource) as AssetStore;
    // A reference that is not even valid is just one no Asset has.
    let canonical = ref;
    try {
      canonical = assets.canonical(ref);
    } catch {}
    const placed = report.assets.filter((a) => a.ref === canonical);
    if (placed.length === 0) {
      const known = report.assets.map((a) => a.ref);
      throw unknownName("loaded Mesh, Texture or Material", ref, known, "ref", {
        hint: "render.residency without ref lists every Mesh, Texture and Material whose load took effect.",
      });
    }
    return { ...report, assets: placed };
  },
});

/**
 * `budgets`: the Residency Budget in bytes of each Texture Page Group, by its key like
 * `wrap/rgba8unorm-srgb/2048`, and of the Geometry Pool, `geometry`; none by default.
 */
export type AssetResidencyConfig = { readonly budgets: Readonly<Record<string, number>> };

/** A Residency Budget in a Plugin's config. */
export const budgetSchema: Schema<number> = schema.raw(
  { type: "integer", minimum: 0 },
  (v, path) =>
    Number.isSafeInteger(v) && (v as number) >= 0
      ? undefined
      : { path, message: "must be a whole number of bytes >= 0" },
);

/** Fails the App build unless the config of Plugin `name` is as `shape` says. */
export function checkConfig(name: string, shape: Schema<unknown>, config: unknown): void {
  const problem = shape.check(config, "");
  if (!problem) return;
  throw new AppBuildError([
    {
      code: "plugin/config-invalid",
      kind: "plugin",
      id: name,
      plugins: [name],
      message: `Config of Plugin "${name}" is invalid: ${problem.path} ${problem.message}.`,
    },
  ]);
}

const configSchema = schema.object({
  budgets: schema.object(
    Object.fromEntries(
      [...defaultTexturePageGroups.map(texturePageGroupKey), "geometry"].map((key) => [
        key,
        schema.optional(budgetSchema),
      ]),
    ),
  ),
});

/**
 * The AssetResidency Resource every Render Path draws from, made at start by the entry
 * `icicle.assetResidency`, and the Extract System `icicle.assetResidency` that applies each Step's
 * Asset loads and releases to it, logging a warning for each Asset released while something refers
 * to it; Systems that read it order themselves after that one.
 */
export const AssetResidencyPlugin: Plugin<AssetResidencyConfig> =
  definePlugin<AssetResidencyConfig>({
    name: "icicle.assetResidency",
    requires: [RenderPlugin, RenderAssetsPlugin],
    defaults: { budgets: {} },
    register(config) {
      checkConfig("icicle.assetResidency", configSchema, config);
      return [
        AssetResidency,
        AssetResidencyKind.define({
          id: "icicle.assetResidency",
          create: ({ session, world }) => {
            const { pages, textures } = world.resource(Renderer) as Renderer;
            const assets = world.resource(AssetsResource) as AssetStore;
            return createAssetResidency({
              session,
              assets,
              pages,
              textures,
              budgets: config.budgets,
              onStreamingWorkReady: () => world.resource(RedrawRequest)?.request(),
            });
          },
        }),
        residencyMethod,
        applyAssets,
        afterRenderAssets,
      ];
    },
    async start({ world, registry }) {
      const renderer = world.resource(Renderer);
      if (!renderer) return;
      // The Plugin added it, so it is there, perhaps replaced.
      const [{ value }] = registry
        .entries(AssetResidencyKind)
        .filter((e) => e.id === "icicle.assetResidency") as [Entry<AssetResidencyFactory>];
      const assets = world.resource(AssetsResource) as AssetStore;
      await renderer.onSession(async ({ session }) => {
        world.resource(AssetResidency)?.dispose?.();
        const residency = value.create({ session, world });
        await restore(assets, residency);
        world.insertResource(AssetResidency, residency);
      });
    },
    dispose({ world }) {
      world.resource(AssetResidency)?.dispose?.();
    },
  });
