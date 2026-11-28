/**
 * The zh-CN catalog, one file per section as in en-US. A change to an en-US message brings its
 * zh-CN text in the same change. Terms are translated by this table; a new term goes in it.
 *
 * | English                              | 简体中文                       |
 * | ------------------------------------ | ------------------------------ |
 * | Project                              | 项目                           |
 * | Scene / Scene Instance               | 场景 / 场景实例                |
 * | Entity                               | 实体                           |
 * | Component                            | 组件                           |
 * | Asset / Asset root                   | 资产 / 资产根目录（不用“资源”） |
 * | Resource (ECS)                       | 资源                           |
 * | Importer / Import Settings           | 导入器 / 导入设置              |
 * | App / Edit App / Play App            | 应用 / 编辑应用 / 运行应用     |
 * | Edit / Play (modes)                  | 编辑 / 运行                    |
 * | Run / Stop / Pause / Resume / Step   | 运行 / 停止 / 暂停 / 继续 / 单步 |
 * | Game / World                         | 游戏 / 世界                    |
 * | Viewport / Inspector / Console       | 视口 / 检查器 / 控制台         |
 * | Game View                            | 游戏（面板名）                 |
 * | Command Palette                      | 命令面板                       |
 * | Dock / Float / Maximize / Restore    | 停靠 / 浮动 / 最大化 / 还原    |
 * | Layout / Panel                       | 布局 / 面板                    |
 * | View Mode                            | 视图模式                       |
 * | Lit / Unlit / Lighting Only          | 光照 / 无光照 / 仅光照         |
 * | Wireframe / Lit Wireframe            | 线框 / 光照线框                |
 * | Normals / Depth / Instances          | 法线 / 深度 / 实例             |
 * | Perspective / Top / Front / Right    | 透视 / 顶视 / 前视 / 右视      |
 * | Selection                            | 所选（聚焦所选、隐藏所选、隔离所选） |
 * | Spawn / Despawn / Duplicate          | 创建 / 删除 / 创建副本（“复制”“粘贴”留给剪贴板） |
 * | Undo / Redo                          | 撤销 / 重做                    |
 * | Camera / Mesh / Sprite               | 相机 / 网格 / 精灵             |
 * | Skeleton / Joint                     | 骨架 / 关节                    |
 * | Rigid body / Collider                | 刚体 / 碰撞体                  |
 * | Animation Clip / Pose Preview        | 动画片段 / 姿势预览            |
 * | Animation Player / Timeline          | 动画播放器 / 时间轴            |
 * | Statistics                           | 统计（FPS、GPU、CPU 不译）     |
 * | Developer Tools                      | 开发者工具                     |
 * | Profiler                             | 性能分析                       |
 * | Threads (Profiler tab)               | 线程                           |
 * | App Thread / Worker                  | 应用线程 / 工作线程            |
 * | Step (its number) / System / Schedule / Pass | 不译                   |
 * | VFX Graph / Emitter / Sub-emitter / Burst | VFX 节点图 / 发射器 / 子发射器 / 爆发 |
 *
 * Style: full-width punctuation within sentences (，。：；“”) and `…` for an ellipsis; a half-width
 * space between Han characters and Latin letters or digits, none around full-width punctuation.
 * Plurals give only `other`. Lists and units come from `Intl`. Command titles are verb + object,
 * buttons short verbs, empty states whole sentences. Key names stay as printed on the keyboard.
 */
import type { Messages } from "../en-US/index.ts";
import { assets } from "./assets.ts";
import { commands } from "./commands.ts";
import { console } from "./console.ts";
import { dock } from "./dock.ts";
import { game } from "./game.ts";
import { inspector } from "./inspector.ts";
import { keymap } from "./keymap.ts";
import { keys } from "./keys.ts";
import { profiler } from "./profiler.ts";
import { shell } from "./shell.ts";
import { start } from "./start.ts";
import { timeline } from "./timeline.ts";
import { tree } from "./tree.ts";
import { vfx } from "./vfx.ts";
import { viewport } from "./viewport.ts";

export const zhCN: Messages = {
  shell,
  dock,
  tree,
  viewport,
  game,
  inspector,
  assets,
  console,
  timeline,
  profiler,
  vfx,
  commands,
  keys,
  keymap,
  start,
};
