import {
  type App,
  definePlugin,
  IcicleError,
  InspectionMethodKind,
  inspectionMethod,
  type Plugin,
  schema,
  Time,
  worldHash,
} from "@icicle-engine/core";

export interface ServeDriver {
  /** Adds `app.pause`, `app.resume` and `app.step`. */
  readonly plugin: Plugin;
  /** Stops real-time stepping for good. */
  stop(): void;
}

/**
 * The Driver of a served App: paused at first, so it steps only by `app.step`; after
 * `app.resume` it steps about 60 times a second with dt from the Host clock.
 */
export function serveDriver(): ServeDriver {
  let timer: NodeJS.Timeout | undefined;
  let last: number | undefined;
  const frameOf = (app: App) => ({ frame: app.world.resource(Time).frame });
  const frameResult = schema.object({ frame: schema.integer() });
  const pause = () => {
    clearTimeout(timer);
    timer = undefined;
  };
  const run = (app: App) => {
    timer = setTimeout(() => {
      const now = performance.now();
      try {
        // In Edit Mode it is the Edit Driver, whose Steps all have dt 0.
        app.step(last === undefined || app.mode === "edit" ? 0 : (now - last) / 1000);
      } catch (e) {
        pause();
        app.log.write("error", "host", `The Driver paused: a Step failed: ${(e as Error).message}`);
        return;
      }
      last = now;
      run(app);
    }, 1000 / 60);
  };

  const plugin = definePlugin({
    name: "icicle.driver",
    build: (b) =>
      void b
        .add(
          InspectionMethodKind,
          inspectionMethod({
            id: "app.pause",
            summary: "Stops the Driver stepping the App; app.step then advances it by hand.",
            effect: "control",
            params: schema.object({}),
            result: frameResult,
            handle: (_, app) => {
              pause();
              return frameOf(app);
            },
          }),
        )
        .add(
          InspectionMethodKind,
          inspectionMethod({
            id: "app.resume",
            summary: "Lets the Driver step the App in real time again.",
            effect: "control",
            params: schema.object({}),
            result: frameResult,
            handle: (_, app) => {
              if (timer === undefined) {
                // The first Step after resuming has dt 0, not the time spent paused.
                last = undefined;
                run(app);
              }
              return frameOf(app);
            },
          }),
        )
        .add(
          InspectionMethodKind,
          inspectionMethod({
            id: "app.step",
            summary:
              "Advances a paused App by `frames` Steps of `dt` seconds each; with `hash`, also returns the World Hash.",
            effect: "control",
            params: schema.object({
              frames: schema.optional(schema.integer()),
              dt: schema.optional(schema.number()),
              hash: schema.optional(schema.boolean()),
            }),
            result: schema.object({
              frame: schema.integer(),
              time: schema.number(),
              worldHash: schema.optional(schema.string()),
            }),
            handle: ({ frames = 1, dt = 1 / 60, hash = false }, app) => {
              if (timer !== undefined) {
                throw new IcicleError(
                  "icicle.bad_state",
                  "The App is running; only a paused App steps by hand.",
                  { hint: "Call app.pause first." },
                );
              }
              for (let i = 0; i < frames; i++) app.step(dt);
              const { frame, elapsed } = app.world.resource(Time);
              return {
                frame,
                time: elapsed,
                ...(hash && { worldHash: worldHash(app.world).hash }),
              };
            },
          }),
        ),
  });
  return { plugin, stop: pause };
}
