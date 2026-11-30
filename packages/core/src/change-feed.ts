import type { Optional } from "@icicle-engine/types";
import type { AnyComponent, Entity } from "./component.ts";
import { createFeed } from "./feed.ts";
import type { Changes } from "./protocol-client.ts";
import { invalidParams } from "./protocol-error.ts";
import { SceneId } from "./scene-id.ts";
import type { StructuralChange, World, WorldData } from "./world.ts";

/** The World's changes by cursor: structural ones as recorded, value ones by Chunk change ticks. */
export interface ChangeFeed {
  /** Where the next read continues: past every change so far. */
  cursor(): string;
  /** Changes since `since`, only of `components` when given; `path` is where `since` sits, for errors. */
  read(since: string, components: Optional<readonly AnyComponent[]>, path: string): Changes;
}

// shortcut: keeps only the newest 20k structural changes; a reader that falls further behind must read the World again.
const CAPACITY = 20_000;
const feeds = new WeakMap<World, ChangeFeed>();

/** The World's Change Feed; it records from the first call on, so Worlds nobody reads pay nothing. */
export function changeFeed(world: World): ChangeFeed {
  let feed = feeds.get(world);
  if (!feed) {
    feed = createChangeFeed(world as WorldData);
    feeds.set(world, feed);
  }
  return feed;
}

interface Record {
  readonly kind: StructuralChange;
  readonly entity: Entity;
  readonly components: readonly AnyComponent[];
  readonly sceneId?: string;
}

function createChangeFeed(w: WorldData): ChangeFeed {
  const feed = createFeed<Record>(CAPACITY);
  w.observe = (kind, entity, components) => {
    // A spawn or despawn names the Scene Id, so a reader pairs an Entity spawned again with the one gone.
    const sceneId =
      (kind === "spawn" || kind === "despawn") && components.includes(SceneId)
        ? (w.get(entity, SceneId) as string)
        : undefined;
    feed.push({
      kind,
      entity,
      components: [...components],
      ...(sceneId !== undefined && { sceneId }),
    });
  };
  return {
    // A sequence number of structural changes and the World's change tick.
    cursor: () => `${feed.end}.${w.tick}`,
    read(since, components, path) {
      const [, seq = "", tick = ""] = /^(\d+)\.(\d+)$/.exec(since) ?? [];
      const from = Number(seq);
      if (!seq || from > feed.end) {
        throw invalidParams(path, "is not a cursor of this App's Change Feed", {
          hint: "Call world.changes without since to get a cursor.",
        });
      }
      if (from < feed.start) {
        throw invalidParams(path, "is older than the changes kept", {
          hint: "Read the World again, then follow it from a new cursor.",
        });
      }
      const wanted = (c: AnyComponent) => !components || components.includes(c);
      const structural = feed.read(from).records.flatMap((r) => {
        const ids = r.components.filter(wanted).map((c) => c.id);
        // Unfiltered, an Entity spawned or despawned without Components still shows.
        return ids.length > 0 || !components
          ? [
              {
                kind: r.kind,
                entity: r.entity,
                ...(r.sceneId !== undefined && { sceneId: r.sceneId }),
                components: ids,
              },
            ]
          : [];
      });
      const changed = [];
      for (const archetype of w.archetypes) {
        for (const chunk of archetype.chunks) {
          // Ticks wrap, so newer means a positive signed distance.
          const ids = archetype.components
            .filter(
              (c, slot) => wanted(c) && (((chunk.ticks[slot] as number) - Number(tick)) | 0) > 0,
            )
            .map((c) => c.id);
          if (ids.length === 0) continue;
          for (let row = 0; row < chunk.length; row++) {
            changed.push({ entity: chunk.entities[row] as Entity, components: ids });
          }
        }
      }
      return { cursor: this.cursor(), structural, changed };
    },
  };
}
