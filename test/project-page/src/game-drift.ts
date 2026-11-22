import {
  commands,
  definePlugin,
  type Plugin,
  query,
  res,
  SceneId,
  Startup,
  system,
  Time,
  Transform,
  TransformPlugin,
  Update,
  write,
} from "@icicle-engine/core";
import { RenderPlugin } from "@icicle-engine/render";

const spawn = system("drift.spawn", { cmd: commands() }, ({ cmd }) => {
  cmd.spawn([SceneId, "drifter"], [Transform]);
});

const move = system(
  "drift.move",
  { q: query([write(Transform)]), time: res(Time) },
  ({ q, time }) =>
    q.forEach((t) => {
      t.translation = [(t.translation[0] as number) + time.dt, 0, 0];
    }),
);

/** A Project's Game that renders, and moves one Entity along x by each Step's dt. */
const game: Plugin = definePlugin({
  name: "drift",
  requires: [TransformPlugin, [RenderPlugin, { width: 64, height: 64 }]],
  build(app) {
    app.addSystems(Startup, [spawn]).addSystems(Update, [move]);
  },
});
export default game;
