import type { Optional } from "@icicle-engine/types";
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

/** Writes a Component value into the preview's subtree, logging each field item it changes. */
export type PreviewWrite = (entity: Entity, component: Component, value: object) => void;

/** One layer of a pose preview. */
export interface PreviewLayer {
  /** Writes this layer's values through `write`, after the layers before it. */
  apply(world: World, write: PreviewWrite): void;
  /** Undoes what the layer keeps outside the log. */
  end?(world: World): void;
}

/** The pose layer: an Animation Clip sampled at a time. */
export interface PoseLayer extends PreviewLayer {
  readonly clip: string;
  readonly time: number;
  readonly duration: number;
}

/** The Expression layer: the input weight of each VRM Expression, by index. */
export interface ExpressionLayer extends PreviewLayer {
  readonly weights: readonly number[];
}

/** A pose preview: its target, its layers, and the items they wrote, in order. */
export interface Preview {
  readonly entity: Entity;
  /** The `spawn` of the subtree it posed. */
  readonly spawn: number;
  readonly pose?: Optional<PoseLayer>;
  readonly expressions?: Optional<ExpressionLayer>;
  readonly targets: readonly Entity[];
  readonly written: readonly Written[];
}

/** Each World's pose preview. */
export const previews: WeakMap<World, Preview> = new WeakMap();

/** Puts back each item that still holds what was written, latest first, so an item written twice gets its first value. */
function putBack(world: World, written: readonly Written[]): void {
  type Value = Optional<Record<string, unknown[]>>;
  const values = new Map<string, [Entity, Component, Value]>();
  for (const w of [...written].reverse()) {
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
}

/** Ends the World's pose preview, both layers. */
export function restore(world: World): void {
  const preview = previews.get(world);
  if (!preview) return;
  putBack(world, preview.written);
  preview.pose?.end?.(world);
  preview.expressions?.end?.(world);
  previews.delete(world);
}

/**
 * Makes `pose` and `expressions` the preview of `entity`: puts back what the World's preview
 * wrote, ends any previous layer that is replaced or dropped, then applies the pose layer and the
 * Expression layer in that order. With neither, there is no preview.
 */
export function repose(
  world: World,
  entity: Entity,
  pose: Optional<PoseLayer>,
  expressions: Optional<ExpressionLayer>,
): void {
  const old = previews.get(world);
  if (old) {
    putBack(world, old.written);
    if (old.pose !== pose) old.pose?.end?.(world);
    if (old.expressions !== expressions) old.expressions?.end?.(world);
    previews.delete(world);
  }
  if (!pose && !expressions) return;
  const written: Written[] = [];
  const targets = new Set<Entity>();
  const write: PreviewWrite = (e, component, value) => {
    targets.add(e);
    const was = world.get(e, component) as Record<string, unknown[]>;
    world.insert(e, component, value as never);
    const stored = world.get(e, component) as Record<string, unknown[]>;
    for (const [field, items] of Object.entries(stored)) {
      items.forEach((after, index) => {
        const before = was[field]?.[index];
        if (after !== before) written.push({ entity: e, component, field, index, before, after });
      });
    }
  };
  pose?.apply(world, write);
  expressions?.apply(world, write);
  previews.set(world, {
    entity,
    spawn: world.get(entity, SpawnedScene)?.spawn as number,
    pose,
    expressions,
    targets: [...targets],
    written,
  });
}

/** The World's preview of `entity` while it is live; any other preview ends first. */
export function previewOf(world: World, entity: Entity): Optional<Preview> {
  const preview = previews.get(world);
  if (preview?.entity === entity && livePreview(world, preview)) return preview;
  restore(world);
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
