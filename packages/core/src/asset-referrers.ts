import type { AssetHandle } from "./asset.ts";
import type { AnyComponent, Entity, Field } from "./component.ts";
import { type AnyResource, ResourceKind } from "./resource.ts";
import { assetsOf, mapLeaves, SceneId } from "./scene.ts";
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
 * Calls `found` for every Handle each referrer holds: Entities ascending, each by Component id,
 * then Resources by id, then the ready Assets whose data loaded it by reference.
 */
function scan(w: WorldData, found: (handle: AssetHandle, referrer: AssetReferrer) => void): void {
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
  const byRef = assets.refs().map((ref, i) => [ref, i + 1] as const);
  for (const [ref, handle] of byRef.sort(([a], [b]) => (a < b ? -1 : 1))) {
    for (const h of assets.dependsOn(handle)) found(h, { asset: ref });
  }
}

/** What refers to the Asset: Entities ascending, then Resources, then Assets. Each call reads the whole World. */
export function assetReferrers(world: World, handle: AssetHandle): AssetReferrer[] {
  const referrers: AssetReferrer[] = [];
  scan(world as WorldData, (h, referrer) => h === handle && referrers.push(referrer));
  return referrers;
}

/** The references of the ready Assets nothing refers to, of `kind` if given, sorted. */
export function unreferencedAssets(world: World, kind?: string): string[] {
  const w = world as WorldData;
  const referred = new Set<AssetHandle>();
  scan(w, (h) => referred.add(h));
  const assets = assetsOf(w);
  return assets
    .refs()
    .filter((_, i) => !referred.has(i + 1) && assets.info(i + 1).state === "ready")
    .filter((ref) => kind === undefined || ref.startsWith(`${kind}:`))
    .sort();
}
