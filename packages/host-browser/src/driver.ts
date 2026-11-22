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

/** Whether each driven App is paused, and the timestamp of its last animation-frame Step. */
const driving = new WeakMap<App, { paused: boolean; last?: number | undefined }>();
const stateOf = (app: App) => {
  const state = driving.get(app) ?? { paused: false };
  driving.set(app, state);
  return state;
};

const frameOf = (app: App) => ({ frame: app.world.resource(Time).frame });
const frameResult = schema.object({ frame: schema.integer() });

const pause = inspectionMethod({
  id: "app.pause",
  summary: "Stops the Driver stepping the App; app.step then advances it by hand.",
  effect: "control",
  params: schema.object({}),
  result: frameResult,
  handle: (_, app) => {
    stateOf(app).paused = true;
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
    // The first frame after resuming steps by 0, not by the time spent paused.
    Object.assign(stateOf(app), { paused: false, last: undefined });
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
    if (!stateOf(app).paused) {
      throw new IcicleError(
        "icicle.bad_state",
        "The App is running; only a paused App steps by hand.",
        { hint: "Call app.pause first." },
      );
    }
    for (let i = 0; i < frames; i++) app.step(dt);
    const { frame, elapsed } = app.world.resource(Time);
    return { frame, time: elapsed, ...(hash && { worldHash: worldHash(app.world).hash }) };
  },
});

/** The real-time Driver's `app.pause`, `app.resume` and `app.step`; a driven App must have it. */
export const DriverPlugin: Plugin = definePlugin({
  name: "icicle.driver",
  build: (app) =>
    void app
      .add(InspectionMethodKind, pause)
      .add(InspectionMethodKind, resume)
      .add(InspectionMethodKind, step),
});

/** DriverPlugin by address, so Task Pool Workers can import it again. */
export const addressedDriver: AddressedPlugin = {
  module: import.meta.url,
  export: "DriverPlugin",
  plugin: DriverPlugin,
};

/**
 * The real-time Driver, which follows the display's refresh: steps the started App every frame,
 * with dt from the frame timestamps, until paused. `requestFrame` is `requestAnimationFrame`.
 */
export function drive(
  app: App,
  requestFrame: (callback: (now: number) => void) => unknown,
  { paused = false }: { paused?: boolean } = {},
): void {
  const state = stateOf(app);
  state.paused = paused;
  const frame = (now: number) => {
    if (!state.paused) {
      // In Edit Mode it is the Edit Driver, whose Steps all have dt 0.
      app.step(state.last === undefined || app.mode === "edit" ? 0 : (now - state.last) / 1000);
      state.last = now;
    }
    requestFrame(frame);
  };
  requestFrame(frame);
}
