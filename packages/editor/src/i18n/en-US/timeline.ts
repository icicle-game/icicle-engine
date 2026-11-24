import { formatters } from "../format.ts";

const { number, unit } = formatters("en-US");
const seconds = { minimumFractionDigits: 2, maximumFractionDigits: 2 };

/** The Timeline panel: the Pose Preview's Clip, time and playing, and the Animation Player in Play. */
export const timeline = {
  title: "Timeline",
  clear: "Clear Preview",
  clipLabel: "Animation Clip",
  pickClip: "Pick a Clip…",
  noClips: "No Animation Clips",
  speedLabel: "Speed",
  speed: (p: { value: number }): string => `${number(p.value)}×`,
  showSeconds: "Show seconds",
  showFrames: "Show frames",
  secondsOfDuration: (p: { time: number; duration: number }): string =>
    `${number(p.time, seconds)} s / ${number(p.duration, seconds)} s`,
  framesOfTotal: (p: { frame: number; total: number }): string =>
    `${number(p.frame)} / ${number(p.total)}`,
  timeLabel: "Animation time",
  timeValue: (p: { seconds: number }): string =>
    unit(p.seconds, "second", { unitDisplay: "long", ...seconds }),
  summaryRow: "Summary",
  readOnlyInPlay: "Running: read only",
  emptyNoInstance: "Select a Scene Instance to preview its animation.",
  emptyNoPlayer: "Select an Entity with an Animation Player to follow it.",
  loading: "Loading the Clip…",
  waitingForScene: "Waiting for the Scene…",
  unsupported: "Pose Preview is unavailable in this App.",
  sceneUnavailable: "The Scene is unavailable.",
  clipFailed: (p: { error: string }): string => `The Clip failed to load: ${p.error}`,
  clipReleased: "The Clip was released.",
};
