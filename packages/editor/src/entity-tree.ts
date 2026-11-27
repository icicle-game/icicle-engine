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

/**
 * One Entity of the tree: its Scene Id, parent and Visibility mode, if it has them, and its
 * Components' names, sorted.
 */
export interface TreeEntity extends EntityInfo {
  readonly parent?: number;
  readonly visibility?: "inherited" | "hidden";
  readonly components: readonly string[];
}

/** The last segment of the Scene Id, or `#<entity>` without one. */
export function entityName({ entity, sceneId }: EntityInfo): string {
  return sceneId?.slice(sceneId.lastIndexOf("/") + 1) ?? `#${entity}`;
}

/** How calls name the Entity: by Scene Id where it has one, which lasts through rebuilds. */
export const entityRef = ({ entity, sceneId }: EntityInfo): EntityRef => sceneId ?? entity;

/** `e`, then each ancestor the tree has, nearest first; a cycle in the parents ends it. */
export function* selfAndAncestors(
  e: TreeEntity,
  entities: ReadonlyMap<number, TreeEntity>,
): Generator<TreeEntity> {
  const seen = new Set<number>();
  for (let at: Optional<TreeEntity> = e; at && !seen.has(at.entity); ) {
    seen.add(at.entity);
    yield at;
    at = at.parent === undefined ? undefined : entities.get(at.parent);
  }
}

/**
 * The Entities of `selection` none of whose ancestors is in it, in its order: what acts on whole
 * subtrees acts on these alone.
 */
export function topmost(
  selection: readonly EntityInfo[],
  entities: ReadonlyMap<number, TreeEntity>,
): EntityInfo[] {
  const chosen = new Set(selection.map((e) => e.entity));
  return selection.filter((e) => {
    const at = entities.get(e.entity);
    if (!at) return true;
    for (const up of selfAndAncestors(at, entities))
      if (up !== at && chosen.has(up.entity)) return false;
    return true;
  });
}

/** Whether the Game hides `e`: its Visibility, or an ancestor's, is hidden. */
export function runtimeHidden(e: TreeEntity, entities: ReadonlyMap<number, TreeEntity>): boolean {
  for (const at of selfAndAncestors(e, entities)) if (at.visibility === "hidden") return true;
  return false;
}

export interface EntityTree {
  /** Every Entity of the World by number. */
  readonly entities: () => ReadonlyMap<number, TreeEntity>;
  /** Each Entity's place in the Hierarchy order: roots in root order, each followed by its subtree. */
  readonly order: () => ReadonlyMap<number, number>;
  /** Reads the whole World. */
  load(): Promise<void>;
  /** Brings the tree up to date with one read of the Change Feed. */
  apply(changes: Changes): Promise<void>;
  /**
   * `<name>-<n>`, with the lowest n no Entity of the tree has and none handed out before has, so
   * spawns quicker than the Change Feed get Scene Ids of their own.
   */
  freshSceneId(name: string): string;
}

/** The Components a tree node shows. */
const shown = (components: readonly string[]) =>
  components.includes("icicle.ChildOf") ||
  components.includes("icicle.SceneId") ||
  components.includes("icicle.Visibility");

const node = (
  { entity, sceneId, components }: EntityInfo & { components: ComponentValues },
  names: readonly string[],
): TreeEntity => {
  const parent = (components["icicle.ChildOf"] as Optional<{ parent: number }>)?.parent;
  const visibility = (
    components["icicle.Visibility"] as Optional<{ mode: TreeEntity["visibility"] }>
  )?.mode;
  return {
    entity,
    ...(sceneId !== undefined && { sceneId }),
    ...(parent !== undefined && { parent }),
    ...(visibility !== undefined && { visibility }),
    components: names,
  };
};

/** Sorted by code point, as `world.query` sorts its names. */
const sorted = (names: Iterable<string>) => [...names].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));

/**
 * The Entities of the World `client` inspects, kept in sync by the Change Feed reads it is given;
 * with `visibility`, for an App that has the Visibility Component, their Visibility modes too.
 */
export function entityTree(
  client: InspectionClient,
  { visibility = false }: { visibility?: boolean } = {},
): EntityTree {
  // Reading a Component the App does not have fails.
  const select = visibility ? ["icicle.ChildOf", "icicle.Visibility"] : ["icicle.ChildOf"];
  const entities = state<ReadonlyMap<number, TreeEntity>>(new Map());
  const edit = (change: (next: Map<number, TreeEntity>) => void) => {
    const next = new Map(entities.get());
    change(next);
    entities.set(next);
  };

  async function refresh(entity: number): Promise<void> {
    try {
      const read = await client.call("world.get_components", { entity, components: select });
      // A despawn may have come in while the read was on its way.
      const was = entities.get().get(entity);
      if (was) edit((next) => next.set(entity, node(read, was.components)));
    } catch (e) {
      if (!(e instanceof IcicleError && e.kind === "icicle.no_entity")) throw e;
    }
  }

  const order = state<ReadonlyMap<number, number>>(new Map());
  let orderReads = 0;
  const readOrder = async () => {
    const read = ++orderReads;
    const { order: list } = await client.call("world.hierarchy", {});
    // A read sent later may have landed first.
    if (read === orderReads) order.set(new Map(list.map((e, i) => [e, i])));
  };

  const handedOut = new Set<string>();

  return {
    entities: entities.get,
    order: order.get,
    freshSceneId(name) {
      const taken = new Set([...entities.get().values()].flatMap((e) => e.sceneId ?? []));
      let n = 1;
      while (taken.has(`${name}-${n}`) || handedOut.has(`${name}-${n}`)) n++;
      handedOut.add(`${name}-${n}`);
      return `${name}-${n}`;
    },
    async load() {
      const found = new Map<number, TreeEntity>();
      let cursor: Optional<string>;
      do {
        const page = await client.call("world.query", { with: [], select, cursor, names: true });
        for (const e of page.entities) found.set(e.entity, node(e, e.names ?? []));
        cursor = page.next;
      } while (cursor !== undefined);
      entities.set(found);
      await readOrder();
    },
    async apply({ structural, changed }) {
      const stale = new Set<number>();
      const moved =
        structural.some(
          (s) =>
            s.kind === "spawn" ||
            s.kind === "despawn" ||
            s.kind === "reorder" ||
            s.components.includes("icicle.ChildOf"),
        ) || changed.some((c) => c.components.includes("icicle.ChildOf"));
      // Component names follow the structural changes alone, which hold every one only while the
      // Editor's subscription to the Change Feed filters no Component out.
      edit((next) => {
        for (const { kind, entity, components } of structural) {
          if (kind === "despawn") {
            next.delete(entity);
            stale.delete(entity);
            continue;
          }
          if (kind === "spawn") {
            next.set(entity, { entity, components: sorted(components) });
            stale.add(entity);
            continue;
          }
          if (kind === "reorder") continue;
          const was = next.get(entity);
          if (was) {
            const names = new Set(was.components);
            for (const name of components) {
              if (kind === "insert") names.add(name);
              else names.delete(name);
            }
            next.set(entity, { ...was, components: sorted(names) });
          }
          if (shown(components)) stale.add(entity);
        }
      });
      for (const { entity, components } of changed) if (shown(components)) stale.add(entity);
      await Promise.all([...[...stale].map(refresh), moved && readOrder()]);
    },
  };
}
