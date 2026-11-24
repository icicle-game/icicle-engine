import { formatters } from "../format.ts";

const { list, number, unit } = formatters("en-US");
const seconds = { minimumFractionDigits: 2, maximumFractionDigits: 2 };
const percent = { style: "percent", maximumFractionDigits: 0 } as const;

export const inspector = {
  title: "Inspector",
  empty: "Select an Entity to inspect it.",
  selectionCount: (p: { count: number }): string => `${number(p.count)} Entities`,
  /** The accessible name of a field whose selected Entities have different values. */
  mixedLabel: (p: { label: string }): string => `${p.label} (mixed values)`,
  componentMenu: (p: { component: string }): string => `${p.component} options`,
  removeComponent: (p: { component: string }): string => `Remove ${p.component}`,
  removeComponentRequired: (p: { component: string; by: readonly string[] }): string =>
    `Remove ${p.component} (required by ${list(p.by)})`,
  copyComponent: (p: { component: string }): string => `Copy ${p.component}`,
  pasteComponentValues: (p: { component: string }): string => `Paste ${p.component} Values`,
  selectionMenu: "Selection options",
  copyAllComponents: "Copy All Components",
  pasteComponents: "Paste Components",
  pasteUnresolved: (p: { paths: string }): string =>
    `Some Entity references have no target here and were cleared: ${p.paths}`,
  addComponent: "Add Component…",
  addComponentLabel: "Add Component",
  searchComponents: "Search Components",
  clearSearch: "Clear search",
  noMatchingComponents: "No matching Components",
  alsoAdds: (p: { components: readonly string[] }): string => `Also adds ${list(p.components)}`,
  addField: (p: { field: string }): string => `Add ${p.field}`,
  appendToField: (p: { field: string }): string => `Append to ${p.field}`,
  removeField: (p: { field: string }): string => `Remove ${p.field}`,
  sliderLabel: (p: { field: string }): string => `${p.field} slider`,
  colorLabel: (p: { field: string }): string => `${p.field} color`,
  saturationValue: "Saturation and value",
  saturationValueText: (p: { saturation: number; value: number }): string =>
    `Saturation ${number(p.saturation, percent)}, value ${number(p.value, percent)}`,
  hue: "Hue",
  alpha: "Alpha",
  hexSrgb: "Hex (sRGB)",
  linear: "Linear",
  srgb: "sRGB",
  premultiplied: "Premultiplied",
  pickFromScreen: "Pick from Screen",
  posePreview: "Pose Preview",
  clearPosePreview: "Clear Pose Preview",
  clip: "clip",
  time: "time",
  animationClipLabel: "Animation Clip",
  pickClip: "Pick a Clip…",
  noClips: "No Animation Clips",
  animationTimeLabel: "Animation time",
  timeValue: (p: { seconds: number }): string =>
    unit(p.seconds, "second", { unitDisplay: "long", ...seconds }),
  timeOfDuration: (p: { time: number; duration: number }): string =>
    `${number(p.time, seconds)} s / ${number(p.duration, seconds)} s`,
  poseLoading: "Loading the Clip…",
  poseWaitingForScene: "Waiting for the Scene…",
  poseUnsupported: "Pose Preview is unavailable in this App.",
  poseSceneUnavailable: "The Scene is unavailable.",
  poseClipFailed: (p: { error: string }): string => `The Clip failed to load: ${p.error}`,
  poseClipReleased: "The Clip was released.",
};
