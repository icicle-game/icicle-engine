# 主流引擎与创作工具编辑器 UX 调研

> 问题：当代引擎与创作工具的编辑器界面，哪些设计做法让它们"看起来精致、用起来顺手"，哪些值得本引擎的自绘 GPU Editor（`packages/ui`）采用？
>
> 调研日期：2026-11-29。范围：Unreal Engine 5.4–5.6（Slate/Starship）、Unity 6、Godot 4.4–4.6、Blender 4.x/5.x、Flax、O3DE、Bevy（`bevy_feathers` + `bevy_editor_prototypes`）、Figma UI3、Linear、Zed（GPUI）、Rive、Spline、Houdini 20–22、JetBrains New UI / Islands、VS Code。

## 0. 方法与可信度

- 能读源码的工具都以**源码中的常量和主题文件**为准，包括 Godot、Blender、Zed、Bevy、Flax、O3DE、VS Code、IntelliJ Community 和 Unity C# Reference。Unreal 的源码同样直接读取，它在 `EpicGames/UnrealEngine` 仓库里，必须把 Epic 账号关联到 GitHub 才能打开，下文给出的路径对未关联的读者会返回 404。
- 闭源工具只用官方文档、官方设计系统和官方博客：Unity Editor Design System、Figma、Linear、Rive、Spline、Houdini 都属于这一类。这几家几乎不公开像素值，所以它们的结论偏重**交互行为**，不偏重数值。
- "（计算）"表示由源码公式推算出的值。"（未核实）"表示找不到一手来源佐证。
- 行号对应 2026-11 抓取时的 master/main 分支，以后可能漂移。Zed 的链接固定在提交 `9fa23a0c`。
- Issue 要求"附截图或官方文档出处"。本文统一给官方文档或源码链接，没有附截图：截图里读不出精确数值，也会很快过时。

链接前缀约定：

| 简写 | 展开 |
|---|---|
| `Z/` | `https://github.com/zed-industries/zed/blob/9fa23a0cf0d173f29afc19998b029855ba298326/` |
| `UE/` | `https://github.com/EpicGames/UnrealEngine/blob/ue5-main/`（需要关联 Epic 账号） |
| `GD/` | `https://github.com/godotengine/godot/blob/master/` |
| `BL/` | `https://github.com/blender/blender/blob/main/` |
| `IJ/` | `https://raw.githubusercontent.com/JetBrains/intellij-community/master/` |
| `VS/` | `https://github.com/microsoft/vscode/blob/main/` |
| `BV/` | `https://github.com/bevyengine/bevy/blob/main/crates/bevy_feathers/src/` |
| `UCS/` | `https://github.com/Unity-Technologies/UnityCsReference/blob/master/` |
| `FX/` | `https://github.com/FlaxEngine/FlaxEngine/blob/master/` |
| `O3/` | `https://github.com/o3de/o3de/tree/development/Code/Framework/AzQtComponents/AzQtComponents/Components/Widgets/` |

---

## 1. 结论先行

1. **层级主要靠底色阶梯表达，线和阴影只做辅助。** JetBrains Islands 把描边 alpha 全部设成 0，靠层间对比度至少 1.20:1 来分区。Zed 的 One Dark 每级相差约 8–15 L*。UE 的 #151515 → #1A1A1A → #242424 → #2F2F2F → #383838 每级相差 9–11。精致感来自**少而准**的几档中性色，不来自描边。
2. **一个强调色，只用在"焦点、选中、主按钮、活动指示"上。** VS Code 的 `#0078D4` 只画成 1–2px 的指示线。JetBrains 的工具栏悬停用白色半透明叠加，不用蓝色。Blender HIG 原文："Avoid accent colors when there's no need to grab attention… the UI should remain calm"。Godot 4.6 的树选中直接用中性灰，不用强调色。
3. **中性色要去掉色相。** Godot 4.6 去掉了蓝调，理由是"perceived white balance"。Linear 2026 改用更暖、更低饱和的灰。VS Code Dark Modern 是纯灰。Bevy 只保留了极轻微的冷调。
4. **行高收敛在 22–28px。** VS Code 为 22，JetBrains New UI 为 24（compact 22），Bevy 为 24，UE Details 为 26，Godot Inspector 为 28。Unity（18）和 O3DE（16）是旧时代的高密度做法，JetBrains 已经明确从 20 放大到 24。
5. **字号以 12–14px 为正文，只用一种字体族。** Inter 已经是事实标准：Godot 4.6、Blender 4.0+、Unity 6、JetBrains 和 Linear 都在用。UE 的 Details 用 8pt，过小，是反面例子。
6. **图标默认 16px，工具栏 20px，单色灰；颜色只用于语义**（运行为绿、停止为红、警告为黄）。
7. **圆角以 4px 为主**：Zed、Godot、Bevy、UE 的输入框和按钮都是 4px。浮层和卡片用 6–8px，窗口级"岛"用 10px。Tooltip 和菜单做成方角或小圆角都可以，但同一套界面要统一。
8. **数值拖拽是 Inspector 手感的核心。** 各家共识：在标签或字段本体上拖动；设一个阈值区分单击和拖动；Shift 加速、Ctrl/Alt 减速；有软范围时按范围换算速度；Enter 提交、Esc 回滚；支持表达式。Blender 和 Houdini 在此基础上还有多字段竖拖、value ladder 这类高阶玩法。
9. **"与默认值不同"必须看得见。** UE 只在值改动后显示 reset 箭头；Houdini 用粗体；O3DE 用橙色并贯穿卡片标题、折叠三角和标签三级；Blender 用状态底色区分 animated、keyed、driven 和 overridden。
10. **外壳朝"单行头部 + 命令面板"收敛。** 标题栏、菜单、工具栏、Play 控件合进一行 30–40px 的头部；菜单可以收进汉堡按钮；所有操作都能在命令面板（Ctrl/Cmd+K 或 Ctrl+Shift+P）里搜到。视口工具栏贴在视口内部，用分段按钮组，变窄时收进溢出菜单。

---

## 2. 外壳：标题栏、菜单、工具栏、Play、命令面板

| 工具 | 头部结构 | 高度 | 来源 |
|---|---|---|---|
| JetBrains New UI | 菜单（Windows/Linux）可选三种形态：并入工具栏、收进汉堡按钮（Alt+\\）、单独一行。工具栏从左到右依次是 Project、VCS、Run 三个 widget，次要动作收进下拉菜单 | `TitlePane.Button.preferredSize 40,40`，compact `40,30`（未找到明确的高度键，按此推断头部高 40 或 30）；工具栏按钮 30×30、图标 20，compact 为 26×26、图标 16 | https://www.jetbrains.com/help/idea/new-ui.html ；`IJ/platform/platform-resources/src/themes/expUI/expUI_dark.theme.json`；`IJ/platform/util/ui/src/com/intellij/util/ui/JBUI.java` |
| VS Code | 自绘标题栏，中央是 Command Center（搜索框），右侧是布局开关；菜单可以设为 compact，收进活动栏 | 有 Command Center 时 35，没有时 30 | `VS/src/vs/platform/window/common/window.ts`（`DEFAULT_CUSTOM_TITLEBAR_HEIGHT = 35`）；`VS/src/vs/workbench/browser/parts/titlebar/titlebarPart.ts` |
| Zed | 标题栏只放项目名、分支和协作信息，没有传统菜单栏 | macOS/Linux 为 `max(1.75rem, 34px)`，Windows 为 32 | `Z/crates/ui/src/utils/constants.rs` L10–24 |
| Godot 4.x | `expand_to_title` 默认开启，主菜单和运行按钮直接画进系统标题栏；中间是 2D/3D/Script/AssetLib 工作区切换 | — | `GD/editor/settings/editor_settings.cpp` |
| UE 5 | 依次是菜单栏、主工具栏（Save、模式切换、Create、PIE 控制 Play/Skip/Stop/Eject、Platforms）、视口工具栏；底部工具栏放 Content Drawer、Output Log 抽屉加命令行（Cmd/Python 切换）、版本控制等 | Slim 工具栏图标 20，padding (8,4) | https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-editor-interface ；`UE/Engine/Source/Runtime/SlateCore/Private/Styling/StarshipCoreStyle.cpp` L2357–2442 |
| Unity 6 | 主工具栏（app_toolbar 底色 #191919，全窗口最暗）；Play/Pause/Step 居中；6.3 起工具栏可以自定义（右键隐藏、拖动重排、保存为预设） | toolbar 21，按钮 20 | https://docs.unity.com/en-us/engine/6000.3/manual/unity-editor/editor-navigating-managing/toolbar-lp/toolbar ；USS 变量参考（见 §5） |
| Figma UI3 | 工具栏浮在画布**底部**；左栏依次是文件、页面、图层；右栏是属性 | — | https://www.figma.com/blog/our-approach-to-designing-ui3/ |
| Spline | 舞台顶部有 Preview / Edit / Code 三个标签，Preview 就是 Play；工具 dock 浮在画布上 | — | https://docs.spline.design/basics/understanding-splines-ui.md |
| Rive | 顶部工具栏里有 Design/Animate 模式切换（快捷键 Tab），两种模式可以各设一个舞台底色 | — | https://rive.app/docs/editor/fundamentals/design-vs-animate-mode.md |

**Play 控件的配色**：JetBrains Islands 的运行按钮底色 `#338555`（悬停 `#2A6E47`），停止按钮底色 `#C54E58`（悬停 `#A4414A`），见 `IJ/platform/platform-resources/src/themes/islands/ManyIslandsDark.theme.json`。Unity 有 `play_mode-background #606060`，并支持 Play mode tint。Flax 进入 Play 模式时状态栏变成 `#2F9135`，失败时变成 `#9C2424`（`FX/Source/Editor/Options/OptionsModule.cs` L290–360）。共同做法是：Play 状态必须一眼可见，并且要占据全局位置（状态栏、视口边框或标签页）。

**命令面板与全局搜索**：

- VS Code 的 Quick Input 宽度取 `min(窗口宽 × 0.62, 600px)`，水平居中、贴近顶部（`VS/src/vs/platform/quickinput/browser/quickInputController.ts`）。命令命名用 "Category: Name" 格式，不用 emoji。多步骤时在标题里写步数 "1/3"，分组用带标签的分隔线（https://code.visualstudio.com/api/ux-guidelines/command-palette 、 https://code.visualstudio.com/api/ux-guidelines/quick-picks ）。
- Zed 的 picker 默认宽 34rem，命令面板 38rem（`Z/crates/picker/src/picker.rs` L45；`Z/crates/command_palette/src/command_palette.rs` L148）。
- Houdini 的 Dashbox 用 Ctrl+Shift+P 打开，支持 `#node #pref #help` 这类标签过滤（https://www.sidefx.com/docs/houdini/basics/dashbox.html ）。
- Blender 4.0 起所有下拉菜单和右键菜单都能按 Space 搜索，最近搜过的项排在最前面（Blender 4.0 release notes，user_interface）。
- Bevy 编辑器设计原则："每个点击动作都有快捷键，每个菜单项都能在命令面板里找到"（`bevy_editor_prototypes/design-book`）。

---

## 3. 停靠布局、Panel 头部与标签页

**默认布局有共识**：中间是视口或画布；左侧放 Hierarchy/Outliner（UE 放在右上）；右侧放 Inspector/Details；底部放 Content Browser、Console、Timeline；Timeline 按需出现（Rive 进入 Animate 模式时才显示）。

| 指标 | 取值与来源 |
|---|---|
| 标签栏 / 标签高度 | Zed 32（内容 31）（`Z/crates/ui/src/components/tab.rs` L8–9）；VS Code 35，compact 22（`VS/src/vs/workbench/browser/parts/editor/editorTabsControl.ts`）；JetBrains `TabbedPane.tabHeight` 40；O3DE 30；Flax 20；UE TabPadding (4,3,10,4) |
| Panel 头部 | VS Code view pane 头 22（`VS/src/vs/base/browser/ui/splitview/paneview.ts`）；JetBrains 工具窗口头 41，compact 31（`JBUI.java`）；Bevy pane header 30（`BV/constants.rs`）；Blender `HEADERY = 26`（`BL/source/blender/makesdna/DNA_screen_types.h`）；Flax 20 |
| 分隔条 / 拖动手柄 | Zed dock 的拖动热区 6px（`Z/crates/workspace/src/dock.rs` L25）；O3DE 分隔条平时 #111111，悬停变成 #1E70EB |
| 默认侧栏宽 | Zed project 面板 240、git 面板 360、底部 320（`Z/assets/settings/default.json`）；Blender 面板 340、侧栏 280 |

**标签页的几种做法**：

- **激活标签与内容区同色、连成一片**，未激活标签与标签栏同色。VS Code、UE、Zed 都这样做：UE 的标签栏是 #151515，激活标签与内容区都是 Panel #242424。Zed 根据标签位置画 1px 描边，让激活标签"融入"内容区。
- **强调色只画成细指示线**：VS Code 用 `tab.activeBorderTop`，JetBrains 用 4px 下划线，Bevy 用 2px 指示条。JetBrains Islands 在下划线之外还给激活标签加一层淡色底（`#233558`）。
- 未激活标签的文字降低 alpha。JetBrains 未选中标签 alpha 0.75；Godot 的悬停标签取 base 色、alpha 0.6。
- 关闭按钮只在激活或悬停时显示：Flax 只在选中标签上显示；Godot 的默认值是 "If Tab Active"；Zed 的 end slot 只在悬停时出现。
- 单标签时隐藏标签栏（Flax），或者给出极简的恢复入口（UE 用 8×8 的三角）。
- 拖拽悬停在某个标签上约 0.5s 就切换到该标签（Godot 的 `dragging_hover_wait_seconds 0.5`；Godot 4.6 release notes）。
- JetBrains 规则：标签最多约 8 个，标题不超过 3 个词，**不禁用标签**（不可用时在内容区里说明原因），内容区不加外框（https://plugins.jetbrains.com/docs/intellij/tabs.html ）。

**分区：用线、留白还是底色层级**：

- JetBrains Islands（2025.3 起为默认）把面板做成圆角"岛"：`Island.arc 20`（这个值是直径，可见半径 10），岛间缝隙 5–6px（SDK 文档和主题文件给出的数值不一致），状态栏、条带和工具栏的描边全部设为 alpha 0。规则是：深色主题下窗口底色必须比岛更亮，与岛的对比度至少 1.20:1（https://plugins.jetbrains.com/docs/intellij/supporting-islands-theme.html ；https://blog.jetbrains.com/platform/2025/12/meet-the-islands-theme-the-new-default-look-for-jetbrains-ides/ ）。
- Linear 2026 的原则是 "Structure should be felt not seen"：分隔线更少、两端圆头、对比更低；侧栏比正文"暗几档"，让内容占主导（https://linear.app/now/behind-the-latest-design-refresh ）。
- Figma UI3 的教训：beta 版用了浮动面板，正式版改回**固定、可调宽**的面板。原因是小屏上画布被挤占，画布内容从面板缝隙透出来分散注意力，而且"they slowed people down"（https://www.figma.com/blog/our-approach-to-designing-ui3/ ）。
- VS Code 的实验性 Modern UI 在各部件之间留出间隙、做成浮动卡片，`window.density` 的 compact 档去掉这些间隙（`VS/src/vs/workbench/browser/workbench.contribution.ts`；圆角与间距的具体值未核实）。

---

## 4. 信息密度

| 工具 | 列表/树行高 | 控件高 | 密度档 |
|---|---|---|---|
| VS Code | 22（`treeView.ts` `ITEM_HEIGHT`），缩进 8 | — | `window.density`：标签 35 → 22 |
| JetBrains New UI | 24（compact 22；Darcula 时代是 20） | 按钮、输入框最小高度 28（compact 24），按钮最小宽 72 | 所有以 `.compact` 结尾的键整体替换（`IJ/platform/platform-impl/src/com/intellij/ide/ui/laf/LafManagerImpl.kt`） |
| Zed | ListItem 默认 Dense，缩进步长 12 | 按钮 Large 32 / Medium 28 / Default 22 / Compact 18 / None 16 | `DynamicSpacing` 每个间距值都有三档，例如 Base04 = 2/4/6、Base08 = 4/8/10（`Z/crates/ui/src/styles/spacing.rs` L29–44） |
| Godot 4.6 | 树的缩进为 `max(3·increased, 12)` = 12 | Inspector 属性行 28（`GD/editor/themes/editor_theme_manager.h` L80） | Compact / Default / Spacious 三档，base_spacing 分别为 2/4/6，对话框按钮 90×26 / 105×34 / 112×36 |
| Bevy feathers | 24 | 复选框 18，开关 32×18 | — |
| UE | Details 行 26（`UE/Engine/Source/Editor/PropertyEditor/Private/UserInterface/PropertyEditor/PropertyEditorConstants.h`） | 按钮 padding (12, 1.5) | — |
| Blender | widget_unit 为 20 | 头部 26，面板头为 1.25u | 只有 UI 缩放，没有密度档 |
| Unity 6 | single_line 18（small 16，large 20） | Inspector 标题栏 22 | — |
| O3DE | 属性行 16 | — | — |

结论：现代工具的默认行高集中在 **22–28**，并且都提供"同一套 token 换值"的密度档，而不是另写一套布局。JetBrains 和 Zed 的做法最干净：每个尺寸 token 自带 compact 和 comfortable 两个变体。

---

## 5. 视觉语言

### 5.1 中性色阶（暗色）

| 工具 | 由暗到亮 | 来源 |
|---|---|---|
| UE 5 | Input/WindowBorder #0F0F0F → Background/Title #151515 → Recessed #1A1A1A → Panel #242424 → Header #2F2F2F → Dropdown #383838 → DropdownOutline #4C4C4C → Hover #575757 → Hover2 #808080；正文 #C0C0C0，标题 #C8C8C8 | `UE/Engine/Source/Runtime/SlateCore/Private/Styling/StyleColors.cpp` L82–135 |
| Godot 4.6（计算） | popup #121212 → lowest #141414 → lower #1C1C1C → low #1F1F1F → base #292929 → high #393939 → highest #444444；按钮 #424242，悬停 #4D4D4D；文字为白色，alpha 0.75 / 0.55 / 0.35 | `GD/editor/themes/theme_modern.cpp`；`GD/editor/themes/editor_theme_manager.cpp` L361–362 |
| JetBrains Islands | layer-0 #191A1C（编辑器、工具窗口）→ layer-1 #26282C（窗口底、弹窗）→ layer-2 #33353B；文字 #D1D3D9 / #9FA2A8 / #73767C / #4C4F56 | `IJ/platform/platform-resources/src/themes/islands/ManyIslandsDark.theme.json` |
| JetBrains New UI 灰阶 | Gray1 #1E1F22、Gray2 #2B2D30、Gray3 #393B40、Gray4 #43454A、Gray5 #4E5157 … Gray12 #DFE1E5 | `IJ/platform/platform-resources/src/themes/expUI/expUI_dark.theme.json` |
| VS Code Dark Modern | 外框（标题栏、活动栏、侧栏、面板、状态栏）#181818 → 编辑器 #1F1F1F → quickInput #222222 → 描边 #2B2B2B → 输入框 #313131 → 输入框描边 #3C3C3C；正文 #CCCCCC，次要文字 #9D9D9D | `VS/extensions/theme-defaults/themes/dark_modern.json` |
| Zed One Dark | 编辑器 #282C33 → 面板、标签栏 #2F343E → 悬停 #363C46 → 标题栏、状态栏 #3B414D → 激活元素 #454A56 → 描边 #464B57；文字 #DCE0E5 / #A9AFBC / #878A98 | `Z/assets/themes/one/one.json` |
| Bevy feathers | GRAY_0 #1F1F24（窗口）→ GRAY_1 #2A2A2E（pane）→ GRAY_2 #36373B（item）→ GRAY_3 #46474D；文字 #B1B1B2 / #838385；按 OKLCH 定义 | `BV/palette.rs` |
| Unity 6 | app_toolbar #191919 → default #282828 → input #2A2A2A → window #383838 → toolbar #3C3C3C → 组件标题 #3E3E3E → 按钮 #585858；正文 #D2D2D2 | https://docs.unity.com/en-us/engine/6000.0/manual/uitoolkits/uielements/uie-uss/variables/built-in-variable-reference |
| Blender | 编辑器边框 #161616 → 菜单 #181818 → 文本框 #1D1D1D → outliner #282828 → 视口 #303030 → 面板 #3D3D3D → 按钮 #545454；正文 #E6E6E6 | `BL/release/datafiles/userdef/userdef_default_theme.c` |
| Flax | 深 #121213 → 输入 #1A1A1B → 背景 #28282B → 亮 #3A3A3D | `FX/Source/Editor/Options/OptionsModule.cs` |
| O3DE | 菜单、标题栏 #222222 → 窗口 #444444；**输入框为浅色 #CCCCCC 配黑字** | `O3/BaseStyleSheet.qss`、`O3/Text.qss` |

观察：

- **内容和外框谁更暗，两种流派都有。** VS Code 和 Unity 的外框更暗、内容更亮；Zed One Dark 的外框更亮、编辑器更暗；JetBrains Islands 的窗口底比岛更亮。对**以视口为内容**的引擎编辑器来说，视口本身就是画面，所以周边面板宜取中暗色。只要层级间差约 8–12 L*、去掉色相，哪一种都能做得精致。
- **文字用 alpha 分级**，不另配灰色 hex：Godot 用白色 alpha 0.75 / 0.55 / 0.35；Figma 用黑色 alpha 90% / 50% / 30%（https://developers.figma.com/docs/plugins/css-variables/ ）。好处是任意底色上对比关系都保持一致。
- **主题生成优于逐个调色。** Linear 把 98 个变量缩成 3 个输入（base、accent、contrast），在 LCH 空间里生成（https://linear.app/now/how-we-redesigned-the-linear-ui ）。Houdini 的主题编辑器也只有 3 个种子色（Base、Accent、Highlight），用 OkLCH 滑条调节（https://www.sidefx.com/docs/houdini/ref/windows/theme_editor.html ）。Godot 用 base、accent、contrast 三个输入加公式推出整套色阶。Bevy 分为 palette → semantic → widget token 三层。

### 5.2 强调色与状态色

- 强调色几乎都是中蓝：UE #0070E0、VS Code #0078D4、Flax #007ACC、JetBrains #3574F0 / #3871E1、Bevy #206EC9、Godot #569EFF、Blender #4772B3、Zed #74ADE8。
- **选中的两种做法**：
  - 实心强调色：UE 列表聚焦时选中为 #0070E0，失焦为 #40576F。
  - 强调色低 alpha 或暗化的蓝：VS Code 选中 #04395E，失焦 #37373D；JetBrains 选中 #2E436E / #2A4371；Bevy 选中为强调色 alpha 0.3；Godot 选中区域为强调色 alpha 0.4。
  - 共识是**聚焦与失焦的选中必须区分**，失焦时退成中性灰。
- 悬停一律用中性色，不用蓝：JetBrains 叠加 `#FFFFFF16`，Islands 叠加 `#FFFFFF10`；VS Code 活动栏叠加 `#FFFFFF11`；Bevy 用 `lighter(0.05)`，按下用 `lighter(0.1)`；Unity 叠加白色约 6%。
- 视口里的对象选中用**橙色**：Blender 选中 #ED5700、激活 #FFA028；Flax 用 Orange。橙色与 UI 选中蓝分开，避免视口内容和界面状态混淆。
- 轴色：Blender X #FF3352、Y #8BDC00、Z #2890FF；Godot X (0.96,0.20,0.32)、Y (0.53,0.84,0.01)、Z (0.16,0.55,0.96)。Bevy 的轴色更柔和（X #AB4051、Y #5D8D0A、Z #2160A3），适合作为 Inspector 向量字段的轴标签底色。
- "被修改"状态色：O3DE 未保存为橙 #E59D25；Flax 被修改为 #A9A906；Blender 的 animated #53992E、keyed #B3AE36、driven #9000CC、overridden #00C3C3；Houdini 参数底色绿为有 key、黄为已改未 key、蓝为有动画、紫为 Python 表达式，等等。

### 5.3 圆角

| 场景 | 取值 |
|---|---|
| 按钮、输入框 | Zed 4（`rounded_sm`）；UE 4（`InputFocusRadius 4`）；Bevy 4；Godot 4（Classic 为 3）；Unity 3；O3DE 2–4；JetBrains 8（compact 6；Darcula 时代为 6/5） |
| 列表或菜单的选中块 | JetBrains 8，左右各内缩 8；Zed 4 |
| 视口工具栏按钮组 | UE 5.6 用 5，分段按钮只圆外侧两角 |
| 浮层、卡片 | UE FloatingBorder 8、通知 5、Details 卡片头 4；Zed md 6 / lg 8 |
| 窗口级岛 | JetBrains Islands 10 |
| Tooltip、菜单 | UE 用 0（方角）；Godot tooltip 用 0；Blender 菜单圆角在 4.x 中改进过 |
| Blender | 以高度的比例表示：控件 0.2，面板 0.4，滚动条 0.5 |

Zed 的半径刻度是 0/2/4/6/8/12/16/24（`Z/crates/gpui_macros/src/styles.rs`）。

### 5.4 阴影与高程

- Zed 让底色承担层级，阴影非常轻（`Z/crates/ui/src/styles/elevation.rs` L40–114）：
  - Surface 没有阴影。
  - ElevatedSurface 为 `0 2 3 rgba(0,0,0,.12)` 加 `0 1 0 rgba(0,0,0,.06)`。
  - Modal 叠四层：`0 2 3 .12`、`0 3 6 .08`、`0 6 12 .04`、`0 1 0 .12`。
- VS Code 的 `widget.shadow` 为黑色，暗色主题 alpha 36%，亮色主题 16%（`VS/src/vs/platform/theme/common/colors/editorColors.ts`）。
- JetBrains 的默认按钮没有阴影，弹窗的阴影内缩为 16。
- Blender 的菜单阴影系数 0.2、宽 6。历史遗留的 emboss（黑色 alpha 0x26）和文字阴影（alpha 0x80，偏移 0,−1）属于拟物时代的做法。
- 共识：**阴影只给悬浮层**（菜单、弹窗、tooltip、拖拽预览），停靠面板不加阴影。

### 5.5 字体与字号阶梯

| 工具 | 字体 | 正文 | 阶梯 |
|---|---|---|---|
| JetBrains | Inter（UI）+ JetBrains Mono | 13 | 正文 −1 用于辅助文字；H2 为正文 +3 加粗，H1 为正文 +5 加粗；对话框、弹窗、工具窗口标题用 semibold；规定不写死字号，只用"默认值 ± 偏移"（https://plugins.jetbrains.com/docs/intellij/typography.html ） |
| VS Code | 系统字体（Segoe UI / -apple-system） | 13 | codicon 图标 16（`VS/src/vs/workbench/browser/media/style.css`） |
| Zed | .ZedSans（IBM Plex Sans） | ui_font_size 16 | TextSize 分 Large 16 / Default 14 / Small 12 / XSmall 10；全部用 rem 表示，整体随 ui_font_size 缩放（`Z/crates/ui/src/styles/typography.rs`） |
| Godot 4.6 | Inter（开启 OpenType 特性） | 14 | — |
| Blender 4.0+ | Inter | 11pt | tooltip 同样 11pt |
| Unity 6 | Inter | 12 | 9 / 10 / 11 / 12 / 14 / 19（https://unityeditordesignsystem.unity.com/foundations/typography ） |
| UE 5 | **Roboto** | Normal 10pt；Details 8pt | 菜单分组标题 Bold 7pt、字距 250、全大写 |
| Bevy feathers | Fira Sans | 14 | 16 / 14 / 13 / 12 / 11 |
| O3DE | Open Sans | 12 | 24 / 18 / 16 / 12 |
| Linear | Inter；标题用 Inter Display | — | — |

结论：正文取 **12–13px**（在 1× 缩放、96dpi 下），配一档辅助小字 11 和一档标题 14–15，**最多 4 档**。Inter 同时覆盖了"中性、等宽数字（tnum）、hinting 良好"这几项需求。

### 5.6 图标

- 尺寸：16 为基准（JetBrains、VS Code、Unity、Godot、UE）；工具栏和侧边条带用 20（JetBrains New UI、UE Slim 工具栏）；状态栏和 gutter 用 12（JetBrains）；指示器 10（Zed）。Zed 的 IconSize 档位是 Indicator 10 / XSmall 12 / Small 14 / Medium 16（`Z/crates/ui/src/components/icon.rs`）。
- 风格：
  - Unity 设计系统：16×16 网格，资产图标留 1px 边，标签图标留 2px 边，**1px 圆端描边，不画亚像素线**，角标放右下角且不超过图标面积的 1/4（https://unityeditordesignsystem.unity.com/fundamentals/iconography ）。
  - JetBrains：默认单色灰，绿色表示运行和创建，红色表示停止和删除，蓝色作强调，黄色表示警告（https://plugins.jetbrains.com/docs/intellij/icons-style.html ）。
- 使用规则：
  - Blender HIG：默认用文字标签；纯图标按钮必须有 tooltip；不要给每个菜单项都配图标；同一个图标不能承载两种含义。
  - O3DE：卡片图标不加框。
  - Godot 的图标饱和度默认 2.0；Blender 默认 0.5。说明彩色类型图标是否需要压饱和，各家没有共识。
- Bevy 原型暂时用 Lucide 作占位图标集。

---

## 6. 视口叠加层

- **UE 5.6 新视口工具栏**（https://dev.epicgames.com/documentation/en-us/unreal-engine/viewport-toolbar ）：
  - 从左到右分 5 组：变换与吸附（Q/W/E/R，Ctrl+` 切换 World/Local，网格、角度、缩放吸附值）→ 相机（透视/正交、速度）→ View Mode（默认 Lit）与 Show Flags → 性能与可扩展性（Realtime 关闭时显示警告图标，以及 Screen Percentage 等）→ 视口设置与布局。
  - 视口变窄时折叠进溢出菜单。
  - 样式：按钮组底色 #383838，圆角 5，分段按钮只圆外侧两角；按钮 padding (6,4)，图标 16；选中的开关用蓝色前景 #26BBFF，**不用蓝色底**（`UE/Engine/Source/Editor/EditorStyle/Private/StarshipStyle.cpp` 的 `SetupNewViewportToolbarStyles`）。
- **Unity Overlays**（https://unityeditordesignsystem.unity.com/patterns/overlays ）：
  - 视口内的浮动面板可以停靠到四边或四角，贴边时变成工具栏，折叠后只显示图标。
  - 按 ` 在光标处打开 Overlay 菜单，可保存预设；Ctrl+` 一键隐藏全部 Overlay。
- **Blender**：视口头部的背景是 #303030，alpha 0xB3，半透明并叠在视口上（region overlap），工具栏和侧栏同样浮在视口内容之上。右上角有导航 gizmo（轴向球加缩放、平移、相机按钮），轴色见 §5.2。
- **Godot 4.4/4.6**：
  - 4.4 起 Game 视图可以嵌入编辑器，支持在运行中的游戏里点选物体、移动相机。
  - 4.6 拆分了 Select 和 Transform 两种模式：新增的 Select 模式不显示 gizmo；旋转 gizmo 增加了一个与视线对齐的第四手柄。
  - 来源：https://godotengine.org/releases/4.4/ 、 https://godotengine.org/releases/4.6/
- **Houdini**：
  - 视口左侧是 Toolbox，顶部是当前节点参数的 operation toolbar，右侧是显示选项图标列。
  - 径向菜单：视口里 C 是当前菜单、X 是吸附、V 是视图；8 个方向，支持"按住键再松开"和"拖拽手势"两种选择方式；数字键 1–9 也能选。
  - 来源：https://www.sidefx.com/docs/houdini/basics/radialmenus.html
- **Rive 和 Spline 的 gizmo 约定**：
  - Rive：红色是 X，绿色是 Y；中心点自由移动；外环旋转，按 Shift 吸附到 45°；小方块按轴缩放。悬停时描出点击会选中的对象轮廓；Alt 在重叠对象之间循环；按住工具快捷键是临时切换工具，松开即恢复（https://rive.app/docs/editor/interface-overview/selection-and-navigation.md ）。
  - Spline：L 切换 gizmo 的局部/世界坐标；M 切换透视/正交；S 聚焦到对象（https://docs.spline.design/basics/keyboard-shortcuts.md ）。
- **统计 HUD**：UE 通过 Stat 命令把数据画在视口左上角，Realtime 关闭时在工具栏上给警告。VS Code 和 JetBrains 没有对应物。共识是用等宽或 tnum 数字，叠一层半透明暗底，不加边框。

---

## 7. Inspector：组件卡片、字段行、数值拖拽、复合控件

### 7.1 结构

- **UE Details**（`UE/Engine/Source/Editor/PropertyEditor/Private/UserInterface/PropertyEditor/PropertyEditorConstants.cpp`；`DetailColumnSizeData.h`）：
  - 行高 26；名称列与值列默认 3:7，中间的分隔线可以拖动。
  - 嵌套层级的底色以 #242424 为基础，按深度往返微调亮度（+0 / +4 / +6 / +10），不画缩进线。
  - 分类头用 #2F2F2F。
- **Unity**（`UCS/Editor/Mono/EditorGUI.cs` L160–190；`UCS/Modules/UIElements/Core/Controls/InputField/AbstractBaseField.cs` L320–325）：
  - 标签宽度为 `max(ceil(宽 × 0.45) − 40, 120)`；UI Toolkit 中为宽度比 0.45、最小 123。
  - 每级缩进 18；foldout 每级 15，最多 6 级。
  - 组件标题栏高 22，底色 #3E3E3E。
- **Flax**（`FX/Source/Editor/CustomEditors/GUI/PropertiesList.cs`）：标签列按最长标签 + 15px 自动计算宽度，值列至少占 40%。
- **Godot**：
  - 属性行 28，section 缩进 6。子资源检查器按嵌套深度加有色描边（`subresource_hue_tint`）。
  - 4.4 起可以把属性钉为收藏；4.6 压缩了数组的显示，并给被链接的资源加了图标。
- **O3DE 组件卡片规范**（https://github.com/o3de/o3de.org/blob/main/content/docs/tools-ui/ux-patterns/component-card/_index.md ）：
  - 两列布局，字段填满宽度、靠右对齐。
  - 卡片内最多 3–4 级嵌套；不允许只装一个属性的子区。
  - 单位（m、px、°）写在字段内部，用更浅的颜色。
  - XYZ 字段前加轴字母。
  - 下拉选项不超过 20 项；每个属性都有 tooltip；只展示 80% 用户需要的数据。
  - 空卡片会被用户理解为"坏了"，必须说明为什么是空的。
- **Rive**（https://rive.app/docs/editor/interface-overview/inspector.md ）：Transform 区放最上面（缩放带比例锁），只读的 Computed Transform 默认折叠；没有选中任何对象时，Inspector 显示文件或场景设置。Spline 同样如此。
- **Figma UI3**：
  - 字段标签用名词（"padding"），方向等细节放进 tooltip（"vertical"）。
  - 去掉无标签的极简版本，理由是影响可访问性。
  - 混合模式原本藏在图标后面，改成在选了非默认值后才内联显示下拉框。
  - 裁剪内容原本是下拉框，改回复选框，少一次点击。
- **Blender 布局规则**：选项超过 2–3 项就用下拉框；能启用整个面板的复选框放进面板头；优先用子面板，不用孤立的小标题。Bevy 沿用了这些规则。

### 7.2 数值拖拽（scrubbing）

| 工具 | 触发位置 | 速度 | 修饰键 | 其他 |
|---|---|---|---|---|
| UE SpinBox | 整个字段 | 5.4 起不再用"每像素固定增量" | Shift ×10，Ctrl ×0.1 | 不显示箭头；字段内画进度填充条（悬停 #575757，激活 #0070E0）（`UE/Engine/Source/Runtime/Slate/Public/Widgets/Input/SSpinBox.h` L97–99） |
| Unity | 字段**标签**，光标变成 SlideArrow | 浮点为 `max(1, √|v|) × 0.03`，值越大越快；有范围时为 range/100 × 0.03 | Shift ×4，Alt ×0.25 | 取 x/y 中占主导的轴作为拖动方向；Enter 提交，Esc 回滚，非法输入回到上一个有效值，获得焦点时全选（`UCS/Runtime/Export/NumericFieldDraggerUtility.cs`） |
| Blender | 字段本体左右拖 | 限制在软范围内 | Ctrl 吸附到步长，Shift 精细调节 | Ctrl+滚轮步进；按 Minus 取负；支持表达式 `3*2`；**在一个字段上按下后竖向拖过多个字段，可以同时编辑多个值**；Tab 在字段间移动（https://docs.blender.org/manual/en/latest/interface/controls/buttons/fields.html ） |
| Godot | EditorSpinSlider | 浮点 drag speed 5.0，整数 0.5；默认步长 0.001 | — | 向量默认横排编辑 |
| Bevy feathers | 字段本体 | 有软范围时按 range/宽度换算，没有时为 step × 0.01 每像素 | — | 0.5px 以内算单击；两侧各有 16px 的 chevron 条；只有存在软范围时才画填充条；按步长的小数位取整以去掉浮点噪声；拖动过程中发出 `is_final=false` 的事件（`BV/controls/number_input.rs`） |
| O3DE | 光标靠近字段边缘时才出现拖拽控件 | 每 10px 一个步长 | — | 悬停 1s 显示未截断的完整值 |
| Figma | — | — | Shift 每步 10（可配置） | 一个滑块组件同时覆盖数值、可变字体刻度和色相预览（https://help.figma.com/hc/en-us/articles/4404575206295 ） |
| Rive | 默认**竖向**拖动 | — | — | 可以改成横向（"Use Horizontal Field Drag"） |
| Houdini | 在参数名或数值上按住中键，弹出 **value ladder** | 竖向选择量级（0.01 … 100），横向加减该量级的值 | Alt 改为乘法 | 光标放在某一位数字左侧时，↑/↓ 只改那一位；Ctrl+中键重置为默认值；**与默认值不同的值显示为粗体**（https://www.sidefx.com/docs/houdini/basics/ladder.html 、 https://www.sidefx.com/docs/houdini/network/parms.html ） |

### 7.3 复合控件

- **颜色**：Godot 的拾色器默认 RGB 模式、"VHS Circle" 形状；Figma 的滑块带色相和不透明度预览；Blender 的棋盘格为 8px（#333333 / #262626），用于表示透明度。
- **向量**：每个分量前用轴色标出 X/Y/Z。Godot 的 Inspector 向量标签色为 X (0.88,0.38,0.47)、Y (0.76,0.93,0.40)、Z (0.42,0.67,0.96)；Bevy 用柔和轴色；O3DE 加轴字母前缀。Rive 和 Figma 的缩放字段带比例锁。
- **资源引用**：
  - Unity 的 object field 带 32×18 的迷你缩略图和一个选择按钮；拖入时整个字段变蓝；**单击会在 Project 窗口里定位（ping）该资源**（https://unityeditordesignsystem.unity.com/components/object-field ）。
  - UE 的资产缩略图圆角 4、1px 描边，悬停时描边变亮。
  - Godot 4.6 给被链接的资源加了图标。
- **重置为默认值**：UE 只在值与默认值不同时显示 16px 的 ResetToDefault 箭头；Houdini 用 Ctrl+中键；JetBrains 和 VS Code 设置页用左侧的修改标记。
- **Override 状态**：UE 用 16px 图标区分 Here / Inside / Inherited（蓝）、Added（绿）、Removed（红）。

---

## 8. 交互

### 8.1 选中、悬停与焦点

- 焦点环：
  - JetBrains 用 2px 外环加 1px 线（`Component.focusWidth`，`IJ/platform/platform-impl/src/com/intellij/ide/ui/laf/darcula/DarculaUIUtil.java`）。
  - VS Code 用 1px **内嵌**描边（`outline-offset:-1px`）。
  - Bevy 用强调色 alpha 0.5，2px 宽，外扩 2px（`BV/focus.rs`）。
  - Godot 用 2px 强调色描边、alpha 0.8、无填充。
  - UE 的输入框聚焦时描边变成强调色，粗 1px，圆角 4。
- 输入框的悬停与焦点：Unity 规定"动作控件悬停时填充变亮，输入控件悬停时描边变亮"（https://unityeditordesignsystem.unity.com/fundamentals/interactions ）。
- 列表操作按钮只在悬停时出现（Zed 的 `visible_on_hover`）。VS Code 规定树节点最多挂 3 个动作（https://code.visualstudio.com/api/ux-guidelines/views ）。
- 禁用态：Unity 约 40% 透明度；Bevy 控件 alpha 0.7，文字 alpha 0.4；Godot 文字 alpha 0.35。
- 选中语义：
  - Blender HIG：右键先选中再弹出菜单。拖动未选中的项时，立即选中并移动它；拖动已选中的项时，移动整个选区；松开时没有发生拖动，则取消其他项的选中。改变选择会进入撤销栈，但纯 UI 的选择不进入（https://projects.blender.org/blender/blender-developer-docs/src/branch/main/docs/features/interface/human_interface_guidelines/ ）。
  - Rive：Ctrl/Cmd 点击可直接选中嵌套深处的对象；Enter/Esc 在层级间下钻和上浮。

### 8.2 键盘

- Tab / Shift+Tab 在控件间移动焦点，Space 激活，方向键在下拉框中循环，Esc 关闭（Unity 交互规范）。
- 视口：F 聚焦选中对象（Rive、Unity、UE）；Q/W/E/R 切换变换工具（UE、Unity；Houdini 用 T/R/E）；按住快捷键是临时切换工具（Rive）；Shift 吸附或步进加 10×。
- 可发现性：
  - Blender 状态栏实时显示当前可用的按键提示，4.x 起做了压缩，例如把 X/Y/Z 合并成一项。
  - Rive 按 Shift+/ 打开快捷键面板。
  - JetBrains 规定 tooltip 不能只显示快捷键。

### 8.3 右键菜单

- VS Code：相近的动作分组，组多就收进子菜单；不要不分上下文地给所有文件加菜单项（https://code.visualstudio.com/api/ux-guidelines/context-menus ）。
- Zed 的上下文菜单最小宽度 200，距窗口边缘至少 8（`Z/crates/ui/src/components/context_menu.rs`）。
- UE 的菜单项 padding 为 (12,1,5,1)，分组标题用 7pt 全大写，快捷键文字用 8pt、右对齐。
- JetBrains 的菜单选中块圆角 8，左右各内缩 8，弹窗内边距 8。
- Unity：Scene 和 Game 视图里不用右键菜单，右键在视口内留给相机导航。

### 8.4 拖放

- Unity：添加时光标显示绿色 + 号，按住 Alt 拖动为复制。树视图里竖向拖动表示重排，横向拖动表示嵌套；插入线为蓝色，起点带一个圆点。拖到文件夹上时目标显示蓝底；拖到 object field 上时整个字段变蓝。
- JetBrains：放置区 `#366ACF4D`，提示 `#366ACF1A`；Islands 的放置行 `#3573F026`。
- Godot：放到某项上时该项用强调色高亮；表示插入位置的线是白色，alpha 0.9。
- Zed：drop_target 为 #838994，alpha 0x80（中性灰，不用蓝）。

### 8.5 Tooltip

| 工具 | 延迟 | 规则 |
|---|---|---|
| JetBrains | 500ms；动作 tooltip 10s 后消失，帮助 tooltip 30s 后消失 | 最大宽 250px，最多 10 行；每个图标都要有 tooltip（https://plugins.jetbrains.com/docs/intellij/tooltip.html ） |
| Blender | 500ms；已有 tooltip 显示时，下一个只需 200ms | 以祈使动词开头，不加句号，2–3 行，不写默认值，开关描述其开启状态；依次显示名称、描述、禁用原因、快捷键 |
| VS Code | macOS 1500ms，其他平台 500ms | — |
| Zed | 悬停弹窗 300ms | 最大宽约 288 |
| O3DE | 悬停 1s 显示截断值的全文 | — |

### 8.6 空状态与校验

- JetBrains（https://plugins.jetbrains.com/docs/intellij/empty-state.html ）：文案用 "No [entity] added." 句式，给 1–2 个动作链接（不要 3 个以上），会弹出输入的链接加省略号；避免 "press / click / add new" 这类措辞。
- VS Code 的 welcome view：优先用链接，只有主动作才做成按钮，不做推广。
- O3DE：空卡片必须说明为什么是空的。Rive 和 Spline：没有选中对象时，Inspector 显示场景设置而不是空白。
- 校验（https://plugins.jetbrains.com/docs/intellij/validation-errors.html ）：非法字符立即报错；需要完整输入才能判断的值在失焦或提交时校验；错误 tooltip 显示在字段上方，右移 40px；不弹消息框，不抖动表单，打开表单时不立即报错。
- VS Code 通知：同一时间只显示一条；必须提供"不再显示"；模态对话框只用于需要立即输入的情况（https://code.visualstudio.com/api/ux-guidelines/notifications ）。

### 8.7 动效

- Blender HIG：动画用缓入缓出，时长随变化量增减。
- 其余工具没有公开动效时长。Zed 的 300ms 悬停延迟和 Blender 的 200ms 快速 tooltip 可以作为节奏参考。

---

## 9. 推荐采用 / 明确不学

目标：一个暗色优先、安静、精确、以内容为先的自绘 GPU Editor。

### 推荐采用

1. **三个种子色生成整套主题**：base、accent、contrast 三个输入，在 OKLCH/LCH 空间生成全部 token（Linear、Houdini、Godot）。亮色主题和高对比主题是同一套公式换输入，不维护第二份手调色表。
2. **5–6 档无色相的中性灰，层间相差约 8–12 L\***，用底色区分各层，不靠描边（Islands 的对比度至少 1.20:1，参考 UE 和 Zed 的色阶）。描边只作为辅助，统一用一种 1px 半透明白色。
3. **单一蓝色强调色，只用于焦点、选中、主按钮和活动指示线**。悬停和按下用白色半透明叠加（约 +4% 和 +8%）。选中分聚焦和失焦两种：聚焦时为强调色低 alpha，失焦时退成中性灰（VS Code、UE、JetBrains）。
4. **文字按 alpha 分三到四级**（约 0.9 / 0.62 / 0.42 / 0.3），不单独配灰色 hex（Godot、Figma）。
5. **只用 Inter**（启用 tnum 等宽数字），正文 12–13px，阶梯最多 4 档（11 / 12–13 / 14–15 / 标题）；数值字段使用 tnum。
6. **尺寸 token 自带密度档**：默认行高 24（compact 20），控件高 22–24，标签栏和 Panel 头 28–32，主头部 36–40。整套 token 一起换值，不写第二套布局（JetBrains `.compact`、Zed `DynamicSpacing`）。
7. **圆角刻度 2 / 4 / 6 / 8**：控件和选中块 4，菜单、弹窗和卡片 6，模态框 8。分段按钮组只圆外侧两角（UE 5.6）。
8. **阴影只给悬浮层**，多层、低 alpha（Zed 的 ElevatedSurface 和 Modal 配方）；停靠面板不加阴影。
9. **外壳合成一行头部**：头部包含菜单（可收进汉堡按钮）、居中的 Play/Pause/Step 段控件、模式和工作区切换、命令面板入口。命令面板（Ctrl+K / Ctrl+Shift+P）收录所有动作，宽度为 `min(0.62·W, 600)`，居中、贴近顶部（VS Code、JetBrains、Bevy 原则）。
10. **Play 状态全局可见**：运行中给视口加一圈细边框或给头部染色，并在状态栏标出（JetBrains 运行绿 / 停止红，Flax 状态栏变色）。
11. **标签页**：激活标签与内容区同色；强调色只画成 2px 指示线；关闭按钮只在激活或悬停时显示；单标签时可以隐藏标签栏；拖拽悬停 0.5s 切换到目标标签。
12. **视口工具栏放在视口内**，是浮在视口上的半透明分段按钮组，从左到右为变换与吸附 → 相机 → 视图模式与显示 → 性能 → 布局，变窄时收进溢出菜单（UE 5.6）。视口对象选中用**橙色**，与 UI 的蓝色分开（Blender）。
13. **Inspector 字段行**：标签列约 35–40%，宽度可拖动并对齐；单位写在字段内部并减淡；向量分量用轴色标签；与默认值不同时显示 reset 箭头并把数值改为高亮（UE + Houdini + O3DE）。没有选中对象时，Inspector 显示场景设置（Rive、Spline）。
14. **数值拖拽**：标签和字段本体都可以拖动；3px 以内算单击，单击进入文本编辑；Shift ×10、Ctrl ×0.1（UE）；有软范围时按范围换算速度（Blender、Bevy）；Enter 提交、Esc 回滚；整个拖动过程只产生一次撤销；支持表达式；按步长取整以去掉浮点噪声（Bevy）。
15. **焦点环只在键盘导航时显示**：2px 强调色、alpha 约 0.6、外扩 1–2px（Bevy、Godot、JetBrains）。
16. **Tooltip 节奏**：首次显示延迟 500ms，已有 tooltip 时下一个只需 150–200ms（Blender）；最大宽约 250–290；动词开头，附带快捷键。每个纯图标按钮都必须有 tooltip。
17. **空状态**：一句 "No X yet" 加 1–2 个动作链接（JetBrains）。
18. **图标**：16px 为基准，工具栏用 20px；1.5px 圆端描边，单色，对齐到整数像素；颜色只表达语义（Unity、JetBrains 规范，Lucide 风格）。

### 明确不学

1. **浮动、悬空的停靠面板**：Figma UI3 已经用实测证明它拖慢专家用户。浮动只留给弹窗、Overlay 和"最小化 UI"模式。
2. **暗色界面里的浅色输入框**（O3DE #CCCCCC）：在暗色界面里会形成刺眼的亮块。
3. **拟物遗留**：emboss、文字阴影、渐变按钮（Blender 的历史主题项，Blender 5.0 已删掉 300 多个主题项）。
4. **多种饱和色一起装饰外壳**：彩色团队图标、按上下文给面板头染色（Houdini 的可选项）、斑马纹。Linear 2026 删掉团队图标的彩色底，UE 列表也不用斑马纹。
5. **过小的字号**：UE Details 用 8pt、菜单分组标题用 7pt；Flax 的 9 也偏小。正文不应低于 12px。
6. **16–18px 的高密度行高**（O3DE 16、Unity 18）：JetBrains 已经从 20 放大到 24。
7. **把强调色当实心大面积选中底**：UE 的 #0070E0 整行实心蓝在大列表里很吵。宜用强调色低 alpha。
8. **以中键为主的交互**（Houdini value ladder、中键 Info 窗口）：笔记本触控板用户无法使用，只可作为高级用户的额外入口。
9. **禁用的标签页和灰掉的整块区域**（JetBrains 明确反对），以及弹出消息框式的校验和表单抖动。
10. **98 个变量逐个手调的主题**（Linear 改版前的状态）：任何新组件都必须从语义 token 派生。
11. **小工具栏里的分隔线**（JetBrains：5 个及以下的图标不加分隔线），以及层层堆叠的工具栏。
12. **在视口里用右键弹菜单**（Unity 的约定）：右键留给相机导航；对象菜单放到 Hierarchy 中，或者改用快捷键或径向菜单。

---

## 10. 给后续设计票的初始 token 草案（暗色）

这一节按第 9 节的原则给出一个起点，取值在第 5 节各家数值的中位附近。下游的视觉语言票可以直接改，不受约束。

| Token | 值 | 依据 |
|---|---|---|
| bg.app（缝隙、标签栏、状态栏） | #141414 | Godot lowest #141414、UE #151515 |
| bg.panel | #1C1C1C | VS #1F1F1F、Godot low #1F1F1F |
| bg.raised（卡片头、按钮） | #262626 | UE Panel #242424 与 Header #2F2F2F 之间 |
| bg.control | #2E2E2E | VS 输入框 #313131 |
| bg.input（下沉的输入框） | #161616 | UE Recessed #1A1A1A 与 Input #0F0F0F 之间 |
| bg.overlay（菜单、弹窗） | #242424，加 Zed Elevated 阴影 | Zed、JetBrains layer-1 |
| overlay.hover / overlay.press | 白色 alpha 0.05 / 0.09 | JetBrains #FFFFFF10–16、Bevy lighter 0.05/0.1 |
| border | 白色 alpha 0.07 | Blender 面板描边 alpha 0x11 |
| text 各级 | 白色 alpha 0.90 / 0.62 / 0.42 / 0.28 | Godot 0.75 / 0.55 / 0.35，略提高对比 |
| accent | 约 OKLCH(0.62 0.17 255)，接近 #3B82F6 | 各家中蓝的中位 |
| selection.focused / selection.unfocused | accent alpha 0.32 / 白色 alpha 0.08 | Bevy 0.3、VS Code #37373D |
| viewport.selection / viewport.active | #F08A24 / #FFB547 | Blender #ED5700 / #FFA028，略降饱和 |
| axis X / Y / Z（界面标签用） | #D0505F / #7FB33A / #4A86D8 | Godot 与 Bevy 之间 |
| font | Inter；大小 11 / 12 / 13 / 15 | §5.5 |
| row / control / tab / header 高度 | 24 / 22 / 30 / 38（compact 20 / 20 / 26 / 32） | §4 |
| radius | 2 / 4 / 6 / 8 | §5.3 |
| icon | 16，工具栏 20；描边 1.5 | §5.6 |
| focus ring | 2px、accent alpha 0.6、外扩 1px | §8.1 |
| tooltip 延迟 | 500ms，已显示时 150ms | §8.5 |
