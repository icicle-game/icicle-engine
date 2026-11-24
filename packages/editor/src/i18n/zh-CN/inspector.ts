import type { Messages } from "../en-US/index.ts";
import { formatters } from "../format.ts";

const { number } = formatters("zh-CN");
const percent = { style: "percent", maximumFractionDigits: 0 } as const;

export const inspector: Messages["inspector"] = {
  title: "检查器",
  empty: "选择一个实体来检查它。",
  componentMenu: (p) => `${p.component} 选项`,
  removeComponent: (p) => `删除 ${p.component}`,
  addComponent: "添加组件…",
  addComponentLabel: "添加组件",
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
