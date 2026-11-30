import type { Nullable, Optional } from "@icicle-engine/types";
import {
  AssetEvent,
  type AssetHandle,
  type AssetStore,
  AssetsResource,
  applyAssetLoads,
  asset,
  type DefinedAssetKind,
  defineAssetKind,
  parseAsset,
} from "./asset.ts";
import {
  ComponentKind,
  type ComponentOf,
  defineComponent,
  type Entity,
  type Field,
  type JsonObject,
  u32,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { IcicleError, type SceneInstanceState, sceneSuffix } from "./protocol-client.ts";
import { invalidParams } from "./protocol-error.ts";
import { loadScene, type Scene, sceneText } from "./scene.ts";
import { First } from "./schedule.ts";
import { defineSystem, logger, type PlacedSystem, readMessages, world } from "./system.ts";
import { isObject } from "./value-codec.ts";
import type { World, WorldData } from "./world.ts";

export type { SceneInstanceState } from "./protocol-client.ts";

const inlineAssets = new WeakMap<JsonObject, AssetHandle>();

/** The dependency prepared for an inline Asset value of a decoded Scene Asset. */
export const sceneInlineAsset = (json: JsonObject): Optional<AssetHandle> => inlineAssets.get(json);

/**
 * The Asset Kind `icicle.scene`: a Scene, as TOML, or JSON as an Importer makes it. It loads the Assets its Entities'
 * fields refer to, so they are ready with it.
 */
export const SceneAssetKind: DefinedAssetKind<Scene> = defineAssetKind<Scene>({
  id: "icicle.scene",
  extensions: [sceneSuffix],
  look: { label: "Scene", icon: "scene", hue: "scene" },
  author: (json, registry) =>
    new TextEncoder().encode(sceneText(json as unknown as Scene, registry)),
  decode(bytes, ctx) {
    const scene = parseAsset(sceneSuffix, ctx.path, bytes) as unknown as Scene;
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
});

export interface SceneInstance {
  scene: number;
}

/**
 * Spawns a Scene's Entities as the Entity's subtree once the Scene has loaded. The subtree is
 * derived: saved Scenes and the World Hash leave it out. Its Entities get the instance's Scene Id
 * and `/` before their own, or no Scene Id when the instance has none.
 */
export const SceneInstance: ComponentOf<SceneInstance> = defineComponent(
  "icicle.SceneInstance",
  { scene: asset("icicle.scene") },
  { sceneInstance: true },
);

export interface SpawnedScene {
  scene: number;
  spawn: number;
}

/**
 * The Scene a Scene Instance's subtree was spawned from, and which spawn in the World made it,
 * counting from 1; `spawn` is 0 when the instance has no Scene or spawning it failed.
 */
export const SpawnedScene: ComponentOf<SpawnedScene> = defineComponent(
  "icicle.SpawnedScene",
  { scene: u32, spawn: u32 },
  {
    version: 2,
    derived: true,
    migrate: { 1: (old: { scene: number }) => ({ scene: old.scene, spawn: 0 }) },
  },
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
export const spawnSceneInstances: PlacedSystem = defineSystem({
  id: "icicle.spawnSceneInstances",
  on: First,
  after: [applyAssetLoads],
  params: { w: world(), log: logger(), events: readMessages(AssetEvent) },
  run({ w, log, events }) {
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
});

/** The state of the Scene Instance `e`, or null when it is not one. */
function ownInstanceState(world: World, e: Entity): Nullable<SceneInstanceState> {
  const scene = world.get(e, SceneInstance)?.scene;
  if (scene === undefined) return null;
  const unavailable = (reason: string) => ({ entity: e, state: "unavailable" as const, reason });
  if (scene === 0) return unavailable(`Scene Instance ${e} has no Scene.`);
  const spawned = world.get(e, SpawnedScene);
  // A failed reload or a Release keeps the subtree spawned from the Scene.
  if (spawned?.scene === scene && spawned.spawn !== 0) return { entity: e, state: "ready" };
  const { ref, state, pending, error } = (world.resource(AssetsResource) as AssetStore).info(scene);
  if (state === "failed" && !pending) return unavailable(`Scene ${ref} failed: ${error}`);
  if (state === "released" && !pending) return unavailable(`Scene ${ref} is released.`);
  if (spawned?.scene === scene && !pending) {
    return unavailable(`Spawning Scene ${ref} failed; the log says why.`);
  }
  return { entity: e, state: "loading" };
}

/** The state of Scene Instance `root` and any nested Scene Instances under it, or null when `root` is not one. */
export function instanceState(world: World, root: Entity): Nullable<SceneInstanceState> {
  let state = ownInstanceState(world, root);
  if (state?.state !== "ready") return state;
  const pending: Entity[] = [...world.children(root)].reverse();
  for (let child = pending.pop(); child !== undefined; child = pending.pop()) {
    const nested = ownInstanceState(world, child);
    if (nested?.state === "unavailable") return { ...nested, entity: root };
    if (nested?.state === "loading") state = { entity: root, state: "loading" };
    const children = world.children(child);
    for (let i = children.length - 1; i >= 0; i--) pending.push(children[i] as Entity);
  }
  return state;
}

/** Throws unless `root` is a Scene Instance that has spawned its Scene (and any nested Scene Instances). */
export function readyInstance(world: World, root: Entity): void {
  const instance = instanceState(world, root);
  if (!instance) {
    throw invalidParams("entity", `is Entity ${root}, which is not a Scene Instance`);
  }
  if (instance.state !== "ready") {
    throw new IcicleError(
      "icicle.bad_state",
      instance.reason ?? `Scene Instance ${root} has not spawned its Scene.`,
      { path: "entity", hint: "Step the App until its Scene is ready, then call again." },
    );
  }
}
