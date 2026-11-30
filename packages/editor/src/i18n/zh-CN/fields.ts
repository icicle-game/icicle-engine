/** Inspector fields: their buttons, Tooltips and what a typed number that cannot be read says. */
export const fields = {
  resetToDefault: "重置为默认值",
  defaultIs: ({ value }: { value: string }): string => `默认值：${value}`,
  lockProportions: "锁定比例",
  reference: ({ label, asset }: { label: string; asset: string }): string => `${label}：${asset}`,
  lightness: "L",
  chroma: "C",
  hue: "H",
  hex: "十六进制",
  unexpected: ({ token, at }: { token: string; at: number }): string =>
    `第 ${at} 个字符处不应出现“${token}”`,
  unexpectedEnd: ({ at }: { at: number }): string => `表达式在第 ${at} 个字符处不完整`,
  unknownName: ({ token, at }: { token: string; at: number }): string =>
    `第 ${at} 个字符处的名称“${token}”无法识别`,
  unknownUnit: ({ token, at }: { token: string; at: number }): string =>
    `第 ${at} 个字符处的单位“${token}”不适用于此字段`,
  notFinite: "结果不是有限数值",
};

/** The field gallery: every field in every state, for visual review. */
export const fieldGallery = {
  normal: "默认",
  hover: "悬停",
  focus: "焦点",
  modified: "已修改",
  disabled: "不可用",
  mixed: "混合值",
  name: "名称",
  speed: "速度",
  opacity: "不透明度",
  position: "位置",
  rotation: "旋转",
  scale: "缩放",
  castShadows: "投射阴影",
  enabled: "启用",
  tint: "色调",
  blendMode: "混合模式",
  opaque: "不透明",
  masked: "遮罩",
  additive: "叠加",
  exposure: "曝光",
  locked: "需要处于编辑模式",
};
