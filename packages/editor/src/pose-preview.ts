import {
  type EntityRef,
  IcicleError,
  type InspectionClient,
} from "@icicle-engine/core/protocol-client";
import { type ReadonlySignal, signal } from "@preact/signals";

const CLIP_KIND = "icicle.animationClip";

/** The Pose Preview of the selected Scene Instance in the Edit App: its Clips, and the one posed. */
export interface PosePreview {
  /** The targeted Scene Instance's Animation Clips, by reference, in its source file's import order. */
  readonly clips: ReadonlySignal<readonly string[]>;
  /** The Clip picked. */
  readonly clip: ReadonlySignal<string | undefined>;
  /** The picked Clip's duration in seconds, once it is ready. */
  readonly duration: ReadonlySignal<number | undefined>;
  /** The time the pose shown was sampled at, in seconds. */
  readonly time: ReadonlySignal<number | undefined>;
  /** What the preview waits for, or what went wrong; empty when neither. */
  readonly status: ReadonlySignal<string>;
  /** Targets the Scene Instance `entity` of the Scene reference `scene`, or none. */
  target(entity: EntityRef | undefined, scene?: string): Promise<void>;
  /** Loads the Clip `clip` of the target and poses its start. */
  pick(clip: string): Promise<void>;
  /** Poses the picked Clip at `time` seconds. */
  scrub(time: number): Promise<void>;
  /** Puts back the pose the preview changed and forgets the Clip. */
  clear(): Promise<void>;
}

/** The Asset Path of the source file the reference `ref` imports from. */
const sourceOf = (ref: string) => ref.slice(ref.indexOf(":") + 1).split("#", 1)[0] as string;

const after = (ms: number) => new Promise((resolve) => setTimeout(resolve, ms));

export function posePreview(client: InspectionClient): PosePreview {
  const clips = signal<readonly string[]>([]);
  const clip = signal<string | undefined>(undefined);
  const duration = signal<number | undefined>(undefined);
  const time = signal<number | undefined>(undefined);
  const status = signal("");
  let entity: EntityRef | undefined;
  /** Counts the requests; only the last one's reply is shown. */
  let asked = 0;
  /** Whether a pose was asked for since the last clear. */
  let posed = false;

  async function scrub(at: number): Promise<void> {
    const ref = clip.value;
    if (entity === undefined || ref === undefined) return;
    const mine = ++asked;
    posed = true;
    try {
      const sampled = await client.call("animation.preview", { entity, clip: ref, time: at });
      if (mine !== asked) return;
      duration.value = sampled.duration;
      time.value = sampled.time;
      status.value = "";
    } catch (e) {
      // The App keeps the pose of the last preview that succeeded.
      if (mine === asked) status.value = (e as Error).message;
    }
  }

  async function clear(): Promise<void> {
    ++asked;
    clip.value = duration.value = time.value = undefined;
    status.value = "";
    if (!posed) return;
    posed = false;
    await client.call("animation.clear_preview", {}).catch((e) => {
      // An App without the method posed nothing.
      if (!(e instanceof IcicleError && e.kind === "icicle.method_not_found")) throw e;
    });
  }

  return {
    clips,
    clip,
    duration,
    time,
    status,
    async target(target, scene) {
      entity = target;
      clips.value = [];
      const clearing = clear();
      const mine = asked;
      await clearing;
      if (mine !== asked || scene === undefined) return;
      const { assets } = await client.call("asset.file", { path: sourceOf(scene) });
      if (mine !== asked) return;
      clips.value = assets.filter((a) => a.kind === CLIP_KIND).map((a) => `${a.kind}:${a.path}`);
    },
    async pick(ref) {
      const mine = ++asked;
      clip.value = ref;
      duration.value = time.value = undefined;
      status.value = "Loading the Clip…";
      await client.call("asset.load", { ref });
      // The load takes effect at an Edit Step.
      let info = await client.call("asset.info", { ref });
      while (info.state === "loading" && mine === asked) {
        await after(16);
        info = await client.call("asset.info", { ref });
      }
      if (mine !== asked) return;
      if (info.state === "failed") {
        status.value = `The Clip failed to load: ${info.error}`;
        return;
      }
      await scrub(0);
    },
    scrub,
    clear,
  };
}
