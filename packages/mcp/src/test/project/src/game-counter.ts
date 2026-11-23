import {
  ComponentKind,
  component,
  definePlugin,
  InspectionMethodKind,
  inspectionMethod,
  type Plugin,
  query,
  schema,
  system,
  Time,
  Update,
  u32,
  write,
} from "@icicle-engine/core";

const Counter = component("game.Counter", 1, { n: u32 });

/** A render.screenshot that writes a solid grey 2×2 PNG, with no GPU; its preview is a stand-in string. */
const FakeRender = definePlugin({
  name: "icicle.fake_render",
  build: (app) =>
    void app.add(
      InspectionMethodKind,
      inspectionMethod({
        id: "render.screenshot",
        summary: "Writes a solid 2×2 PNG.",
        effect: "read",
        params: schema.object({
          name: schema.optional(schema.string()),
          path: schema.optional(schema.string()),
          view: schema.optional(schema.string()),
          inline: schema.optional(schema.literal("preview")),
        }),
        result: schema.raw<object>({}),
        async handle(params, app) {
          const frame = app.world.resource(Time).frame;
          const name = params.name ?? `frame-${frame}`;
          const path = params.path ?? `.icicle/out/${name}.png`;
          const data = new Uint8Array(16).fill(128);
          await app.host.writeImage?.(path, { width: 2, height: 2, data });
          const shot = { name, frame, path, width: 2, height: 2, likelyBlank: true };
          const preview = { width: 2, height: 2, base64: "cHJldmlldw==" };
          return params.inline === "preview" ? { ...shot, preview } : shot;
        },
      }),
    ),
});

/** A Game for MCP tests: each Step adds 1 to every game.Counter. */
const game: Plugin = definePlugin({
  name: "game",
  requires: [FakeRender],
  build(app) {
    app.add(ComponentKind, Counter).addSystems(Update, [
      system("game.count", { q: query([write(Counter)]) }, ({ q }) => {
        q.forEach((c) => {
          c.n += 1;
        });
      }),
    ]);
  },
});
export default game;
