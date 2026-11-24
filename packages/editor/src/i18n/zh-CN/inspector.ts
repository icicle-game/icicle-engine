import type { Messages } from "../en-US/index.ts";
import { formatters } from "../format.ts";

const { number, unit } = formatters("zh-CN");
const seconds = { minimumFractionDigits: 2, maximumFractionDigits: 2 };

export const inspector: Messages["inspector"] = {
  title: "检查器",
  empty: "选择一个实体来检查它。",
  componentMenu: (p) => `${p.component} 选项`,
  removeComponent: (p) => `删除 ${p.component}`,
  copyComponent: (p) => `复制 ${p.component}`,
  pasteComponentValues: (p) => `粘贴 ${p.component} 的值`,
  selectionMenu: "选择操作",
  copyAllComponents: "复制全部组件",
  pasteComponents: "粘贴组件",
  pasteUnresolved: (p) => `有的实体引用在这里找不到目标，已清空：${p.paths}`,
  addComponent: "添加组件…",
  addComponentLabel: "添加组件",
  addField: (p) => `添加 ${p.field}`,
  appendToField: (p) => `追加到 ${p.field}`,
  removeField: (p) => `删除 ${p.field}`,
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
