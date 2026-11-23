import {
  AssetEvent,
  type AssetHandle,
  type AssetStore,
  AssetsResource,
  commands,
  definePlugin,
  type Entity,
  Expressions,
  evaluateExpressions,
  hierarchy,
  opt,
  type Plugin,
  POSE,
  PostUpdate,
  query,
  read,
  resMut,
  type System,
  system,
  type Vrm,
  type VrmExpression,
  VrmModel,
  writeMessages,
} from "@icicle-engine/core";
import type { Material } from "../materials/material.ts";
import { MaterialOverrides, MeshRenderer, MeshRendererPlugin } from "./mesh-renderer.ts";

/** The param each VRM Material color bind type sets, by the glTF and MToon names Material Mappers keep. */
const PARAMS = {
  color: "baseColorFactor",
  emissionColor: "emissiveFactor",
  shadeColor: "shadeColorFactor",
  matcapColor: "matcapFactor",
  rimColor: "parametricRimColorFactor",
  outlineColor: "outlineColorFactor",
} as const;

/** A Material param an Expression moves toward `target`. */
interface Move {
  readonly material: string;
  readonly name: string;
  readonly target: readonly number[];
}

/** The params an Expression's color and texture transform binds move. */
const movesOf = (e: VrmExpression): Move[] => [
  ...e.materialColorBinds.map((b) => ({
    material: b.material,
    name: PARAMS[b.type],
    target: b.targetValue,
  })),
  ...e.textureTransformBinds.flatMap((b) => [
    { material: b.material, name: "uvScale", target: b.scale },
    { material: b.material, name: "uvOffset", target: b.offset },
  ]),
];

type Bind = Move & { weight: number };

/** Each App's Material clones: per VRM root, the clone of each Material by the Material's Handle. */
const clonesOf = new WeakMap<AssetStore, Map<Entity, Map<AssetHandle, AssetHandle>>>();

/** `base` with each bound param moved toward its target: base + Σ (target − base) × weight. */
function blend(base: Material, binds: readonly Bind[]): Material {
  const params: Record<string, unknown> = { ...base.params };
  for (const { name, target, weight } of binds) {
    const from = base.params[name];
    // A Material without the value leaves the bind unused, as VRM 1.0 has it.
    if (!Array.isArray(from)) continue;
    params[name] = (params[name] as number[]).map(
      (v, i) => v + ((target[i] as number) - from[i]) * weight,
    );
  }
  return { ...base, params };
}

const vrmMaterials: System = system(
  "icicle.vrm.materials",
  {
    roots: query([read(VrmModel), read(Expressions)]),
    renderers: query([read(MeshRenderer), opt(MaterialOverrides)]),
    hierarchy: hierarchy(),
    assets: resMut(AssetsResource),
    events: writeMessages(AssetEvent),
    commands: commands(),
  },
  ({ roots, renderers, hierarchy, assets, events, commands }) => {
    const clones = clonesOf.get(assets) ?? new Map<Entity, Map<AssetHandle, AssetHandle>>();
    clonesOf.set(assets, clones);
    // A root despawned, or no longer a VRM, releases its clones.
    for (const [root, of] of clones) {
      if (roots.get(root)) continue;
      for (const clone of of.values()) assets.release(assets.info(clone).ref);
      clones.delete(root);
    }
    roots.forEach((model, expressions, root) => {
      const data = model.vrm === 0 ? undefined : (assets.get(model.vrm) as Vrm | undefined);
      if (!data) return;
      const weights = evaluateExpressions(data, expressions.weights);
      const binds = new Map<string, Bind[]>();
      data.expressions.forEach((e, i) => {
        const weight = weights[i] as number;
        if (weight === 0) return;
        for (const b of movesOf(e)) {
          binds.set(b.material, [...(binds.get(b.material) ?? []), { ...b, weight }]);
        }
      });
      const of = clones.get(root) ?? new Map<AssetHandle, AssetHandle>();
      for (const ref of new Set(
        data.expressions.flatMap((e) => movesOf(e).map((b) => b.material)),
      )) {
        const material = assets.load(ref);
        const base = assets.get(material) as Material | undefined;
        if (!base) continue;
        const next = blend(base, binds.get(ref) ?? []);
        const clone = of.get(material);
        // Cloned on demand: a Material no Expression moves stays shared.
        if (clone === undefined) {
          if (!binds.has(ref)) continue;
          const name = ref.slice(ref.indexOf(":") + 1).replace("#", "/");
          of.set(material, assets.create(`icicle.material:#vrm/${root}/${name}`, next));
          clones.set(root, of);
          continue;
        }
        const now = assets.get(clone) as Material | undefined;
        if (!now || JSON.stringify(now) === JSON.stringify(next)) continue;
        // In place, so what draws with the clone changes this Step.
        assets.replace(clone, next);
        events.write({ asset: clone, event: "reloaded" });
      }
      if (of.size === 0) return;
      const visit = (e: Entity) => {
        const row = renderers.get(e);
        if (row) {
          const [{ mesh, material }, overrides] = row;
          const uses = mesh === 0 ? [] : assets.dependsOn(mesh);
          const swaps = [...of].filter(([m]) => m === material || uses.includes(m));
          // shortcut: an Entity swaps at most 8 Materials; widen MaterialOverrides if a model binds more.
          const [from, to] = [0, 1].map((k) =>
            Array.from({ length: 8 }, (_, i) => swaps[i]?.[k] ?? 0),
          ) as [number[], number[]];
          const same = overrides && `${overrides.from}|${overrides.to}` === `${from}|${to}`;
          if (swaps.length > 0 && !same) commands.insert(e, MaterialOverrides, { from, to });
        }
        for (const child of hierarchy.children(e)) visit(child);
      };
      visit(root);
    });
  },
  { edit: "skip" },
);

/**
 * VRM Material color and texture transform binds, the latter moving `uvScale` and `uvOffset`:
 * once an Expression moves a Material of a VRM root, the root gets an
 * anonymous clone of it to change, `icicle.material:#vrm/<root>/<path>`, which the MeshRenderers
 * under the root draw with through MaterialOverrides; the clone is released with the root.
 */
export const VrmMaterialsPlugin: Plugin = definePlugin({
  name: "icicle.vrm.materials",
  requires: [MeshRendererPlugin],
  build(app) {
    // After Look At, which writes the look Expressions.
    app.addSystems(PostUpdate, [vrmMaterials], { after: [POSE] });
  },
});
