import type { Optional } from "@icicle-engine/types";
import { AssetEvent, type AssetHandle, type AssetKind, AssetsResource, asset } from "./asset.ts";
import {
  type Component,
  ComponentKind,
  component,
  type Entity,
  type Field,
  type JsonObject,
  u32,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { isObject, loadScene, type Scene, sceneText } from "./scene.ts";
import { logger, readMessages, type System, system, world } from "./system.ts";
import { parseDocument } from "./toml.ts";
import type { WorldData } from "./world.ts";

const inlineAssets = new WeakMap<JsonObject, AssetHandle>();

/** The dependency prepared for an inline Asset value of a decoded Scene Asset. */
export const sceneInlineAsset = (json: JsonObject): Optional<AssetHandle> => inlineAssets.get(json);

/**
 * The Asset Kind `icicle.scene`: a Scene, as TOML or JSON text. It loads the Assets its Entities'
 * fields refer to, so they are ready with it.
 */
export const SceneAssetKind: AssetKind<Scene> = {
  id: "icicle.scene",
  extensions: [".iscene"],
  author: (json, registry) =>
    new TextEncoder().encode(sceneText(json as unknown as Scene, registry)),
  decode(bytes, ctx) {
    const scene = parseDocument(new TextDecoder().decode(bytes)) as unknown as Scene;
    const components = new Map(ctx.registry.entries(ComponentKind).map((e) => [e.id, e.value]));
    const load = (f: Field<unknown>, v: unknown): void => {
      if (f.of) {
        if (Array.isArray(v)) for (const item of v) load(f.of, item);
      } else if (f.asset !== undefined) {
        // Spawning the Scene reports a reference that is not valid.
        try {
          if (typeof v === "string" && v.startsWith(`${f.asset}:`)) ctx.load(v);
          else if (isObject(v) && ctx.loadInline) {
            const json = v as JsonObject;
            inlineAssets.set(json, ctx.loadInline(f.asset, json));
          }
        } catch {}
      }
    };
    for (const { components: values } of Array.isArray(scene?.entities) ? scene.entities : []) {
      for (const [id, value] of Object.entries(isObject(values) ? values : {})) {
        const c = components.get(id);
        if (!c || c.object || !isObject(value)) continue;
        for (const [name, f] of Object.entries(c.fields)) load(f, value[name]);
      }
    }
    return scene;
  },
};

/**
 * Spawns a Scene's Entities as the Entity's subtree once the Scene has loaded. The subtree is
 * derived: saved Scenes and the World Hash leave it out. Its Entities get the instance's Scene Id
 * and `/` before their own, or no Scene Id when the instance has none.
 */
export const SceneInstance: Component<{ readonly scene: Field<number> }> = component(
  "icicle.SceneInstance",
  1,
  { scene: asset("icicle.scene") },
  { sceneInstance: true },
);

/**
 * The Scene a Scene Instance's subtree was spawned from, and which spawn in the World made it,
 * counting from 1; `spawn` is 0 when the instance has no Scene or spawning it failed.
 */
export const SpawnedScene: Component<{
  readonly scene: Field<number>;
  readonly spawn: Field<number>;
}> = component(
  "icicle.SpawnedScene",
  2,
  { scene: u32, spawn: u32 },
  { derived: true, migrate: { 1: (old: { scene: number }) => ({ scene: old.scene, spawn: 0 }) } },
);

/** Each World's count of the subtrees it spawned. */
const spawns = new WeakMap<WorldData, number>();

/** Whether an ancestor of `e` is a Scene Instance of `scene`, which spawning would nest without end. */
const insideSame = (w: WorldData, e: Entity, scene: number): boolean => {
  for (let a = w.get(e, ChildOf)?.parent; a !== undefined; a = w.get(a, ChildOf)?.parent) {
    if (w.get(a, SceneInstance)?.scene === scene) return true;
  }
  return false;
};

/**
 * Spawns each Scene Instance's subtree once its Scene is ready, and again when it refers to another
 * Scene or its Scene's data takes effect anew. A failed reload or a Release keeps the subtree.
 */
export const spawnSceneInstances: System = system(
  "icicle.spawnSceneInstances",
  { w: world(), log: logger(), events: readMessages(AssetEvent) },
  ({ w, log, events }) => {
    const data = w as WorldData;
    const assets = data.resource(AssetsResource);
    const renewed = new Set<number>();
    for (const e of events)
      if (e.event === "loaded" || e.event === "reloaded") renewed.add(e.asset);
    const instances: Entity[] = [];
    for (const archetype of data.archetypes) {
      if (!archetype.has(SceneInstance)) continue;
      for (const chunk of archetype.chunks)
        instances.push(...chunk.entities.subarray(0, chunk.length));
    }
    const { children } = data;
    for (const e of instances) {
      if (!data.alive(e)) continue;
      const { scene } = data.get(e, SceneInstance) as { scene: number };
      const spawned = data.get(e, SpawnedScene)?.scene ?? 0;
      const ready = scene !== 0 && assets?.info(scene).state === "ready";
      if ((spawned === scene && !renewed.has(scene)) || (scene !== 0 && !ready)) continue;
      for (const child of [...children(e)]) data.despawn(child);
      const spawn = ready ? (spawns.get(data) ?? 0) + 1 : 0;
      data.insert(e, SpawnedScene, { scene, spawn });
      if (!ready) continue;
      if (insideSame(data, e, scene)) {
        data.insert(e, SpawnedScene, { scene, spawn: 0 });
        log.error(
          `Scene Instance ${e} cannot spawn ${assets?.info(scene).ref}: it is inside an instance of the same Scene.`,
        );
        continue;
      }
      spawns.set(data, spawn);
      try {
        loadScene(data, assets?.get(scene) as Scene, "additive", e);
      } catch (error) {
        data.insert(e, SpawnedScene, { scene, spawn: 0 });
        log.error(`Scene Instance ${e} cannot spawn ${assets?.info(scene).ref}: ${error}`);
      }
    }
  },
);
