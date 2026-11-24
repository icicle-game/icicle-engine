import type { Messages } from "./en-US.ts";
import { formatters } from "./format.ts";

const { plural, list } = formatters("zh-CN");

export const zhCN: Messages = {
  commands: {
    save: "保存场景",
    play: "运行",
  },
  entityTree: {
    title: "实体",
    empty: "这个场景还没有实体",
    selected: (p) => plural(p.count, { other: "已选择 # 个实体" }),
  },
  inspector: {
    missingComponents: (p) => `缺少组件：${list(p.names)}`,
    removeComponent: (p) => ["从这个实体上移除 ", p.strong(p.name), "？"],
  },
};
