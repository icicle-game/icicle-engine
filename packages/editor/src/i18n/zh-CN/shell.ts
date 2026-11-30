import { formatters } from "../format.ts";

const f = formatters("zh-CN");

/** The header and the status bar. */
export const shell = {
  mainMenu: "主菜单",
  untitledScene: "未命名",
  playing: ({ seconds }: { seconds: number }): string => `运行中 · ${f.clock(seconds)}`,
  paused: ({ frame }: { frame: number }): string => `已暂停 · 第 ${f.integer(frame)} 帧`,
  searchCommands: "搜索命令",
  pathSeparator: "/",
  project: "项目",
  layout: "布局",
  layoutDefault: "默认",
  layoutAnimate: "动画",
  layoutVfx: "VFX",
  layoutModified: ({ name }: { name: string }): string => `${name} •`,
  minimize: "最小化",
  maximize: "最大化",
  restore: "还原",
  close: "关闭",
  dismiss: "关闭",
  playStateEdit: "编辑",
  playStatePlaying: "运行中",
  playStatePaused: "已暂停",
  playState: "运行状态",
  openConsole: "在控制台中查看",
  errorsAndWarnings: "错误与警告",
  count: ({ n }: { n: number }): string => f.integer(n),
  backgroundJobs: "后台任务",
  selection: "选中项",
  selectionHint: "所选实体数与场景中的实体总数",
  importing: ({ done, total }: { done: number; total: number }): string =>
    `正在导入 ${f.integer(done)} / ${f.integer(total)}`,
  entities: ({ selected, entities }: { selected: number; entities: number }): string => {
    const count = f.plural(entities, { other: "# 个实体" });
    return selected > 0 ? `已选 ${f.integer(selected)} 个 · ${count}` : count;
  },
  frame: ({ fps, ms }: { fps: number; ms: number }): string =>
    `${f.quantity(fps, "fps")} · ${f.quantity(ms, "ms", 1)}`,
  idle: "空闲",
  frameRate: "帧率",
  frameRateHint: "最近一秒 GPU 完成的帧数",
  gpu: ({ name, tier }: { name: string; tier: string }): string => `${name} · ${tier}`,
  gpuTitle: "GPU",
  gpuHint: "图形适配器及其能力等级",
  softwareAdapter: ({ name }: { name: string }): string => `${name}（软件渲染）`,
  upscaling: ({ name, ratio }: { name: string; ratio: number }): string =>
    `${name} ${f.percent(ratio)}`,
  upscalingTitle: "超分辨率",
  upscalingHint: "超分辨率算法及其渲染分辨率占输出分辨率的比例",
  uiScale: ({ ratio }: { ratio: number }): string => f.percent(ratio),
};
