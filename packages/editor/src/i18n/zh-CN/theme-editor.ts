import { formatters } from "../format.ts";

const f = formatters("zh-CN");

type Check = { fg: string; bg: string; ratio: string; floor: string };

/** The Theme Editor Panel: the seeds, the color overrides and the contrast report. */
export const themeEditor = {
  name: "名称",
  mode: "模式",
  dark: "暗色",
  light: "亮色",
  builtinNote: "内置主题 — 另存一份才能保留改动",
  seeds: "种子",
  baseHue: "底色色相",
  baseChroma: "底色彩度",
  accent: "强调色",
  highlight: "高亮色",
  contrast: "对比度",
  overrides: "覆盖",
  noOverrides: "这个主题没有颜色覆盖。",
  addOverride: "添加覆盖…",
  removeOverride: "移除覆盖",
  searchTokens: "搜索颜色变量",
  report: "对比度报告",
  allPass: ({ count }: { count: number }): string => `${f.integer(count)} 组配对全部达标`,
  failing: ({ count }: { count: number }): string => `${f.integer(count)} 组配对未达标`,
  pass: ({ fg, bg, ratio, floor }: Check): string =>
    `${fg} 在 ${bg} 上 · ${ratio}:1 · 达到 ${floor}:1`,
  fail: ({ fg, bg, ratio, floor }: Check): string =>
    `${fg} 在 ${bg} 上 · ${ratio}:1 · 需要 ${floor}:1`,
  minimum: ({ floor }: { floor: string }): string => `≥ ${floor}`,
  unsaved: "有未保存的改动",
  discarded: ({ name }: { name: string }): string => `已放弃对“${name}”未保存的改动。`,
  deleteTitle: ({ name }: { name: string }): string => `删除“${name}”？`,
  deleteBody: ({ path }: { path: string }): string => `这会删除 ${path}。`,
  deleteTheme: "删除主题",
};
