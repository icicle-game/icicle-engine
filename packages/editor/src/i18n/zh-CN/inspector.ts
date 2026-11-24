import type { Messages } from "../en-US/index.ts";
export const inspector: Messages["inspector"] = {
  title: "检查器",
  empty: "选择一个实体来检查它。",
  componentMenu: (p) => `${p.component} 选项`,
  removeComponent: (p) => `删除 ${p.component}`,
  addComponent: "添加组件…",
  addComponentLabel: "添加组件",
  addField: (p) => `添加 ${p.field}`,
  appendToField: (p) => `追加到 ${p.field}`,
  removeField: (p) => `删除 ${p.field}`,
};
