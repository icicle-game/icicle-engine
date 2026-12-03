import {
  defineMethod,
  defineObjectResource,
  definePlugin,
  IcicleError,
  type ObjectResource,
  order,
  type Plugin,
  ResourceKind,
  SystemKind,
  schema,
} from "@icicle-engine/core";
import { createDeformer } from "../deform/deformer.ts";
import {
  createForwardPlus,
  type ForwardPlus as ForwardPlusInstance,
  forwardPlusPath,
} from "../forward-plus/forward-plus.ts";
import { positionOnlyShadingModel } from "../forward-plus/shading-models.ts";
import { MaterialPassKind } from "../materials/material-pass.ts";
import { ShadingModelKind } from "../materials/shading-model.ts";
import { materialPasses } from "../opaque-geometry/opaque-geometry.ts";
import { InstancePool } from "../pools/instance-pool.ts";
import type { RenderClusterStats } from "../protocol.ts";
import { AssetResidency, AssetResidencyPlugin, meshExtractTarget } from "./asset-residency.ts";
import { Deformer, extractDeform } from "./deform-extract.ts";
import { MeshExtract, MeshRendererPlugin } from "./mesh-renderer.ts";
import {
  defineRenderFeaturesFrom,
  RenderFeatureKind,
  RenderPathKind,
  RenderPlugin,
} from "./render-plugin.ts";
import { Renderer } from "./renderer.ts";
import { frameInputs } from "./scene-lighting.ts";
import { meshThumbnailer, StudioThumbnailersPlugin } from "./thumbnail-studio.ts";
import { RenderViews } from "./views.ts";
import { VrmMaterialsPlugin } from "./vrm-materials.ts";

export type ForwardPlus = ForwardPlusInstance;

/** The forward+ an App renders with, made by ForwardPlusPlugin once the GPU Session exists. */
export const ForwardPlus: ObjectResource<ForwardPlus> = defineObjectResource<ForwardPlus>(
  "icicle.ForwardPlus",
  { state: false },
);

const clusterStats = defineMethod({
  id: "render.cluster_stats",
  summary:
    "Reads GPU Virtual Geometry cluster culling and LOD distribution counters for a View (defaults to the first active 3D View).",
  effect: "read",
  params: schema.object({ view: schema.optional(schema.string()) }),
  result: schema.raw<RenderClusterStats>({ type: "object" }),
  async handle({ view: requested }, app): Promise<RenderClusterStats> {
    const views = app.world.resource(RenderViews);
    const chosen =
      requested !== undefined
        ? views?.views.find((v) => v.id === requested)
        : views?.views.find(
            (v) => v.path.id === forwardPlusPath.id || v.path.id === "icicle.visibilityBuffer",
          );
    if (!chosen) {
      throw new IcicleError(
        "icicle.bad_state",
        requested !== undefined
          ? `No active rendered View with id "${requested}".`
          : "No active 3D View has rendered yet.",
      );
    }
    const vbEntry = app.registry.entry(ResourceKind, "icicle.VisibilityBuffer");
    const vb = vbEntry
      ? (app.world.resource(vbEntry.value as never) as
          | { readClusterStats(viewId: string): Promise<Omit<RenderClusterStats, "view" | "path">> }
          | undefined)
      : undefined;
    const fp = app.world.resource(ForwardPlus);
    const reader =
      chosen.path.id === "icicle.visibilityBuffer"
        ? vb
        : chosen.path.id === forwardPlusPath.id
          ? fp
          : undefined;
    if (!reader) {
      throw new IcicleError(
        "icicle.bad_state",
        `View "${chosen.id}" renders with path "${chosen.path.id}", which has no GPU cluster culler.`,
      );
    }
    const stats = await reader.readClusterStats(chosen.id);
    return {
      view: chosen.id,
      path: chosen.path.id,
      candidateClusters: stats.candidateClusters,
      visiblePass1: stats.visiblePass1,
      visiblePass2: stats.visiblePass2,
      culledFrustum: stats.culledFrustum,
      culledCone: stats.culledCone,
      culledHzb: stats.culledHzb,
      lodDistribution: [...stats.lodDistribution],
    };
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
    clusterStats,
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
    extractDeform,
  ],
  async start({ world, registry }) {
    await world.resource(Renderer)?.onSession(({ session, pages, textures }) => {
      const residency = world.resource(AssetResidency) as AssetResidency;
      const instances = new InstancePool(session);
      const forwardPlus = createForwardPlus({
        session,
        models: registry.entries(ShadingModelKind).map((e) => e.value),
        geometry: residency.geometry,
        instances,
        textures,
        pages,
        views: world.resource(RenderViews) as RenderViews,
        frame: frameInputs(world),
        feedbackSink: residency.feedbackSink,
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
