import {
  AssetEvent,
  added,
  array,
  asset,
  type Chunk,
  type Component,
  defineComponent,
  defineObjectResource,
  definePlugin,
  defineSystem,
  defineTag,
  Extract,
  type Field,
  GlobalTransform,
  logger,
  MorphWeights,
  type ObjectResource,
  type Optional,
  PerfCounterKind,
  type Plugin,
  query,
  read,
  readMessages,
  removed,
  SkinnedMesh,
  type Tag,
  Transform,
  VrmPlugin,
  type World,
  world,
} from "@icicle-engine/core";
import type { GpuSession } from "@icicle-engine/gpu";
import type { Deformer } from "../deform/deformer.ts";
import type { OutlineReach } from "../materials/shading-model.ts";
import type { GeometryMesh } from "../pools/geometry-pool.ts";
import type { InstancePool } from "../pools/instance-pool.ts";
import { RenderAssetsPlugin } from "./asset-kinds.ts";
import { RenderViews, RenderViewsPlugin } from "./views.ts";
import { drawn, InheritedVisibility, RenderHidden, VisibilityPlugin } from "./visibility.ts";

/** Draws a Mesh at the Entity's GlobalTransform; `material` 0 draws each Section with its default Material. */
export const MeshRenderer: Component<{
  readonly mesh: Field<number>;
  readonly material: Field<number>;
}> = defineComponent(
  "icicle.MeshRenderer",
  { mesh: asset("icicle.mesh"), material: asset("icicle.material") },
  { track: true, requires: [Transform, InheritedVisibility] },
);

/** How many Materials one Entity's MaterialOverrides can swap. */
const MAX_OVERRIDES = 8;

/**
 * Draws the Sections of a MeshRenderer's Entity that would draw with Material `from[i]` with
 * `to[i]` instead, while `to[i]` is resident; 0 swaps nothing.
 */
export const MaterialOverrides: Component<{
  readonly from: Field<number[]>;
  readonly to: Field<number[]>;
}> = defineComponent(
  "icicle.MaterialOverrides",
  {
    from: array(asset("icicle.material"), MAX_OVERRIDES),
    to: array(asset("icicle.material"), MAX_OVERRIDES),
  },
  { track: true },
);

/**
 * Gives a MeshRenderer's Entity an exclusive region that Deformers write its posed vertices into,
 * as SkinnedMesh and MorphWeights do.
 */
export const Deformed: Tag = defineTag("icicle.Deformed", { track: true });

/** A MeshRenderer's Mesh as it is resident on the GPU, and each Section's Material Table slot. */
export interface ResolvedMesh {
  readonly mesh: GeometryMesh;
  readonly materials: readonly number[];
  /** Per-Section descriptor indices in `MeshSdfPool`; 0 or absent when none. */
  readonly sdfIds?: Optional<readonly number[]>;
}

/** Where Extract puts MeshRenderers: the Instance Pool it fills and uploads, and how Asset Handles resolve. */
export interface MeshExtractTarget {
  readonly session: GpuSession;
  readonly instances: InstancePool;
  /**
   * Undefined while the Mesh or a Material is not resident; such an Entity gets no slots. A Material
   * in `overrides.from` draws as the one at its index in `overrides.to` while that one is resident.
   */
  resolve(
    mesh: number,
    material: number,
    overrides?: { readonly from: readonly number[]; readonly to: readonly number[] },
  ): Optional<ResolvedMesh>;
  /** Where deformed Entities get their exclusive regions; without it they draw undeformed. */
  readonly deformer?: Pick<Deformer, "place" | "free">;
  /** How far the Hull Outline of the Material in Material Table slot `material` reaches past its Mesh; undefined, or left out, when unknown. */
  outlineReach?(material: number): Optional<OutlineReach>;
}

export const MeshExtract: ObjectResource<MeshExtractTarget> =
  defineObjectResource<MeshExtractTarget>("icicle.MeshExtract", { state: false });

const terms = [read(GlobalTransform), read(MeshRenderer), read(InheritedVisibility)] as const;

/** Targets Extract has placed every MeshRenderer in, and the Render Hiding version it placed them under. */
const placed = new WeakMap<MeshExtractTarget, Optional<number>>();

/** The Entities each target's Instance Pool had no room for, and why. */
const refused = new WeakMap<MeshExtractTarget, Map<number, string>>();

// Gaining or losing one moves the row to another Chunk, which the `changed` Queries below place again.
const deforming = [Deformed, SkinnedMesh, MorphWeights];
const instanceDeformed = 1;

/**
 * Writes one Entity's records, first taking a slot per Section if its slot count does not match;
 * a deformed one draws from its exclusive region. One not `shown` gets no slots and no region, nor
 * does one the Instance Pool has no room for, which goes into `full`.
 */
function place(
  target: MeshExtractTarget,
  entities: World,
  entity: number,
  world: ArrayLike<number>,
  mesh: number,
  material: number,
  shown: boolean,
  full: Map<number, string>,
  checkOverrides = true,
  checkDeforming = true,
): void {
  const { instances, deformer } = target;
  const resolved = shown
    ? target.resolve(
        mesh,
        material,
        checkOverrides ? entities.get(entity, MaterialOverrides) : undefined,
      )
    : undefined;
  const count = resolved?.mesh.sections.length ?? 0;
  if (full.size > 0) full.delete(entity);
  if (instances.slotsOf(entity)?.count !== count) {
    instances.free(entity);
    try {
      if (count > 0) instances.allocate(entity, count);
    } catch (error) {
      if (!(error instanceof RangeError)) throw error;
      full.set(entity, error.message);
    }
  }
  const first = instances.slotsOf(entity)?.first;
  const deformed = checkDeforming && deforming.some((c) => entities.get(entity, c) !== undefined);
  const region =
    resolved && first !== undefined && deformed
      ? deformer?.place(entity, resolved.mesh)
      : undefined;
  if (region === undefined) deformer?.free(entity);
  if (!resolved || first === undefined) return;
  const { vertexBase, staticVertexBase, bounds } = resolved.mesh;
  resolved.mesh.sections.forEach((section, i) => {
    instances.write(first + i, {
      world,
      bounds,
      firstCluster: section.firstCluster,
      clusterCount: section.clusterCount,
      leafClusterCount: section.leafClusterCount,
      material: resolved.materials[i] ?? 0,
      flags: region === undefined ? 0 : instanceDeformed,
      deformVertexBase: region ?? vertexBase,
      staticVertexBase,
      instanceData: 0,
      sdfId: resolved.sdfIds?.[i] ?? 0,
      pageBase: region === undefined ? resolved.mesh.pageBase : undefined,
    });
  });
}

const extractMeshRenderers = defineSystem({
  id: "icicle.meshRenderer.extract",
  on: Extract,
  params: {
    world: world(),
    log: logger(),
    loaded: readMessages(AssetEvent),
    added: readMessages(added(MeshRenderer)),
    removed: readMessages(removed(MeshRenderer)),
    tagged: readMessages(added(Deformed)),
    untagged: readMessages(removed(Deformed)),
    overridden: readMessages(added(MaterialOverrides)),
    restored: readMessages(removed(MaterialOverrides)),
    all: query(terms),
    moved: query(terms, { changed: [GlobalTransform] }),
    edited: query(terms, { changed: [MeshRenderer] }),
    swapped: query(terms, { changed: [MaterialOverrides] }),
    toggled: query(terms, { changed: [InheritedVisibility] }),
  },
  run({
    world,
    log,
    loaded,
    added,
    removed,
    tagged,
    untagged,
    overridden,
    restored,
    all,
    moved,
    edited,
    swapped,
    toggled,
  }) {
    // No GPU, nothing resident: MeshRenderers stay unplaced.
    const target = world.resource(MeshExtract);
    if (!target) return;
    const hidden = world.resource(RenderHidden);
    // Assets that took effect may resolve differently, a new target is empty, and a change of Render Hiding may
    // touch any Entity, so every Entity is placed again.
    const reload =
      [...loaded].length > 0 || !placed.has(target) || placed.get(target) !== hidden?.version;
    placed.set(target, hidden?.version);
    const full = refused.get(target) ?? new Map<number, string>();
    refused.set(target, full);
    const warned = new Set(full.keys());
    // Removals first, so an Entity that lost and regained its MeshRenderer gets fresh slots.
    for (const { entity } of removed) {
      target.instances.free(entity);
      target.deformer?.free(entity);
      full.delete(entity);
    }
    const placeEntity = (entity: number): void => {
      const row = all.get(entity);
      if (!row) return;
      const [g, m, v] = row;
      place(target, world, entity, g.matrix, m.mesh, m.material, drawn(v, hidden, entity), full);
    };
    // Room may have come free since; the first that still has none ends the tries.
    for (const entity of warned) {
      placeEntity(entity);
      if (full.has(entity)) break;
    }
    for (const { entity } of [...added, ...tagged, ...untagged, ...overridden, ...restored]) {
      placeEntity(entity);
    }
    const done = new Set<Chunk>();
    const placeChunk = (chunk: Chunk, from: number, to: number): void => {
      if (done.has(chunk) || to <= from) return;
      done.add(chunk);
      const g = chunk.column(GlobalTransform);
      const m = chunk.column(MeshRenderer);
      const v = chunk.column(InheritedVisibility);
      if (!g || !m || !v) return;
      const e0 = chunk.entities[from] as number;
      const checkOverrides = chunk.column(MaterialOverrides) !== undefined;
      const checkDeforming = deforming.some((c) => world.get(e0, c) !== undefined);
      const gAt = g.at.matrix as number;
      const mMeshAt = m.at.mesh as number;
      const mMatAt = m.at.material as number;
      const vAt = v.at.state as number;
      for (let row = from; row < to; row++) {
        const at = row * g.stride + gAt;
        const mesh = m.u32[row * m.stride + mMeshAt] as number;
        const material = m.u32[row * m.stride + mMatAt] as number;
        const state = InheritedVisibility.fields.state.read(v, row * v.stride + vAt);
        const entity = chunk.entities[row] as number;
        place(
          target,
          world,
          entity,
          g.f32.subarray(at, at + 12),
          mesh,
          material,
          drawn({ state }, hidden, entity),
          full,
          checkOverrides,
          checkDeforming,
        );
      }
    };
    if (reload) {
      all.forEachChunk(placeChunk);
    } else {
      edited.forEachChunk(placeChunk);
      swapped.forEachChunk(placeChunk);
      toggled.forEachChunk(placeChunk);
    }
    // Chunks where only GlobalTransform changed copy world matrices directly into existing slots.
    moved.forEachChunk((chunk, from, to) => {
      if (done.has(chunk)) return;
      done.add(chunk);
      const g = chunk.column(GlobalTransform);
      if (!g) return;
      const gf = g.f32;
      const gStride = g.stride;
      const gAt = g.at.matrix as number;
      const entities = chunk.entities;
      const { instances } = target;
      for (let row = from; row < to; row++) {
        const slots = instances.slotsOf(entities[row] as number);
        if (slots !== undefined) {
          instances.writeWorld(slots.first, slots.count, gf, row * gStride + gAt);
        }
      }
    });
    const entities = [...full.keys()].filter((entity) => !warned.has(entity));
    if (entities.length > 0) {
      const reason = full.get(entities[0] as number) as string;
      const who =
        entities.length === 1 ? "1 MeshRenderer is" : `${entities.length} MeshRenderers are`;
      log.warn(`${who} not drawn: ${reason}`, { entities: entities.slice(0, 16), reason });
    }
    const views = world.resource(RenderViews);
    if (!views || (views.enabled && !views.redraws(world))) target.instances.advancePrevWorlds();
    target.instances.upload(target.session);
  },
});

/** MeshRenderer and the Extract System that keeps the Instance Pool in step with it. */
export const MeshRendererPlugin: Plugin = definePlugin({
  name: "icicle.meshRenderer",
  // VRM brings Animation, so imported VRM models' Expressions and Look At work on the 3D path.
  requires: [VrmPlugin, RenderAssetsPlugin, RenderViewsPlugin, VisibilityPlugin],
  register: [
    MeshRenderer,
    Deformed,
    MaterialOverrides,
    MeshExtract,
    PerfCounterKind.define({
      id: "icicle.render.instances",
      // Before GPU culling: every drawn MeshRenderer whose Mesh and Materials are resident.
      read: (app) => app.world.resource(MeshExtract)?.instances.entities ?? 0,
    }),
    extractMeshRenderers,
  ],
});
