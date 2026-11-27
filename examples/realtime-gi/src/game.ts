import {
  type ComponentOf,
  defineComponent,
  definePlugin,
  defineSystem,
  f32,
  type Plugin,
  query,
  read,
  res,
  Time,
  Transform,
  Update,
  write,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import { ForwardPlus, RenderPlugin, RenderPlugins, ToonPlugin } from "@icicle-engine/render";

/** Slides an occluder smoothly along the world X axis to demonstrate dynamic GI updates. */
export const Oscillate: ComponentOf<{
  readonly originX: number;
  readonly amplitude: number;
  readonly speed: number;
}> = defineComponent("atrium.Oscillate", {
  originX: f32.default(0),
  amplitude: f32.default(1.35),
  speed: f32.default(0.9),
});

/** Turns its Entity about the world Y axis at `speed` radians per second. */
export const Spin: ComponentOf<{ readonly speed: number }> = defineComponent("atrium.Spin", {
  speed: f32.default(0.5),
});

const oscillateSystem = defineSystem({
  id: "atrium.oscillate",
  on: Update,
  params: { q: query([read(Oscillate), write(Transform)]), time: res(Time) },
  run({ q, time }) {
    const tSec = time.elapsed;
    q.forEach((cfg, t) => {
      const [, y, z] = t.translation;
      t.translation = [cfg.originX + Math.sin(tSec * cfg.speed) * cfg.amplitude, y, z];
    });
  },
});

const spinSystem = defineSystem({
  id: "atrium.spin",
  on: Update,
  params: { q: query([read(Spin), write(Transform)]), time: res(Time) },
  run({ q, time }) {
    q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    });
  },
});

/**
 * Real-Time GI Cornell-box atrium: vivid red and green walls, emissive light strips, a moving
 * occluder pillar, PBR metallic/matte spheres, and an MToon figure lit by multi-bounce Global SDF
 * + DDGI probes.
 */
const game: Plugin = definePlugin({
  name: "atrium",
  requires: [
    [RenderPlugin, { width: 320, height: 180 }],
    RenderPlugins,
    ToonPlugin,
    ImportersPlugin,
  ],
  register: [Oscillate, Spin, oscillateSystem, spinSystem],
  start({ world }) {
    const forwardPlus = world.resource(ForwardPlus);
    if (forwardPlus) {
      forwardPlus.lighting = {
        sunDirection: [0.55, 1.0, 0.28],
        sunColor: [4.0, 3.7, 3.2],
        sky: [0.22, 0.26, 0.34],
        ground: [0.08, 0.07, 0.06],
      };
    }
  },
});
export default game;
