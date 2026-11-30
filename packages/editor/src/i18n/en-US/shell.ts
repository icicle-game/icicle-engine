import { formatters } from "../format.ts";

const f = formatters("en-US");

/** The header and the status bar. */
export const shell = {
  mainMenu: "Main Menu",
  untitledScene: "Untitled",
  playing: ({ seconds }: { seconds: number }): string => `Playing · ${f.clock(seconds)}`,
  paused: ({ frame }: { frame: number }): string => `Paused · frame ${f.integer(frame)}`,
  searchCommands: "Search commands",
  pathSeparator: "/",
  project: "Project",
  layout: "Layout",
  layoutDefault: "Default",
  layoutAnimate: "Animate",
  layoutVfx: "VFX",
  layoutModified: ({ name }: { name: string }): string => `${name} •`,
  minimize: "Minimize",
  maximize: "Maximize",
  restore: "Restore",
  close: "Close",
  dismiss: "Dismiss",
  playStateEdit: "Edit",
  playStatePlaying: "Playing",
  playStatePaused: "Paused",
  playState: "Play State",
  openConsole: "Open the Console",
  errorsAndWarnings: "Errors and Warnings",
  count: ({ n }: { n: number }): string => f.integer(n),
  backgroundJobs: "Background Jobs",
  selection: "Selection",
  selectionHint: "Selected entities and every entity in the scene",
  importing: ({ done, total }: { done: number; total: number }): string =>
    `Importing ${f.integer(done)} of ${f.integer(total)}`,
  entities: ({ selected, entities }: { selected: number; entities: number }): string => {
    const count = f.plural(entities, { one: "# entity", other: "# entities" });
    return selected > 0 ? `${f.integer(selected)} selected · ${count}` : count;
  },
  frame: ({ fps, ms }: { fps: number; ms: number }): string =>
    `${f.quantity(fps, "fps")} · ${f.quantity(ms, "ms", 1)}`,
  idle: "Idle",
  frameRate: "Frame Rate",
  frameRateHint: "Frames the GPU finished in the last second",
  gpu: ({ name, tier }: { name: string; tier: string }): string => `${name} · ${tier}`,
  gpuTitle: "GPU",
  gpuHint: "The graphics adapter and its capability tier",
  softwareAdapter: ({ name }: { name: string }): string => `${name} (software)`,
  upscaling: ({ name, ratio }: { name: string; ratio: number }): string =>
    `${name} ${f.percent(ratio)}`,
  upscalingTitle: "Upscaling",
  upscalingHint: "The upscaler and the share of the output resolution it renders at",
  uiScale: ({ ratio }: { ratio: number }): string => f.percent(ratio),
};
