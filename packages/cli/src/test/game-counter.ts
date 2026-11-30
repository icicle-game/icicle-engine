import { writeFile } from "node:fs/promises";
import {
  defineComponent,
  defineMethod,
  definePlugin,
  defineSystem,
  IcicleError,
  type InspectionMethods,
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
      params: schema.object({
        name: schema.optional(schema.string()),
        path: schema.optional(schema.string()),
        view: schema.optional(schema.string()),
        window: schema.optional(schema.string()),
        inline: schema.optional(schema.enum("preview")),
        messages: schema.optional(schema.boolean()),
      }),
      result: schema.raw<InspectionMethods["render.screenshot"]["result"]>({}),
      async handle({ name = "", path = "" }, app) {
        const data = new Uint8Array(16).fill(128);
        await writeFile(path, encodePng({ width: 2, height: 2, data }));
        const { frame } = app.world.resource(Time);
        const image = { width: 2, height: 2, pixelHash: "", likelyBlank: true, meanColor: [128] };
        return { name, frame, view: "main", window: "main", path, ...image };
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
