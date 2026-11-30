import type { Optional } from "@icicle-engine/types";
import type { App } from "./app.ts";
import { defineMethod } from "./inspection-method.ts";
import { type AddressedPlugin, definePlugin, type Plugin } from "./plugin.ts";
import { IcicleError } from "./protocol-client.ts";
import { defineObjectResource, type ObjectResource } from "./resource.ts";
import { worldHash } from "./scene.ts";
import { schema } from "./schema.ts";
import { Time } from "./time.ts";

/**
 * Holds the real-time Driver back: while `ready()` is false, a Driver frame passes without a
 * Step, so a GPU slower than the frames does not pile up submitted frames. Only the real-time
 * Driver asks; `app.step`, run scripts and Headless runs never do, so their Steps never depend on
 * the GPU. Machine state, so never in a World Hash.
 */
export interface FramePacing {
  ready(): boolean;
}
export const FramePacing: ObjectResource<FramePacing> = defineObjectResource<FramePacing>(
  "icicle.FramePacing",
  { state: false },
);

/** Asks the Driver of a paused App for one Redraw at the next frame; machine state, never in a World Hash. */
export interface RedrawRequest {
  request(): void;
}
export const RedrawRequest: ObjectResource<RedrawRequest> = defineObjectResource<RedrawRequest>(
  "icicle.RedrawRequest",
  { state: false },
);

export interface DriveOptions {
  /** Starts paused, stepping only by `app.step` until `app.resume`. */
  readonly paused?: boolean;
  /**
   * Seconds each Step takes, whatever the frame timestamps and Frame Pacing say; real time, at most
   * 0.1 a Step, by default.
   */
  readonly dt?: Optional<number>;
  /** Hears each pause and resume, and why when a Step threw and paused the Driver. */
  readonly onPausedChange?: (paused: boolean, reason?: string) => void;
}

interface Driving {
  paused: boolean;
  dt?: Optional<number>;
  last?: Optional<number>;
  /** Each run of frames has its own number, so a frame requested before a pause never steps. */
  run: number;
  /** The run whose Redraw frame is requested and has not redrawn yet. */
  redrawRun?: Optional<number>;
  requestFrame?: Optional<(callback: (now: number) => void) => unknown>;
  onPausedChange?: Optional<(paused: boolean, reason?: string) => void>;
}

/** Each App's Driver state, created by `drive` or the first `app.pause`. */
const driving = new WeakMap<App, Driving>();
const stateOf = (app: App): Driving => {
  const state = driving.get(app) ?? { paused: false, run: 0 };
  driving.set(app, state);
  return state;
};

/** Whether the Driver has paused `app`; undefined when nothing drives it. */
export const pausedOf = (app: App): Optional<boolean> => driving.get(app)?.paused;

function setPaused(state: Driving, paused: boolean, reason?: string): void {
  if (state.paused === paused) return;
  state.paused = paused;
  state.onPausedChange?.(paused, reason);
}

/** The longest real-time Step in seconds, however long ago the last one was, such as in a page long hidden. */
const maxStep = 0.1;

function loop(app: App, state: Driving): void {
  const mine = ++state.run;
  const { requestFrame } = state;
  if (!requestFrame) return;
  const frame = (now: number) => {
    if (mine !== state.run || state.paused) return;
    const { dt, last } = state;
    // state.last stays, so the next Step's dt covers the frames held back.
    if (dt === undefined && app.world.resource(FramePacing)?.ready() === false) {
      requestFrame(frame);
      return;
    }
    try {
      // In Edit Mode it is the Edit Driver, whose Steps all have dt 0.
      const real = last === undefined ? 0 : Math.min(maxStep, (now - last) / 1000);
      app.step(app.mode === "edit" ? 0 : (dt ?? real));
    } catch (e) {
      const reason = `The Driver paused: a Step failed: ${(e as Error).message}`;
      app.log.write("error", "host", reason);
      setPaused(state, true, reason);
      return;
    }
    state.last = now;
    requestFrame(frame);
  };
  requestFrame(frame);
}

/** Redraws a paused App at the next frame, once however many requests come before it. */
function requestRedraw(app: App): void {
  const state = driving.get(app);
  const requestFrame = state?.requestFrame;
  if (!(state?.paused && requestFrame) || state.redrawRun === state.run) return;
  const mine = state.run;
  state.redrawRun = mine;
  const frame = () => {
    // app.resume and stopDriver start another run, which drops this frame.
    if (mine !== state.run || !state.paused) return;
    if (app.world.resource(FramePacing)?.ready() === false) {
      requestFrame(frame);
      return;
    }
    state.redrawRun = undefined;
    try {
      app.redraw();
    } catch (e) {
      app.log.write(
        "error",
        "host",
        `The Driver could not redraw the paused App: ${(e as Error).message}`,
      );
    }
  };
  requestFrame(frame);
}

const frameOf = (app: App) => ({ frame: app.world.resource(Time).frame });
const frameResult = schema.object({ frame: schema.integer() });

/** Adds `app.pause`, `app.resume` and `app.step`, which control the real-time Driver of `drive`. */
export const DriverPlugin: Plugin = definePlugin({
  name: "icicle.driver",
  register: [
    defineMethod({
      id: "app.pause",
      summary: "Stops the Driver stepping the App; app.step then advances it by hand.",
      effect: "control",
      params: schema.empty(),
      result: frameResult,
      handle: (_, app) => {
        setPaused(stateOf(app), true);
        return frameOf(app);
      },
    }),
    defineMethod({
      id: "app.resume",
      summary: "Lets the Driver step the App in real time again.",
      effect: "control",
      params: schema.empty(),
      result: frameResult,
      handle: (_, app) => {
        const state = stateOf(app);
        if (state.paused) {
          setPaused(state, false);
          // The first Step after resuming has dt 0, not the time spent paused.
          state.last = undefined;
          loop(app, state);
        }
        return frameOf(app);
      },
    }),
    defineMethod({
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
        return {
          frame,
          time: elapsed,
          ...(hash && { worldHash: worldHash(app.world).hash }),
        };
      },
    }),
  ],
});

/** DriverPlugin by address, so Task Pool Workers can import it again. */
export const addressedDriver: AddressedPlugin = {
  module: import.meta.url,
  export: "DriverPlugin",
  plugin: DriverPlugin,
};

/**
 * Steps the started App, which has DriverPlugin, once per frame until paused: as the real-time
 * Driver, with dt from the frame timestamps, or with a fixed `dt`. `requestFrame` calls back once, at the next frame,
 * with a timestamp in milliseconds: `requestAnimationFrame`, or a timer.
 */
export function drive(
  app: App,
  requestFrame: (callback: (now: number) => void) => unknown,
  { paused = false, dt, onPausedChange }: DriveOptions = {},
): void {
  const state = stateOf(app);
  Object.assign(state, { paused, dt, requestFrame, onPausedChange, last: undefined });
  app.world.insertResource(RedrawRequest, { request: () => requestRedraw(app) });
  if (!paused) loop(app, state);
}

/** Stops the App's real-time stepping for good. */
export function stopDriver(app: App): void {
  const state = stateOf(app);
  state.requestFrame = undefined;
  state.paused = true;
  state.run++;
}
