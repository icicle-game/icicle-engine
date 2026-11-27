import {
  definePlugin,
  type Host,
  InspectionMethodKind,
  inspectionMethod,
  type Optional,
  type Plugin,
  schema,
} from "@icicle-engine/core";

/** A Game whose methods report its name and the Host its App runs on. */
export function fixtureGame(name: string): Plugin {
  let host: Optional<Host>;
  return definePlugin({
    name: "fixture",
    build(app) {
      app.add(
        InspectionMethodKind,
        inspectionMethod({
          id: "fixture.name",
          summary: "Names the Game.",
          effect: "read",
          params: schema.object({}),
          result: schema.string(),
          handle: () => name,
        }),
      );
      app.add(
        InspectionMethodKind,
        inspectionMethod({
          id: "fixture.host",
          summary: "Reports the Host's capabilities.",
          effect: "read",
          params: schema.object({}),
          result: schema.raw<Host>({ type: "object" }),
          handle: () => host as Host,
        }),
      );
    },
    start(ctx) {
      host = ctx.host;
    },
  });
}
