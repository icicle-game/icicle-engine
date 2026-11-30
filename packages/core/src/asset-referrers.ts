import type { AssetHandle } from "./asset.ts";
import type { AnyComponent, Entity, Field } from "./component.ts";
import { type AnyResource, ResourceKind } from "./resource.ts";
import { SceneId } from "./scene-id.ts";
import { assetsOf, mapLeaves } from "./value-codec.ts";
import type { World, WorldData } from "./world.ts";

/** What holds an Asset Handle: an Entity's field, a Resource's field, or another Asset's data. */
export type AssetReferrer =
  | {
      readonly entity: Entity;
      readonly sceneId?: string;
      readonly component: string;
      readonly field: string;
    }
  | { readonly resource: string; readonly field: string }
  | { readonly asset: string };

const holdsAsset = (f: Field<unknown>): boolean =>
  f.of ? holdsAsset(f.of) : f.asset !== undefined;
const byId = (a: { id: string }, b: { id: string }): number => (a.id < b.id ? -1 : 1);

/** Each field of `x` holding Asset Handles, with the Handles its value holds. */
function* held(x: AnyComponent | AnyResource, value: unknown) {
  if (x.object) return;
  for (const [field, f] of Object.entries(x.fields)) {
    if (!holdsAsset(f)) continue;
    const handles = new Set<AssetHandle>();
    mapLeaves(f, (value as Record<string, unknown>)[field], (_, h) =>
      handles.add(h as AssetHandle),
    );
    handles.delete(0);
    yield { field, handles };
  }
}

/**
 * The referrers of every Asset something refers to, read from the whole World in one pass. Each
 * Asset's list: Entities ascending, each by Component id, then Resources by id, then the ready
 * Assets whose data loaded it, by reference.
 */
export function assetReferences(world: World): Map<AssetHandle, AssetReferrer[]> {
  const w = world as WorldData;
  const references = new Map<AssetHandle, AssetReferrer[]>();
  const found = (h: AssetHandle, referrer: AssetReferrer) => {
    const list = references.get(h);
    if (list) list.push(referrer);
    else references.set(h, [referrer]);
  };
  const holds = (c: AnyComponent) => !c.object && Object.values(c.fields).some(holdsAsset);
  const entities = w.archetypes
    .filter((a) => a.components.some(holds))
    .flatMap((a) => a.chunks.flatMap((c) => [...c.entities.subarray(0, c.length)]))
    .sort((a, b) => a - b);
  for (const e of entities) {
    const [archetype] = w.locate(e);
    const sceneId = archetype.has(SceneId) ? (w.get(e, SceneId) as string) : undefined;
    for (const c of archetype.components.filter(holds).sort(byId)) {
      for (const { field, handles } of held(c, w.get(e, c as never))) {
        const referrer = {
          entity: e,
          ...(sceneId !== undefined && { sceneId }),
          component: c.id,
          field,
        };
        for (const h of handles) found(h, referrer);
      }
    }
  }
  const resources = w.registry.entries(ResourceKind).map((r) => r.value);
  for (const r of resources.sort(byId)) {
    for (const { field, handles } of held(r, r.object ? undefined : w.resource(r))) {
      for (const h of handles) found(h, { resource: r.id, field });
    }
  }
  const assets = assetsOf(w);
  const byRef = [...assets.entries()].sort((a, b) => (a.ref < b.ref ? -1 : 1));
  for (const { ref, handle } of byRef) {
    for (const h of assets.dependsOn(handle)) found(h, { asset: ref });
  }
  return references;
}

/** What refers to the Asset, as `assetReferences` lists it. Each call reads the whole World. */
export const assetReferrers = (world: World, handle: AssetHandle): AssetReferrer[] =>
  assetReferences(world).get(handle) ?? [];

/** The references of the ready Assets nothing refers to, of `kind` if given, sorted. */
export function unreferencedAssets(world: World, kind?: string): string[] {
  const referred = assetReferences(world);
  const assets = assetsOf(world as WorldData);
  return assets
    .entries()
    .filter(({ handle }) => !referred.has(handle) && assets.info(handle).state === "ready")
    .map(({ ref }) => ref)
    .filter((ref) => kind === undefined || ref.startsWith(`${kind}:`))
    .sort();
}

/**
 * Releases the Asset and, with it, each dependency its data loaded, transitively, that nothing but
 * Assets of this release refers to. Returns the references of the releases it queued: the Asset's
 * first, then the rest by reference.
 */
export function cascadeRelease(world: World, ref: string): string[] {
  const assets = assetsOf(world as WorldData);
  const root = assets.lookup(ref);
  if (root === undefined) return [];
  const references = assetReferences(world);
  const chain = new Set([root]);
  const inChain = (r: AssetReferrer) => "asset" in r && chain.has(assets.lookup(r.asset) ?? 0);
  // A dependency joins once its last referrer in the chain is visited, so it suffices to check then.
  for (const parent of chain) {
    for (const h of assets.dependsOn(parent)) {
      if (!chain.has(h) && references.get(h)?.every(inChain)) chain.add(h);
    }
  }
  const rest = [...chain].slice(1).map((handle) => ({ handle, ...assets.info(handle) }));
  rest.sort((a, b) => (a.ref < b.ref ? -1 : 1));
  const queued: string[] = [];
  for (const { ref, handle, generation } of [{ handle: root, ...assets.info(root) }, ...rest]) {
    assets.release(ref);
    if (assets.info(handle).generation !== generation) queued.push(ref);
  }
  return queued;
}
