import {
  type Component,
  ComponentKind,
  component,
  definePlugin,
  type Field,
  f32,
  type Plugin,
  query,
  read,
  res,
  system,
  Time,
  Transform,
  Update,
  write,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import { RenderPlugin, RenderPlugins } from "@icicle-engine/render";

/** Turns its Entity about the world Y axis at `speed` radians per second. */
export const Spin: Component<{ readonly speed: Field<number> }> = component("game.Spin", 1, {
  speed: f32,
});

const spin = system(
  "game.spin",
  { q: query([read(Spin), write(Transform)]), time: res(Time) },
  ({ q, time }) =>
    q.forEach(({ speed }, t) => {
      const [x, y, z, w] = t.rotation as [number, number, number, number];
      const half = (speed * time.dt) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      // (0, s, 0, c) * rotation: a turn about world Y after the current one.
      t.rotation = [c * x + s * z, c * y + s * w, c * z - s * x, c * w - s * y];
    }),
);

/** The Game: renders with the Forward+ and 2D paths, imports glTF and PNG files, and spins. */
const game: Plugin = definePlugin({
  name: "game",
  requires: [RenderPlugin, RenderPlugins, ImportersPlugin],
  build(app) {
    app.add(ComponentKind, Spin).addSystems(Update, [spin]);
  },
});
export default game;
