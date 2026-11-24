import type { Messages } from "../en-US/index.ts";
import { formatters } from "../format.ts";

const { list, number, unit } = formatters("zh-CN");
const seconds = { minimumFractionDigits: 2, maximumFractionDigits: 2 };
const percent = { style: "percent", maximumFractionDigits: 0 } as const;

export const inspector: Messages["inspector"] = {
  title: "检查器",
  empty: "选择一个实体来检查它。",
  selectionCount: (p) => `${number(p.count)} 个实体`,
  mixedLabel: (p) => `${p.label}（多个值）`,
  componentMenu: (p) => `${p.component} 选项`,
  removeComponent: (p) => `删除 ${p.component}`,
  removeComponentRequired: (p) => `删除 ${p.component}（${list(p.by)} 需要它）`,
  addComponent: "添加组件…",
  addComponentLabel: "添加组件",
  searchComponents: "搜索组件",
  clearSearch: "清除搜索",
  noMatchingComponents: "没有匹配的组件",
  alsoAdds: (p) => `还会添加 ${list(p.components)}`,
  addField: (p) => `添加 ${p.field}`,
  appendToField: (p) => `追加到 ${p.field}`,
  removeField: (p) => `删除 ${p.field}`,
  sliderLabel: (p) => `${p.field} 滑条`,
  colorLabel: (p) => `${p.field} 颜色`,
  saturationValue: "饱和度与明度",
  saturationValueText: (p) =>
    `饱和度 ${number(p.saturation, percent)}，明度 ${number(p.value, percent)}`,
  hue: "色相",
  alpha: "不透明度",
  hexSrgb: "十六进制（sRGB）",
  linear: "线性",
  srgb: "sRGB",
  premultiplied: "预乘",
  pickFromScreen: "从屏幕取色",
  posePreview: "姿势预览",
  clearPosePreview: "清除姿势预览",
  clip: "片段",
  time: "时间",
  animationClipLabel: "动画片段",
  pickClip: "选择片段…",
  noClips: "没有动画片段",
  animationTimeLabel: "动画时间",
  timeValue: (p) => unit(p.seconds, "second", { unitDisplay: "long", ...seconds }),
  timeOfDuration: (p) => `${number(p.time, seconds)} 秒 / ${number(p.duration, seconds)} 秒`,
  poseLoading: "正在加载片段…",
  poseWaitingForScene: "正在等待场景…",
  poseUnsupported: "此应用不支持姿势预览。",
  poseSceneUnavailable: "场景不可用。",
  poseClipFailed: (p) => `片段加载失败：${p.error}`,
  poseClipReleased: "片段已被释放。",
};
