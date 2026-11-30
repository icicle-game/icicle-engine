import {
  AppBuildError,
  AssetEvent,
  type AssetHandle,
  type AssetStore,
  AssetsResource,
  assetReferences,
  closest,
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
  world,
} from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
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
import { RenderAssetsPlugin } from "./asset-kinds.ts";
import type { MeshExtractTarget, ResolvedMesh } from "./mesh-renderer.ts";
import {
  liveRenderer,
  Renderer,
  type RenderFeatureContext,
  RenderPlugin,
} from "./render-plugin.ts";

export type { AssetPlacement, GeometryStreamingStats, ResidencyReport };

/** A Mesh as it is resident in the Geometry Pool, and each Section's default Material. */
export interface ResidentMesh {
  readonly mesh: GeometryMesh;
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
  readonly geometry: GeometryPool;
  /** On-demand Virtual Geometry page streamer; present on the engine's asset residency. */
  readonly streamer?: Optional<GeometryStreamer>;
  /** Resident Mesh SDF pool; present on the engine's asset residency. */
  readonly meshSdf?: Optional<MeshSdfPool>;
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
   * Makes resident the Assets that took effect this Step, in request order; a released one gives
   * back what it held. One with no room within the device's limits and the Residency Budgets is
   * resident a Size Tier down or not at all, writing a `warn` to `log`; the Asset stays as it is.
   */
  apply(
    events: readonly { readonly asset: AssetHandle; readonly event: string }[],
    log?: Logger,
  ): void;
  /** Runs synchronous Extract-stage streaming maintenance (retire + LRU evict + mount ready pages). */
  tick?(): void;
  /** Runs immediately after a frame's GPU commands are submitted to start non-blocking feedback readback. */
  afterRender?(): void;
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

class Residency implements AssetResidency {
  readonly geometry: GeometryPool;
  readonly streamer: GeometryStreamer;
  readonly meshSdf: MeshSdfPool;
  readonly #options: AssetResidencyOptions;
  readonly #textures = new Map<AssetHandle, TextureTableEntry>();
  readonly #meshes = new Map<AssetHandle, ResidentMesh>();
  /** Resident Materials, texture params by their canonical reference. */
  readonly #materials = new Map<AssetHandle, Material>();
  /** Each Material Table's slots by Material. */
  readonly #tables = new Map<MaterialTable, Map<AssetHandle, number>>();
  readonly #placements = new Map<AssetHandle, AssetPlacement>();

  constructor(options: AssetResidencyOptions) {
    this.#options = options;
    this.geometry = new GeometryPool(options.session, { budget: options.budgets?.geometry });
    this.streamer = new GeometryStreamer({
      session: options.session,
      geometry: this.geometry,
      readChunk: (handle, chunkId) => options.assets.readChunk(handle, chunkId),
      onWorkReady: options.onStreamingWorkReady,
    });
    this.meshSdf = new MeshSdfPool(options.session);
    if (options.budgets) options.pages.budgets = options.budgets;
    options.pages.onRepack = (moves) => {
      options.textures.move(moves);
      for (const [asset, entry] of this.#textures) {
        const to = moves.get(entry);
        if (!to) continue;
        this.#textures.set(asset, to);
        options.assets.replace(asset, to);
      }
    };
  }

  mesh(mesh: AssetHandle): Optional<ResidentMesh> {
    return this.#meshes.get(mesh);
  }

  textureHandle(texture: AssetHandle): number {
    const { assets, textures } = this.#options;
    return texture === 0 ? 0 : textures.handleOf(assets.info(texture).ref);
  }

  tick(): void {
    this.streamer.tick();
  }

  afterRender(): void {
    this.streamer.onSubmitted();
  }

  dispose(): void {
    this.streamer.dispose();
  }

  report(): ResidencyReport {
    const groups = [...this.#options.pages.stats()];
    // Where a Texture is comes from its entry, which a repack moves.
    const assets = [...this.#placements].map(([asset, { ref, placement, ...why }]) => {
      const entry = this.#textures.get(asset);
      if (!entry) return { ref, placement, ...why };
      const group = (groups[entry.group] as TexturePageGroupStats).key;
      return { ref, placement, group, layer: entry.layer, ...why };
    });
    assets.sort((a, b) => (a.ref < b.ref ? -1 : 1));
    const streaming = this.streamer.stats();
    return {
      groups,
      geometry: this.geometry.stats(),
      ...(streaming.pages.total > 0 && { streaming }),
      assets,
    };
  }

  addMaterialTable(table: MaterialTable): (material: AssetHandle) => Optional<number> {
    const slots = new Map<AssetHandle, number>();
    this.#tables.set(table, slots);
    for (const [asset, material] of this.#materials) this.#write(table, slots, asset, material);
    return (material) => slots.get(material);
  }

  apply(
    events: readonly { readonly asset: AssetHandle; readonly event: string }[],
    log?: Logger,
  ): void {
    const { assets, pages, textures } = this.#options;
    // Prepare batch MeshData (computing deform streams once) so GeometryPool grows at most once up front.
    const prepared = new Map<AssetHandle, MeshData>();
    for (const { asset, event } of events) {
      if (event === "released" || event === "failed") continue;
      if (!assets.info(asset).ref.startsWith("icicle.mesh:")) continue;
      const baked = assets.get(asset) as Optional<BakedMesh>;
      if (!baked?.positions || prepared.has(asset)) continue;
      const deform = deformData(baked);
      prepared.set(asset, deform ? { ...baked, deform } : baked);
    }
    this.geometry.batch(
      () => {
        for (const { asset, event } of events) {
          const { ref } = assets.info(asset);
          // A released Asset gives its GPU storage back and, like one that failed, is drawn as not loaded.
          const released = event === "released";
          const failed = released || event === "failed";
          const data = assets.get(asset);
          switch (ref.slice(0, ref.indexOf(":"))) {
            case "icicle.texture": {
              const old = this.#textures.get(asset);
              if (old) pages.remove(old);
              this.#textures.delete(asset);
              if (failed) {
                textures.place(ref, released ? pages.white : pages.magenta);
                this.#placements.set(asset, { ref, placement: "placeholder" });
                break;
              }
              const baked = data as BakedTexture;
              let placed = baked;
              let entry: Optional<TextureTableEntry>;
              let reason = "";
              // A whole-page Texture that does not fit drops its first mip level, one Size Tier down, until it fits.
              for (;;) {
                try {
                  entry = pages.add(placed);
                  break;
                } catch (error) {
                  if (!(error instanceof RangeError)) throw error;
                  reason ||= error.message;
                  if (placed.usage !== "wrap" || placed.levels.length < 2) break;
                  const [width, height] = [placed.width >> 1, placed.height >> 1];
                  placed = { ...placed, width, height, levels: placed.levels.slice(1) };
                }
              }
              if (!entry) {
                // The Asset stays ready; only the GPU has no room for it.
                textures.place(ref, pages.magenta);
                log?.warn(`${ref} is not resident: ${reason}`, { ref, reason });
                this.#placements.set(asset, { ref, placement: "refused", reason });
                break;
              }
              if (placed !== baked) {
                const [size, from] = [placed.width, baked.width];
                log?.warn(
                  `${ref} is resident at ${size}×${size} instead of ${from}×${from}: ${reason}`,
                  { ref, size, from, reason },
                );
                this.#placements.set(asset, { ref, placement: "downgraded", size, from, reason });
              } else this.#placements.set(asset, { ref, placement: "resident" });
              textures.place(ref, entry);
              this.#textures.set(asset, entry);
              assets.replace(asset, entry);
              break;
            }
            case "icicle.mesh": {
              const old = this.#meshes.get(asset);
              if (old) {
                this.streamer.unregisterMesh(asset);
                this.geometry.release(old.mesh);
                for (const sdfId of old.sdfIds ?? []) this.meshSdf.release(sdfId);
              }
              this.#meshes.delete(asset);
              if (failed) {
                this.#placements.set(asset, { ref, placement: "placeholder" });
                break;
              }
              const baked = data as BakedMesh;
              let mesh: GeometryMesh;
              try {
                mesh = this.geometry.add(prepared.get(asset) ?? baked);
              } catch (error) {
                if (!(error instanceof RangeError)) throw error;
                // The Asset stays ready; only the GPU has no room for it, so its Entities draw nothing.
                const reason = error.message;
                log?.warn(`${ref} is not resident: ${reason}`, { ref, reason });
                this.#placements.set(asset, { ref, placement: "refused", reason });
                break;
              }
              if (mesh.streaming) this.streamer.registerMesh(asset, mesh);
              const sdfIds = baked.sections.map((_, i) => {
                try {
                  return this.meshSdf.add(baked.sdfs?.[i] ?? null, mesh.aabb);
                } catch {
                  return 0;
                }
              });
              this.#placements.set(asset, { ref, placement: "resident" });
              // Already requested by the Mesh's decode, so these only look the Handles up.
              const defaults = baked.sections.map((s) => assets.load(s.material));
              this.#meshes.set(asset, { mesh, materials: defaults, sdfIds });
              assets.replace(asset, mesh);
              break;
            }
            case "icicle.material": {
              let resident: Optional<Material>;
              this.#placements.set(asset, {
                ref,
                placement: failed ? "placeholder" : "resident",
              });
              if (failed) this.#materials.delete(asset);
              else {
                // Texture params refer to Textures by their canonical reference, as they are placed.
                const material = data as Material;
                let params = material.params;
                let changed = false;
                for (const [name, value] of Object.entries(material.params)) {
                  if (typeof value === "string" && value.startsWith("icicle.texture:")) {
                    const canonical = assets.canonical(value);
                    if (canonical !== value) {
                      if (!changed) {
                        params = { ...material.params };
                        changed = true;
                      }
                      (params as Record<string, unknown>)[name] = canonical;
                    }
                  }
                }
                resident = changed ? { ...material, params } : material;
                this.#materials.set(asset, resident);
              }
              for (const [table, slots] of this.#tables) this.#write(table, slots, asset, resident);
              break;
            }
          }
        }
      },
      prepared.size > 1 ? { reserve: prepared.values() } : undefined,
    );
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
      residency?.apply(events, log);
    }
    residency?.tick?.();
  },
});

const afterRenderAssets = defineSystem({
  id: "icicle.assetResidency.afterRender",
  on: Render,
  after: ["icicle.render.frame"],
  params: { world: world() },
  run({ world }) {
    world.resource(AssetResidency)?.afterRender?.();
  },
});

const residentKinds = ["icicle.mesh:", "icicle.texture:", "icicle.material:"];

/**
 * Makes `residency` hold every Asset that took effect, as on a new GPU device, reading each from its
 * source again since uploads dropped the data.
 */
async function restore(assets: AssetStore, residency: AssetResidency): Promise<void> {
  const took = () =>
    assets
      .entries()
      .flatMap(({ handle, ref }) =>
        residentKinds.some((k) => ref.startsWith(k)) &&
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
  residency.apply(events);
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
    "What the asset residency holds on the GPU. Each asset Texture Page Group's pages and bytes in use and made, its Residency Budget, and an atlas's hole area in pixels. The Geometry Pool's bytes and budget, and per stream (vertices a Deformer may rewrite, static vertices, Clusters, Cluster vertex slots, Cluster triangle words) how many are in use and made and the largest free run a Mesh fits in without growing, and the exclusive regions of deformed instances: how many, their vertices and bytes. Each Mesh, Texture and Material whose load took effect: resident, downgraded a Size Tier, refused for want of room, or a placeholder; only those of `ref` if given. The Assets themselves stay ready whatever the placement.",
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
      throw new IcicleError(
        "icicle.unknown_name",
        `No Mesh, Texture or Material "${ref}" took effect.`,
        {
          path: "ref",
          candidates: closest(
            ref,
            report.assets.map((a) => a.ref),
          ),
          hint: "render.residency without ref lists every Mesh, Texture and Material whose load took effect.",
        },
      );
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
