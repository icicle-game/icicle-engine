import {
  defineObjectResource,
  definePlugin,
  type ObjectResource,
  order,
  type Plugin,
} from "@icicle-engine/core";
import { ShadingModelKind } from "../materials/shading-model.ts";
import {
  createVisibilityBuffer,
  type VisibilityBufferInstance,
  visibilityBufferPath,
} from "../visibility-buffer/visibility-buffer.ts";
import { AssetResidency } from "./asset-residency.ts";
import { ForwardPlus, ForwardPlusPlugin } from "./forward-plus-plugin.ts";
import { MeshExtract } from "./mesh-renderer.ts";
import { defineRenderFeaturesFrom, RenderFeatureKind, RenderPathKind } from "./render-plugin.ts";
import { Renderer } from "./renderer.ts";
import { frameInputs } from "./scene-lighting.ts";
import { RenderViews } from "./views.ts";

export type VisibilityBuffer = VisibilityBufferInstance;

/** The Visibility Buffer Render Path instance, created once the GPU Session exists. */
export const VisibilityBuffer: ObjectResource<VisibilityBuffer> =
  defineObjectResource<VisibilityBuffer>("icicle.VisibilityBuffer", { state: false });

/**
 * Registers the `icicle.visibilityBuffer` Render Path and its Render Features, sharing
 * `ForwardPlus`'s `MaterialTable`, `InstancePool` and `GeometryPool` so any Camera can choose
 * `icicle.visibilityBuffer` without duplicating residency.
 */
export const VisibilityBufferPlugin: Plugin = definePlugin({
  name: "icicle.visibilityBuffer",
  requires: [ForwardPlusPlugin],
  register: [
    VisibilityBuffer,
    RenderPathKind.define(visibilityBufferPath),
    defineRenderFeaturesFrom(VisibilityBuffer, [
      "icicle.visCull",
      "icicle.visShadow",
      "icicle.visRaster",
      "icicle.visResolve",
      "icicle.visOutline",
    ]),
    order(RenderFeatureKind, "icicle.tonemap", {
      after: ["icicle.visResolve", "icicle.visOutline"],
    }),
  ],
  async start({ world, registry }) {
    await world.resource(Renderer)?.onSession(({ session, pages, textures }) => {
      const residency = world.resource(AssetResidency) as AssetResidency;
      const forwardPlus = world.resource(ForwardPlus) as ForwardPlus;
      const extract = world.resource(MeshExtract);
      if (!extract) return;
      const vb = createVisibilityBuffer({
        session,
        models: registry.entries(ShadingModelKind).map((e) => e.value),
        geometry: residency.geometry,
        instances: extract.instances,
        textures,
        pages,
        materials: forwardPlus.materials,
        views: world.resource(RenderViews) as RenderViews,
        frame: frameInputs(world),
        feedbackSink: residency.feedbackSink,
      });
      world.insertResource(VisibilityBuffer, vb);
    });
  },
});
