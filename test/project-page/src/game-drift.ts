import {
  definePlugin,
  type Plugin,
  query,
  res,
  system,
  Time,
  Transform,
  TransformPlugin,
  Update,
  write,
} from "@icicle-engine/core";
import { RenderPlugin } from "@icicle-engine/render";

const move = system(
  "drift.move",
  { q: query([write(Transform)]), time: res(Time) },
  ({ q, time }) =>
    q.forEach((t) => {
      t.translation = [(t.translation[0] as number) + time.dt, 0, 0];
    }),
);

/** A Project's Game that renders, and moves every Transform along x by each Step's dt. */
const game: Plugin = definePlugin({
  name: "drift",
  requires: [TransformPlugin, [RenderPlugin, { width: 64, height: 64 }]],
  build(app) {
    app.addSystems(Update, [move]);
  },
});
export default game;
