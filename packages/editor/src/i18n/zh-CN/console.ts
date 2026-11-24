import type { Messages } from "../en-US/index.ts";
import { formatters } from "../format.ts";

const { list, number, plural } = formatters("zh-CN");

export const console: Messages["console"] = {
  title: "控制台",
  levelFilterLabel: "显示",
  levelAll: "全部",
  levelWarn: "警告和错误",
  levelError: "错误",
  clear: "清空控制台",
  empty: "没有消息。",
  logLabel: "消息",
  appEdit: "编辑",
  appPlay: "运行",
  // The narrow conjunction joins with 、; a zh-CN unit list joins with nothing.
  counts: (p) =>
    `${list(
      [
        p.errors > 0 ? plural(p.errors, { other: "# 个错误" }) : "",
        p.warnings > 0 ? plural(p.warnings, { other: "# 个警告" }) : "",
      ].filter(Boolean),
      { style: "narrow" },
    )}。显示控制台`,
  count: (p) => number(p.count),
};
