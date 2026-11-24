import {
  animatable,
  bounds,
  type Component,
  ComponentKind,
  component,
  definePlugin,
  type Entity,
  entity,
  type Field,
  f32,
  type Plugin,
  slider,
  type Tuple,
  vec3f,
  zeroReadsAs,
} from "@icicle-engine/core";
import { toonShadingModel } from "../forward-plus/shading-models.ts";
import { ShadingModelKind } from "../materials/shading-model.ts";
import { ForwardPlusPlugin } from "./forward-plus-plugin.ts";

type Vec3 = Field<Tuple<number, 3>>;

/** Where a toon character's face points, for face shading: its head Joint and the head's own axes. */
export const ToonFace: Component<{ head: Field<Entity>; forward: Vec3; right: Vec3 }> = component(
  "icicle.ToonFace",
  1,
  {
    head: entity,
    /** In the head Joint's space; a VRM 1.0 model faces +Z. */
    forward: zeroReadsAs(vec3f, [0, 0, 1]),
    right: zeroReadsAs(vec3f, [-1, 0, 0]),
  },
);

/** A light direction that overrides the scene's for one toon character, e.g. per shot. */
export const ToonLight: Component<{ direction: Vec3; weight: Field<number> }> = component(
  "icicle.ToonLight",
  1,
  {
    /** World space, toward the light. */
    direction: animatable(zeroReadsAs(vec3f, [0, 1, 0])),
    /** 0 keeps the scene's light, 1 uses `direction` alone. */
    weight: animatable(slider(bounds(f32, { min: 0, max: 1 }), { min: 0, max: 1 })),
  },
);

/** Registers the Shading Model `icicle.toon` and its Components, so toon Materials, VRM ones included, load. */
export const ToonPlugin: Plugin = definePlugin({
  name: "icicle.toon",
  requires: [ForwardPlusPlugin],
  build(app) {
    app
      .add(ShadingModelKind, toonShadingModel)
      .add(ComponentKind, ToonFace)
      .add(ComponentKind, ToonLight);
  },
});
