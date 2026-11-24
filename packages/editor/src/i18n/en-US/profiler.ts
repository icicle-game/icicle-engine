import { formatters } from "../format.ts";

const { number } = formatters("en-US");

/** The Profiler panel: the shown App's frames, as recorded. */
export const profiler = {
  title: "Profiler",
  appEdit: "Edit",
  appPlay: "Play",
  historyLabel: "Frame history",
  /** A frame's bar in the history; the times come formatted. */
  historyTooltip: (p: { step: string; cpu: string; gpu: string }): string =>
    `Step ${p.step} · CPU ${p.cpu} · GPU ${p.gpu}`,
  frameSummary: (p: { step: string; frame: string; cpu: string; gpu: string }): string =>
    `Step ${p.step} · Frame ${p.frame} · CPU ${p.cpu} · GPU ${p.gpu}`,
  /** A time the frame has none of. */
  unavailable: "—",
  empty: "Record to see this App's frames.",
  /** Beside the history's guide lines. */
  fps: (p: { fps: number }): string => `${number(p.fps)} FPS`,
  tabsLabel: "Profiler views",
  tabs: { timeline: "Timeline", systems: "Systems", gpu: "GPU Passes" },
  timelineLabel: "The selected frame's timeline",
  threads: {
    app: "App Thread",
    worker: (p: { n: number }): string => `Worker ${number(p.n)}`,
    gpu: "GPU",
  },
  gpuAligned:
    "GPU times run on the GPU's clock; the GPU track starts where the frame was submitted.",
  /** A span or GPU pass on the timeline: its System or pass, Schedule or Render Feature, thread and time. */
  spanTooltip: (p: { system: string; schedule: string; thread: string; ms: string }): string =>
    `${p.system} · ${p.schedule} · ${p.thread} · ${p.ms}`,
  gpuFrameTooltip: (p: { ms: string }): string => `GPU frame · ${p.ms}`,
  scopeLabel: "Over",
  scopeFrame: "Selected Frame",
  scopeAll: "All Recorded Frames",
  columns: {
    system: "System",
    schedule: "Schedule",
    calls: "Calls",
    total: "Total",
    average: "Average",
    max: "Max",
    pass: "Pass",
    feature: "Render Feature",
    view: "View",
    gpu: "GPU",
    share: "% of Frame",
  },
  passesOff: "Turn on GPU Pass Timing to time each pass.",
  quantized: "This GPU rounds its timestamps to 65.5 µs, so short passes read as 0 or 0.07 ms.",
  gpuNone: "This App has no GPU.",
  gpuUnsupported: "This GPU cannot time its work.",
  gpuUntimed: "This frame's GPU work was not timed.",
};
