import type { Messages } from "../en-US/index.ts";
import { formatters } from "../format.ts";

const { number } = formatters("zh-CN");
/** Resolutions read without digit grouping. */
const plain = { useGrouping: false };

export const game: Messages["game"] = {
  title: "游戏",
  empty: "运行时在这里显示游戏画面。",
  sizeLabel: "游戏尺寸",
  sizeFree: "自由比例",
  sizeAspectGroup: "宽高比",
  sizeFixedGroup: "固定分辨率",
  sizeAspect: (p) => `${p.width}:${p.height}`,
  sizeFixed: (p) => `${number(p.width, plain)} × ${number(p.height, plain)}`,
  scaleLabel: "缩放",
  scaleFit: (p) => `适应（${number(p.percent)}%）`,
  scalePercent: (p) => `${number(p.percent)}%`,
};
