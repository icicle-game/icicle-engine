import type { Messages } from "../en-US/index.ts";

export const start: Messages["start"] = {
  openProject: "打开项目…",
  pickProjectTitle: "打开项目",
  projectFilter: "icicle 项目",
  notAProject: (p) => `${p.path} 不是项目：其中没有项目清单。`,
  oldProject: (p) => `${p.path} 是旧格式的项目。请先运行 icicle migrate "${p.path}"，再重新打开。`,
  serverExited: (p) => `项目的 dev server 已停止（退出码 ${p.code}）。`,
};
