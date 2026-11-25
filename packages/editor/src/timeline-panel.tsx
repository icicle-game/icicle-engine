import { IcicleError } from "@icicle-engine/core/protocol-client";
import type { JSX } from "@solidjs/web";
import { createEffect, createMemo, createSignal, For, onCleanup, Show } from "solid-js";
import type { Session } from "./app-sessions.ts";
import type { Messages } from "./i18n/en-US/index.ts";
import { fmt, m } from "./i18n/i18n.ts";
import { CommandButton, type CommandUi } from "./menu.tsx";
import type { State } from "./state.ts";
import {
  Clapperboard,
  Pause,
  Play,
  Repeat,
  SkipBack,
  SkipForward,
  StepBack,
  StepForward,
  X,
} from "./theme/icons.ts";
import {
  FPS,
  followedSlot,
  frameOf,
  type PoseStatus,
  speeds,
  summaryOf,
  type Timeline,
  type TimelineKeys,
} from "./timeline.ts";
import { IconButton } from "./ui/button.tsx";
import { EmptyState } from "./ui/empty-state.tsx";
import { Select } from "./ui/select.tsx";
import "./timeline-panel.css";

type Unit = State<"seconds" | "frames">;

/**
 * The Edit App's Pose Preview on a timeline, or during Play the selected Animation Player's
 * heaviest Clip, read only. `timeline` is the Edit App's, whose settings Play shares.
 */
export function TimelinePanel(props: {
  session: Session;
  timeline: Timeline | undefined;
  ui: CommandUi;
}): JSX.Element {
  const unit = () => props.timeline?.settings.unit;
  return (
    <div class="icicle-timeline">
      <Show
        when={props.session.timeline}
        keyed
        fallback={<Following session={props.session} unit={unit()} ui={props.ui} />}
      >
        {(timeline) => (
          <Previewing timeline={timeline} ui={props.ui} report={props.session.report} />
        )}
      </Show>
    </div>
  );
}

function Previewing(props: {
  timeline: Timeline;
  ui: CommandUi;
  report: (error: Error) => void;
}): JSX.Element {
  const { timeline: t, report } = props;
  // A closed panel plays nothing.
  onCleanup(() => t.pause());
  // Read with the options, so a Clip picked before they arrive shows once they do. A memo, so the
  // select is set only when this changes, not over the user's pick on every update of the preview.
  const picked = createMemo(() => {
    const clip = t.clip() ?? "";
    return t.clips().includes(clip) ? clip : "";
  });
  return (
    <Show
      when={t.targeted()}
      fallback={<EmptyState icon={<Clapperboard />} title={m().timeline.emptyNoInstance} />}
    >
      <div class="icicle-timeline-header">
        <Select
          label={m().timeline.clipLabel}
          disabled={!t.supported() || t.clips().length === 0}
          value={picked()}
          onChange={(value) => (value === "" ? t.clear() : t.pick(value)).catch(report)}
        >
          <option value="">
            {t.clips().length > 0 ? m().timeline.pickClip : m().timeline.noClips}
          </option>
          <For each={t.clips()}>
            {(c) => (
              <option value={c} translate="no">
                {clipName(c)}
              </option>
            )}
          </For>
        </Select>
        <Transport ui={props.ui} />
        <Select
          label={m().timeline.speedLabel}
          value={String(t.settings.speed.get())}
          onChange={(value) => t.settings.speed.set(Number(value))}
        >
          <For each={speeds}>
            {(s) => <option value={String(s)}>{m().timeline.speed({ value: s })}</option>}
          </For>
        </Select>
        <Readout time={t.sliderTime()} duration={t.duration()} unit={t.settings.unit} />
        <IconButton
          label={m().timeline.clear}
          disabled={!t.supported()}
          onClick={() => t.clear().catch(report)}
        >
          <X />
        </IconButton>
      </div>
      <Sheet
        time={t.sliderTime()}
        duration={t.duration()}
        frames={t.settings.unit.get() === "frames"}
        keys={t.keys()}
        onScrub={t.ready() ? (at) => t.scrub(at).catch(report) : undefined}
      />
      <Show when={t.status()}>
        {(status) => (
          // The engine's own error is data.
          <p role="status" translate={"error" in status() ? "no" : undefined}>
            {poseStatusText(m(), status())}
          </p>
        )}
      </Show>
    </Show>
  );
}

/** Play's Animation Player, followed as the Inspector reads it. */
function Following(props: {
  session: Session;
  unit: Unit | undefined;
  ui: CommandUi;
}): JSX.Element {
  const { session } = props;
  const slot = createMemo(() =>
    followedSlot(session.inspect.components()["icicle.AnimationPlayer"]),
  );
  const clip = createMemo(() => slot()?.clip);
  const [duration, setDuration] = createSignal<number | undefined>(undefined);
  const [keys, setKeys] = createSignal<TimelineKeys | undefined>(undefined);
  createEffect(clip, {
    effect: (ref) => {
      setDuration(undefined);
      setKeys(undefined);
      if (ref === undefined) return;
      session.client.call("animation.clip_keys", { clip: ref }).then(
        ({ duration, targets }) => {
          if (clip() !== ref) return;
          setDuration(duration);
          setKeys({ summary: summaryOf(targets), targets });
        },
        (e) => {
          // shortcut: a Clip still loading shows no keys until the Player's Clip changes; poll if that shows up.
          if (!(e instanceof IcicleError && e.kind === "icicle.bad_state")) session.report(e);
        },
      );
    },
    error: (e) => session.report(e as Error),
  });
  return (
    <Show
      when={slot()}
      fallback={<EmptyState icon={<Clapperboard />} title={m().timeline.emptyNoPlayer} />}
    >
      {(followed) => (
        <>
          <div class="icicle-timeline-header">
            <span class="icicle-timeline-clip" translate="no" title={followed().clip}>
              {clipName(followed().clip)}
            </span>
            <Transport ui={props.ui} />
            <span class="icicle-timeline-badge">{m().timeline.readOnlyInPlay}</span>
            <Readout time={followed().time} duration={duration()} unit={props.unit} />
          </div>
          <Sheet
            time={followed().time}
            duration={duration()}
            frames={props.unit?.get() === "frames"}
            keys={keys()}
          />
        </>
      )}
    </Show>
  );
}

const clipName = (ref: string) => ref.slice(ref.indexOf("#") + 1);

function Transport(props: { ui: CommandUi }): JSX.Element {
  const playing = () => props.ui.commands.get("timeline.playPause").checked?.() ?? false;
  return (
    <div class="icicle-timeline-transport">
      <CommandButton ui={props.ui} id="timeline.toStart">
        <SkipBack />
      </CommandButton>
      <CommandButton ui={props.ui} id="timeline.previousKey">
        <StepBack />
      </CommandButton>
      <CommandButton ui={props.ui} id="timeline.playPause">
        {playing() ? <Pause /> : <Play />}
      </CommandButton>
      <CommandButton ui={props.ui} id="timeline.nextKey">
        <StepForward />
      </CommandButton>
      <CommandButton ui={props.ui} id="timeline.toEnd">
        <SkipForward />
      </CommandButton>
      <CommandButton ui={props.ui} id="timeline.toggleLoop">
        <Repeat />
      </CommandButton>
    </div>
  );
}

/** The time and the Clip's length, in seconds or frames; a click shows the other. */
function Readout(props: {
  time: number | undefined;
  duration: number | undefined;
  unit: Unit | undefined;
}): JSX.Element {
  const frames = () => props.unit?.get() === "frames";
  return (
    <Show when={props.time !== undefined && props.duration !== undefined}>
      <button
        type="button"
        class="icicle-button icicle-timeline-readout"
        data-variant="ghost"
        title={frames() ? m().timeline.showSeconds : m().timeline.showFrames}
        onClick={() => props.unit?.set(frames() ? "seconds" : "frames")}
      >
        {frames()
          ? m().timeline.framesOfTotal({
              frame: frameOf(props.time ?? 0),
              total: frameOf(props.duration ?? 0),
            })
          : m().timeline.secondsOfDuration({
              time: props.time ?? 0,
              duration: props.duration ?? 0,
            })}
      </button>
    </Show>
  );
}

/** Steps between ruler marks, in seconds; the first at least this far apart is used. */
const secondSteps = [0.05, 0.1, 0.25, 0.5, 1, 2, 5, 10, 30, 60];
const frameSteps = [1, 2, 5, 10, 15, 30, 60, 150, 300, 600].map((f) => f / FPS);
const MARK_SPACING = 48;

/** The ruler's height above the rows, and each row's, in px. */
const RULER_HEIGHT = 20;
const ROW_HEIGHT = 20;
/** How far in from the canvas's sides the Clip's ends are, so a key there shows whole. */
const INSET = 6;
/** Half a key's diamond, in px. */
const KEY_SIZE = 4;

/** The x in px of `time` on a canvas `width` px wide. */
export const timeX = (time: number, duration: number, width: number): number =>
  INSET + (time / duration) * (width - 2 * INSET);

/** The y in px of row `row`'s middle, the summary's 0, on the canvas scrolled `scroll` px. */
export const rowY = (row: number, scroll: number): number =>
  RULER_HEIGHT + (row + 0.5) * ROW_HEIGHT - scroll;

/**
 * The dopesheet: the rows' names, and beside them a canvas with the time ruler, each row's keys
 * and the playhead; pressing and dragging on the canvas scrubs. Its keys are the timeline's
 * commands. The names scroll the rows, which the canvas draws as far as it shows.
 */
function Sheet(props: {
  time: number | undefined;
  duration: number | undefined;
  frames: boolean;
  keys: TimelineKeys | undefined;
  onScrub?: ((at: number) => void) | undefined;
}): JSX.Element {
  let canvas: HTMLCanvasElement | undefined;
  let names: HTMLDivElement | undefined;
  let dragging = false;
  const [scroll, setScroll] = createSignal(0);
  const scrubbing = () => props.onScrub !== undefined && props.duration !== undefined;
  const at = (event: PointerEvent) => {
    const box = (event.currentTarget as Element).getBoundingClientRect();
    const inner = box.width - 2 * INSET;
    const share = inner > 0 ? (event.clientX - box.left - INSET) / inner : 0;
    const duration = props.duration ?? 0;
    const t = Math.min(Math.max(share, 0), 1) * duration;
    // Whole frames, the last within the Clip.
    return props.frames ? Math.min(frameOf(t), Math.floor(duration * FPS + 1e-6)) / FPS : t;
  };
  const rows = () =>
    props.keys ? [props.keys.summary, ...props.keys.targets.map((t) => t.times)] : [];
  const draw = () => {
    if (canvas) drawSheet(canvas, props.time, props.duration, props.frames, rows(), scroll());
  };
  createEffect(() => [props.time, props.duration, props.frames, rows(), scroll()] as const, draw);
  const resized = typeof ResizeObserver === "undefined" ? undefined : new ResizeObserver(draw);
  onCleanup(() => resized?.disconnect());
  return (
    <div
      class="icicle-timeline-sheet"
      style={{ "--ruler-height": `${RULER_HEIGHT}px`, "--row-height": `${ROW_HEIGHT}px` }}
    >
      <div
        class="icicle-timeline-names"
        ref={names}
        onScroll={(event) => setScroll(event.currentTarget.scrollTop)}
      >
        <div class="icicle-timeline-corner" />
        <Show when={props.keys}>
          {(keys) => (
            <ul>
              <li>{m().timeline.summaryRow}</li>
              <For each={keys().targets}>
                {(target) => (
                  <li translate="no" title={target.targetPath}>
                    {target.targetPath?.split("/").at(-1) ?? `#${target.target}`}
                  </li>
                )}
              </For>
            </ul>
          )}
        </Show>
      </div>
      {/* biome-ignore lint/a11y/useFocusableInteractive: its tabindex is 0 */}
      <div
        class="icicle-timeline-ruler"
        role="slider"
        tabindex={0}
        aria-label={m().timeline.timeLabel}
        aria-valuemin={0}
        aria-valuemax={props.duration ?? 0}
        aria-valuenow={props.time ?? 0}
        aria-valuetext={
          props.time === undefined ? undefined : m().timeline.timeValue({ seconds: props.time })
        }
        aria-disabled={scrubbing() ? undefined : "true"}
        onPointerDown={(event) => {
          if (!scrubbing() || event.button !== 0) return;
          dragging = true;
          (event.currentTarget as Element).setPointerCapture?.(event.pointerId);
          props.onScrub?.(at(event));
        }}
        onPointerMove={(event) => {
          if (dragging && scrubbing()) props.onScrub?.(at(event));
        }}
        onPointerUp={() => {
          dragging = false;
        }}
        onPointerCancel={() => {
          dragging = false;
        }}
        onWheel={(event) => {
          if (names) names.scrollTop += event.deltaY;
        }}
      >
        <canvas
          ref={(el) => {
            canvas = el;
            resized?.observe(el);
          }}
        />
      </div>
    </div>
  );
}

function drawSheet(
  canvas: HTMLCanvasElement,
  time: number | undefined,
  duration: number | undefined,
  frames: boolean,
  rows: readonly (readonly number[])[],
  scroll: number,
): void {
  const g = canvas.getContext("2d");
  if (!g) return;
  const width = canvas.clientWidth;
  const height = canvas.clientHeight;
  const scale = devicePixelRatio || 1;
  canvas.width = Math.round(width * scale);
  canvas.height = Math.round(height * scale);
  g.setTransform(scale, 0, 0, scale, 0, 0);
  g.clearRect(0, 0, width, height);
  if (!duration || width === 0) return;
  // Colors and type from the theme, read as drawn.
  const style = getComputedStyle(canvas);
  const token = (name: string) => style.getPropertyValue(name).trim();
  const x = (t: number) => Math.round(timeX(t, duration, width)) + 0.5;
  const steps = frames ? frameSteps : secondSteps;
  const step =
    steps.find((s) => (s / duration) * (width - 2 * INSET) >= MARK_SPACING) ??
    (steps.at(-1) as number);
  g.font = `${token("--font-xs")} ${token("--font-mono")}`;
  g.textBaseline = "top";
  g.lineWidth = 1;
  g.strokeStyle = token("--border-subtle");
  g.beginPath();
  g.moveTo(0, RULER_HEIGHT - 0.5);
  g.lineTo(width, RULER_HEIGHT - 0.5);
  g.stroke();
  for (let i = 0; i * step <= duration + 1e-9; i++) {
    const t = i * step;
    g.beginPath();
    g.moveTo(x(t), 0);
    g.lineTo(x(t), RULER_HEIGHT);
    g.stroke();
    g.fillStyle = token("--text-muted");
    const label = frames ? fmt().number(frameOf(t)) : fmt().number(t, { maximumFractionDigits: 2 });
    g.fillText(label, x(t) + 3, 3);
  }
  // The rows under the ruler, those in view alone.
  g.save();
  g.beginPath();
  g.rect(0, RULER_HEIGHT, width, height - RULER_HEIGHT);
  g.clip();
  for (let row = Math.max(0, Math.floor(scroll / ROW_HEIGHT)); row < rows.length; row++) {
    const y = rowY(row, scroll);
    if (y - ROW_HEIGHT / 2 >= height) break;
    g.fillStyle = token(row === 0 ? "--text-primary" : "--text-secondary");
    g.beginPath();
    for (const t of rows[row] ?? []) {
      g.moveTo(x(t), y - KEY_SIZE);
      g.lineTo(x(t) + KEY_SIZE, y);
      g.lineTo(x(t), y + KEY_SIZE);
      g.lineTo(x(t) - KEY_SIZE, y);
      g.closePath();
    }
    g.fill();
  }
  g.restore();
  if (time === undefined) return;
  g.strokeStyle = token("--accent-fg");
  g.lineWidth = 2;
  g.beginPath();
  g.moveTo(x(time), 0);
  g.lineTo(x(time), height);
  g.stroke();
}

function poseStatusText(msg: Messages, status: PoseStatus): string {
  switch (status.kind) {
    case "loading":
      return msg.timeline.loading;
    case "waitingForScene":
      return msg.timeline.waitingForScene;
    case "unsupported":
      return msg.timeline.unsupported;
    case "sceneUnavailable":
      return msg.timeline.sceneUnavailable;
    case "clipReleased":
      return msg.timeline.clipReleased;
    case "clipFailed":
      return msg.timeline.clipFailed({ error: status.error });
    case "failed":
      return status.error;
  }
}
