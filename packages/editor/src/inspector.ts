import {
  type Changes,
  type ComponentValues,
  type EntityInfo,
  type EntityRef,
  IcicleError,
  type InspectionClient,
  type Optional,
} from "@icicle-engine/core/protocol-client";
import { state } from "./state.ts";

export interface Inspector {
  /** The Selection in the order it was made; the last is the Active Entity. */
  readonly selection: () => readonly EntityInfo[];
  /** The Active Entity: the last of the Selection; what single-Entity actions (focus, Pose Preview) act on. */
  readonly selected: () => Optional<EntityInfo>;
  /** The Active Entity's Components, with their values. */
  readonly components: () => ComponentValues;
  /** Every selected Entity's Components, by Entity. */
  readonly values: () => ReadonlyMap<number, ComponentValues>;
  /** Replaces the Selection; the last one given becomes the Active Entity. */
  select(entities: Optional<EntityRef | readonly EntityRef[]>): Promise<void>;
  /** Rereads the selected Entities a read of the Change Feed touches. */
  apply(changes: Changes): Promise<void>;
}

/** An Entity as `world.get_components` reads it. */
type Read = EntityInfo & { components: ComponentValues };

/** Nothing, for an Entity that is no longer alive. */
const gone = (e: unknown): undefined => {
  if (e instanceof IcicleError && e.kind === "icicle.no_entity") return undefined;
  throw e;
};

const same = (a: Optional<EntityInfo>, b: Optional<EntityInfo>) =>
  a?.entity === b?.entity && a?.sceneId === b?.sceneId;

/** The selected Entities of the World `client` inspects, kept in sync by the Change Feed reads it is given. */
export function inspector(client: InspectionClient): Inspector {
  const selection = state<readonly EntityInfo[]>([]);
  const values = state<ReadonlyMap<number, ComponentValues>>(new Map());
  const components = state<ComponentValues>({});
  /** The last select asked for, by number, Entities and those it need not read; only its reads are shown. */
  let asked = 0;
  let wanted: readonly EntityRef[] = [];
  let kept: ReadonlyMap<EntityRef, Read> = new Map();
  let shown = 0;

  /** Selects `refs`, reading afresh all but the Entities `known` holds. */
  async function load(
    refs: readonly EntityRef[],
    known: ReadonlyMap<EntityRef, Read> = new Map(),
  ): Promise<void> {
    const mine = ++asked;
    wanted = refs;
    kept = known;
    const reads = await Promise.all(
      refs.map(
        (entity) =>
          known.get(entity) ?? client.call("world.get_components", { entity }).catch(gone),
      ),
    );
    if (mine !== asked) return;
    shown = mine;
    // An Entity given twice keeps its last place.
    const byEntity = new Map<number, Read>();
    for (const read of reads) {
      if (!read) continue;
      byEntity.delete(read.entity);
      byEntity.set(read.entity, read);
    }
    const was = selection.get();
    const next = [...byEntity.values()].map(
      ({ components: _, ...info }) => was.find((w) => same(w, info)) ?? info,
    );
    // A reread of the same Entities keeps the Selection, so what follows it is not sent again.
    if (next.length !== was.length || next.some((e, i) => e !== was[i])) selection.set(next);
    values.set(new Map([...byEntity].map(([entity, read]) => [entity, read.components])));
    components.set([...byEntity.values()].at(-1)?.components ?? {});
  }

  return {
    selection: selection.get,
    selected: () => selection.get().at(-1),
    components: components.get,
    values: values.get,
    select(entities) {
      if (entities === undefined) return load([]);
      return load(typeof entities === "object" ? entities : [entities]);
    },
    async apply({ structural, changed }) {
      const touched = new Set([...structural, ...changed].map((c) => c.entity));
      // The Selection is changing: read the Entities it changes to afresh instead.
      if (shown !== asked)
        return load(wanted, new Map([...kept].filter(([, read]) => !touched.has(read.entity))));
      const was = selection.get();
      if (was.length === 0) return;
      if (!was.some((e) => touched.has(e.entity))) return;
      const despawned = new Set(
        structural.filter((s) => s.kind === "despawn").map((s) => s.entity),
      );
      const known = new Map<EntityRef, Read>();
      const refs: EntityRef[] = [];
      for (const e of was) {
        if (despawned.has(e.entity)) {
          // The Selection follows its Scene Id to an Entity spawned again under it, as a Scene
          // Instance's subtree is on a reload.
          const again = structural.findLast((s) => s.kind === "spawn" && s.sceneId === e.sceneId);
          if (e.sceneId !== undefined && again) refs.push(again.entity);
          continue;
        }
        refs.push(e.entity);
        const read = values.get().get(e.entity);
        if (!touched.has(e.entity) && read) known.set(e.entity, { ...e, components: read });
      }
      return load(refs, known);
    },
  };
}
