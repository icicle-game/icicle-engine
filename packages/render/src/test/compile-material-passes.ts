import { type CapabilityTier, createGpuSession } from "@icicle-engine/gpu";
import { defaultLighting } from "../extract/scene-lighting.ts";
import { createForwardPlus } from "../forward-plus/forward-plus.ts";
import { type Material, readMaterial } from "../materials/material.ts";
import type { ShadingModel } from "../materials/shading-model.ts";
import type { DrawBucketState } from "../opaque-geometry/opaque-geometry.ts";
import { GeometryPool } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { TexturePages } from "../textures/texture-pages.ts";
import { TextureTable } from "../textures/texture-table.ts";

export interface CompiledDrawBucket extends DrawBucketState {
  readonly tier: CapabilityTier;
}

/** A Material of `model` for every combination of alpha mode, sidedness and switch values. */
function everyMaterial(model: ShadingModel): Material[] {
  const alphaModes = model.functions.includes("coverage") ? ["opaque", "mask"] : ["opaque"];
  const materials: Material[] = [];
  for (let bits = 0; bits < 2 ** model.switches.length; bits++) {
    const switches = Object.fromEntries(
      model.switches.map((name, i) => [name, !!(bits & (1 << i))]),
    );
    for (const alphaMode of alphaModes) {
      for (const doubleSided of [false, true]) {
        materials.push(
          readMaterial(
            {
              shadingModel: `${model.id}@${model.version}`,
              renderState: { alphaMode, doubleSided },
              switches,
            },
            [model],
          ),
        );
      }
    }
  }
  return materials;
}

/**
 * Compiles every Draw Bucket the Shading Models can fall into, in every forward+ Material Pass,
 * at every Capability Tier the adapter reaches, each on its own GPU Session; the gpu-node check
 * for engine and third-party Shading Models alike. A pass a model takes part in only for some
 * params, such as an outline of non-zero width, is compiled too.
 */
export async function compileMaterialPasses(
  gpu: GPU,
  shadingModels: readonly ShadingModel[],
): Promise<CompiledDrawBucket[]> {
  // A Draw Bucket's program does not depend on params, so default params stand in for every set.
  const models = shadingModels.map(({ participates: _, ...model }) => model);
  const probe = await createGpuSession(gpu);
  const top = probe.tier;
  probe.device.destroy();
  const results: CompiledDrawBucket[] = [];
  for (const tier of (["T0", "T1", "T2"] as const).slice(0, Number(top[1]) + 1)) {
    const session = await createGpuSession(gpu, { tier });
    try {
      const forwardPlus = createForwardPlus({
        session,
        models,
        geometry: new GeometryPool(session),
        instances: new InstancePool(),
        textures: new TextureTable(),
        pages: new TexturePages(session, {
          renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
          bindGroup: 1,
        }),
        views: { views: [] },
        frame: { lighting: defaultLighting, time: 0 },
      });
      for (const model of models) {
        for (const material of everyMaterial(model)) forwardPlus.materials.add(material);
      }
      await forwardPlus.ready();
      results.push(...forwardPlus.drawBuckets().map((state) => ({ tier, ...state })));
    } finally {
      session.device.destroy();
    }
  }
  return results;
}
