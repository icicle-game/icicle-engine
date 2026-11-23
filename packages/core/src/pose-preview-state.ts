import type { Component, Entity } from "./component.ts";
import { SceneInstance, SpawnedScene } from "./scene-instance.ts";
import type { World } from "./world.ts";

/** One field item a pose preview wrote: the value it had before, and the value written. */
export interface Written {
  readonly entity: Entity;
  readonly component: Component;
  readonly field: string;
  readonly index: number;
  readonly before: unknown;
  readonly after: unknown;
}

/** A pose preview: what it sampled, and the items it wrote. */
interface Preview {
  readonly entity: Entity;
  /** The `spawn` of the subtree it posed. */
  readonly spawn: number;
  readonly clip: string;
  readonly time: number;
  readonly duration: number;
  readonly targets: readonly Entity[];
  readonly written: readonly Written[];
}

/** Each World's pose preview. */
export const previews: WeakMap<World, Preview> = new WeakMap();

/** Ends the World's pose preview, putting back each item that still holds what it wrote. */
export function restore(world: World): void {
  type Value = Record<string, unknown[]> | undefined;
  const values = new Map<string, [Entity, Component, Value]>();
  for (const w of previews.get(world)?.written ?? []) {
    // A despawned Entity's number never comes back, so a respawned subtree is left alone.
    if (!world.alive(w.entity)) continue;
    const key = `${w.entity}:${w.component.id}`;
    if (!values.has(key)) {
      values.set(key, [w.entity, w.component, world.get(w.entity, w.component) as Value]);
    }
    const items = values.get(key)?.[2]?.[w.field];
    if (items && items[w.index] === w.after) items[w.index] = w.before;
  }
  for (const [e, c, value] of values.values()) if (value) world.insert(e, c, value);
  previews.delete(world);
}

export function livePreview(world: World, preview: Preview): boolean {
  return (
    world.alive(preview.entity) &&
    world.get(preview.entity, SceneInstance) !== undefined &&
    world.get(preview.entity, SpawnedScene)?.spawn === preview.spawn &&
    preview.targets.every((entity) => world.alive(entity))
  );
}

export function restoreInvalidPreview(world: World): void {
  const preview = previews.get(world);
  if (preview && !livePreview(world, preview)) restore(world);
}
