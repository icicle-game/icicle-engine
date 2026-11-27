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
  Update,
  write,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import {
  ForwardPlus,
  ParticleForceField,
  RenderPlugin,
  RenderPlugins,
} from "@icicle-engine/render";

/** Gently oscillates a wind force field's direction to create organic swaying plumes. */
export const WindSway: ComponentOf<{ readonly speed: number; readonly strength: number }> =
  defineComponent("vfx.WindSway", {
    speed: f32.default(0.75),
    strength: f32.default(1.6),
  });

const windSwaySystem = defineSystem({
  id: "vfx.windSway",
  on: Update,
  params: { q: query([read(WindSway), write(ParticleForceField)]), time: res(Time) },
  run({ q, time }) {
    const t = time.elapsed;
    q.forEach((cfg, field) => {
      const angle = Math.sin(t * cfg.speed) * 0.9;
      field.direction = [Math.cos(angle), 0.12, Math.sin(angle)];
      field.strength = cfg.strength * (0.7 + 0.3 * Math.cos(t * cfg.speed * 1.5));
    });
  },
});

/**
 * GPU Particle & VFX stage: multi-emitter spark fountain with Global SDF collision bounce,
 * onCollision/onDeath sub-emitters, soft GI-lit smoke, 3D curl-noise vortex with ribbon trail,
 * instanced mesh debris, and animated ECS particle force fields.
 */
const game: Plugin = definePlugin({
  name: "vfx",
  requires: [[RenderPlugin, { width: 320, height: 180 }], RenderPlugins, ImportersPlugin],
  register: [WindSway, windSwaySystem],
  start({ world }) {
    const forwardPlus = world.resource(ForwardPlus);
    if (forwardPlus) {
      forwardPlus.lighting = {
        sunDirection: [0.6, 1.0, 0.45],
        sunColor: [2.8, 2.6, 2.35],
        sky: [0.24, 0.3, 0.42],
        ground: [0.1, 0.09, 0.08],
      };
    }
  },
});
export default game;
