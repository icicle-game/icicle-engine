import type { CommandRegistry } from "./commands/registry.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { EDITED_APP } from "./panels.ts";
import type { EditorState } from "./protocol.ts";

/** The App Play In Editor runs, made from the edited App's World and dropped on Stop. */
export const PLAY_APP = "play";

export type PlayState = EditorState["play"];

/** How often the Play clock is read, in milliseconds: the label shows tenths of a second. */
const CLOCK_MS = 100;

export interface PlayOptions {
  /** Calls a method of the App `appId` or of its Host. */
  readonly call: (appId: string, method: string, params?: unknown) => Promise<unknown>;
  /** Hears each change of the Play state or clock. */
  readonly changed: () => void;
  /**
   * Hears that Play is about to start or stop, such as to cancel the gestures under way; the Play
   * App is made once its promise resolves.
   */
  readonly leaving: () => Promise<void>;
  /** Hears the Play App start and stop. */
  readonly started?: () => void;
  readonly stopped?: () => void;
}

/**
 * Play In Editor: Play makes the Play App from main's World with `host.create_app`, Stop drops it
 * with `host.dispose_app`, leaving main as it was; Pause, Resume and Step drive the Play App.
 */
export function createPlay({ call, changed, leaving, started, stopped }: PlayOptions) {
  let state: PlayState = "stopped";
  let clock = { time: 0, frame: 0 };
  /** A start or stop under way, which other runs of play.toggle wait out. */
  let busy = false;
  let polled = Number.NEGATIVE_INFINITY;
  let polling = false;

  const set = (next: PlayState) => {
    if (next === state) return;
    const was = state;
    state = next;
    if (was === "stopped") started?.();
    if (next === "stopped") stopped?.();
    changed();
  };
  const whilePlaying = () =>
    state === "stopped" ? (m: Messages) => m.commands.availableWhilePlaying : undefined;

  async function stop(): Promise<undefined> {
    busy = true;
    // Not awaited: a Play App that answers no more must still stop.
    void leaving();
    try {
      await call(EDITED_APP, "host.dispose_app", { appId: PLAY_APP });
    } finally {
      busy = false;
      set("stopped");
    }
    return undefined;
  }

  return {
    get state(): PlayState {
      return state;
    },
    /** The Play App's simulated seconds and Steps, as last read. */
    get clock(): { readonly time: number; readonly frame: number } {
      return clock;
    },

    /** Once an Editor frame: reads the Play clock; a Play App gone from the Host stops Play. */
    frame(now: number): void {
      if (state === "stopped" || busy || polling || now - polled < CLOCK_MS) return;
      polled = now;
      polling = true;
      call(PLAY_APP, "app.info", {})
        .then((info) => {
          const { time, frame } = info as { time: number; frame: number };
          if (state === "stopped" || (time === clock.time && frame === clock.frame)) return;
          clock = { time, frame };
          changed();
        })
        .catch(() => {
          if (!busy) set("stopped");
        })
        .finally(() => {
          polling = false;
        });
    },

    register(registry: CommandRegistry): void {
      registry.register({
        id: "play.toggle",
        title: (m) => (state === "stopped" ? m.commands.playToggle : m.commands.playStop),
        description: (m) => (state === "stopped" ? undefined : m.commands.playStopDescription),
        icon: "play",
        async run(): Promise<undefined> {
          if (busy) return undefined;
          if (state !== "stopped") return stop();
          busy = true;
          try {
            await leaving();
            await call(EDITED_APP, "host.create_app", {
              appId: PLAY_APP,
              mode: "play",
              sceneFrom: EDITED_APP,
            });
          } finally {
            busy = false;
          }
          clock = { time: 0, frame: 0 };
          polled = Number.NEGATIVE_INFINITY;
          set("running");
          return undefined;
        },
      });
      registry.register({
        id: "play.pause",
        title: (m) => m.commands.playPause,
        icon: "pause",
        enabled: whilePlaying,
        checked: () => state === "paused",
        async run() {
          const pausing = state === "running";
          await call(PLAY_APP, pausing ? "app.pause" : "app.resume", {});
          set(pausing ? "paused" : "running");
          return undefined;
        },
      });
      registry.register({
        id: "play.step",
        title: (m) => m.commands.playStep,
        icon: "step",
        enabled: whilePlaying,
        async run() {
          if (state === "running") {
            await call(PLAY_APP, "app.pause", {});
            set("paused");
          }
          const stepped = (await call(PLAY_APP, "app.step", {})) as { time: number; frame: number };
          clock = { time: stepped.time, frame: stepped.frame };
          changed();
          return undefined;
        },
      });
    },
  };
}

export type Play = ReturnType<typeof createPlay>;
