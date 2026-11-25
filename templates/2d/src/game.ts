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

/** Turns its Entity about the world Z axis at `speed` radians per second. */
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
      // (0, 0, s, c) * rotation: a turn about world Z after the current one.
      t.rotation = [c * x - s * y, c * y + s * x, c * z + s * w, c * w - s * z];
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
