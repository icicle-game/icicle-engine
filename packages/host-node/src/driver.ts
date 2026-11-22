import {
  type AddressedPlugin,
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

/** Each driven App's timer while it steps in real time, and the time of its last real-time Step. */
const driving = new WeakMap<
  App,
  { timer?: NodeJS.Timeout | undefined; last?: number | undefined }
>();
const stateOf = (app: App) => {
  const state = driving.get(app) ?? {};
  driving.set(app, state);
  return state;
};

/** Stops the App's real-time stepping until `app.resume`. */
export function pauseDriver(app: App): void {
  const state = stateOf(app);
  clearTimeout(state.timer);
  state.timer = undefined;
}

function run(app: App): void {
  const state = stateOf(app);
  state.timer = setTimeout(() => {
    const now = performance.now();
    try {
      // In Edit Mode it is the Edit Driver, whose Steps all have dt 0.
      app.step(state.last === undefined || app.mode === "edit" ? 0 : (now - state.last) / 1000);
    } catch (e) {
      pauseDriver(app);
      app.log.write("error", "host", `The Driver paused: a Step failed: ${(e as Error).message}`);
      return;
    }
    state.last = now;
    run(app);
  }, 1000 / 60);
}

const frameOf = (app: App) => ({ frame: app.world.resource(Time).frame });
const frameResult = schema.object({ frame: schema.integer() });

/**
 * The Driver of a served App: paused at first, so it steps only by `app.step`; after
 * `app.resume` it steps about 60 times a second with dt from the Host clock.
 */
export const DriverPlugin: Plugin = definePlugin({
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
            pauseDriver(app);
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
            const state = stateOf(app);
            if (state.timer === undefined) {
              // The first Step after resuming has dt 0, not the time spent paused.
              state.last = undefined;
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
            if (stateOf(app).timer !== undefined) {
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

/** DriverPlugin by address, so Task Pool Workers can import it again. */
export const addressedDriver: AddressedPlugin = {
  module: import.meta.url,
  export: "DriverPlugin",
  plugin: DriverPlugin,
};
