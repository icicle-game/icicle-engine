import type { Messages } from "../en-US/index.ts";
import { formatters } from "../format.ts";

const { list } = formatters("zh-CN");

export const keymap: Messages["keymap"] = {
  title: "键盘快捷键",
  search: "搜索命令或按键",
  clearSearch: "清除搜索",
  scopeGlobal: "任何位置",
  scopeEditor: "编辑器",
  scopePanels: (p) => `在${list(p.panels)}中`,
  followsFocus: "焦点在材质编辑器中时作用于材质编辑器，否则作用于世界",
  add: (p) => `为“${p.title}”添加快捷键`,
  remove: (p) => `移除 ${p.chord}`,
  reset: "恢复默认",
  resetAll: "全部恢复默认…",
  resetAllConfirm: "将所有快捷键恢复为默认值？",
  recording: "请按下组合键，Esc 取消。",
  clashWith: (p) => `“${p.title}”（${p.scope}）`,
  conflict: (p) => `${p.chord} 也绑定在${list(p.titles)}上。`,
  shadowed: "列表中靠后的命令不会响应这个按键。",
  bindAnyway: "仍然绑定",
  rebind: "绑定并从其他命令移除",
  cancel: "取消",
  needsModifier: "在任何位置都生效的命令需要 Ctrl、Alt 或功能键。",
  modified: "已修改",
  none: "无快捷键",
  invalidEntries: (p) => `keymap.toml 中有 ${p.count} 项不是组合键，已略过。`,
};
