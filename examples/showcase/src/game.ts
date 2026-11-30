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
  screen,
  Time,
  Transform,
  Update,
  write,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import { JoltPhysicsPlugin } from "@icicle-engine/physics-jolt";
import { RenderPlugin, RenderPlugins, SceneLighting, ToonPlugin } from "@icicle-engine/render";

/** Turns its Entity about the world Y axis at `speed` radians per second. */
export const Spin: ComponentOf<{ readonly speed: number }> = defineComponent("showcase.Spin", {
  speed: f32,
});

const spin = defineSystem({
  id: "showcase.spin",
  on: Update,
  params: { q: query([read(Spin), write(Transform)]), time: res(Time) },
  run({ q, time }) {
    q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      // (0, s, 0, c) * rotation: a turn about world Y after the current one.
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    });
  },
});

/** Shows the simulated time over the picture, in the same line each Step. */
const clock = defineSystem({
  id: "showcase.clock",
  on: Update,
  params: { time: res(Time), screen: screen() },
  run({ time, screen }) {
    const text = `Simulated ${time.elapsed.toFixed(1)} s`;
    screen.print(text, { key: "showcase.clock", duration: 0 });
  },
});

/**
 * The showcase: PBR props, a toon mascot and a skinned toon dancer playing its Sway Clip, from
 * glTF files; Jolt boxes that fall and stack, a 2D badge over the 3D View, and a sun whose shadows
 * fall across them.
 */
const game: Plugin = definePlugin({
  name: "showcase",
  requires: [
    [RenderPlugin, { width: 320, height: 180 }],
    RenderPlugins,
    ToonPlugin,
    // Imports the glTF and PNG sources as they load; a release build would ship baked data instead.
    ImportersPlugin,
    // Two Jolt worker threads even on a two-core machine, whose budget leaves none.
    [JoltPhysicsPlugin, { workerThreads: 2 }],
  ],
  register: [Spin, spin, clock],
  start({ world }) {
    world.insertResource(SceneLighting, {
      sunDirection: [0.8, 1, 0.45],
      sunColor: [2.6, 2.5, 2.3],
      sky: [0.32, 0.36, 0.45],
      ground: [0.12, 0.1, 0.08],
    });
  },
});
export default game;
