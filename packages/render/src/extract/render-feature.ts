import {
  type Anchors,
  type DefinedEntry,
  defineKind,
  type Host,
  type Kind,
  type ObjectResource,
  type Optional,
  type World,
} from "@icicle-engine/core";
import type { GpuSession, RenderFeature, RenderPath } from "@icicle-engine/gpu";

/** What a Render Feature factory makes its feature from. */
export interface RenderFeatureContext {
  readonly session: GpuSession;
  readonly world: World;
  readonly host?: Optional<Host>;
}

/**
 * A Render Feature that needs the App's GPU Session: RenderPlugin calls `create` once, when the
 * first frame builds the Render Graph, after every Plugin's `start`.
 */
export interface RenderFeatureFactory {
  readonly id: string;
  create(context: RenderFeatureContext): RenderFeature;
}

/** Render Features: Plugins add, replace, disable and order them by id. */
export const RenderFeatureKind: Kind<
  RenderFeature | RenderFeatureFactory,
  "add" | "replace" | "disable" | "order"
> = defineKind<RenderFeature | RenderFeatureFactory, "add" | "replace" | "disable" | "order">(
  "icicle.renderFeature",
  { verbs: ["add", "replace", "disable", "order"] },
);

/** A self-registering Render Feature or Render Feature factory carrying its Kind tag. */
export type DefinedRenderFeature = (RenderFeature | RenderFeatureFactory) &
  DefinedEntry<RenderFeature | RenderFeatureFactory, "add" | "replace" | "disable" | "order">;

/** Defines a self-registering Render Feature or Render Feature factory, with optional ordering anchors. */
export function defineRenderFeature(
  feature: RenderFeature | RenderFeatureFactory,
  anchors?: Anchors,
): DefinedRenderFeature {
  return RenderFeatureKind.define(feature, anchors);
}

/** Defines self-registering Render Feature factories resolved by id from an Object Resource's `features` list. */
export function defineRenderFeaturesFrom<T extends { readonly features: readonly RenderFeature[] }>(
  resource: ObjectResource<T>,
  ids: readonly string[],
): readonly DefinedRenderFeature[] {
  return ids.map((id) =>
    defineRenderFeature({
      id,
      create: ({ world }) =>
        world.resource(resource)?.features.find((f) => f.id === id) as RenderFeature,
    }),
  );
}

/** Render Paths by the name Cameras run them under; `render.set_path` changes them at run time. */
export const RenderPathKind: Kind<RenderPath, "add" | "replace"> = defineKind<
  RenderPath,
  "add" | "replace"
>("icicle.renderPath", {
  verbs: ["add", "replace"],
});
