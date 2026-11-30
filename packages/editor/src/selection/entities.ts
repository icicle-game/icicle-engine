import type { Optional } from "@icicle-engine/core";
import type { ProtocolCache } from "../cache.ts";

/** What the Selection and the Hierarchy need to know of each Entity of the edited App. */
export interface EntityIndex {
  sceneIdOf(entity: number): Optional<string>;
  entityOf(sceneId: string): Optional<number>;
  /**
   * The Entity a pick of `entity` selects: the outermost Scene Instance whose subtree it is in,
   * since that subtree is derived and an edit of it is lost; else `entity` itself.
   */
  promoted(entity: number): number;
  /** The Entities of `entity`'s subtree when it is a Scene Instance, which its outline covers. */
  derived(entity: number): readonly number[];
  /** The Scene Ids of the Entities a pick can select, in Hierarchy order. */
  readonly selectable: readonly string[];
  /** Every Entity in Hierarchy order. */
  readonly order: readonly number[];
  parentOf(entity: number): Optional<number>;
  /** Its children in sibling order. */
  childrenOf(entity: number): readonly number[];
  /** The registered names of its Components, sorted. */
  componentsOf(entity: number): readonly string[];
}

interface Row {
  readonly entity: number;
  readonly sceneId?: Optional<string>;
  readonly components: { readonly "icicle.ChildOf"?: Optional<{ readonly parent: number }> };
  readonly names?: Optional<readonly string[]>;
}

const PAGE = 1000;

type Call = (method: string, params: Record<string, unknown>) => Promise<unknown>;

/** Every Entity's Scene Id, parent and Component names, read a page at a time. */
async function readRows(call: Call): Promise<Map<number, Row>> {
  const rows = new Map<number, Row>();
  let cursor: Optional<string>;
  do {
    const page = (await call("world.query", {
      with: [],
      select: ["icicle.ChildOf"],
      names: true,
      limit: PAGE,
      ...(cursor !== undefined && { cursor }),
    })) as { entities: Row[]; next?: Optional<string> };
    for (const row of page.entities) rows.set(row.entity, row);
    cursor = page.next;
  } while (cursor !== undefined);
  return rows;
}

/** Reads the rows of `entities` again into `rows`, dropping those that are gone. */
async function rereadRows(
  call: Call,
  rows: Map<number, Row>,
  entities: ReadonlySet<number>,
): Promise<void> {
  await Promise.all(
    [...entities].map(async (entity) => {
      const read = (await call("world.get_components", { entity }).catch(
        () => undefined,
      )) as Optional<{ sceneId?: Optional<string>; components: Record<string, unknown> }>;
      if (!read) {
        rows.delete(entity);
        return;
      }
      const parent = read.components["icicle.ChildOf"] as Optional<{ parent: number }>;
      rows.set(entity, {
        entity,
        ...(read.sceneId !== undefined && { sceneId: read.sceneId }),
        components: parent ? { "icicle.ChildOf": parent } : {},
        names: Object.keys(read.components).sort(),
      });
    }),
  );
}

/** Reads every Entity's Scene Id, parent and Component names, a page at a time. */
export async function readEntityIndex(call: Call): Promise<EntityIndex> {
  const [rows, order] = await Promise.all([
    readRows(call),
    call("world.hierarchy", {}) as Promise<{ order: number[] }>,
  ]);
  return indexOf(rows, order.order);
}

function indexOf(rows: ReadonlyMap<number, Row>, order: readonly number[]): EntityIndex {
  const instances = new Set<number>();
  const parent = new Map<number, number>();
  const children = new Map<number, number[]>();
  const sceneIds = new Map<number, string>();
  const entities = new Map<string, number>();
  const names = new Map<number, readonly string[]>();
  for (const { entity, sceneId, components, names: has = [] } of rows.values()) {
    names.set(entity, has);
    if (has.includes("icicle.SceneInstance")) instances.add(entity);
    const up = components["icicle.ChildOf"]?.parent;
    if (up !== undefined) parent.set(entity, up);
    if (sceneId !== undefined) {
      sceneIds.set(entity, sceneId);
      entities.set(sceneId, entity);
    }
  }
  // Hierarchy order lists each Entity's children in sibling order.
  for (const e of order) {
    const up = parent.get(e);
    if (up === undefined) continue;
    const list = children.get(up);
    if (list) list.push(e);
    else children.set(up, [e]);
  }
  const promoted = (entity: number): number => {
    let root = entity;
    for (let a = parent.get(entity); a !== undefined; a = parent.get(a)) {
      if (instances.has(a)) root = a;
    }
    return root;
  };
  const below = (entity: number): number[] =>
    (children.get(entity) ?? []).flatMap((c) => [c, ...below(c)]);
  return {
    sceneIdOf: (entity) => sceneIds.get(entity),
    entityOf: (sceneId) => {
      const id = /^#\d+$/.test(sceneId) ? Number(sceneId.slice(1)) : undefined;
      return id === undefined ? entities.get(sceneId) : names.has(id) ? id : undefined;
    },
    promoted,
    derived: (entity) => (instances.has(entity) ? below(entity) : []),
    selectable: order.flatMap((e) => {
      const id = sceneIds.get(e);
      return id !== undefined && promoted(e) === e ? [id] : [];
    }),
    order,
    parentOf: (entity) => parent.get(entity),
    childrenOf: (entity) => children.get(entity) ?? [],
    componentsOf: (entity) => names.get(entity) ?? [],
  };
}

/** What the index reader follows of an App: its Protocol Cache, or one that took its place. */
type Followed = Pick<ProtocolCache, "structure" | "touchedSince">;

/**
 * Reads an App's Entity index again once its structure changed, and keeps the last one read.
 * After the first read only the Entities `source` says changed are read again, unless it no
 * longer knows which or another cache took its place.
 */
export function entityIndexReader(
  call: Call,
  source: () => Followed,
  changed: () => void,
): { index(): Promise<EntityIndex>; readonly last: Optional<EntityIndex> } {
  let read: Optional<{
    readonly from: Followed;
    readonly structure: number;
    readonly index: Promise<EntityIndex>;
  }>;
  /** The rows the last read left, as of `structure` of `from`. */
  let rows: Optional<{
    readonly from: Followed;
    readonly structure: number;
    readonly map: Map<number, Row>;
  }>;
  let last: Optional<EntityIndex>;
  async function reread(from: Followed, structure: number): Promise<EntityIndex> {
    const kept = rows?.from === from ? rows : undefined;
    const touched = kept && from.touchedSince(kept.structure);
    const [map, order] = await Promise.all([
      kept && touched ? rereadRows(call, kept.map, touched).then(() => kept.map) : readRows(call),
      call("world.hierarchy", {}) as Promise<{ order: number[] }>,
    ]);
    rows = { from, structure, map };
    return indexOf(map, order.order);
  }
  return {
    index() {
      const from = source();
      if (read?.from !== from || read.structure !== from.structure) {
        // One read at a time, so each starts from the rows the one before it left.
        const before = read?.index.catch(() => undefined);
        const structure = from.structure;
        const index = (async () => {
          await before;
          return reread(from, structure);
        })();
        read = { from, structure, index };
        void index.then(
          (i) => {
            last = i;
            changed();
          },
          () => {
            rows = undefined;
          },
        );
      }
      return read.index;
    },
    get last() {
      return last;
    },
  };
}
