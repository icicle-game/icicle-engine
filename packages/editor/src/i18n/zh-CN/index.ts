/*
 * The zh-CN Message Catalog, translating en-US key for key.
 *
 * Terms (the interface words of the Glossary, en-US → zh-CN):
 *   Editor 编辑器 · Project 项目 · Template 模板 · Scene 场景 · Entity 实体 · Component 组件 ·
 *   Resource 资源 · Asset 资产（never 资源）· Panel 面板 · Hierarchy 层级 · Viewport 视口 ·
 *   Game / Game View 游戏 / 游戏视图 · Inspector 检查器 · Assets / Asset Browser 资产 / 资产浏览器 ·
 *   Console 控制台 · Timeline 时间轴 · VFX Graph VFX 节点图 · Profiler 性能分析 ·
 *   Theme Editor 主题编辑器 · Command Palette 命令面板 · Command 命令 ·
 *   Keymap / Shortcut 键位映射 / 快捷键 · Layout / preset 布局 / 预设 · Theme 主题 ·
 *   Density 密度（Default 默认、Compact 紧凑）· UI Scale 界面缩放 · Reduce Motion 减弱动态效果 ·
 *   Settings 设置 · Selection / selected 选中项 / 所选、已选 · Edit / Play 编辑 / 运行 ·
 *   Play / Pause / Step / Stop 运行 / 暂停 / 单步 / 停止 · Gizmo Gizmo · Ground Grid 地面网格 ·
 *   View Mode 视图模式（Lit 光照、Unlit 无光照、Wireframe 线框）· Start Screen 起始界面 ·
 *   Undo / Redo 撤销 / 重做 · Language 语言 · System 跟随系统 · software 软件渲染.
 *   Built-in Themes: Glacier 冰川、Light 浅色、Basalt 玄武岩、High Contrast 高对比度.
 *   Layout presets: Default 默认、Animate 动画、VFX VFX.
 *   Menus: File 文件、Edit 编辑、Entity 实体、View 视图、Window 窗口、Help 帮助.
 *
 * Voice:
 *   - Full-width punctuation inside a sentence (，。：；“”（）); an ellipsis is one `…`.
 *   - One half-width space between Han and Latin letters or digits; none beside full-width
 *     punctuation.
 *   - Command titles are verb + object (保存场景); buttons are two to four characters.
 *   - Never 请, 您 or 点击; 你 when the user must be addressed. No exclamation marks.
 *   - Plurals write only `other`.
 *   - An error says what happened, then what to do: 无法保存“main.scene”。检查该文件夹是否可写。
 *   - Key names, unit symbols, Component type and field names stay as they are.
 */
import type { Messages } from "../en-US/index.ts";
import { assets, assetTypes } from "./assets.ts";
import { commands } from "./commands.ts";
import { common } from "./common.ts";
import { consolePanel } from "./console.ts";
import { descriptions } from "./descriptions.ts";
import { dnd } from "./dnd.ts";
import { dock } from "./dock.ts";
import { fieldGallery, fields } from "./fields.ts";
import { hierarchy } from "./hierarchy.ts";
import { inspector } from "./inspector.ts";
import { menus } from "./menus.ts";
import { categories, palette } from "./palette.ts";
import { panels } from "./panels.ts";
import { profiler } from "./profiler.ts";
import { settings } from "./settings.ts";
import { shell } from "./shell.ts";
import { start } from "./start.ts";
import { themeDiagnostics } from "./theme-diagnostics.ts";
import { themeEditor } from "./theme-editor.ts";
import { timeline } from "./timeline.ts";
import { vfx, vfxNodes, vfxParams, vfxPins } from "./vfx.ts";
import { viewport } from "./viewport.ts";

/** The zh-CN Message Catalog. */
export const zhCN: Messages = {
  shell,
  start,
  panels,
  profiler,
  dock,
  menus,
  commands,
  descriptions,
  settings,
  palette,
  categories,
  themeDiagnostics,
  console: consolePanel,
  hierarchy,
  viewport,
  fields,
  fieldGallery,
  common,
  themeEditor,
  dnd,
  inspector,
  timeline,
  assets,
  assetTypes,
  vfx,
  vfxNodes,
  vfxPins,
  vfxParams,
};

/** What zh-CN calls itself, in every catalog. */
export const zhCNName = "简体中文";
