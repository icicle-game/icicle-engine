import {
  type Component,
  defineComponent,
  definePlugin,
  type Entity,
  entity,
  type Field,
  f32,
  type Plugin,
  type Tuple,
  vec3f,
} from "@icicle-engine/core";
import { toonShadingModel } from "../forward-plus/shading-models.ts";
import { ForwardPlusPlugin } from "./forward-plus-plugin.ts";

type Vec3 = Field<Tuple<number, 3>>;

/** Where a toon character's face points, for face shading: its head Joint and the head's own axes. */
export const ToonFace: Component<{ head: Field<Entity>; forward: Vec3; right: Vec3 }> =
  defineComponent("icicle.ToonFace", {
    head: entity,
    /** In the head Joint's space; a VRM 1.0 model faces +Z. */
    forward: vec3f.default([0, 0, 1]),
    right: vec3f.default([-1, 0, 0]),
  });

/** A light direction that overrides the scene's for one toon character, e.g. per shot. */
export const ToonLight: Component<{ direction: Vec3; weight: Field<number> }> = defineComponent(
  "icicle.ToonLight",
  {
    /** World space, toward the light. */
    direction: vec3f.default([0, 1, 0]).animatable(),
    /** 0 keeps the scene's light, 1 uses `direction` alone. */
    weight: f32.bounds({ min: 0, max: 1 }).slider({ min: 0, max: 1 }).animatable(),
  },
);

/** Registers the Shading Model `icicle.toon` and its Components, so toon Materials, VRM ones included, load. */
export const ToonPlugin: Plugin = definePlugin({
  name: "icicle.toon",
  requires: [ForwardPlusPlugin],
  register: [toonShadingModel, ToonFace, ToonLight],
});
