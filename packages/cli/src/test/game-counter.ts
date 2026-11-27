import { writeFile } from "node:fs/promises";
import {
  defineComponent,
  defineMethod,
  definePlugin,
  defineSystem,
  IcicleError,
  logger,
  type Plugin,
  query,
  schema,
  Time,
  Update,
  u32,
  write,
} from "@icicle-engine/core";
import { encodePng } from "@icicle-engine/host-node";

const Counter = defineComponent("game.Counter", { n: u32 });

/** A render.screenshot that writes a solid grey 2×2 PNG where it is asked to. */
const FakeRender = definePlugin({
  name: "icicle.fake_render",
  register: [
    defineMethod({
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
  ],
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
  register: ({ fail }) => [
    Counter,
    defineSystem({
      id: "game.count",
      on: Update,
      params: { q: query([write(Counter)]), log: logger() },
      run({ q, log }) {
        if (fail === "step") throw new Error("The count failed.");
        q.forEach((c) => {
          c.n += 1;
        });
        log.info("counted");
      },
    }),
  ],
});
export default game;
