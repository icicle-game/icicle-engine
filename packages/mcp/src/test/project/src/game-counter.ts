import {
  AnimationPlugin,
  defineComponent,
  defineMethod,
  definePlugin,
  defineSystem,
  type Plugin,
  query,
  schema,
  Time,
  Update,
  u32,
  write,
} from "@icicle-engine/core";

const Counter = defineComponent("game.Counter", { n: u32 });

/**
 * A render.screenshot that writes a solid grey 2×2 PNG and a render.thumbnail that writes a 1×1 one,
 * with no GPU; their previews are stand-in strings.
 */
const FakeRender = definePlugin({
  name: "icicle.fake_render",
  register: [
    defineMethod({
      id: "render.screenshot",
      summary: "Writes a solid 2×2 PNG.",
      effect: "read",
      writeParams: ["path"],
      params: schema.object({
        name: schema.optional(schema.string()),
        path: schema.optional(schema.string()),
        view: schema.optional(schema.string()),
        window: schema.optional(schema.string()),
        messages: schema.optional(schema.boolean()),
        inline: schema.optional(schema.literal("preview")),
      }),
      result: schema.raw<object>({}),
      async handle(params, app) {
        const frame = app.world.resource(Time).frame;
        const name = params.name ?? `frame-${frame}`;
        const path = params.path ?? `.icicle/out/${name}.png`;
        const data = new Uint8Array(16).fill(128);
        await app.host.writeImage?.(path, { width: 2, height: 2, data });
        const shot = {
          name,
          frame,
          path,
          width: 2,
          height: 2,
          likelyBlank: true,
          ...(params.window !== undefined && { window: params.window }),
          ...(params.messages !== undefined && { messages: params.messages }),
        };
        const preview = { width: 2, height: 2, base64: "cHJldmlldw==" };
        return params.inline === "preview" ? { ...shot, preview } : shot;
      },
    }),
    defineMethod({
      id: "render.thumbnail",
      summary: "Writes a solid 1×1 PNG.",
      effect: "read",
      writeParams: ["path"],
      params: schema.object({
        ref: schema.string(),
        size: schema.optional(schema.integer()),
        path: schema.optional(schema.string()),
        inline: schema.optional(schema.literal("preview")),
        file: schema.optional(schema.literal(false)),
      }),
      result: schema.raw<object>({}),
      async handle(params, app) {
        const writeFile = params.file !== false;
        const path = writeFile
          ? (params.path ?? `.icicle/thumbnails/${params.ref.replace(":", "/")}.png`)
          : undefined;
        if (path !== undefined) {
          await app.host.writeImage?.(path, { width: 1, height: 1, data: new Uint8Array(4) });
        }
        const thumbnail = {
          ref: params.ref,
          generation: 1,
          ...(path !== undefined && { path }),
          width: 1,
          height: 1,
        };
        const preview = { width: 1, height: 1, base64: "dGh1bWI=" };
        return params.inline === "preview" ? { ...thumbnail, preview } : thumbnail;
      },
    }),
  ],
});

const count = defineSystem({
  id: "game.count",
  on: Update,
  params: { q: query([write(Counter)]) },
  run({ q }) {
    q.forEach((c) => {
      c.n += 1;
    });
  },
});

/** A Game for MCP tests: each Step adds 1 to every game.Counter. */
const game: Plugin = definePlugin({
  name: "game",
  requires: [FakeRender, AnimationPlugin],
  register: [Counter, count],
});
export default game;
