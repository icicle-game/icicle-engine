import { formatters } from "../format.ts";

const { list, number, unit } = formatters("en-US");
const seconds = { minimumFractionDigits: 2, maximumFractionDigits: 2 };

export const inspector = {
  title: "Inspector",
  empty: "Select an Entity to inspect it.",
  componentMenu: (p: { component: string }): string => `${p.component} options`,
  removeComponent: (p: { component: string }): string => `Remove ${p.component}`,
  removeComponentRequired: (p: { component: string; by: readonly string[] }): string =>
    `Remove ${p.component} (required by ${list(p.by)})`,
  addComponent: "Add Component…",
  addComponentLabel: "Add Component",
  searchComponents: "Search Components",
  clearSearch: "Clear search",
  noMatchingComponents: "No matching Components",
  alsoAdds: (p: { components: readonly string[] }): string => `Also adds ${list(p.components)}`,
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
