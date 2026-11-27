import {
  defineMethod,
  definePlugin,
  type Host,
  type Optional,
  type Plugin,
  schema,
} from "@icicle-engine/core";

/** A Game whose methods report its name and the Host its App runs on. */
export function fixtureGame(name: string): Plugin {
  let host: Optional<Host>;
  return definePlugin({
    name: "fixture",
    register: [
      defineMethod({
        id: "fixture.name",
        summary: "Names the Game.",
        effect: "read",
        params: schema.empty(),
        result: schema.string(),
        handle: () => name,
      }),
      defineMethod({
        id: "fixture.host",
        summary: "Reports the Host's capabilities.",
        effect: "read",
        params: schema.empty(),
        result: schema.raw<Host>({ type: "object" }),
        handle: () => host as Host,
      }),
    ],
    start(ctx) {
      host = ctx.host;
    },
  });
}
