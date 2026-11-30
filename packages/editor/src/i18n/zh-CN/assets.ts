import { formatters } from "../format.ts";

const f = formatters("zh-CN");

/** The Assets Panel: its breadcrumb, filter, tiles and rows, its commands and its delete dialog. */
export const assets = {
  filter: "筛选资产",
  fileName: "文件名",
  file: "文件",
  typed: ({ name, type }: { name: string; type: string }): string => `${name}，${type}`,
  name: "名称",
  type: "类型",
  types: "类型",
  sortBy: "排序方式",
  sortName: "按名称排序",
  sortType: "按类型排序",
  empty: "此文件夹为空。",
  noMatches: "没有与筛选条件匹配的资产。",
  open: "打开",
  rename: "重命名…",
  duplicate: "创建副本",
  delete: "删除…",
  copyPath: "复制路径",
  reveal: "在文件管理器中显示",
  import: "导入…",
  move: "移到文件夹",
  searchFolders: "搜索文件夹",
  parentFolder: "转到上级文件夹",
  back: "后退",
  forward: "前进",
  newFolder: "新建文件夹",
  newMenu: "新建",
  newMaterial: "新建材质",
  newScene: "新建场景",
  filterAssets: "筛选资产",
  toggleView: "切换网格与列表",
  quickOpen: "转到资产…",
  select: "选择资产",
  searchAssets: "按路径搜索资产",
  requiresAsset: "需要先选中资产",
  requiresFolder: "仅在文件夹内可用",
  requiresHistory: "需要有可前往的文件夹",
  deleteTitle: ({ n, name }: { n: number; name: string }): string =>
    n === 1 ? `删除“${name}”？` : `删除 ${f.integer(n)} 个资产？`,
  deleteBody: "此操作无法撤销。其他资产中对它的引用将失效。",
  notSaved: ({ name }: { name: string }): string => `无法保存“${name}”。`,
  copiedPath: "已复制路径",
  deleted: ({ n }: { n: number }): string => `已删除 ${f.integer(n)} 个资产`,
};

/** The names of the engine's Asset Kinds and Importers, by id. */
export const assetTypes = {
  "icicle.scene": "场景",
  "icicle.material": "材质",
  "icicle.vfx": "VFX 特效",
  "icicle.animationClip": "动画片段",
  "icicle.mesh": "网格",
  "icicle.texture": "纹理",
  "icicle.gltf": "模型",
  "icicle.vrm": "VRM",
};
