/** The Command Palette and the Quick Pick that shares its overlay. */
export const palette = {
  entry: ({ category, title }: { category: string; title: string }): string =>
    `${category}：${title}`,
  recentlyUsed: "最近使用",
  otherCommands: "其他命令",
  noMatchingCommands: "没有匹配的命令",
  noMatchingItems: "没有匹配项",
  goToAsset: "转到资产",
  goToEntity: "转到实体",
};

/** The Palette's prefix for each command category: a menu, a Panel or a group. */
export const categories = {
  help: "帮助",
  file: "文件",
  edit: "编辑",
  entity: "实体",
  view: "视图",
  window: "窗口",
  play: "运行",
  viewport: "视口",
  game: "游戏",
  hierarchy: "层级",
  inspector: "检查器",
  assets: "资产",
  console: "控制台",
  timeline: "时间轴",
  "vfx-graph": "VFX 节点图",
  profiler: "性能分析器",
  lightmap: "光照贴图",
};
