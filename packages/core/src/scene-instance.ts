import { AssetEvent, type AssetKind, AssetsResource, asset } from "./asset.ts";
import { type Component, component, type Entity, type Field, u32 } from "./component.ts";
import { Hierarchy } from "./hierarchy.ts";
import { loadScene, type Scene } from "./scene.ts";
import { logger, readMessages, type System, system, world } from "./system.ts";
import type { WorldData } from "./world.ts";

/** The Asset Kind `icicle.scene`: Scene JSON. */
export const SceneAssetKind: AssetKind<Scene> = {
  id: "icicle.scene",
  decode: (bytes) => JSON.parse(new TextDecoder().decode(bytes)) as Scene,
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

/** The Scene a Scene Instance's subtree was spawned from. */
export const SpawnedScene: Component<{ readonly scene: Field<number> }> = component(
  "icicle.SpawnedScene",
  1,
  { scene: u32 },
  { derived: true },
);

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
    const { children } = data.resource(Hierarchy) as Hierarchy;
    for (const e of instances) {
      const { scene } = data.get(e, SceneInstance) as { scene: number };
      const spawned = data.get(e, SpawnedScene)?.scene ?? 0;
      const ready = scene !== 0 && assets?.info(scene).state === "ready";
      if ((spawned === scene && !renewed.has(scene)) || (scene !== 0 && !ready)) continue;
      for (const child of [...children(e)]) data.despawn(child);
      data.insert(e, SpawnedScene, { scene });
      if (!ready) continue;
      try {
        loadScene(data, assets?.get(scene) as Scene, "additive", e);
      } catch (error) {
        log.error(`Scene Instance ${e} cannot spawn ${assets?.info(scene).ref}: ${error}`);
      }
    }
  },
);
