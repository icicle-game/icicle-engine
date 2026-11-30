/** The Timeline Panel: what stands for no clip, its ruler and tracks, and why an edit cannot run. */
export const timeline = {
  noClip: "No Animation Clip selected.",
  selectHint: "Select an entity with an Animation Player",
  noPlayer: "No Animation Player on this entity.",
  noClips: "No clips on this Animation Player.",
  loading: "Loading the clip…",
  failed: "The clip did not load.",
  ruler: "Timeline ruler",
  tracks: "Tracks",
  track: ({ target, path }: { target: string; path: string }): string => `${target} · ${path}`,
  clip: "Animation Clip",
  moveKeys: "Move Keys",
  readOnly: "Imported clips are read-only",
  noKeys: "Requires selected keys",
  noClipShown: "Requires an Animation Clip",
  noPlayerShown: "Requires an Animation Player",
  hasPlayer: "The entity has an Animation Player",
};
