import {
  type ComponentValues,
  type EntityInfo,
  type EntityRef,
  IcicleError,
  type InspectionClient,
  type InspectionMethods,
  type PosePreviewState,
} from "@icicle-engine/core/protocol-client";
import { assetRef, fileOf, refPath } from "./asset-path.ts";
import { selfAndAncestors, type TreeEntity } from "./entity-tree.ts";
import { type State, state } from "./state.ts";

const CLIP_KIND = "icicle.animationClip";
const SCENE_INSTANCE = "icicle.SceneInstance";

/** A Clip's key times: each Animation Target's, and `summary`, all of them, ascending, once each. */
export interface TimelineKeys {
  readonly summary: readonly number[];
  readonly targets: InspectionMethods["animation.clip_keys"]["result"]["targets"];
}

export const summaryOf = (targets: TimelineKeys["targets"]): number[] =>
  [...new Set(targets.flatMap((t) => t.times))].sort((a, b) => a - b);

/** The frame rate the timeline counts and steps frames at. */
export const FPS = 30;

export const frameOf = (seconds: number): number => Math.round(seconds * FPS);

export const speeds = [0.25, 0.5, 1, 2] as const;

type Subscribe = (
  entity: EntityRef,
  receive: (result: InspectionMethods["animation.preview_state"]["result"]) => void,
) => Promise<() => void>;

/** Asks for `callback` on the next frame, with the frame's time in ms; returns how to cancel it. */
export type FrameRequest = (callback: (now: number) => void) => () => void;

const animationFrame: FrameRequest = (callback) => {
  // biome-ignore lint/style/noRestrictedGlobals: the Editor page's frames play the preview, not an App's Driver
  const id = requestAnimationFrame(callback);
  // biome-ignore lint/style/noRestrictedGlobals: as above
  return () => cancelAnimationFrame(id);
};

/** How the timeline plays and shows time: kept for the Editor's session, not saved. */
export interface TimelineSettings {
  readonly loop: State<boolean>;
  /** One of `speeds`. */
  readonly speed: State<number>;
  readonly unit: State<"seconds" | "frames">;
}

export const timelineSettings = (): TimelineSettings => ({
  loop: state(true),
  speed: state(1),
  unit: state<"seconds" | "frames">("seconds"),
});

/**
 * The Pose Preview of the targeted Scene Instance in the Edit App, which the timeline picks a Clip
 * for, scrubs and plays: each frame of playing samples the time it reaches, one sample in flight.
 */
export interface Timeline {
  readonly settings: TimelineSettings;
  /** Whether a Scene Instance is targeted. */
  readonly targeted: () => boolean;
  readonly clips: () => readonly string[];
  readonly clip: () => string | undefined;
  readonly duration: () => number | undefined;
  readonly time: () => number | undefined;
  /** The playhead: it follows the latest input, and playing, until the App replies. */
  readonly sliderTime: () => number | undefined;
  readonly ready: () => boolean;
  readonly supported: () => boolean;
  readonly playing: () => boolean;
  /** Whether there is a posed Clip to play and move along. */
  readonly playable: () => boolean;
  /** What the preview waits for, or what went wrong. */
  readonly status: () => PoseStatus | undefined;
  /** The posed Clip's key times, once the App has given them. */
  readonly keys: () => TimelineKeys | undefined;
  /** Without `scene`, reads the instance's own. The same instance and Scene again changes nothing. */
  target(entity: EntityRef | undefined, scene?: string): Promise<void>;
  pick(clip: string): Promise<void>;
  /** Pauses, then poses `time`. */
  scrub(time: number): Promise<void>;
  play(): void;
  pause(): void;
  /** Pauses, then moves `frames` frames from the frame shown, within the Clip. */
  step(frames: number): Promise<void>;
  /** Goes to the Clip's start or end, playing on from there if playing. */
  toStart(): Promise<void>;
  toEnd(): Promise<void>;
  /** Goes to the nearest summary key after or before the time shown; past the last or first, stays. */
  nextKey(): Promise<void>;
  previousKey(): Promise<void>;
  clear(): Promise<void>;
  /** Cancels pending Editor input and playing when leaving Edit Mode. */
  cancelPending(): void;
  /** Retires this App's preview when the Session is replaced. */
  dispose(): void;
}

/** What the Pose Preview waits for, or what went wrong; `error` is the engine's own text. */
export type PoseStatus =
  | { kind: "loading" }
  | { kind: "waitingForScene" }
  | { kind: "unsupported" }
  | { kind: "sceneUnavailable" }
  | { kind: "clipReleased" }
  | { kind: "clipFailed"; error: string }
  | { kind: "failed"; error: string };

const failed = (e: unknown): PoseStatus => ({ kind: "failed", error: (e as Error).message });

const sourceOf = (ref: string) => fileOf(refPath(ref));
const after = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

function ignoreMissingAnimation(e: unknown): void {
  if (!(e instanceof IcicleError && e.kind === "icicle.method_not_found")) throw e;
}

export async function clearPosePreview(client: InspectionClient): Promise<void> {
  await client.call("animation.clear_preview").catch(ignoreMissingAnimation);
}

/**
 * What the timeline targets: the selected Entity where it is a Scene Instance, with its Scene from
 * `components`, else its nearest Scene Instance ancestor in the tree.
 */
export function timelineTarget(
  selected: EntityInfo | undefined,
  components: ComponentValues,
  entities: ReadonlyMap<number, TreeEntity>,
): { entity: number; scene?: string } | undefined {
  if (!selected) return undefined;
  const scene = (components[SCENE_INSTANCE] as { scene?: string | null } | undefined)?.scene;
  if (components[SCENE_INSTANCE]) return { entity: selected.entity, ...(scene && { scene }) };
  const self = entities.get(selected.entity);
  for (const e of self ? selfAndAncestors(self, entities) : []) {
    if (e !== self && e.components.includes(SCENE_INSTANCE)) return { entity: e.entity };
  }
}

/** The slot of an `icicle.AnimationPlayer` value that weighs most of those with a Clip. */
export function followedSlot(player: unknown): { clip: string; time: number } | undefined {
  const {
    clip = [],
    time = [],
    weight = [],
  } = (player ?? {}) as {
    clip?: readonly (string | null)[];
    time?: readonly number[];
    weight?: readonly number[];
  };
  let best: number | undefined;
  for (const [i, ref] of clip.entries()) {
    if (ref && (best === undefined || (weight[i] ?? 0) > (weight[best] ?? 0))) best = i;
  }
  return best === undefined ? undefined : { clip: clip[best] as string, time: time[best] ?? 0 };
}

export function timeline(
  client: InspectionClient,
  subscribe: Subscribe,
  {
    instance,
    settings = timelineSettings(),
    frame = animationFrame,
  }: { instance?: string; settings?: TimelineSettings; frame?: FrameRequest } = {},
): Timeline {
  const availableClips = state<readonly string[]>([]);
  const snapshot = state<PosePreviewState | undefined>(undefined);
  const problem = state<PoseStatus | undefined>(undefined);
  const subscriptionError = state<PoseStatus | undefined>(undefined);
  const picking = state<string | undefined>(undefined);
  const sliding = state<number | undefined>(undefined);
  const playing = state(false);
  const playTime = state(0);
  const keys = state<TimelineKeys | undefined>(undefined);
  /** The Clip whose keys are asked for or shown: a reply for another is dropped. */
  let keyed: string | undefined;
  const pose = () => {
    const state = snapshot.get();
    if (state?.preview?.entity === state?.instance?.entity) return state?.preview ?? undefined;
  };
  const clip = () => picking.get() ?? pose()?.clip;
  const ready = () => snapshot.get()?.instance?.state === "ready";
  const time = () => (picking.get() === undefined ? pose()?.time : undefined);
  const duration = () => (picking.get() === undefined ? pose()?.duration : undefined);
  const sliderTime = () => (playing.get() ? playTime.get() : (sliding.get() ?? time()));
  const playable = () => ready() && duration() !== undefined && !disposed;
  const targetedEntity = state<EntityRef | undefined>(undefined);
  let entity: EntityRef | undefined;
  let scene: string | undefined;
  let stop: (() => void) | undefined;
  let selection = 0;
  let asked = 0;
  let request = 0;
  let disposed = false;
  let stopFrames: (() => void) | undefined;
  /** The sample asked for while one is in flight: only the latest is sent after it. */
  let queued: { ref: string; at: number; mine: number } | undefined;
  let sending = false;

  function pause(): void {
    stopFrames?.();
    stopFrames = undefined;
    playing.set(false);
  }

  function cancel(): void {
    pause();
    request++;
    picking.set(undefined);
    sliding.set(undefined);
    problem.set(undefined);
  }

  function detach(): void {
    selection++;
    stop?.();
    stop = undefined;
    cancel();
    snapshot.set(undefined);
    availableClips.set([]);
    keyed = undefined;
    keys.set(undefined);
    subscriptionError.set(undefined);
  }

  async function clear(): Promise<void> {
    if (disposed) return;
    cancel();
    await clearPosePreview(client);
  }

  async function readScene(target: EntityRef): Promise<string | undefined> {
    const read = await client
      .call("world.get_components", { entity: target, components: [SCENE_INSTANCE] })
      .catch(() => undefined);
    return (
      (read?.components[SCENE_INSTANCE] as { scene?: string | null } | undefined)?.scene ??
      undefined
    );
  }

  async function target(target: EntityRef | undefined, given?: string): Promise<void> {
    if (disposed) return;
    const mine = ++asked;
    const read = given ?? (target === undefined ? undefined : await readScene(target));
    if (mine !== asked || (target === entity && read === scene && target !== undefined)) return;
    const previous = typeof entity === "number" ? entity : snapshot.get()?.instance?.entity;
    const changedEntity = target !== entity;
    detach();
    entity = target;
    targetedEntity.set(target);
    scene = read;
    const current = selection;
    if (changedEntity && previous !== undefined) {
      try {
        await client.call("animation.clear_preview_for", {
          entity: previous,
          ...(instance !== undefined && { instance }),
        });
      } catch (e) {
        if (current === selection) ignoreMissingAnimation(e);
      }
    }
    if (current !== selection || target === undefined) return;
    const listening = subscribe(target, ({ updates }) => {
      if (current !== selection || !updates[0]) return;
      snapshot.set(updates[0]);
      readKeys(pose()?.clip);
    }).then(
      (end) => {
        if (current === selection) stop = end;
        else end();
      },
      (e) => {
        if (current !== selection) return;
        subscriptionError.set(
          e instanceof IcicleError && e.kind === "icicle.invalid_params" && e.path === "method"
            ? { kind: "unsupported" }
            : failed(e),
        );
      },
    );
    if (read !== undefined) {
      try {
        const { assets } = await client.call("asset.file", { path: sourceOf(read) });
        if (current === selection)
          availableClips.set(
            assets.filter((a) => a.kind === CLIP_KIND).map((a) => assetRef(a.kind, a.path)),
          );
      } catch (e) {
        if (current === selection) throw e;
      }
    }
    await listening;
  }

  function readKeys(ref: string | undefined): void {
    if (ref === keyed) return;
    keyed = ref;
    keys.set(undefined);
    if (ref === undefined) return;
    client.call("animation.clip_keys", { clip: ref }).then(
      ({ targets }) => {
        if (keyed === ref) keys.set({ summary: summaryOf(targets), targets });
      },
      (e) => {
        if (keyed === ref) problem.set(failed(e));
      },
    );
  }

  /** Goes to the summary key nearest the time shown in `direction`, if there is one. */
  async function toKey(direction: 1 | -1): Promise<void> {
    const from = sliderTime() ?? 0;
    const summary = keys.get()?.summary ?? [];
    const key = direction > 0 ? summary.find((t) => t > from) : summary.findLast((t) => t < from);
    if (key !== undefined) await seek(key);
  }

  /** Samples `at`, or, with a sample in flight, sends the latest asked for once it is answered. */
  async function sample(ref: string, at: number, mine: number): Promise<void> {
    if (entity === undefined || mine !== request) return;
    sliding.set(at);
    queued = { ref, at, mine };
    if (sending) return;
    sending = true;
    let last = mine;
    try {
      while (queued) {
        const next = queued;
        queued = undefined;
        if (entity === undefined || next.mine !== request) continue;
        last = next.mine;
        try {
          await client.call("animation.preview", { entity, clip: next.ref, time: next.at });
        } catch (e) {
          if (next.mine === request) problem.set(failed(e));
        }
      }
    } finally {
      sending = false;
      if (last === request) sliding.set(undefined);
    }
  }

  async function scrub(at: number): Promise<void> {
    pause();
    const ref = pose()?.clip;
    if (disposed || !ready() || ref === undefined || picking.get() !== undefined) return;
    problem.set(undefined);
    await sample(ref, at, ++request);
  }

  /** Goes to `at`: playing goes on from there. */
  async function seek(at: number): Promise<void> {
    if (playing.get()) playTime.set(at);
    else await scrub(at);
  }

  function play(): void {
    const ref = pose()?.clip;
    const end = duration();
    if (playing.get() || !playable() || ref === undefined || end === undefined) return;
    const from = sliderTime() ?? 0;
    playTime.set(from >= end ? 0 : from);
    playing.set(true);
    problem.set(undefined);
    const mine = ++request;
    let last: number | undefined;
    const tick = (now: number) => {
      const dt = last === undefined ? 0 : (now - last) / 1000;
      last = now;
      let t = playTime.get() + dt * settings.speed.get();
      const ended = !settings.loop.get() && t >= end;
      if (ended) t = end;
      else if (t >= end) t = end > 0 ? t % end : 0;
      playTime.set(t);
      void sample(ref, t, mine);
      if (ended) pause();
      else stopFrames = frame(tick);
    };
    stopFrames = frame(tick);
  }

  return {
    settings,
    targeted: () => targetedEntity.get() !== undefined,
    clips: () => {
      const clips = availableClips.get();
      const ref = pose()?.clip;
      return ref === undefined || clips.includes(ref) ? clips : [...clips, ref];
    },
    clip,
    ready,
    supported: () => !subscriptionError.get(),
    time,
    duration,
    sliderTime,
    playing: playing.get,
    playable,
    keys: keys.get,
    status: () => {
      const instance = snapshot.get()?.instance;
      const problems = problem.get() ?? subscriptionError.get();
      if (problems || instance?.state !== "unavailable") return problems;
      return instance.reason
        ? { kind: "failed", error: instance.reason }
        : { kind: "sceneUnavailable" };
    },
    target,
    async pick(ref) {
      if (disposed || entity === undefined || subscriptionError.get()) return;
      pause();
      const mine = ++request;
      picking.set(ref);
      sliding.set(undefined);
      problem.set({ kind: "loading" });
      try {
        await client.call("asset.load", { ref });
        while (mine === request) {
          const info = await client.call("asset.info", { ref });
          if (mine !== request) return;
          if (info.state === "failed") {
            problem.set({ kind: "clipFailed", error: String(info.error) });
            return;
          }
          if (info.state === "released") {
            problem.set({ kind: "clipReleased" });
            return;
          }
          if (info.state === "ready") break;
          await after(16);
        }
        while (mine === request) {
          const state = snapshot.get();
          if (subscriptionError.get() || (state && state.instance?.state !== "loading")) break;
          problem.set({ kind: "waitingForScene" });
          await after(16);
        }
        if (mine !== request) return;
        problem.set(undefined);
        if (ready()) await sample(ref, 0, mine);
      } catch (e) {
        if (mine === request) problem.set(failed(e));
      } finally {
        if (mine === request) picking.set(undefined);
      }
    },
    scrub,
    play,
    pause,
    async step(frames) {
      const end = duration();
      if (end === undefined) return;
      const at = (frameOf(sliderTime() ?? 0) + frames) / FPS;
      await scrub(Math.min(Math.max(at, 0), end));
    },
    toStart: () => seek(0),
    async toEnd() {
      const end = duration();
      if (end !== undefined) await seek(end);
    },
    nextKey: () => toKey(1),
    previousKey: () => toKey(-1),
    clear,
    cancelPending: cancel,
    dispose() {
      disposed = true;
      detach();
    },
  };
}
