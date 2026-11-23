import {
  definePlugin,
  Extract,
  type ObjectResource,
  objectResource,
  type Plugin,
  ResourceKind,
  type System,
  SystemKind,
  system,
  Time,
  world,
} from "@icicle-engine/core";
import type { FrameFeature, ViewFeature } from "@icicle-engine/gpu";
import { createDeformer } from "../deform/deformer.ts";
import {
  createForwardPlus,
  type ForwardPlus as ForwardPlusInstance,
  forwardPlusPath,
  materialPasses,
} from "../forward-plus/forward-plus.ts";
import { positionOnlyShadingModel } from "../forward-plus/shading-models.ts";
import { MaterialPassKind } from "../materials/material-pass.ts";
import { ShadingModelKind } from "../materials/shading-model.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { AssetResidency, AssetResidencyPlugin, meshExtractTarget } from "./asset-residency.ts";
import { Deformer, extractDeform } from "./deform-extract.ts";
import { MeshExtract, MeshRendererPlugin } from "./mesh-renderer.ts";
import { Renderer, RenderFeatureKind, RenderPathKind, RenderPlugin } from "./render-plugin.ts";
import { materialThumbnailer, meshThumbnailer, sceneThumbnailer } from "./thumbnail-studio.ts";
import { ThumbnailerKind } from "./thumbnails.ts";
import { RenderViews } from "./views.ts";
import { VrmMaterialsPlugin } from "./vrm-materials.ts";

export type ForwardPlus = ForwardPlusInstance;

/** The forward+ an App renders with, made by ForwardPlusPlugin once the GPU Session exists. */
export const ForwardPlus: ObjectResource<ForwardPlus> = objectResource<ForwardPlus>(
  "icicle.ForwardPlus",
  1,
  { state: false },
);

/** Hands forward+ the elapsed time of the Step it renders, for `icicle::frame::time()`. */
const extractTime: System = system("icicle.forwardPlus.time", { world: world() }, ({ world }) => {
  const forwardPlus = world.resource(ForwardPlus);
  if (forwardPlus) forwardPlus.time = world.resource(Time).elapsed;
});

/**
 * The default 3D Render Path `icicle.forwardPlus`: its Shading Models, Material Passes and Render
 * Features, the Deformer's once-a-frame `icicle.deform` and `icicle.deform.bounds`, and the
 * Thumbnailers of Meshes and Materials, all Registry Entries. At start it makes the ForwardPlus
 * Resource from every registered Shading Model, feeds its Material Table to the asset residency
 * and draws MeshRenderers from it, deformed ones from their exclusive regions.
 */
export const ForwardPlusPlugin: Plugin = definePlugin({
  name: "icicle.forwardPlus",
  requires: [RenderPlugin, MeshRendererPlugin, VrmMaterialsPlugin, AssetResidencyPlugin],
  build(app) {
    app.add(ShadingModelKind, positionOnlyShadingModel);
    for (const pass of materialPasses) app.add(MaterialPassKind, pass);
    app.add(ResourceKind, ForwardPlus).add(RenderPathKind, forwardPlusPath);
    app
      .add(ThumbnailerKind, meshThumbnailer)
      .add(ThumbnailerKind, materialThumbnailer)
      .add(ThumbnailerKind, sceneThumbnailer);
    for (const id of [
      "icicle.cull",
      "icicle.shadow",
      "icicle.prepass",
      "icicle.opaque",
      "icicle.outline",
    ]) {
      app.add(RenderFeatureKind, {
        id,
        create: ({ world }) =>
          world.resource(ForwardPlus)?.features.find((f) => f.id === id) as ViewFeature,
      });
    }
    for (const [i, id] of ["icicle.deform", "icicle.deform.bounds"].entries()) {
      app.add(RenderFeatureKind, {
        id,
        create: ({ world }) => world.resource(Deformer)?.features[i] as FrameFeature,
      });
    }
    app
      .add(ResourceKind, Deformer)
      .order(RenderFeatureKind, "icicle.tonemap", { after: ["icicle.opaque"] })
      .order(SystemKind, "icicle.meshRenderer.extract", { after: ["icicle.assetResidency"] })
      .addSystems(Extract, [extractTime])
      .addSystems(Extract, [extractDeform], { after: ["icicle.meshRenderer.extract"] });
  },
  async start({ world, registry }) {
    await world.resource(Renderer)?.onSession(({ session, pages, textures }) => {
      const residency = world.resource(AssetResidency) as AssetResidency;
      const instances = new InstancePool();
      const forwardPlus = createForwardPlus({
        session,
        models: registry.entries(ShadingModelKind).map((e) => e.value),
        geometry: residency.geometry,
        instances,
        textures,
        pages,
        views: world.resource(RenderViews) as RenderViews,
      });
      const deformer = createDeformer({ session, geometry: residency.geometry, instances });
      world.insertResource(ForwardPlus, forwardPlus);
      world.insertResource(Deformer, deformer);
      world.insertResource(MeshExtract, {
        ...meshExtractTarget(session, residency, forwardPlus.materials, instances),
        deformer,
      });
    });
  },
});
