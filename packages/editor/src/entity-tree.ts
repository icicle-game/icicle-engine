import {
  type Changes,
  type ComponentValues,
  type EntityInfo,
  type EntityRef,
  IcicleError,
  type InspectionClient,
} from "@icicle-engine/core/protocol-client";
import { state } from "./state.ts";

/** One Entity of the tree: its Scene Id and parent, if it has them. */
export interface TreeEntity extends EntityInfo {
  readonly parent?: number;
}

/** The last segment of the Scene Id, or `#<entity>` without one. */
export function entityName({ entity, sceneId }: EntityInfo): string {
  return sceneId?.slice(sceneId.lastIndexOf("/") + 1) ?? `#${entity}`;
}

/** How calls name the Entity: by Scene Id where it has one, which lasts through rebuilds. */
export const entityRef = ({ entity, sceneId }: EntityInfo): EntityRef => sceneId ?? entity;

export interface EntityTree {
  /** Every Entity of the World by number. */
  readonly entities: () => ReadonlyMap<number, TreeEntity>;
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

const select = ["icicle.ChildOf"];
/** The Components a tree node shows. */
const shown = (components: readonly string[]) =>
  components.includes("icicle.ChildOf") || components.includes("icicle.SceneId");

const node = ({ entity, sceneId, components }: EntityInfo & { components: ComponentValues }) => {
  const parent = (components["icicle.ChildOf"] as { parent: number } | undefined)?.parent;
  return {
    entity,
    ...(sceneId !== undefined && { sceneId }),
    ...(parent !== undefined && { parent }),
  };
};

/** The Entities of the World `client` inspects, kept in sync by the Change Feed reads it is given. */
export function entityTree(client: InspectionClient): EntityTree {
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
      if (entities.get().has(entity)) edit((next) => next.set(entity, node(read)));
    } catch (e) {
      if (!(e instanceof IcicleError && e.kind === "icicle.no_entity")) throw e;
    }
  }

  const handedOut = new Set<string>();

  return {
    entities: entities.get,
    freshSceneId(name) {
      const taken = new Set([...entities.get().values()].flatMap((e) => e.sceneId ?? []));
      let n = 1;
      while (taken.has(`${name}-${n}`) || handedOut.has(`${name}-${n}`)) n++;
      handedOut.add(`${name}-${n}`);
      return `${name}-${n}`;
    },
    async load() {
      const found = new Map<number, TreeEntity>();
      let cursor: string | undefined;
      do {
        const page = await client.call("world.query", { with: [], select, cursor });
        for (const e of page.entities) found.set(e.entity, node(e));
        cursor = page.next;
      } while (cursor !== undefined);
      entities.set(found);
    },
    async apply({ structural, changed }) {
      const stale = new Set<number>();
      edit((next) => {
        for (const { kind, entity, components } of structural) {
          if (kind === "despawn") {
            next.delete(entity);
            stale.delete(entity);
          } else if (kind === "spawn") {
            next.set(entity, { entity });
            stale.add(entity);
          } else if (shown(components)) stale.add(entity);
        }
      });
      for (const { entity, components } of changed) if (shown(components)) stale.add(entity);
      await Promise.all([...stale].map(refresh));
    },
  };
}
