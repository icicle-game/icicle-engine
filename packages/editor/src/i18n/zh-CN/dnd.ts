import { formatters } from "../format.ts";

const f = formatters("zh-CN");

/** Drag and drop: drag previews, placing Assets, moving Entities and importing dropped files. */
export const dnd = {
  more: ({ n }: { n: number }): string => `+${f.integer(n)}`,
  placeAsset: "放置资产",
  applyMaterial: "应用材质",
  materialInInstance: "无法把材质应用到场景实例的一部分：重新载入时它会按场景重建。",
  moveTo: "移动到…",
  searchParents: "搜索新的父项",
  requiresSelection: "需要先选中实体",
  sceneRoot: "场景根级",
  imported: ({ n }: { n: number }): string => `已导入 ${f.plural(n, { other: "# 个文件" })}`,
  importFailed: ({ name }: { name: string }): string => `无法导入“${name}”。`,
  importUnsupported: "此宿主无法导入文件。",
};
