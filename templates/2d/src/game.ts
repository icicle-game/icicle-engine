import {
  defineComponent,
  definePlugin,
  defineSystem,
  f32,
  query,
  read,
  res,
  Time,
  Transform,
  Update,
  write,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import { RenderPlugin, RenderPlugins } from "@icicle-engine/render";

/** Turns its Entity about the world Z axis at `speed` radians per second. */
export const Spin = defineComponent("game.Spin", {
  speed: f32,
});

const spin = defineSystem({
  id: "game.spin",
  on: Update,
  params: { q: query([read(Spin), write(Transform)]), time: res(Time) },
  run({ q, time }) {
    q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation;
      const half = (speed * time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      // (0, 0, s, c) * rotation: a turn about world Z after the current one.
      t.rotation = [c * x - s * y, c * y + s * x, c * z + s * w, c * w - s * z];
    });
  },
});

/** The Game: renders with the Forward+ and 2D paths, imports glTF and PNG files, and spins. */
export default definePlugin({
  name: "game",
  requires: [RenderPlugin, RenderPlugins, ImportersPlugin],
  register: [Spin, spin],
});
