import { formatters } from "../format.ts";

const { number, unit } = formatters("en-US");
const seconds = { minimumFractionDigits: 2, maximumFractionDigits: 2 };

export const inspector = {
  title: "Inspector",
  empty: "Select an Entity to inspect it.",
  componentMenu: (p: { component: string }): string => `${p.component} options`,
  removeComponent: (p: { component: string }): string => `Remove ${p.component}`,
  copyComponent: (p: { component: string }): string => `Copy ${p.component}`,
  pasteComponentValues: (p: { component: string }): string => `Paste ${p.component} Values`,
  selectionMenu: "Selection options",
  copyAllComponents: "Copy All Components",
  pasteComponents: "Paste Components",
  pasteUnresolved: (p: { paths: string }): string =>
    `Some Entity references have no target here and were cleared: ${p.paths}`,
  addComponent: "Add Component…",
  addComponentLabel: "Add Component",
  addField: (p: { field: string }): string => `Add ${p.field}`,
  appendToField: (p: { field: string }): string => `Append to ${p.field}`,
  removeField: (p: { field: string }): string => `Remove ${p.field}`,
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
