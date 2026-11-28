import {
  defineObjectResource,
  definePlugin,
  defineSystem,
  Extract,
  type ObjectResource,
  order,
  type Plugin,
  SystemKind,
  Time,
  world,
} from "@icicle-engine/core";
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
import {
  defineRenderFeaturesFrom,
  Renderer,
  RenderFeatureKind,
  RenderPathKind,
  RenderPlugin,
} from "./render-plugin.ts";
import { meshThumbnailer, StudioThumbnailersPlugin } from "./thumbnail-studio.ts";
import { RenderViews } from "./views.ts";
import { VrmMaterialsPlugin } from "./vrm-materials.ts";

export type ForwardPlus = ForwardPlusInstance;

/** The forward+ an App renders with, made by ForwardPlusPlugin once the GPU Session exists. */
export const ForwardPlus: ObjectResource<ForwardPlus> = defineObjectResource<ForwardPlus>(
  "icicle.ForwardPlus",
  { state: false },
);

/** Hands forward+ the elapsed time of the Step it renders, for `icicle::frame::time()`. */
const extractTime = defineSystem({
  id: "icicle.forwardPlus.time",
  on: Extract,
  params: { world: world() },
  run({ world }) {
    const forwardPlus = world.resource(ForwardPlus);
    if (forwardPlus) forwardPlus.time = world.resource(Time).elapsed;
  },
});

/**
 * The default 3D Render Path `icicle.forwardPlus`: its Shading Models, Material Passes and Render
 * Features, the Deformer's once-a-frame `icicle.deform` and `icicle.deform.bounds`, and the
 * Thumbnailers of Meshes and Scenes, all Registry Entries. At start it makes the ForwardPlus
 * Resource from every registered Shading Model, feeds its Material Table to the asset residency
 * and draws MeshRenderers from it, deformed ones from their exclusive regions.
 */
export const ForwardPlusPlugin: Plugin = definePlugin({
  name: "icicle.forwardPlus",
  requires: [
    RenderPlugin,
    MeshRendererPlugin,
    VrmMaterialsPlugin,
    AssetResidencyPlugin,
    StudioThumbnailersPlugin,
  ],
  register: [
    positionOnlyShadingModel,
    ...materialPasses.map((pass) => MaterialPassKind.define(pass)),
    ForwardPlus,
    RenderPathKind.define(forwardPlusPath),
    meshThumbnailer,
    defineRenderFeaturesFrom(ForwardPlus, [
      "icicle.cull",
      "icicle.shadow",
      "icicle.prepass",
      "icicle.opaque",
      "icicle.wireframe",
      "icicle.outline",
    ]),
    defineRenderFeaturesFrom(Deformer, ["icicle.deform", "icicle.deform.bounds"]),
    Deformer,
    order(RenderFeatureKind, "icicle.tonemap", { after: ["icicle.opaque"] }),
    order(SystemKind, "icicle.meshRenderer.extract", { after: ["icicle.assetResidency"] }),
    extractTime,
    extractDeform,
  ],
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
        feedbackSink: residency.streamer,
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
