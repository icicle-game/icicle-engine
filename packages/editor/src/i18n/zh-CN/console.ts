import { formatters } from "../format.ts";

const f = formatters("zh-CN");

/** The Console Panel: its toolbar, its rows and its receipts. */
export const consolePanel = {
  filter: "筛选消息",
  errors: "错误",
  warnings: "警告",
  info: "信息",
  debug: "调试",
  empty: "没有消息。",
  noMatches: "没有与筛选条件匹配的消息。",
  source: "日志来源",
  sourceGame: "游戏",
  sourcePlay: "运行",
  sourceEditor: "编辑器",
  searchSources: "搜索日志来源",
  repeated: ({ count }: { count: number }): string => `×${f.integer(count)}`,
  copied: ({ count }: { count: number }): string => f.plural(count, { other: "已复制 # 条消息" }),
};
