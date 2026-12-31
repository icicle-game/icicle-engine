# Editor 外壳：48 px 单行头部、视口居中的三列岛式 Dock、24 px 状态栏、视口内浮动工具组、整窗起始界面

> **Note:** `play.pause` 是 F7、`play.step` 是 F8，见 [ADR-0066](0066-editor-interaction-model.md)。视口统计由 Editor 自己画，不是 Screen Message。

本 ADR 定下自绘 GPU Editor 的外壳布局与信息架构，是 ADR-0058（岛、一个强调色、视口是主角、Play 状态全局可见、Ctrl+K）的具体落地，界面跑在 ADR-0059 的 Editor App 里，尺寸与颜色取 ADR-0060 的 Token。文中尺寸是 Default Density 下的逻辑像素；Compact 时头部、标签条、状态栏、工具条按 `size.*` 换值，布局规则不变。线框图另见 [assets/0061-editor-shell-wireframe.svg](assets/0061-editor-shell-wireframe.svg)。

## 窗口骨架

从上到下只有三段：头部 48（`size.header`，Compact 40）、Dock、状态栏 24（`size.statusBar`）。Dock 距窗口左右和底边各 4（`island.gap`），顶边直接贴着头部（头部是 `surface.app` 底色，头部控件 28 高、垂直居中，上下各留 10 px，Compact 是 24 高、各留 8；控件高是组件 Token `header.control`，等于 `size.control` + 4）。没有单独的工具栏行、菜单栏行、标签栏行或提问栏。首次启动窗口为 1600×900（不超过工作区的 90%），之后记住上次的位置和大小；最小窗口 960×600。

```
1600 × 900（默认密度；一格字符不按比例，坐标以标注为准）
y=0    ┌───────────────────────────────────────────────────────────────────────────────────────────────────────┐
       │ [≡] my-game ▾ / main ●              [ > | || | >| ] Playing 00:12 [Search  Ctrl K][Default ▾][◐][⚙] _ □ x │
y=48   ├─┬────────────────┬─┬────────────────────────────────────────────────────────┬─┬─────────────────────┬─┤
       │ │ Hierarchy    ⋯ │ │ Viewport  Game          (tabs on app color)            │ │ Inspector  [lock] ⋯ │ │
       │ │ [Filter     ]  │ │ ╭────────────────────────────────────────────────────╮ │ │                     │ │
       │ │ ▾ World        │ │ │ [A tools][B space·snap][C camera]   ! [D display]  │ │ │ ▸ Transform         │ │
       │ │   Camera       │ │ │ [E stats]                                          │ │ │ ▸ Mesh Renderer     │ │
       │ │   Sun          │ │ │             Viewport image 1004 x 572              │ │ │ ▸ Visibility        │ │
       │ │ ▸ Citadel      │ │ │                                                    │ │ │ [+ Add Component]   │ │
       │ │                │ │ │                                             [F xyz]│ │ │                     │ │
       │ │   260 x 824    │ │ ╰────────────────────────────────────────────────────╯ │ │     320 x 824       │ │
y=652  │ │                │ ├────────────────────────────────────────────────────────┤ │                     │ │
y=656  │ │                │ │ Assets  Console                                  ⋯     │ │                     │ │
       │ │                │ │ assets / models                  [Filter     ]         │ │                     │ │
       │ │                │ │ [citadel Model] [hero Material] [campfire VFX Effect]  │ │                     │ │
       │ │                │ │                       1004 x 216                       │ │                     │ │
y=872  ├─┴────────────────┴─┴────────────────────────────────────────────────────────┴─┴─────────────────────┴─┤
y=876  │ ● Playing  Saved main             ⊗0 ⚠2     Importing 3/12  1 sel · 1,204 ent  60 fps · 16.6 ms  Arc B580 │
y=900  └───────────────────────────────────────────────────────────────────────────────────────────────────────┘
       x=0 4              264 268                                                    1272 1276               1596 1600
```

## 头部（48）

一行合并：没有系统标题栏（原生窗口无边框），也没有内联菜单栏。头部所有空白处是窗口拖动区，双击切换最大化。

| 区 | 内容（从左到右） | 尺寸与规则 |
|---|---|---|
| 左 | **主菜单按钮**：应用标志（20 px 单色字形）本身就是汉堡按钮，Tooltip 标题 "Main Menu"、快捷键 "Alt"，单按 Alt 或 F10 也打开；菜单是 File / Edit / Entity / View / Window / Help 六个子菜单，每一项都是 Editor Command | 48×48，占满头部高度 |
|  | **Project 按钮** `my-game ▾`：Recent Projects、Open Project…、New Project…、Reveal in File Manager、Close Project（回到起始界面） | 高 28，文字 `type.bodyStrong`，最宽 200，超出省略 |
|  | `/` 分隔（三级文字色）+ **Scene 按钮** `main ●`：只写名字（ADR-0069），另有同名 Scene 时是 `main · scenes`；Tooltip 给完整路径与 Asset Id；Scene 文件改名或移动后按钮跟着它；点开列出 Project 里的 Scene；有未保存的修改时名字后跟 6 px 圆点，用二级文字色而不是强调色 | 文字最宽 240 |
| 中 | **Play 段控件** `[▶ Play \| ⏸ Pause \| ⏭ Step]`：三段 32×28，只圆外侧两角；以窗口而不是剩余空间水平居中，所以永远不动；底色是组件 Token `header.controlBg`（见下） | 96×28，x = W/2 − 48 |
|  | **Play 状态标签**：挂在段控件右侧 8 px，不参与居中：Edit 时不显示；`Playing · 00:12.4`、`Paused · frame 742`，等宽数字，二级文字色 | 最宽 160 |
| 右 | **Command Palette 入口**：画成搜索框（`surface.input` 底，`radius.sm`），占位文字 "Search commands"，右侧键帽 "Ctrl K"；点击打开 Command Palette（居中、贴头部下沿 8 px，宽 `min(0.62·W, 600)`） | 240×28；窗口宽 < 1440 时缩成 28×28 的搜索图标 |
|  | **Layout 切换器** `▦ Default ▾`：下拉菜单列出 Layout 预设、用户的 Named Layout，分隔线后是 Save Layout As…、Reset to “Default”、Delete Layout…；当前 Layout 与所应用的那个不同时名字后加 "•" | 最宽 120；窗口宽 < 1200 时只留图标 |
|  | **主题切换** `◐`：运行不带参数的 `view.theme`，即 ADR-0060 的主题 Quick Pick（上下移动实时预览，Enter 确认，Esc 还原）；Quick Pick 末尾两项是 Edit Theme…（`view.edit-theme`）与 New Theme…（`view.new-theme`） | 28×28 |
|  | **Settings** `⚙`（Ctrl+,），打开 Settings 模态框 | 28×28 |
|  | **窗口控制** 最小化 / 最大化·还原 / 关闭：占满头部高度，关闭悬停时用错误色底、白色图标 | 各 46×48，贴右边 |

头部直接画在 `surface.app` 上，所以头部里带底色的控件（Play 段控件）不用 `surface.control`，而用组件 Token `header.controlBg`：暗色取 `surface.control`，亮色取 `surface.panel`。亮色的推导里 control 与 app 只差 0.25Δ（Glacier Light 1.03:1），段控件在头部上会消失（外壳原型实测）；亮色里白色控件压在灰色头部上，与暗色里浅一档的控件压在深色头部上是同一层级关系。

间距：同组图标按钮间 4，组间 8；右区左边界与 Play 状态标签至少留 24，不够时按"Palette 入口缩成图标 → Layout 切换器只留图标 → Scene 名截短到 120 → Project 名截短到 120"的顺序让位。1600 宽时右区从 x = 1026 起：Palette 1026–1266、Layout 1274–1386、主题 1394–1422、Settings 1426–1454、窗口控制 1462–1600；Play 段控件 752–848。

Play 状态在三处同时可见：

| 状态 | Play 段控件 | 视口岛 | 状态栏第一项 |
|---|---|---|---|
| Edit | 三段中性；Pause、Step 不可用，Tooltip 写明"Available while playing" | 无边圈 | `○ Edit`（三级文字色） |
| Playing | ▶ 换成 ■ Stop，图标为 `accent.base`，整组底为 `accent.muted` | 图像外沿 `stroke.playEdge` 的 `play.running` | `● Playing`（强调色圆点） |
| Paused | ⏸ 呈按下态，图标为 `status.warning`，整组底为 `status.warningMuted` | 图像外沿 `play.paused` | `● Paused`（警告色圆点） |

三处都读 Editor 自己的 Play 状态（agent 经 `editor.state.play` 读同一个值）。

外壳的 Editor Command 与默认键（id 以此为准；键位冲突与作用域由「交互模型」裁定）：

| id | 默认键 | 说明 |
|---|---|---|
| `play.toggle` | F5 | Play / Stop |
| `play.pause` | F6 | 暂停 / 继续 |
| `play.step` | F7 | 运行中先暂停再走一帧 |
| `palette.open` | Ctrl+K | Command Palette |
| `menu.open` | Alt、F10 | 主菜单 |
| `settings.open` | Ctrl+, | Settings 模态框 |
| `dock.toggle-maximize` | Shift+Space | 最大化 / 还原焦点所在的组 |
| `window.toggle-fullscreen` | F11 | 全屏 |
| `panel.focus.<panel-id>` | Ctrl+1 … Ctrl+9 | 按下表前九个 Panel 的顺序；没开的 Panel 开到 home 并聚焦 |
| `layout.apply` / `layout.save-as` / `layout.delete` / `layout.reset` | — | 参数 `{name}`；`layout.reset` 重新应用当前所基于的预设 |
| `project.open` / `project.new` / `project.close` | Ctrl+O（open） | `{path?}`、`{template \| example, name, location}`、无参数 |
| `scene.new` / `scene.open` / `scene.save` / `scene.save-as` | Ctrl+S（save）、Ctrl+Shift+S（save-as） | `{path?}` |

## Panel 与默认 Layout

| Panel id | 标题 | 图标（Lucide） | 默认 | home | 可关闭 | 最小尺寸 | 工具条行 |
|---|---|---|---|---|---|---|---|
| `hierarchy` | Hierarchy | `list-tree` | 开 | 左列 | 是 | 200×160 | 有：Filter 搜索框 + 类型过滤 |
| `viewport` | Viewport | `box` | 开 | 中上组，首个标签 | **否** | 320×200 | 无：浮动工具组 |
| `game` | Game | `gamepad-2` | 开 | 与 `viewport` 同组 | 是 | 320×200 | 无：浮动工具组 |
| `inspector` | Inspector | `sliders-horizontal` | 开 | 右列 | 是 | 268×160 | 无（头部动作：锁定目标） |
| `assets` | Assets | `folder` | 开 | 中下组，首个标签 | 是 | 320×120 | 有：路径面包屑 + Filter |
| `console` | Console | `terminal` | 开 | 与 `assets` 同组 | 是 | 280×100 | 有：Filter + 级别开关 |
| `timeline` | Timeline | `film` | 按需 | 中下组 | 是 | 480×140 | 有：播放控制与 Clip 选择 |
| `vfx-graph` | VFX Graph | `sparkles` | 按需 | 中下组 | 是 | 480×240 | 无：浮动工具组 |
| `profiler` | Profiler | `activity` | 按需 | 中下组 | 是 | 480×160 | 有：录制控制 + 范围 |
| `theme-editor` | Theme Editor | `palette` | 按需 | 与 `inspector` 同组 | 是 | 300×240 | 无（ADR-0060） |

- 视口 Panel 叫 **Viewport**，不叫 Scene：Scene 是 Asset，头部的 Scene 按钮才是它。
- 底部 Panel 叫 **Assets**（Asset Browser），不叫 Content 或 Project：词表里 Asset 明确避免 Content，Project 是整个目录。ADR-0060 里的 "Content Browser" 指的就是它。
- **没有 Material Panel。** 在 Assets 里选中一个 Asset（例如 Material）时，Inspector 检视这个 Asset（预览球 + 参数）。Inspector 跟随最后一次选中的东西：Selection（Entity）或 Assets 里的 Asset；头部的锁定按钮把当前目标钉住，不再跟随。
- 按需 Panel 从 Window 菜单、Command Palette、`Ctrl+数字`或双击对应 Asset（VFX Effect 开 VFX Graph）打开，开到 home 并成为活动标签。

**默认 Layout 是三列**：Hierarchy 占左列全高，Inspector 占右列全高，中列上是 Viewport/Game 组、下是 Assets/Console 组。底部组只在中列下面，不横跨左右两列。中列是唯一的伸缩组：窗口变大变小时左右列宽和底部组高保持像素值不变，只有中上组吸收差值；拖动分隔条改的也是像素值。默认值（再取 4 的倍数）：

- Hierarchy 宽 `clamp(240, 0.1625·W, 300)`
- Inspector 宽 `clamp(300, 0.225·W, 420)`：标签与字段并排（ADR-0066），这个宽度下常见的名字都看得全
- 底部组高 `clamp(180, 0.26·H_dock, 320)`，`H_dock = H − 48 − 24 − 4`

| 窗口 | Dock | Hierarchy | 中列 | Viewport 组 | 底部组 | Inspector |
|---|---|---|---|---|---|---|
| 1280×720 | 1272×644 | 240 | 724 | 724×460 | 724×180 | 300 |
| 1600×900 | 1592×824，x 4–1596，y 48–872 | 260，x 4–264 | 964，x 268–1232 | 964×604，y 48–652 | 964×216，y 656–872 | 360，x 1236–1596 |
| 2560×1440 | 2552×1364，x 4–2556，y 48–1412 | 300，x 4–304 | 1824，x 308–2132 | 1824×1040，y 48–1088 | 1824×320，y 1092–1412 | 420，x 2136–2556 |

2560 宽时 Viewport 组的图像区是 1824×1008，接近 16:9。

**岛与分隔条**：每个 Panel 组是一块 `island.radius` 6 的岛（`surface.panel`，`elevation.none`）；岛间缝隙 4，分隔条命中区 8（`size.splitterHit`，向两侧岛内各伸 2），悬停 150 ms 后缝隙中线显示 2 px `border.strong`，拖动时变成 `accent.base`；光标为双向箭头。组的最小尺寸取组内 Panel 最小尺寸的最大值；拖到最小值后分隔条停住，不把别的组挤没。窗口缩到所有组的最小值之和时，窗口本身不再缩小。

**Dock 能做的**：拆分、并入标签、拖标签重新停靠（5 个落区：上下左右与中心，落区画 `accent.muted` 加 1 px `accent.base` 边，落位用 `motion.layout`）、拖着标签悬停另一个标签 500 ms 切到它、最大化一个组（双击标签或 Shift+Space，再按还原）、关闭再打开。**这一版没有浮动组和 Popout**：ADR-0058 拒绝悬浮面板；原生多窗口留到以后。

**持久化**：当前 Layout 按 Project 存在 `.icicle/editor/layout.toml`，格式版本 `LAYOUT_VERSION = 3`（存树、各组像素尺寸、活动标签、视口分格），不迁移旧文件；用户的 Named Layout 存在用户配置目录 `icicle/editor/layouts.toml`（目录规则同 ADR-0048）。Layout 变化 500 ms 不再变就写一次。空文件（只有空白）是合法的空 TOML，等同没有文件：显示 Default，照常保存。读不出或解析失败（版本不符也算，没有兼容要求）时显示 Default、保持文件不动、弹一次错误 Toast，写明文件名、拒绝的原因和“删除这个文件即可重置”，直到下次打开 Project 重新读成功之前都不写它：覆盖会丢掉用户的布局，文件留给用户修或删。同在 `.icicle/editor/` 下的 `hierarchy.toml`、`assets.toml`、`vfx-graph.toml`、`anim-graph.toml` 用同一规则；读失败后，本会话里对它们的改动只留在内存中。用户的 `layouts.toml` 也用同一规则，只是“重新读成功”指 Editor 下次启动或文件被改动后重读，这之前“布局另存为”报告失败，不把布局留在内存里假装已保存；整个文件能解析时，单个不可用的 Named Layout 照旧跳过。`recent.toml` 同样，读失败后到 Editor 下次启动前不写。这些文件都经过一个 module（`EditorFile`）：正在读的时候发生的改动，等文件内容并入后再写；写入按改动的先后落盘，写进状态所读自的那个 Project；换 Project 或关闭 Editor 时，还在等 500 ms 的那次立刻写完。写不进去时弹一次带原因的错误 Toast，改动留在内存里，不自动重试；下一次改动照常再写，写成功后再失败才再次提示。`settings.toml` 等按单项写的设置用同一规则。

## Layout 预设

不引入独立的"工作区"概念：头部的 Layout 切换器应用的就是 Named Layout，内置的三个叫预设，用户的与预设分属两个命名空间、不能覆盖预设。三个预设只在底部组的内容和高度上不同，左右列不变：

| 预设 id | 标题 | 底部组 | 底部组高 |
|---|---|---|---|
| `default` | Default | Assets、Console（Assets 活动） | `clamp(180, 0.26·H_dock, 320)` |
| `animate` | Animate | Timeline、Assets、Console（Timeline 活动） | `clamp(240, 0.34·H_dock, 400)` |
| `vfx` | VFX | VFX Graph、Assets、Console（VFX Graph 活动） | `clamp(280, 0.45·H_dock, 640)` |

"Reset Layout" 就是重新应用当前所基于的预设。

## 标签与 Panel 头部

- **标签条**高 32（`size.tab`），在岛内顶部，底色与岛体相同（`surface.panel`）；活动标签不画单独的底，靠 `text.primary` + `type.bodyStrong` 和 2 px 指示线区分；非活动标签用 `text.secondary` + `type.body`，悬停叠 `state.hover`。
- **指示线**（`stroke.indicator`）画在活动标签底边、左右各缩进 8，换标签时用 `motion.layout` 滑过去：只有键盘焦点所在的组用 `accent.base`，其他组用 `text.tertiary`。所以任意时刻屏幕上最多一条强调色指示线。
- **标签**：左右内边距 12，图标 16 + 间距 6 + 标题；关闭按钮 16，槽位一直保留（不让宽度跳动），只在悬停或活动时显示图标；中键关闭；不可关闭的 Viewport 没有槽位。标签放不下时先只留图标（Tooltip 给标题），再不够就在右端出现 `▾` 溢出菜单。
- **单标签组也画标签条**：它是停靠拖动的把手、焦点指示线的位置和 Panel 动作的位置。
- **标签条与内容之间默认没有线**；内容向上滚动后才出现 1 px `border.subtle`。
- **Viewport 所在的岛**例外：标签条透明、压在 `surface.app` 上，岛体就是圆角 6 的图像；Play 状态的 1 px 边圈画在图像外沿。

Panel 内工具条的规则：

1. **Panel 动作放在标签条右端**：只显示活动 Panel 的动作，最多 3 个 24×24 图标按钮（`size.control`，图标 16），多出的收进 `⋯`；
2. **每个 Panel 最多一行工具条**，高 32（`size.toolbar`），底色同岛体，只放搜索、过滤、面包屑这类"作用于下面列表"的控件；不叠第二行，不在 5 个及以下的图标之间加分隔线，组与组之间留 8；
3. 搜索框高 24、`radius.sm`、`surface.input`，占位文字写明搜索对象（"Filter entities"）；
4. 画面类 Panel（Viewport、Game、VFX Graph）不用工具条行，工具做成浮在内容里的分段组（见下节）；
5. 每个按钮都是 Editor Command，都有 Tooltip，写明动作与快捷键。

## 状态栏（24）

`surface.app` 底色，不是岛；左右内边距 12，项间距 16，`type.caption`（11 px）、`text.secondary`，数字一律等宽；每项都有 Tooltip，能点的项悬停有叠加。左对齐三项，右对齐其余，窗口不够宽时从右往左依次隐藏 UI 缩放、超分、GPU、后台任务：

| # | 项 | 示例 | 数据来源 | 点击 |
|---|---|---|---|---|
| 1 | Play 状态 | `○ Edit` / `● Playing` / `● Paused` | Editor 自己的 Play 状态（`editor.state.play`） | 无 |
| 2 | 消息 | 最新一条警告或错误日志，或 Editor 的操作回执（"Saved main"），省略到可用宽度 | `log.read` | 打开 Console |
| 3 | 计数 | `⊗ 0  ⚠ 2`，大于 0 时才用语义色 | `log.read` | 打开 Console 并按级别过滤 |
| 4 | 后台任务 | `Importing 3 of 12`，没有任务时整项不显示；不用转圈动画 | **新：`asset.jobs`** | 打开 Console |
| 5 | 选择与规模 | `1 selected · 1,204 entities` | Selection + `world.stats` | 无 |
| 6 | 帧 | `60 fps · 16.6 ms`；按需重绘、没有新帧时显示 `Idle` | 焦点 Viewport 所属 App 的 `render.frame_stats`，至多 4 Hz（ADR-0059） | 打开 Profiler |
| 7 | GPU | `Intel Arc B580 · T2`；软件适配器显示为警告色 `lavapipe (software)` | **新：`render.device_info`** + `render.frame_stats.tier` | Settings › Rendering |
| 8 | 超分 | `FSR3 67%`，没有超分时不显示 | `render.view_info` | Settings › Rendering |
| 9 | UI 缩放 | `125%`，100% 时不显示 | User Preferences（`settings.toml` 的 `uiScale`） | 运行 `view.ui-scale` |

状态栏在 Play 时不整条变色：Play 状态已经在头部、视口边圈和第 1 项三处可见。

## 视口叠加层

Viewport 图像里只有浮动的分段组，没有贴边的工具栏行。每组高 32（`size.toolbar`），内边距 4，按钮 28×24、图标 16，分段只圆外侧两角（`radius.md`）；组底为 `viewport.chrome` 加 `blur.viewportChrome`（模糊的是 Editor 帧里已画好的视口图像，ADR-0059）、`elevation.low` 和 1 px `border.default`；组间距 4，距图像边 8。开着的开关与当前工具用 `accent.base` 图标加 `state.press` 底，不用实心强调色底。下面的文字图以 28 高示意。

```
Viewport image 1004 x 572 (Viewport group 1004 x 604 minus the 32 tab strip)
┌────────────────────────────────────────────────────────────────────────────────────────────────┐
│ [Sel Q|Move W|Rot E|Scale R] [World|Snap 0.5m▾|15°▾] [Perspective▾]    ! [Lit▾][Show▾][Cells▾] │
│  A tools                      B space + snap           C camera      warn D display + cells    │
│ 60 fps · 16.6 ms                                                                               │
│ CPU 4.1 ms                    E stats and other Screen Messages                                │
│ GPU 9.8 ms                                                                                     │
│                                   Fly: WASD · Shift faster                                     │
│                                   (transient hint, bottom center, fades in 1.5 s)              │
│                                                                                      ╭──────╮  │
│                                                                            F compass │  Y   │  │
│                                                                                64x64 │ Z──X │  │
│                                                                                      ╰──────╯  │
└────────────────────────────────────────────────────────────────────────────────────────────────┘
```

| 组 | 位置 | 内容 |
|---|---|---|
| A 变换工具 | 左上 | Select Q、Move W、Rotate E、Scale R，单选 |
| B 空间与吸附 | A 右侧 | World/Local 切换；位移吸附开关 + 步长下拉；角度吸附开关 + 步长下拉 |
| C 相机 | B 右侧 | 投影与视角下拉：Perspective、Top、Bottom、Front、Back、Left、Right；菜单里还有相机速度、FOV、Frame Selection（F） |
| 警告标记 | D 左侧 | 有降级时才出现的警告色图标：画面没在实时刷新、超分回退、软件适配器；Tooltip 说明原因与去处 |
| D 显示与分格 | 右上 | View Mode 下拉（默认 Lit，列出全部 View Mode）；Show 下拉（Ground Grid、Gizmos、Selection Outline、Bounds、Stats）；Viewport 分格下拉（1 / 2 / 4 格） |
| E 统计与其他屏幕消息 | 左上，浮动组下方 8，止于罗盘上方 | 由显示的 App 自己画的 Screen Message（ADR-0070），与主题无关；Show › Stats 打印或清除帧、CPU、GPU 一条，只在焦点格 |
| F 轴罗盘 | 右下 | 64×64，正轴实心带字母、负轴空心；点轴切到对应正交视角，拖动绕选中物体旋转 |
| 临时提示 | 底部居中 | 飞行、相机速度变化等提示，1.5 s 后淡出 |

- **变窄**：格宽 < 640 时 B 收进 A 末尾的 `⋯`；< 520 时 C 和 D 合成一个 `⋯`；格高 < 400 时罗盘缩到 48、统计只留一行。
- **分格**：2 / 4 格时只有焦点格显示完整的组，其他格左上只显示一个小标签（"Top · Wireframe"，点击成为焦点格）；焦点格外沿 1 px `border.strong`。各格依次是 Edit App 的 `main`、`viewport-2`…`viewport-4`；Play 时 Viewport 只有一格，显示 Play App 的 `viewport`（ADR-0059）。
- **Game 的叠加层**：左上一组 `[Free ▾][1× ▾]`（尺寸：Free、16:9、16:10、4:3、1920×1080、1280×720；缩放 0.5×–2×），右上一组 `[Stats]`；没有变换工具和罗盘。

**Viewport 与 Game 的关系**：默认在同一组里做两个标签。按 Play 时，如果两者同组，就切到 Game；按 Stop 时，如果用户在运行期间没有自己切过标签，就切回 Viewport。设置项 `play.focusGameView`（默认 true）可以关掉自动切换。想同时看两者，就把 Game 拖到旁边拆分。Game 显示 Play App 的 `main`；运行中点进 Game 就把输入交给游戏（`host.set_input_focus`），按 Host 保留的 Shift+F1 或在 Game 外按下指针还给 Editor（ADR-0059）；交出输入期间 Game 标签条右端显示一枚 `Shift+F1 to release` 的 `type.caption` 提示。

## 空状态

空状态都是一句 "No X yet." 加最多两个链接，链接就是 Editor Command：

| 场合 | 显示 |
|---|---|
| Inspector，没有选中 | 检视当前 Scene：标题是 Scene 名，下面是 World 里有 schema 的 Resource 卡片（环境、渲染、物理设置等，`world.get_resources` / `world.insert_resources` + `scene.schema`）；标题下一行三级文字 "No selection — showing scene settings" |
| Inspector，选中多个 | 显示共同的 Component，不同的值显示为混合态（细节由 Inspector 的票定） |
| Hierarchy，场景为空 | "No entities in this scene." · Create Empty（Ctrl+N）· Add from Assets… |
| Viewport，场景为空 | 只有 Ground Grid；底部居中一行三级文字 "Empty scene — drag an asset here or create an entity (Ctrl+N)"，出现第一个 Entity 后消失 |
| Viewport，没有打开 Scene（Project 没有起始 Scene） | 居中："No scene open." · Open Scene… · New Scene |
| Game，没在运行 | 居中："Not playing." · 主按钮 `▶ Play  F5` |
| Assets，空文件夹 | "This folder is empty." · Import… · Reveal in File Manager |
| Console，无消息 | "No messages." |
| Timeline，没有 Clip | "No Animation Clip selected." · Select an entity with an Animation Player or a Cutscene |
| VFX Graph，没有打开 | "No VFX asset open." · Open from Assets… |

New Scene 清空 Edit App 的 World（`world.apply` 销毁全部根 Entity），Scene 按钮显示 `Untitled ●`；第一次保存时问路径，写入用 `scene.save {path}`。

## 起始界面（Start Screen）

没有打开 Project 时（`icicle editor` 不带目录、Close Project、或给的目录不是 Project），整个窗口是起始界面，不是叠在空 Editor 上的弹窗。头部只保留主菜单按钮、"icicle" 字样、Command Palette 入口、主题、Settings 和窗口控制；没有 Play、Project、Scene 和 Layout。没有 Dock 和状态栏，内容是 `surface.panel` 底色的一块岛（x 4 起、贴头部、距底 4）。这时 Host 的 App 表里只有 Editor App，没有 `main`。

```
Start Screen, 1600 x 900; content column 880 wide, centered (x 360-1240), 96 below the header
┌────────────────────────────────────────────────────────────────────────────────────────────────┐
│ [≡] icicle                                     [Search  Ctrl K][◐][⚙]                    _ □ x │
├────────────────────────────────────────────────────────────────────────────────────────────────┤
│                                                                                                │
│    New Project (320) [Templates|Examples]  Recent Projects (520)                     Open...   │
│    [▣ Empty  A camera, a sun and a sky ]   my-game     ~/games/my-game              2h ago     │
│    [▣ 3D     Ground, shadows, a cube   ]   toon-demo   ~/dev/toon-demo              3d ago     │
│    [▣ 2D …]          (row 44, gap 4)       old-proj    ! Not found                  Remove     │
│    … First Person, Third Person, Platformer   (row 40, at most 12)                             │
│    Name      [my-game          ]                                                               │
│    Location  [~/games    ] [Browse]                                                            │
│                          [Create]                                                              │
│                                                                                                │
│    ! Not a Project: /home/me/foo   (only after a failed open)                                  │
└────────────────────────────────────────────────────────────────────────────────────────────────┘
```

- **New Project**：标题右侧的分段开关在 Templates 与 Examples 之间切换，默认 Templates；下面是一列行（图标、名称、一句说明），来自随引擎发布的 `Templates/` 与 `Examples/`，与 `icicle new --template`、`--example` 提供同一套、同一顺序（ADR-0050）；两边各记住自己选中的那一行；Name 默认 `my-game`，Location 默认上次用的父目录，目标已存在时字段下方报错；Create 是这一屏唯一的主按钮，成功后直接打开新 Project。
- **Recent Projects**：最多 12 条，最近的在前，每行项目名（一级文字）、路径（三级文字，中间省略）、相对时间；Enter 或单击打开，悬停出现 Remove；路径不存在的行显示警告色 "Not found" 和 Remove。没有最近项目时显示 "No recent projects." · Open…。
- **Open…**（Ctrl+O）：打开目录选择；没有原生对话框时退回为路径输入框加目录补全。
- 最近项目记在用户配置目录 `icicle/editor/recent.toml`（`[[projects]] path、opened`），按真实路径去重，Project 成功打开时写入；读写走 ADR-0060 的 `UserPreferenceStore` 同一套注入接口。
- 新建、打开、关闭 Project 是 Editor Command（`project.new` / `project.open` / `project.close`），不是 Host Method（ADR-0050 的结论不变）。Editor 包只调注入的 `ProjectSession { open(dir), create({template | example, name, location}), close() }`，由 `cli` 的 `icicle editor` 实现：`create` 复制与 `icicle new` 同一套模板与示例；`open` 丢弃表里的 Game App（旧 Project 的 Endpoint File 随之删除），把 Host 指向新目录，再建 `main`；Editor App 不重建。agent 在运行中的 Editor 里用 `editor.run_command` 做同样的事，不经 Editor 时用 `icicle new` 与 `icicle editor <dir>`。

## Considered Options

- **内联菜单栏（File Edit … 直接排在头部）**：拒绝。要占 300 px 以上，和 Project/Scene 名抢位置；Command Palette 加汉堡菜单加 Alt 已经覆盖了发现和键盘可达。
- **两行头部（标题栏 + 工具栏）或再加一条主工具栏**：拒绝。多占 30–40 px 高度，调研里的各家都在往单行收敛。
- **撤销/重做按钮放头部**：拒绝。Ctrl+Z 和 Edit 菜单已经足够，头部保持安静。
- **底部组横跨三列（Unity 默认）**：拒绝。Hierarchy 和 Inspector 都是长列表，全高收益更大；视口宽度不受影响。
- **按比例缩放所有组**：拒绝。窗口变大时侧栏没必要变宽，多出的空间都给视口。
- **单标签组隐藏标签条（Flax）**：拒绝。会失去停靠把手、焦点指示和 Panel 动作的位置。
- **标签条用比岛体暗一级的底色、活动标签凸起**（VS Code、UE）：拒绝。要多一级底色；同色标签条加指示线（JetBrains Islands）更安静，"活动标签与内容同色"自然成立。
- **独立的 Material Panel**：拒绝。材质是一组扁平参数，Inspector 检视 Asset 就够了，同一份数据不要两个编辑入口。
- **Viewport 与 Game 默认并排**：拒绝。会把视口切成两半；同组标签加 Play 时自动切换覆盖了常见流程，需要并排时自己拆分。
- **视口工具条做成图像上方的一行**（旧版、UE 5.6 以前）：拒绝。ADR-0058 要求视口工具浮在画面里。
- **独立的工作区概念**（Blender 那种头部工作区标签）：拒绝。词表里 Layout 明确避免 Workspace；预设就是 Named Layout，一个切换器就够了。
- **浮动组与 Popout**：这一版不做。ADR-0058 拒绝悬浮面板；原生多窗口涉及 DPR、焦点和持久化，等有真实需求再说。
- **Play 时整条状态栏变色**（Flax）：拒绝。强调色要可数，三处指示已经足够。
- **起始界面做成叠在空 Editor 上的弹窗**：拒绝。没有 Project 时 Dock 里没有任何有意义的东西。
- **新建、打开 Project 做成 Host Method**：拒绝。ADR-0050 的理由（新建时没有可连的 Host）仍成立；运行中的 Editor 换 Project 已经能经 `editor.run_command` 由 agent 触发，不需要给每个 Host 都加这条能力。
- **换 Project 时连 Editor App 一起重建**：拒绝。主题、Layout 预设、命令历史这些 Editor 自己的状态没理由丢，切换也更慢。

## Consequences

- 头部的窗口控制与拖动用 ADR-0059 的 `host.window` / `host.window_control`（`start_move`、`start_resize`），Game 的输入交接用 `host.set_input_focus`，Viewport 分格用 `render.set_window_size`；这些不再另开。本 ADR 新增的协议能力，按 ADR-0020 先于界面实现：
  1. **`render.device_info {}`**（read）→ `{adapter: {vendor, architecture, device, description, fallback: boolean}, backend, tier}`：状态栏 GPU 项与视口警告标记。Shared Device 下所有 App 返回相同的值。
  2. **`app.info` 增加 `frame`（已 Step 的帧数）与 `time`（模拟秒数）**：头部的 Play 状态标签。
  3. **`asset.jobs {}`**（read）→ `{importing, baking, done, failed: [{path, error}]}`，`done` 是本轮批次里已完成的数量，队列清空后归零：状态栏后台任务项。
  4. **`editor.state` 增加 `project: Nullable<{path, name}>`、`scene: Nullable<{path, dirty}>`、`layout: {base, modified}`、`recentProjects: [{path, name, opened, exists}]`**：agent 读到的与头部、起始界面显示的是同一份。
- 不需要新协议的：起始界面、Layout 文件、Viewport/Game 的切换规则——它们是 Editor 自己的界面状态，写操作都是上表的 Editor Command，agent 经 `editor.run_command` 运行。
- 新增 Panel `theme-editor` 来自 ADR-0060，home 定为与 Inspector 同组。ADR-0060 提到的 Material 节点图只有在材质真有节点图时才会成为 Panel；在那之前材质参数由 Inspector 的 Asset 检视编辑。
- `icicle editor` 的 `<projectDir>` 变成可选，不给时打开起始界面。
- 默认 Layout 的公式与 1280×720、1600×900、2560×1440 三组像素值可以直接写成单元测试；旧 workbench 的布局测试随重写删除。
- Dock 模型（`dock.ts`）要从比例改为像素尺寸加一个伸缩组，并补 Panel 最小尺寸；`LAYOUT_VERSION = 3`，旧 Layout 不迁移。
- macOS 的窗口控制（左侧红绿灯）不在本次验证范围；以后支持时左区整体右移 72。
