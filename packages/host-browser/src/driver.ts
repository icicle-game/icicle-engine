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

export interface RealTimeDriver {
  /** Adds `app.pause`, `app.resume` and `app.step`; the App must have it to be driven. */
  readonly plugin: Plugin;
  /** Steps the started App every frame, with dt from the frame timestamps, until paused. */
  drive(app: App): void;
}

/** The Driver that follows the display's refresh; `requestFrame` is `requestAnimationFrame`. */
export function realTimeDriver(
  requestFrame: (callback: (now: number) => void) => unknown,
): RealTimeDriver {
  let paused = false;
  let last: number | undefined;
  const frameOf = (app: App) => ({ frame: app.world.resource(Time).frame });
  const frameResult = schema.object({ frame: schema.integer() });

  const pause = inspectionMethod({
    id: "app.pause",
    summary: "Stops the Driver stepping the App; app.step then advances it by hand.",
    effect: "control",
    params: schema.object({}),
    result: frameResult,
    handle: (_, app) => {
      paused = true;
      return frameOf(app);
    },
  });
  const resume = inspectionMethod({
    id: "app.resume",
    summary: "Lets the Driver step the App every frame again.",
    effect: "control",
    params: schema.object({}),
    result: frameResult,
    handle: (_, app) => {
      paused = false;
      // The first frame after resuming steps by 0, not by the time spent paused.
      last = undefined;
      return frameOf(app);
    },
  });
  const step = inspectionMethod({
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
      if (!paused) {
        throw new IcicleError(
          "icicle.bad_state",
          "The App is running; only a paused App steps by hand.",
          {
            hint: "Call app.pause first.",
          },
        );
      }
      for (let i = 0; i < frames; i++) app.step(dt);
      const { frame, elapsed } = app.world.resource(Time);
      return { frame, time: elapsed, ...(hash && { worldHash: worldHash(app.world).hash }) };
    },
  });

  return {
    plugin: definePlugin({
      name: "icicle.driver",
      build: (app) =>
        void app
          .add(InspectionMethodKind, pause)
          .add(InspectionMethodKind, resume)
          .add(InspectionMethodKind, step),
    }),
    drive(app) {
      const frame = (now: number) => {
        if (!paused) {
          // In Edit Mode it is the Edit Driver, whose Steps all have dt 0.
          app.step(last === undefined || app.mode === "edit" ? 0 : (now - last) / 1000);
          last = now;
        }
        requestFrame(frame);
      };
      requestFrame(frame);
    },
  };
}
