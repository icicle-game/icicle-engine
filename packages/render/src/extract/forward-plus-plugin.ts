import {
  type AssetStore,
  AssetsResource,
  definePlugin,
  Extract,
  type ObjectResource,
  objectResource,
  type Plugin,
  ResourceKind,
  type System,
  system,
  Time,
  world,
} from "@icicle-engine/core";
import type { ViewFeature } from "@icicle-engine/gpu";
import {
  createForwardPlus,
  type ForwardPlus as ForwardPlusInstance,
  forwardPlusPath,
  materialPasses,
} from "../forward-plus/forward-plus.ts";
import {
  pbrShadingModel,
  positionOnlyShadingModel,
  unlitShadingModel,
} from "../forward-plus/shading-models.ts";
import { MaterialPassKind } from "../materials/material-pass.ts";
import { ShadingModelKind } from "../materials/shading-model.ts";
import { GeometryPool } from "../pools/geometry-pool.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import { AssetResidency } from "./asset-residency.ts";
import { MeshExtract, MeshRendererPlugin } from "./mesh-renderer.ts";
import { Renderer, RenderFeatureKind, RenderPathKind, RenderPlugin } from "./render-plugin.ts";
import { RenderViews } from "./views.ts";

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
 * Features, all Registry Entries. At start it makes the ForwardPlus Resource from every registered
 * Shading Model and keeps Meshes, Textures and Materials resident for MeshRenderers.
 */
export const ForwardPlusPlugin: Plugin = definePlugin({
  name: "icicle.forwardPlus",
  requires: [RenderPlugin, MeshRendererPlugin],
  build(app) {
    for (const model of [pbrShadingModel, unlitShadingModel, positionOnlyShadingModel]) {
      app.add(ShadingModelKind, model);
    }
    for (const pass of materialPasses) app.add(MaterialPassKind, pass);
    app.add(ResourceKind, ForwardPlus).add(RenderPathKind, forwardPlusPath);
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
    app
      .order(RenderFeatureKind, "icicle.tonemap", { after: ["icicle.opaque"] })
      .addSystems(Extract, [extractTime]);
  },
  start({ world, registry }) {
    const renderer = world.resource(Renderer);
    if (!renderer) return;
    const { session, pages, textures } = renderer;
    const geometry = new GeometryPool(session);
    const instances = new InstancePool();
    const forwardPlus = createForwardPlus({
      session,
      models: registry.entries(ShadingModelKind).map((e) => e.value),
      geometry,
      instances,
      textures,
      pages,
      views: world.resource(RenderViews) as RenderViews,
    });
    world.insertResource(ForwardPlus, forwardPlus);
    world.insertResource(
      MeshExtract,
      new AssetResidency({
        session,
        assets: world.resource(AssetsResource) as AssetStore,
        pages,
        textures,
        geometry,
        materials: forwardPlus.materials,
        instances,
      }),
    );
  },
});
