/** The Profiler panel: the shown App's frame history, the selected frame's summary, its timeline and its tables. */
import type { JSX } from "@solidjs/web";
import { createEffect, createMemo, createSignal, For, onSettled, Show } from "solid-js";
import "./profiler-panel.css";
import type { Messages } from "./i18n/en-US/index.ts";
import { fmt, m } from "./i18n/i18n.ts";
import { CommandButton, type CommandUi } from "./menu.tsx";
import {
  cpuGroups,
  fitView,
  type ProfiledFrame,
  type Profiler,
  panView,
  type SystemRow,
  systemRows,
  type TimelineLayout,
  type TimelineThread,
  type TimelineView,
  timelineLayout,
  zoomView,
} from "./profiler.ts";
import type { State } from "./state.ts";
import {
  Activity,
  ArrowRightToLine,
  Circle,
  Download,
  Info,
  Layers,
  Trash2,
} from "./theme/icons.ts";
import { Banner } from "./ui/banner.tsx";
import { Button } from "./ui/button.tsx";
import { EmptyLine, EmptyState } from "./ui/empty-state.tsx";
import { Select } from "./ui/select.tsx";

/** The panel's tab shown; the Editor keeps it while it runs. */
export type ProfilerTab = "timeline" | "systems" | "gpu";

const ms = (value: number, digits: number) =>
  fmt().unit(value, "millisecond", {
    minimumFractionDigits: digits,
    maximumFractionDigits: digits,
  });

const selectedFrame = (p: Profiler): ProfiledFrame | undefined => {
  const step = p.selected();
  return p.frames().find((f) => f.step === step);
};

/** CSS px a frame's bar takes, the gap after it included, and the history's height. */
const BAR = 4;
const HEIGHT = 72;

/**
 * Which frames the history shows, `start` to before `end`, with room for `room`: the newest while
 * live, else the window that ended at `end` before, moved only as far as keeps `selected` (an
 * index, -1 for none) in view.
 */
export function historyWindow(o: {
  count: number;
  room: number;
  selected: number;
  live: boolean;
  end: number;
}): { start: number; end: number } {
  const { count, room, selected } = o;
  let end = o.live ? count : Math.min(o.end, count);
  if (!o.live && selected >= 0) {
    if (selected >= end) end = selected + 1;
    else if (selected < end - room) end = selected + room;
  }
  end = Math.min(count, Math.max(end, Math.min(room, count)));
  return { start: Math.max(0, end - room), end };
}

const groups = [
  ["fixed", "chart-fixed"],
  ["simulation", "chart-simulation"],
  ["render", "chart-render"],
] as const;

/**
 * A canvas drawn at its box's width in the theme's colors: both watched as signals, and its draws
 * made at most once a display frame. Call it in a component.
 */
function canvasSurface(box: () => HTMLElement, canvas: () => HTMLCanvasElement) {
  const [width, setWidth] = createSignal(0);
  const [theme, setTheme] = createSignal(0);
  /** Cancels the draw asked for and not yet made. */
  let cancelDraw: (() => void) | undefined;
  /** The window the canvas is in now: the Editor's, or a popout's. */
  const win = () => (canvas().isConnected ? canvas().ownerDocument.defaultView : null);
  // Watches the box's width, and the theme's colors: a chosen theme, or the OS's.
  onSettled(() => {
    const doc = box().ownerDocument;
    const resized = new ResizeObserver(() => setWidth(box().clientWidth));
    resized.observe(box());
    const recolor = () => setTheme((n) => n + 1);
    const chosen = new MutationObserver(recolor);
    chosen.observe(doc.documentElement, { attributes: true, attributeFilter: ["data-theme"] });
    const scheme = doc.defaultView?.matchMedia("(prefers-color-scheme: light)");
    scheme?.addEventListener("change", recolor);
    return () => {
      cancelDraw?.();
      resized.disconnect();
      chosen.disconnect();
      scheme?.removeEventListener("change", recolor);
    };
  });
  return {
    width,
    theme,
    /** Draws when the next display frame comes, in place of a draw asked for before. */
    later(draw: () => void) {
      cancelDraw?.();
      const view = win();
      const frame = view?.requestAnimationFrame(draw);
      cancelDraw = frame === undefined ? undefined : () => view?.cancelAnimationFrame(frame);
    },
    /** The cleared canvas sized `width` by `height` CSS px, and the theme's tokens by name. */
    begin(width: number, height: number) {
      const ctx = canvas().getContext("2d");
      // A hidden panel's canvas is out of the page: it draws once back, at its size then.
      const view = win();
      if (!view || !ctx || width === 0) return undefined;
      const ratio = view.devicePixelRatio || 1;
      canvas().width = Math.round(width * ratio);
      canvas().height = Math.round(height * ratio);
      ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
      ctx.clearRect(0, 0, width, height);
      const style = view.getComputedStyle(canvas());
      const token = (name: string) => style.getPropertyValue(`--${name}`).trim();
      return { ctx, token };
    },
  };
}

/** A bar per frame, newest right, stacked by CPU group with a GPU mark; a click selects one. */
function FrameHistory(props: { profiler: Profiler }): JSX.Element {
  const p = props.profiler;
  let box!: HTMLDivElement;
  let canvas!: HTMLCanvasElement;
  const surface = canvasSurface(
    () => box,
    () => canvas,
  );
  const width = surface.width;
  const [tooltip, setTooltip] = createSignal<string>();
  /** The frames drawn last. */
  let shown = { start: 0, end: 0 };

  const draw = (d: {
    frames: readonly ProfiledFrame[];
    selected: number | undefined;
    live: boolean;
    width: number;
    guides: readonly (readonly [string, number])[];
  }) => {
    const drawn = surface.begin(d.width, HEIGHT);
    if (!drawn) return;
    const { ctx, token } = drawn;
    const selected = d.frames.findIndex((f) => f.step === d.selected);
    shown = historyWindow({
      count: d.frames.length,
      room: Math.floor((d.width + 1) / BAR),
      selected,
      live: d.live,
      end: shown.end,
    });
    const visible = d.frames.slice(shown.start, shown.end);
    const top = Math.min(
      100,
      Math.max(1000 / 30, ...visible.map((f) => Math.max(f.wallMs, f.gpu?.ms ?? 0))),
    );
    const y = (value: number) => HEIGHT - Math.min(value / top, 1) * HEIGHT;
    const x = (i: number) => d.width - (shown.end - i) * BAR + 1;
    visible.forEach((f, k) => {
      const left = x(shown.start + k);
      const times = cpuGroups(f);
      let sum = 0;
      for (const [group, color] of groups) {
        const from = y(sum);
        sum += times[group];
        ctx.fillStyle = token(color);
        ctx.fillRect(left, y(sum), BAR - 1, from - y(sum));
      }
      if (f.gpu) {
        ctx.fillStyle = token("chart-gpu");
        ctx.fillRect(left, Math.max(0, y(f.gpu.ms) - 2), BAR - 1, 2);
      }
    });
    ctx.strokeStyle = token("border-strong");
    ctx.fillStyle = token("text-muted");
    ctx.font = `10px ${token("font-ui")}`;
    ctx.setLineDash([2, 2]);
    for (const [label, at] of d.guides) {
      const line = Math.round(y(at)) + 0.5;
      ctx.beginPath();
      ctx.moveTo(0, line);
      ctx.lineTo(d.width, line);
      ctx.stroke();
      // Above its line, or below it where the line is at the top.
      ctx.fillText(label, 2, line < 12 ? line + 11 : line - 2);
    }
    if (selected >= shown.start && selected < shown.end) {
      ctx.fillStyle = token("accent-fg");
      ctx.fillRect(x(selected) + 1, 0, 1, HEIGHT);
    }
  };

  // New frames come each Step: drawn at most once a display frame.
  createEffect(
    () => ({
      frames: p.frames(),
      selected: p.selected(),
      live: p.live.get(),
      width: width(),
      theme: surface.theme(),
      guides: [
        [m().profiler.fps({ fps: 60 }), 1000 / 60],
        [m().profiler.fps({ fps: 30 }), 1000 / 30],
      ] as const,
    }),
    (d) => surface.later(() => draw(d)),
  );

  /** The frame whose bar is at `offsetX`, if any. */
  const frameAt = (offsetX: number) => {
    const fromRight = Math.max(1, Math.ceil((width() - offsetX) / BAR));
    const i = shown.end - fromRight;
    return i >= shown.start ? p.frames()[i] : undefined;
  };

  return (
    // biome-ignore lint/a11y/useSemanticElements: a group of the bars, which the canvas draws.
    <div
      class="icicle-profiler-history"
      role="group"
      tabindex="0"
      aria-label={m().profiler.historyLabel}
      title={tooltip()}
      ref={box}
    >
      <canvas
        ref={canvas}
        style={{ height: `${HEIGHT}px` }}
        onClick={(e) => {
          const f = frameAt(e.offsetX);
          if (f) p.select(f.step);
        }}
        onMouseMove={(e) => {
          const f = frameAt(e.offsetX);
          setTooltip(
            f &&
              m().profiler.historyTooltip({
                step: fmt().number(f.step),
                cpu: ms(f.wallMs, 1),
                gpu: f.gpu ? ms(f.gpu.ms, 1) : m().profiler.unavailable,
              }),
          );
        }}
        onMouseLeave={() => setTooltip(undefined)}
      />
    </div>
  );
}

/** CSS px a Timeline row takes. */
const ROW = 18;

const threadName = (thread: TimelineThread) =>
  thread === "app"
    ? m().profiler.threads.app
    : thread === "gpu"
      ? m().profiler.threads.gpu
      : m().profiler.threads.worker({ n: thread });

/** `text` cut with an ellipsis to fit `width` px, or nothing where not even that fits. */
function fitText(ctx: CanvasRenderingContext2D, text: string, width: number): string {
  if (ctx.measureText(text).width <= width) return text;
  for (let n = text.length - 1; n > 0; n--) {
    const cut = `${text.slice(0, n)}…`;
    if (ctx.measureText(cut).width <= width) return cut;
  }
  return "";
}

/**
 * The frame's spans by thread and its GPU work after them, from where it was submitted: the wheel
 * zooms about the cursor, a drag pans, a double-click fits it again, and so does another frame.
 */
function Timeline(props: { frame: ProfiledFrame }): JSX.Element {
  let box!: HTMLDivElement;
  let canvas!: HTMLCanvasElement;
  const surface = canvasSurface(
    () => box,
    () => canvas,
  );
  const [zoomed, setZoomed] = createSignal<{ step: number; view: TimelineView }>();
  const view = () => {
    const z = zoomed();
    return z?.step === props.frame.step ? z.view : fitView;
  };
  const setView = (v: TimelineView) => setZoomed({ step: props.frame.step, view: v });
  const layout = createMemo(() => timelineLayout(props.frame, surface.width(), view()));
  const [tooltip, setTooltip] = createSignal<string>();
  /** Where the drag was last, while one is on. */
  let dragX: number | undefined;

  const draw = (l: TimelineLayout, width: number) => {
    const drawn = surface.begin(width, l.rows * ROW);
    if (!drawn) return;
    const { ctx, token } = drawn;
    ctx.fillStyle = token("border-subtle");
    for (const t of l.tracks.slice(1)) ctx.fillRect(0, t.row * ROW, width, 1);
    ctx.font = `10px ${token("font-ui")}`;
    for (const bar of l.bars) {
      const y = bar.row * ROW + 2;
      ctx.fillStyle = token(`chart-${bar.group}`);
      ctx.fillRect(bar.x, y, Math.max(1, bar.width), ROW - 3);
      if (!bar.label || !bar.name) continue;
      // Its visible part, so a bar half off the left edge shows its name too.
      const left = Math.max(bar.x, 0);
      ctx.fillStyle = token("bg-panel");
      ctx.fillText(fitText(ctx, bar.name, bar.x + bar.width - left - 6), left + 3, y + 11);
    }
  };
  createEffect(
    () => ({ layout: layout(), width: surface.width(), theme: surface.theme() }),
    (d) => surface.later(() => draw(d.layout, d.width)),
  );

  const barAt = (x: number, y: number) =>
    layout().bars.findLast(
      (b) => b.row === Math.floor(y / ROW) && x >= b.x && x < b.x + Math.max(1, b.width),
    );
  const ms2 = (value: number) => ms(value, 2);

  return (
    <div class="icicle-profiler-timeline">
      <div class="icicle-profiler-tracks">
        <For each={layout().tracks}>
          {(track) => (
            <div class="icicle-profiler-track" style={{ height: `${track.rows * ROW}px` }}>
              {threadName(track.thread)}
              <Show when={track.thread === "gpu"}>
                <span
                  role="img"
                  title={m().profiler.gpuAligned}
                  aria-label={m().profiler.gpuAligned}
                >
                  <Info />
                </span>
              </Show>
            </div>
          )}
        </For>
      </div>
      <div class="icicle-profiler-lanes" ref={box} title={tooltip()}>
        <canvas
          ref={canvas}
          role="img"
          aria-label={m().profiler.timelineLabel}
          style={{ height: `${layout().rows * ROW}px` }}
          onWheel={(e) => {
            e.preventDefault();
            const by = Math.exp(-e.deltaY * 0.002);
            setView(zoomView(view(), layout().totalMs, surface.width(), e.offsetX, by));
          }}
          onPointerDown={(e) => {
            if (e.button === 0) dragX = e.clientX;
          }}
          onPointerUp={() => {
            dragX = undefined;
          }}
          onPointerMove={(e) => {
            if (dragX !== undefined && e.buttons & 1) {
              const dx = e.clientX - dragX;
              dragX = e.clientX;
              setView(panView(view(), layout().totalMs, surface.width(), dx));
              return;
            }
            dragX = undefined;
            const bar = barAt(e.offsetX, e.offsetY);
            setTooltip(
              bar &&
                (bar.name
                  ? m().profiler.spanTooltip({
                      system: bar.name,
                      schedule: bar.detail ?? "",
                      thread: threadName(bar.thread),
                      ms: ms2(bar.ms),
                    })
                  : m().profiler.gpuFrameTooltip({ ms: ms2(bar.ms) })),
            );
          }}
          onPointerLeave={() => {
            dragX = undefined;
            setTooltip(undefined);
          }}
          onDblClick={() => setView(fitView)}
        />
      </div>
    </div>
  );
}

/** A table's column; its cells are data, Project names or numbers Intl formats, never translated. */
type Column<Row> = {
  readonly title: (msg: Messages) => string;
  readonly text: (row: Row) => string;
};

const systemColumns: readonly (Column<SystemRow> & { key: keyof SystemRow })[] = [
  { key: "system", title: (msg) => msg.profiler.columns.system, text: (r) => r.system },
  {
    key: "schedule",
    title: (msg) => msg.profiler.columns.schedule,
    text: (r) => r.schedule,
  },
  { key: "calls", title: (msg) => msg.profiler.columns.calls, text: (r) => fmt().number(r.calls) },
  { key: "totalMs", title: (msg) => msg.profiler.columns.total, text: (r) => ms(r.totalMs, 2) },
  {
    key: "averageMs",
    title: (msg) => msg.profiler.columns.average,
    text: (r) => ms(r.averageMs, 2),
  },
  { key: "maxMs", title: (msg) => msg.profiler.columns.max, text: (r) => ms(r.maxMs, 2) },
];

/** The Systems that ran in the selected frame, or in every frame recorded, sortable by column. */
function SystemsTable(props: { profiler: Profiler }): JSX.Element {
  const [scope, setScope] = createSignal<"frame" | "all">("frame");
  const [sort, setSort] = createSignal<{ key: keyof SystemRow; descending: boolean }>({
    key: "totalMs",
    descending: true,
  });
  const rows = createMemo(() => {
    const frame = selectedFrame(props.profiler);
    const over = scope() === "all" ? props.profiler.frames() : frame ? [frame] : [];
    const { key, descending } = sort();
    const sorted = systemRows(over).sort((a, b) => {
      const [x, y] = [a[key], b[key]];
      return typeof x === "string" ? x.localeCompare(y as string) : x - (y as number);
    });
    return descending ? sorted.reverse() : sorted;
  });
  const sortBy = (key: keyof SystemRow) => {
    const { key: was, descending } = sort();
    // Names first go A to Z, times and counts most first.
    setSort({ key, descending: key === was ? !descending : typeof rows()[0]?.[key] !== "string" });
  };
  return (
    <>
      <div class="icicle-profiler-toolbar">
        <Select
          label={m().profiler.scopeLabel}
          value={scope()}
          onChange={(v) => setScope(v as "frame" | "all")}
        >
          <option value="frame">{m().profiler.scopeFrame}</option>
          <option value="all">{m().profiler.scopeAll}</option>
        </Select>
      </div>
      <table class="icicle-profiler-table">
        <thead>
          <tr>
            <For each={systemColumns}>
              {(column) => (
                <th
                  scope="col"
                  aria-sort={
                    sort().key === column.key
                      ? sort().descending
                        ? "descending"
                        : "ascending"
                      : undefined
                  }
                >
                  <button type="button" onClick={() => sortBy(column.key)}>
                    {column.title(m())}
                  </button>
                </th>
              )}
            </For>
          </tr>
        </thead>
        <tbody>
          <For each={rows()}>
            {(row) => (
              <tr>
                <For each={systemColumns}>
                  {(column) => <td translate="no">{column.text(row)}</td>}
                </For>
              </tr>
            )}
          </For>
        </tbody>
      </table>
    </>
  );
}

type Pass = NonNullable<NonNullable<ProfiledFrame["gpu"]>["passes"]>[number];

/** The selected frame's GPU passes, or why there are none to show. */
function GpuPassesTable(props: { profiler: Profiler; ui: CommandUi }): JSX.Element {
  const p = props.profiler;
  const gpu = () => selectedFrame(p)?.gpu;
  const columns: readonly Column<Pass>[] = [
    { title: (msg) => msg.profiler.columns.pass, text: (r) => r.id },
    { title: (msg) => msg.profiler.columns.feature, text: (r) => r.feature },
    { title: (msg) => msg.profiler.columns.view, text: (r) => r.view },
    { title: (msg) => msg.profiler.columns.gpu, text: (r) => ms(r.ms, 2) },
    {
      title: (msg) => msg.profiler.columns.share,
      text: (r) =>
        fmt().number(r.ms / (gpu()?.ms || 1), { style: "percent", maximumFractionDigits: 1 }),
    },
  ];
  return (
    <Show
      when={p.gpu() === undefined}
      fallback={
        <EmptyLine>
          {p.gpu() === "none" ? m().profiler.gpuNone : m().profiler.gpuUnsupported}
        </EmptyLine>
      }
    >
      <Show
        when={p.passTiming.get()}
        fallback={
          <EmptyState icon={<Layers />} title={m().profiler.passesOff}>
            <Button onClick={() => props.ui.commands.execute("profiler.togglePassTiming")}>
              {m().commands.profilerTogglePassTiming}
            </Button>
          </EmptyState>
        }
      >
        <Show when={gpu()?.passes} fallback={<EmptyLine>{m().profiler.gpuUntimed}</EmptyLine>}>
          {(passes) => (
            <>
              <Show when={gpu()?.quantized}>
                <Banner tone="warning">{m().profiler.quantized}</Banner>
              </Show>
              <table class="icicle-profiler-table">
                <thead>
                  <tr>
                    <For each={columns}>{(column) => <th scope="col">{column.title(m())}</th>}</For>
                  </tr>
                </thead>
                <tbody>
                  <For each={passes()}>
                    {(row) => (
                      <tr>
                        <For each={columns}>
                          {(column) => <td translate="no">{column.text(row)}</td>}
                        </For>
                      </tr>
                    )}
                  </For>
                </tbody>
              </table>
            </>
          )}
        </Show>
      </Show>
    </Show>
  );
}

const tabTitles: Readonly<Record<ProfilerTab, (msg: Messages) => string>> = {
  timeline: (msg) => msg.profiler.tabs.timeline,
  systems: (msg) => msg.profiler.tabs.systems,
  gpu: (msg) => msg.profiler.tabs.gpu,
};

export function ProfilerPanel(props: {
  profiler: Profiler;
  ui: CommandUi;
  tab: State<ProfilerTab>;
}): JSX.Element {
  const p = props.profiler;
  const summary = () => {
    const f = selectedFrame(p);
    return (
      f &&
      m().profiler.frameSummary({
        step: fmt().number(f.step),
        frame: fmt().number(f.frame),
        cpu: ms(f.wallMs, 1),
        gpu: f.gpu ? ms(f.gpu.ms, 1) : m().profiler.unavailable,
      })
    );
  };
  return (
    <Show
      when={p.frames().length > 0}
      fallback={
        <EmptyState icon={<Activity />} title={m().profiler.empty}>
          <Button
            variant="primary"
            onClick={() => props.ui.commands.execute("profiler.toggleRecord")}
          >
            {m().commands.profilerToggleRecord({ recording: p.recording.get() })}
          </Button>
        </EmptyState>
      }
    >
      <div class="icicle-profiler">
        <FrameHistory profiler={p} />
        <p class="icicle-profiler-summary">{summary()}</p>
        <div role="tablist" aria-label={m().profiler.tabsLabel}>
          <For each={["timeline", "systems", "gpu"] as const}>
            {(tab) => (
              <button
                type="button"
                role="tab"
                aria-selected={props.tab.get() === tab ? "true" : "false"}
                onClick={() => props.tab.set(tab)}
              >
                {tabTitles[tab](m())}
              </button>
            )}
          </For>
        </div>
        <div role="tabpanel" aria-label={tabTitles[props.tab.get()](m())}>
          <Show when={props.tab.get() === "timeline"}>
            <Show when={selectedFrame(p)}>{(frame) => <Timeline frame={frame()} />}</Show>
          </Show>
          <Show when={props.tab.get() === "systems"}>
            <SystemsTable profiler={p} />
          </Show>
          <Show when={props.tab.get() === "gpu"}>
            <GpuPassesTable profiler={p} ui={props.ui} />
          </Show>
        </div>
      </div>
    </Show>
  );
}

/** The Profiler's group header: which App, then recording, following, pass timing, clearing and export. */
export function ProfilerActions(props: {
  profiler: Profiler;
  ui: CommandUi;
  app: "edit" | "play" | undefined;
}): JSX.Element {
  return (
    <>
      <Show when={props.app}>
        {(app) => (
          <span class="icicle-profiler-app" data-app={app()}>
            {app() === "play" ? m().profiler.appPlay : m().profiler.appEdit}
          </span>
        )}
      </Show>
      <CommandButton ui={props.ui} id="profiler.toggleRecord">
        <Circle />
      </CommandButton>
      <CommandButton ui={props.ui} id="profiler.toggleLive">
        <ArrowRightToLine />
      </CommandButton>
      <CommandButton ui={props.ui} id="profiler.togglePassTiming">
        <Layers />
      </CommandButton>
      <CommandButton ui={props.ui} id="profiler.clear">
        <Trash2 />
      </CommandButton>
      <CommandButton ui={props.ui} id="profiler.export">
        <Download />
      </CommandButton>
    </>
  );
}
