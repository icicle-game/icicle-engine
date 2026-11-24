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
  expressions: "表情",
  expressionsMenu: "表情选项",
  zeroExpressions: "全部归零",
  expressionsPreview: "预览",
  expressionsPreviewTooltip: "仅为预览：不写入场景，也没有撤销。",
  expressionWeight: (p) => `${p.name} 权重`,
  expressionPercent: (p) => number(p.weight, percent),
  expressionEffective: (p) => `${p.name} 有效权重`,
  overridden: "被覆盖",
  overriddenBy: (p) => `被 ${p.names} 的覆盖压低。`,
  binaryRounded: "二值：权重只取 0 或 1，受到任何覆盖时为 0。",
  binary: "二值",
  overrides: "覆盖",
  overrideBlock: (p) => `阻断${p.kind}`,
  overrideBlend: (p) => `混合压低${p.kind}`,
  overrideMouth: "口型",
  overrideBlink: "眨眼",
  overrideLookAt: "视线",
  drivenByLookAt: "由 Look At 驱动",
};
