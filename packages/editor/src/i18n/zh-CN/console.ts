import type { Messages } from "../en-US/index.ts";
import { formatters } from "../format.ts";

const { list, number, plural } = formatters("zh-CN");

export const console: Messages["console"] = {
  title: "控制台",
  levelDebug: "调试",
  levelInfo: "信息",
  levelWarn: "警告",
  levelError: "错误",
  levelToggle: (p) => `${p.level}：${number(p.count)}`,
  countCapped: "999+",
  searchLabel: "筛选消息",
  searchPlaceholder: "筛选",
  clearSearch: "清除筛选",
  fromLabel: "来源",
  fromAll: "全部",
  fromApps: "App",
  fromSources: "来源",
  collapse: "折叠重复",
  repeated: (p) => `×${number(p.count)}`,
  frames: (p) => `第 ${number(p.first)}–${number(p.last)} 帧`,
  showData: "显示数据",
  hideData: "隐藏数据",
  clear: "清空控制台",
  empty: "没有消息。",
  noMatch: "没有匹配的消息。",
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
