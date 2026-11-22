import { writeFile } from "node:fs/promises";
import {
  ComponentKind,
  component,
  definePlugin,
  IcicleError,
  InspectionMethodKind,
  inspectionMethod,
  logger,
  type Plugin,
  query,
  schema,
  system,
  Time,
  Update,
  u32,
  write,
} from "@icicle-engine/core";
import { encodePng } from "@icicle-engine/host-node";

const Counter = component("game.Counter", 1, { n: u32 });

/** A render.screenshot that writes a solid grey 2×2 PNG where it is asked to. */
const FakeRender = definePlugin({
  name: "icicle.fake_render",
  build: (app) =>
    void app.add(
      InspectionMethodKind,
      inspectionMethod({
        id: "render.screenshot",
        summary: "Writes a solid 2×2 PNG.",
        effect: "read",
        params: schema.object({ name: schema.string(), path: schema.string() }),
        result: schema.raw<object>({}),
        async handle({ name, path }, app) {
          const data = new Uint8Array(16).fill(128);
          await writeFile(path, encodePng({ width: 2, height: 2, data }));
          return { name, frame: app.world.resource(Time).frame, path, width: 2, height: 2 };
        },
      }),
    ),
});

/**
 * A Game for CLI tests: counts each Step and takes screenshots. Config `fail` makes it fail: `step`
 * in its System, `gpu` as if no GPU adapter were found.
 */
const game: Plugin<{ fail: string }> = definePlugin({
  name: "game",
  defaults: { fail: "" },
  requires: [FakeRender],
  start(_, { fail }) {
    if (fail === "gpu") throw new IcicleError("icicle.gpu", "No GPU adapter was found.");
  },
  build(app, { fail }) {
    app.add(ComponentKind, Counter).addSystems(Update, [
      system("game.count", { q: query([write(Counter)]), log: logger() }, ({ q, log }) => {
        if (fail === "step") throw new Error("The count failed.");
        q.forEach((c) => {
          c.n += 1;
        });
        log.info("counted");
      }),
    ]);
  },
});
export default game;
