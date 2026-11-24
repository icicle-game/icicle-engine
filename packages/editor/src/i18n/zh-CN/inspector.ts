import type { Messages } from "../en-US/index.ts";
import { formatters } from "../format.ts";

const { list, number } = formatters("zh-CN");
const percent = { style: "percent", maximumFractionDigits: 0 } as const;

export const inspector: Messages["inspector"] = {
  title: "检查器",
  empty: "选择一个实体来检查它。",
  selectionCount: (p) => `${number(p.count)} 个实体`,
  mixedLabel: (p) => `${p.label}（多个值）`,
  componentMenu: (p) => `${p.component} 选项`,
  removeComponent: (p) => `删除 ${p.component}`,
  removeComponentRequired: (p) => `删除 ${p.component}（${list(p.by)} 需要它）`,
  copyComponent: (p) => `复制 ${p.component}`,
  pasteComponentValues: (p) => `粘贴 ${p.component} 的值`,
  selectionMenu: "选择操作",
  copyAllComponents: "复制全部组件",
  pasteComponents: "粘贴组件",
  pasteUnresolved: (p) => `有的实体引用在这里找不到目标，已清空：${p.paths}`,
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
};
