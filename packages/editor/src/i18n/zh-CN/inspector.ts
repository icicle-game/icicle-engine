import { formatters } from "../format.ts";

const f = formatters("zh-CN");

/** The Inspector Panel: its header, component cards, scene settings and receipts. */
export const inspector = {
  name: "名称",
  visibility: "可见",
  scene: "场景",
  noSelection: "未选中实体，显示场景设置",
  selected: ({ count }: { count: number }): string => f.plural(count, { other: "# 个实体" }),
  componentActions: "组件操作",
  pickAsset: "选择资产",
  none: "无",
  missing: "缺失",
  missingAsset: ({ id }: { id: string }): string => `缺失 ${id}`,
  id: "标识",
  noSuchAsset: ({ type }: { type: string }): string => `项目中没有这样的资产：${type}`,
  searchComponents: "搜索组件",
  searchAssets: "按名称、路径或标识搜索资产",
  notEditable: "需要能编辑此类值的编辑器",
  noCopiedValues: "需要先复制此组件的值",
  change: ({ field }: { field: string }): string => `更改 ${field}`,
  reverted: ({ field }: { field: string }): string => `已还原 ${field}`,
  copied: ({ name }: { name: string }): string => `已复制 ${name}`,
  shadingModel: "着色模型",
  preview: "预览",
  saved: "已保存",
  previewing: "预览中",
  notSaved: "未保存",
  nothingToEdit: "此类资产没有可编辑的内容",
};
