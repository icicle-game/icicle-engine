/** The Timeline Panel: what stands for no clip, its ruler and tracks, and why an edit cannot run. */
export const timeline = {
  noClip: "未选择 Animation Clip。",
  selectHint: "选择一个带 Animation Player 的实体",
  noPlayer: "此实体没有 Animation Player。",
  noClips: "此 Animation Player 没有 Animation Clip。",
  loading: "正在加载 Animation Clip…",
  failed: "Animation Clip 未能加载。",
  ruler: "时间标尺",
  tracks: "轨道",
  track: ({ target, path }: { target: string; path: string }): string => `${target} · ${path}`,
  clip: "Animation Clip",
  moveKeys: "移动关键帧",
  readOnly: "导入的 Animation Clip 是只读的",
  noKeys: "需要选中关键帧",
  noClipShown: "需要一个 Animation Clip",
  noPlayerShown: "需要一个 Animation Player",
  hasPlayer: "此实体已有 Animation Player",
};
