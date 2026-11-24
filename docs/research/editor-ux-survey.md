# 研究：主流引擎与创作工具的编辑器 UX 横向分析

> 调研日期 2026-11-23。对象：Unity 6（手册 6000.x）、Unreal Engine 5（5.0 起的新界面，5.6 的视口工具条）、Godot 4（4.6 的 Modern 主题与统一 Dock）、Blender 4.x（兼顾 2.80 改版与 5.0）、Bevy 与 Fyrox 的编辑器、PlayCanvas、Babylon.js Editor v5、Figma UI3、VS Code。
> 来源以一手资料为主：官方手册、发布说明、官方设计系统（Unity Editor Foundations、Blender HIG、VS Code UX Guidelines）、官方博客、官方仓库的 issue 与依赖清单。论坛帖只用来说明「用户在抱怨什么」，标为「社区」。没在一手来源里核对到的说法标为「未核实」。
> 用途：给 Editor 重做（SolidJS + Dock）的信息架构、Dock、视觉、交互决策提供依据。第 6 节的原则可以直接引用。

## TL;DR

1. **布局已经趋同。** Unity、UE、Godot、PlayCanvas、Babylon.js Editor、Fyrox 的默认界面都是「左树、中视口、右 Inspector、下资产/日志」，差别在细节上。icicle 现有的固定 grid 也是这个骨架，**不需要另起炉灶，只需要把它变成可拖拽、能重置、能持久化的 Dock**。
2. **Dock 的必备功能也趋同：** 标签、分割、浮动、命名布局、一键恢复默认、重启后保持原样。Unity、Godot、VS Code 都有「恢复出厂布局」入口，Godot 的 Default 布局甚至删不掉。**能重置**比能自由拖拽更重要。
3. **视口优先是近几年改版的共同目标。** UE5 想「减少视觉杂乱、把屏幕让给视口」，Godot 4.6 的 Modern 主题「把视口放到舞台中央」，Figma UI3 的北极星是「作品居中」。但 **Figma 把浮动面板上线后又撤回**，因为它「拖慢了用户」。UE 5.6 的视口工具条在预览版里也被抱怨遮挡视口。所以：**面板贴边，不悬浮在内容上**。
4. **视觉上收敛到中性深灰、按明度分层、单一蓝色强调、Inter 12–13px、16px 单色图标。** Godot 4.6 去掉蓝色底色，因为蓝色会干扰对白平衡的判断。反面教训同样明确：Godot Modern 主题因为对比度太低，在发布前就被要求调高；UE5 因为「太暗、太单调、图标小且没有文字」挨批。**「安静」不等于「低对比」**，要用 WCAG 的数值兜底（Unity Foundations 采用 4.5:1 文本、3:1 非文本）。
5. **Edit 和 Play 必须一眼能分清。** Unity 给整个编辑器染色，UE 用 PIE 外加一个显式的「保留模拟改动」（K），Godot 和 Fyrox 把游戏放进独立进程。icicle 已经有独立的 Play App，缺的是**醒目的模式提示**和**把 Play 中的改动带回 Edit 的显式通道**。
6. **交互上要有键盘入口和顺手的数值控件。** 主流工具都有命令面板或全局搜索（VS Code、Godot 用 Ctrl+Shift+P，Unity Search、Figma Actions 用 Ctrl/Cmd+K，Blender 用 F3 并支持在菜单里直接打字搜索），而且**面板里显示快捷键**。数值字段普遍支持「拖标签改值、修饰键调精度、表达式、Esc 撤回」，Unity 还支持对多选对象用 `L(a,b)` 做线性分布。

---

## 0. 基线：icicle Editor 现状

`packages/editor/src/editor.tsx` 是一个 Preact 固定 CSS grid：`toolbar` 占 36px，`tree` 240px、`viewport` 自适应、`inspector` 300px 三列，`assets` 占 180px，`status` 占 24px。面板之间用 1px 间隙露出背景色作分隔线。字体是 `13px system-ui`。颜色只有 `--border #3a3d44`、`--panel #24262b`、`--text #d7dae0`、`--muted #8b909a` 这几个变量，选中色 `#3d5a80` 和错误色 `#e87b7b` 直接写死在样式里。面板标题是 11px 大写。

Edit 和 Play 是两个 App（`appId` 分别为 `edit` 和 `play`），视口按 `shown` 切换显示哪个 canvas。模式只在状态栏用文字显示 `${mode} · ${status}`。工具条上有 Run / Pause / Resume / Step / Stop，用的是文字按钮。数值字段已经有 `dragNumber`：按下后移动 3px 才开始拖，同一次拖动的所有写入共用一个 gesture，以便合并成一步撤销。视口目前只响应一个键盘快捷键（`f` 聚焦选中物体），没有命令面板，也没有统一的快捷键表。

---

## 1. 布局与 Dock

### 1.1 对比

| 工具 | 组织单位 | 分割 / 标签 / 浮动 | 落点反馈 | 布局预设 | 重置 | 持久化 |
|---|---|---|---|---|---|---|
| **Unity 6** | Editor Window = 标签页，可停靠在任意 tab dock 中 | 拖标题移动。浮动窗口可容纳多个标签。右键标签可最大化或关闭 ([Customize workspace](https://docs.unity.com/en-us/engine/current/manual/extending-the-editor/customizing-your-workspace)) | 「When you hover your tab over a location, the Editor shows its outline」（同上） | Layout 菜单：内置布局与自定义布局，可导出成文件给别的项目用 | **Reset all Layouts**（同上） | 默认窗口「serializes the location and size of dockable windows through Editor restarts」([Foundations: Windowing](https://www.foundations.unity.com/patterns/windowing)) |
| **Unity Scene 视图内** | **Overlays**：视口内部的二级停靠系统 | 可以浮动，也可以停靠到边或角。有 Panel、横排、竖排三种形态，停靠到边时折叠成图标 ([Foundations: Overlays](https://www.foundations.unity.com/patterns/overlays)) | — | Overlay presets 可以保存、导入、导出 ([Overlays](https://docs.unity.com/en-us/engine/current/manual/working-with-scenes/scenes-manage-gameobjects/overlays)) | — | 预设 |
| **UE5** | Tab，可停靠到主窗口 | 拖放。右键标签选「Dock to Sidebar」把面板收进侧边抽屉（Slate API 中的 `MoveTabToSidebar` / `STabDrawer`）([API](https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/Slate/SDockingTabStack/MoveTabToSidebar)) | 未核实 | Window > Load Layout，自带「UE4 Classic Layout」([社区](https://forums.unrealengine.com/t/why-does-the-new-version-of-ue5-have-such-a-terrible-interface/488797)) | 有默认布局 | 「save these layouts」([Interface and navigation](https://dev.epicgames.com/documentation/unreal-engine/unreal-engine-interface-and-navigation?lang=en-US)) |
| **UE5 Content Drawer** | 临时的 Content Browser | Ctrl+Space 打开，「automatically minimizes when it loses focus」([Editor interface](https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-editor-interface)) | — | — | — | — |
| **Godot 4.6** | Dock | 4.6 把底部面板统一成普通 Dock，可以在两侧和底部之间移动，大多数 Dock 可以浮动。官方称这是「a significant step toward a full workspace system」([4.6 release](https://godotengine.org/releases/4.6/)) | 4.6 中拖动经过标签时会自动切换到该标签（同上） | Editor > Editor Layouts，可保存、加载、删除 ([Customizing editor](https://docs.godotengine.org/en/stable/tutorials/editor/customizing_editor.html)) | 「**Default** is a hardcoded editor layout that can't be removed」（同上） | 用户级的 `editor_layouts.cfg`，连浮动窗口的位置也会保存（同上） |
| **Blender** | Area 平铺（不重叠）+ Workspace 标签 | 从角上拖出分割，拖进相邻 Area 合并，Ctrl 拖动交换。Ctrl+Space 最大化，Ctrl+Alt+Space 进入 Focus Mode，可以复制当前 Area 成新窗口 ([areas.rst](https://projects.blender.org/blender/blender-manual/raw/branch/main/manual/interface/window_system/areas.rst)) | Area 选项里有分割指示线，Tab 切换分割方向（同上）。5.0 起角落热区可以设为常显 ([5.0 UI](https://developer.blender.org/docs/release_notes/5.0/user_interface/)) | Workspace 是「predefined window layouts」，按任务分（Layout、Modeling、Sculpting、Animation 等），可以从模板新建或复制 ([workspaces.rst](https://projects.blender.org/blender/blender-manual/raw/branch/main/manual/interface/window_system/workspaces.rst)) | 从模板重建 | 「The workspaces are saved in the blend-file」，打开文件时由 Load UI 选项决定用文件里的布局还是当前布局（同上） |
| **VS Code** | 容器（Activity Bar、主侧栏、副侧栏、Editor、Panel、Status Bar）+ View | View 可以在两个侧栏和 Panel 之间拖动，拖到另一个 View 上会合并成组。编辑器组可以按网格分割。编辑器和终端可以拖出成独立窗口，重启后恢复原位 ([Custom layout](https://code.visualstudio.com/docs/configure/custom-layout)) | 未在文档中描述 | 「Customize Layout」下拉框，含 Zen、Centered、Full Screen | 单个 View 有「Reset Location」，全局有 **View: Reset View Locations**（同上） | 「remember the layout of views and panels across your sessions」（同上） |
| **Bevy（设计稿）** | Screen → Pane → Region，**不允许重叠** | 「you should never have to move a window out of your way」([Design book](https://bevyengine.github.io/bevy_editor_prototypes/print.html)) | — | 计划做「Blender-style workspaces」（同上） | — | 「pane layout persists across editor invocations」（同上） |
| **Babylon.js Editor v5** | Electron + React | 依赖 `flexlayout-react` 0.7.15 和 `react-resizable-panels`，另有 Blueprint、Radix、`cmdk` ([package.json](https://raw.githubusercontent.com/BabylonJS/Editor/master/editor/package.json)) | 由库提供 | 未核实 | 未核实 | 未核实 |
| **PlayCanvas** | 固定的五区布局 | 文档没有描述 Dock。2020 年改版时用 CSS grid 简化布局管理 ([blog](https://blog.playcanvas.com/a-new-ui-for-the-playcanvas-editor)) | — | 工具条可以重新排列 ([Interface](https://developer.playcanvas.com/user-manual/editor/interface/)) | — | — |

参考实现：Web 端的 Dock 库 dockview 内置「在两个标签之间插入」「插入到标签末尾」「合并组」「相对组或容器边缘放置」几种落点，提供 `onWillShowOverlay` 钩子自定义落点遮罩，并有 VS Code 风格的「DnD compass」([dockview DnD](https://dockview.dev/docs/core/dnd/overview))。Dear ImGui 的做法是拖标题栏停靠，按住 Shift 拖动则不停靠 ([ImGui Docking](https://github.com/ocornut/imgui/wiki/Docking))。

### 1.2 结论

- **两种流派。** 一种是 Blender 和 Bevy 的「平铺、不重叠」，靠 Workspace 按任务切换。另一种是 Unity、UE、Godot、VS Code 的「标签 + 分割 + 浮动」。后者是游戏引擎的主流，学习成本最低。前者的优点（不遮挡、不会有窗口丢失）可以靠「浮动是例外，不是常态」来吸收。
- **重置和持久化是 Dock 的一部分，不是附加功能。** 所有 Dock 型工具都有恢复默认的入口。VS Code 还把重置细化到单个 View（Reset Location），这对「某个面板拖丢了」最有用。
- **按需显示的抽屉（UE 的 Content Drawer、Dock to Sidebar）** 解决的问题是：资产浏览器需要时要大，平时不该占地方。这和 icicle 底部 180px 的 assets 区正好对应。
- **视口内部可以有二级停靠（Unity Overlays）。** 工具、吸附、视图选项这类内容放在视口边缘的工具条里，用户可以自定义，但它们只贴边或贴角，不浮在画面中央。
- **布局存在哪里，各家做法不同。** Godot 存在用户配置里，Blender 存在项目文件里（会把别人的 UI 带进来，所以需要 Load UI 开关），Unity 支持导出成文件。推断：icicle 应该把布局存在**用户级**，以 Project 为键。项目里只放可选的共享预设。

---

## 2. 信息架构

### 2.1 默认面板

| 工具 | 默认面板 | 备注 |
|---|---|---|
| UE5 | 菜单栏、主工具栏、Level Viewport（中央）、**Content Drawer**（左下，平时收起）、底部工具栏（Command Console、Output Log、Derived Data、版本控制状态）、Outliner（右上）、Details（右下）([Editor interface](https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-editor-interface)) | 资产浏览器默认收起，把空间让给视口 |
| PlayCanvas | Toolbar、Hierarchy、Viewport、Inspector、Assets。视口上方一条显示项目、分支、场景 ([Interface](https://developer.playcanvas.com/user-manual/editor/interface/)) | Inspector 是「most of your editing」发生的地方 |
| Babylon.js Editor | Graph（左）、Preview（中）、Inspector（右）、Assets Browser（下）([Composing scene](https://editor.babylonjs.com/documentation/basics/composing-scene)) | 「The layout of the inspector may change according to the nature of the edited object」 |
| Fyrox | World Viewer、Scene Preview、Inspector、Asset Browser、**Command Stack**（撤销历史）、Message Log ([Editor overview](https://fyrox-book.github.io/beginning/editor_overview.html)) | 把撤销历史做成一等面板 |
| Blender（Layout workspace） | 3D Viewport、Outliner、Properties、Timeline ([workspaces.rst](https://projects.blender.org/blender/blender-manual/raw/branch/main/manual/interface/window_system/workspaces.rst)) | 另外还有一条状态栏，显示当前鼠标和按键分别能做什么 ([2.80 UI](https://developer.blender.org/docs/release_notes/2.80/ui/)) |
| Unity / Godot | 左侧层级树，中央 Scene/Game，右侧 Inspector，底部 Project 或 FileSystem 与 Console/Output | 位置依据默认布局，**未在本次抓取的页面中逐项核实** |
| icicle（现状） | toolbar、tree、viewport、inspector、assets、status | 骨架与上面一致 |

**结论**：「树 / 视口 / Inspector / 资产」这四件是共识，icicle 已经具备。值得补的有三样：**日志/Console**（UE 和 Godot 放在底部，并在状态栏给入口），**撤销历史**（Fyrox 做成面板，Unity 放在工具栏，见 [toolbar reference](https://docs.unity3d.com/Manual/toolbar-reference.html) 中的 Undo History），以及**按需展开的资产区**（UE Drawer）。

### 2.2 Edit 与 Play 的区分

| 工具 | 运行在哪里 | 如何提示「正在 Play」 | Play 中的改动 |
|---|---|---|---|
| **Unity** | 同一进程，在 Game 视图中运行。可以设置 Play Focused、Play Maximized、Play Unfocused | 「the Editor darkens parts of the interface outside the Game view」([Game view](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-windows-views-reference/game-view))。另有可配置的 **Playmode tint**，会给整个编辑器染色 ([Preferences: Colors](https://docs.unity3d.com/Manual/preferences-colors.html)) | 「any changes you make are temporary and are reset when you exit Play mode」（Game view）。Game 视图获得焦点时，编辑器快捷键失效（同上） |
| **UE5** | 默认 PIE 跑在选中的视口里，也可以选 New Editor Window、Standalone 或 Simulate（不生成玩家）([Play & Simulate](https://dev.epicgames.com/documentation/en-us/unreal-engine/playing-and-simulating-in-unreal-engine)) | 视口左上角的文字提示（「Shift+F1 for Mouse Cursor」），工具栏换成 Pause、Skip、Stop、Eject | 「not saved by default」。要保留就右键选 **Keep Simulation Changes**，或按 **K**（同上）。Eject 和 Possess 用来在玩家控制与编辑相机之间切换 |
| **Godot 4** | **始终是独立进程**，「no matter the embedding mode」。默认在浮动窗口中运行，也可以嵌入主窗口，或完全不嵌入 ([Game embedding](https://docs.godotengine.org/en/stable/tutorials/editor/game_embedding.html)) | Game bar：Pause（F9）、逐帧（F10）、速度、**在运行中的游戏里点选节点**、相机覆盖、静音 | 独立进程，不会直接改到场景文件 |
| **Fyrox** | 独立进程，「the editor won't crash if your game does」 | 「The editor UI is locked during play」([Editor overview](https://fyrox-book.github.io/beginning/editor_overview.html)) | — |
| **PlayCanvas** | **新的浏览器标签页**（Launch，Ctrl+Enter），并且「stays connected to the Editor」([Interface](https://developer.playcanvas.com/user-manual/editor/interface/)) | 另一个标签页本身就是提示 | 编辑器里的改动会实时同步到运行中的游戏 |
| **Bevy（设计稿）** | 「Run Game」会在新窗口里启动游戏可执行文件。用 Remote Protocol 做独立进程检查还在评估中 ([Design book](https://bevyengine.github.io/bevy_editor_prototypes/print.html)) | — | — |
| **icicle（现状）** | 独立的 Play App，视口在 Edit 和 Play 的 canvas 之间切换 | 只有状态栏文字 | 未定义带回 Edit 的通道 |

**结论**：
- **隔离**：Godot、Fyrox、icicle 都让 Play 和 Edit 分开运行，这条路是对的，崩溃不会连累编辑器。
- **提示必须醒目，但不能污染内容的颜色。** Unity 的染色确实能防止「在 Play 中改了半天，退出全丢」。但它连 Color 和 Gradient 字段也一起染了，官方标为 By Design，用户一直在提 ([issue tracker](https://issuetracker.unity3d.com/issues/playmode-tint-is-applied-to-color-and-gradient-fields-when-in-play-mode))。Godot 去掉蓝色底色的理由正是「caused some issues with the perceived white balance」([4.6 dev 3](https://godotengine.org/article/dev-snapshot-godot-4-6-dev-3/))。所以模式提示应该放在**界面外框**上（工具条、视口边框、标签），不要碰视口内容和颜色控件。
- **要有显式的「保留改动」通道**（UE 的 K），否则「Play 中的改动会丢失」这件事只能靠用户记住。
- **要能检查运行中的游戏**（Godot 的点选节点和相机覆盖）。在 icicle 里，这些能力要走 Inspection Protocol 调用 Play App。

### 2.3 Inspector 的信息组织

| 能力 | 出处 |
|---|---|
| 属性搜索过滤 | UE Details 的「Search Details」([Details panel](https://dev.epicgames.com/documentation/en-us/unreal-engine/level-editor-details-panel-in-unreal-engine))，Godot Inspector ([Inspector dock](https://docs.godotengine.org/en/stable/tutorials/editor/inspector_dock.html))，Blender 侧栏的 Ctrl+F ([regions.rst](https://projects.blender.org/blender/blender-manual/raw/branch/main/manual/interface/window_system/regions.rst)) |
| 非默认值标记 + 一键恢复默认 | UE：「When a property is modified to a value other than its default value, an indicator is displayed」。Godot：revert 图标 |
| 收藏、置顶属性 | UE 的 Favorites（实验功能），Godot 的 Favorite Property（同类对象共享） |
| 选择历史的前进与后退 | Godot 的「<」「>」按钮，Unity Foundations 的 Selection History Navigation 模式 |
| 属性状态指示（是否动画、是否 key、驱动、覆盖） | Blender 2.80：「little indicators that describe the current state of each property」([2.80 UI](https://developer.blender.org/docs/release_notes/2.80/ui/)) |
| 单列布局，高级项放进默认折叠的子面板 | Blender 2.80（同上），Bevy 设计稿「closely related options belong in collapsible sub-panels」 |
| 按重要性排序，同时尊重肌肉记忆 | Figma UI3 把组件控件放到颜色、尺寸之上。曾把 W/H 移到 X/Y 之上，因为「disrupted muscle memory too much」又改回来 ([behind UI3](https://www.figma.com/blog/behind-our-redesign-ui3/)) |
| 最小宽度下不出现横向滚动 | Unity：「no horizontal scrolling when the Inspector is at its minimum width of 275px」([Windowing](https://www.foundations.unity.com/patterns/windowing)) |
| 空状态 | Unity：「Windows with no displayable content use empty states rather than leaving the window empty」（同上） |

### 2.4 状态栏

VS Code 的状态栏左边放全局信息，右边放上下文信息。官方建议「Use short text labels」，并且不要自定义颜色，错误和警告的背景色只能「as a last resort」使用 ([Status Bar](https://code.visualstudio.com/api/ux-guidelines/status-bar))。Blender 2.80 起状态栏会显示当前鼠标和按键分别能做什么，还有进度和场景统计 ([2.80 UI](https://developer.blender.org/docs/release_notes/2.80/ui/))。UE 的底部工具栏放 Console、Output Log 和版本控制状态。

---

## 3. 视觉语言

### 3.1 近年的改版：解决了什么，又引出了什么

| 改版 | 改了什么 | 解决的问题 | 引出的问题 |
|---|---|---|---|
| **Unity 2019.3 → Foundations** | 字体换成 Inter，图标统一并支持高 DPI，增加 hover 反馈 ([2019.3 beta](https://blog.unity.com/en/technology/unity-2019-3-beta-is-now-available))。后来在 Foundations 设计系统里把色板、字号、图标都写成规范 | 旧字体渲染差，图标不统一 | 社区批评扁平化丢掉了信息（[社区](https://discussions.unity.com/t/new-editor-theme/716999)） |
| **UE5（2022）** | 新的 Starship 样式（SlateCore 中的 `FStarshipCoreStyle`，[API](https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/SlateCore/FStarshipCoreStyle)），新增 Content Drawer，工具栏重排。官方目标是「consistency, improve the user experience」([Inside Unreal](https://forums.unrealengine.com/t/livestream-unreal-engine-5s-new-ux-inside-unreal/610763)) | 视觉杂乱，视口空间不够 | 「too monochromatic and dark」「tiny text-less grey buttons」，常用按钮被藏起来（[社区](https://forums.unrealengine.com/t/why-does-the-new-version-of-ue5-have-such-a-terrible-interface/488797)） |
| **UE 5.6** | 视口工具条重做：「Section Menus and Quick Access Controls」，「resizes dynamically to show relevant tool options」，各资产编辑器之间「a consistent look」([5.6 release](https://forums.unrealengine.com/t/unreal-engine-5-6-released/2538952.md)) | 工具入口零散，各编辑器不一致 | 预览版用户抱怨整条实心工具条挡住了视口（[社区](https://forums.unrealengine.com/t/unreal-engine-5-6-preview/2508377?page=2)） |
| **Godot 4.6 Modern** | 来自社区的 Minimal 主题。底色从蓝色改为深灰，并新增灰阶选项。「subtle contrast adjustments and improved readability and spacing」「gives center-stage to the viewport」([4.6 release](https://godotengine.org/releases/4.6/)) | 蓝色底色影响对白平衡的感知，界面杂乱 | 开发版里对比度太低，「much harder to parse the engine foreground from the background」。发布前合并了提高对比度的 PR（基色 `#252525`→`#272727`，contrast 0.3→0.35），讨论中还提到可以参照 WCAG 的非文本对比度 ([Godot issue「Lower contrast in modern theme」](https://github.com/godotengine/godot/issues/112258)) |
| **Blender 2.80** | 新的深色主题，图标由主题着色，新增工具栏、Workspace、左键选择、全局右键菜单、Quick Favorites（Q）、状态栏。目标是「focus on your artwork rather than distracting UI elements」([2.80 UI](https://developer.blender.org/docs/release_notes/2.80/ui/)) | 学习门槛高，快捷键被占满（「the number of available shortcut keys … has become too small」） | — |
| **Blender 4.0** | 字体换成 Inter。所有下拉菜单和右键菜单都能按空格搜索，Add 菜单可以直接打字搜索，最近用过的排在前面。菜单统一从上到下排列，向上弹出时不再倒序。树视图加层级线。描边透明度可调，支持扁平主题 ([4.0 UI](https://developer.blender.org/docs/release_notes/4.0/user_interface/)) | 菜单难找，排版质量差 | — |
| **Blender 5.0** | 主题设置删掉 300 多项并合并成共享组，面板改用全局样式，新增「Reduce Motion」选项，菜单要点击才关闭 ([5.0 UI](https://developer.blender.org/docs/release_notes/5.0/user_interface/)) | 主题难做、各编辑器不一致 | — |
| **Figma UI3（2024）** | 工具条移到底部，面板可以调整大小和折叠，新增 Minimize UI（Shift+\），重画了 200 个图标，输入框加底色，下拉框加边框 ([behind UI3](https://www.figma.com/blog/behind-our-redesign-ui3/)) | 功能越来越多，把画布挤满了 | **浮动面板在 beta 中被撤回**：挤占画布，在小屏上尤其明显，设计稿从面板缝隙里露出来，而且「they slowed people down」([approach to UI3](https://www.figma.com/blog/our-approach-to-designing-ui3/)) |
| **PlayCanvas（2020）** | 用 CSS grid 管理布局，新增资产的列表视图 ([blog](https://blog.playcanvas.com/a-new-ui-for-the-playcanvas-editor)) | 缩略图模式下长文件名看不全 | — |

### 3.2 具体的数值和做法（可以直接借用）

- **色板**（Unity Foundations [Color](https://www.foundations.unity.com/fundamentals/color-palette)）：「Limit color usage in the Editor to a subtly nuanced palette」。不用阴影，用三层明度表达层次：应用工具条 `#191919`，窗口 `#383838` 和 `#282828`，工具条 `#3C3C3C`（都是深色主题的值）。选中色 `#2C5D87`，失焦时的选中色 `#4D4D4D`，聚焦边框 `#3A79BB`，错误 `#D32222`，警告 `#F4BC02`。「Avoid using hard-coded colors」，一律用变量。
- **选中分两种状态**：VS Code 区分 `list.activeSelectionBackground`（列表有焦点时）和 `list.inactiveSelectionBackground`（列表无焦点时）。`focusBorder` 是全局焦点边框，`contrastBorder` 和 `contrastActiveBorder` 供高对比主题使用。Token 按「组件.部位.状态」命名 ([Theme color](https://code.visualstudio.com/api/references/theme-color))。
- **字体**（Unity [Typography](https://www.foundations.unity.com/fundamentals/typography)）：Inter，默认 12px，字号阶梯为 9/10/11/12/14/19，最小 9px（「only when absolutely necessary」）。单行控件高 16/18/20px。文本左对齐，按钮文字居中。Blender 4.0 和 Unity 都选了 Inter。
- **图标**（Unity [Iconography](https://www.foundations.unity.com/fundamentals/iconography)）：16×16 画板，四周留 1px，有效区域 14×14。深色主题的中性灰是 `#C4C4C4`。彩色只用于语义（错误、警告、成功、激活）和功能分类。Blender 2.80 的图标由主题着色。Bevy 设计稿目前用 Lucide。
- **对比与可达性**（Unity [Accessibility](https://www.foundations.unity.com/fundamentals/accessibility)）：文本 4.5:1，非文本 3:1。焦点用 1px 蓝色描边，并且要和 hover 区分开。「Color should never be used as the sole differentiator」。Unity 建议点击目标至少 44×44，图标较小时把热区向四周扩展。不过编辑器的控件本身只有 16–20px 高，这一条实际只能靠扩大热区来满足；WCAG 2.2 AA 的下限是 24×24 CSS px ([WCAG 2.2 SC 2.5.8](https://www.w3.org/TR/WCAG22/#target-size-minimum))。
- **克制**：Blender HIG 要求「Avoid strong changes in colors, big jumps in layouts, or popping elements on simple interactions」([Best practices](https://developer.blender.org/docs/features/interface/human_interface_guidelines/best_practices/))。Bevy 设计稿要求「Avoid strong accent colors for no reason」。
- **区分不同编辑器**：Blender HIG 说「The header is a well known region for users, that helps them tell apart the multiple editors visible on screen」([Editors](https://developer.blender.org/docs/features/interface/human_interface_guidelines/editors/))。所以每个面板都应该有一条稳定的头部。

### 3.3 结论

主流做法是**中性深灰（不带色相）、按明度分层、1px 分隔线或细微的明度差、单一蓝色同时表示选中和焦点、红黄只用于语义、Inter 12–13px、16px 单色图标**。改版中反复出现的失败是**为了「极简」压低对比度、去掉文字标签**，Godot 和 UE5 都因此挨批。Figma 则特意保留标签，因为「Visible labels now match screen-reader labels」([approach to UI3](https://www.figma.com/blog/our-approach-to-designing-ui3/))。

---

## 4. 交互

### 4.1 命令面板与全局搜索

| 工具 | 入口 | 搜索范围 | 特点 |
|---|---|---|---|
| VS Code | Ctrl+Shift+P（命令），Ctrl+P（文件）([UI](https://code.visualstudio.com/docs/getstarted/userinterface)) | 命令 | 指南要求「Use clear names」「Group commands together in the same category」，不要用 emoji，不要覆盖已有快捷键 ([Command Palette](https://code.visualstudio.com/api/ux-guidelines/command-palette)) |
| Godot | Ctrl+Shift+P ([key mapping](https://docs.godotengine.org/en/4.6/getting_started/editor/default_key_mapping.html)) | 编辑器命令。插件通过 `EditorCommandPalette.add_command` 注册，键名用斜杠分段，并带快捷键文本 ([class ref](https://docs.godotengine.org/de/stable/classes/class_editorcommandpalette.html)) | 4.6 的 Quick Open 在列表中移动时会**实时预览**选中的资源 ([4.6](https://godotengine.org/releases/4.6/)) |
| Unity | Search 窗口（快捷键 Ctrl+K，未在本次页面中核实） | 资产、GameObject、**菜单项**、设置、包，可以直接对结果执行操作 ([Search](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-navigating-managing/editor-searching/search-overview)) | 搜索和命令合在一起 |
| Blender | F3 菜单搜索。4.0 起任何菜单内按空格搜索，Add 菜单可以直接打字 | 运算符、菜单项 | 「Recently used search results appear first」([4.0 UI](https://developer.blender.org/docs/release_notes/4.0/user_interface/)) |
| Figma | Ctrl/Cmd+K 打开 Actions ([help](https://help.figma.com/hc/en-us/articles/23570416033943-Use-quick-actions)) | 操作、插件、资产、快捷键查询 | 占用 Cmd+K 后，原来插入链接的快捷键失效，引来抱怨（[社区](https://forum.figma.com/t/in-ui3-return-to-cmd-k-shortcut-for-adding-links/78622)） |
| Bevy（设计稿） | — | — | 「Anything that can be found in a menu can be found in the command palette」，鼠标操作和快捷键要互为冗余 ([Design book](https://bevyengine.github.io/bevy_editor_prototypes/print.html)) |

### 4.2 快捷键体系

- **作用域**：VS Code 用 `when` 子句决定快捷键在什么上下文生效，用「Show Same Keybindings」查冲突，并提供「Migrate Keyboard Shortcuts from…」导入其他编辑器的键位 ([Keybindings](https://code.visualstudio.com/docs/configure/keybindings))。Unity 的 Shortcuts 窗口区分全局与上下文快捷键，能管理冲突，支持多套 profile，还有一张键盘图 ([Shortcuts](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-navigating-managing/shortcuts-manager))。
- **Play 中的快捷键**：Unity 在 Game 视图获得焦点时禁用编辑器快捷键。PIE 用 Shift+F1 释放鼠标。
- **预留按键**：Blender 2.80 主动减少了默认快捷键，给新功能和用户自定义留空间。
- **熟悉的预设**：Bevy 设计稿主张在标准互相冲突时，提供映射到常见工具的键位预设。PlayCanvas 的视口键位是 1/2/3 切换移动、旋转、缩放，F 聚焦，L 切换世界/局部坐标，WASD 加 Q/E 飞行 ([Interface](https://developer.playcanvas.com/user-manual/editor/interface/))，与 Unity 和 UE 的习惯接近。

### 4.3 右键菜单

- Blender HIG：右键菜单应该直接列出常用**动作**，不要先进入按名词分组的子菜单。标签用动词，例如「Mark as Asset」([Best practices](https://developer.blender.org/docs/features/interface/human_interface_guidelines/best_practices/))。
- VS Code：「Show actions when contextually appropriate」「Group similar actions together」「Place large groups of actions into a submenu」。不要对所有对象都显示同一批无关的动作 ([Context menus](https://code.visualstudio.com/api/ux-guidelines/context-menus))。
- Blender 2.80 让右键菜单在全局可用，并且可以从任何按钮的右键菜单把命令加进 Quick Favorites（Q）。

### 4.4 数值拖拽与 Inspector 字段

| 行为 | Unity | Blender | Godot | Figma |
|---|---|---|---|---|
| 拖动改值 | **拖标签**，光标会变形 ([Foundations: Numeric field](https://www.foundations.unity.com/components/numeric-field)) | 在字段上左右拖 ([fields.rst](https://projects.blender.org/blender/blender-manual/raw/branch/main/manual/interface/controls/buttons/fields.rst)) | 在字段上拖 ([Inspector](https://docs.godotengine.org/en/stable/tutorials/editor/inspector_dock.html)) | 悬停时按 Alt 出现 scrub 光标（[社区](https://forum.figma.com/report-a-problem-6/option-drag-to-change-values-is-inconsistent-36984)） |
| 精度与吸附 | — | Ctrl 吸附到步长，Shift 提高精度 | — | — |
| 表达式 | `2+3`。多选时 `L(a,b)` 线性分布、`R(a,b)` 随机，还支持 `+=`、`*=` 等 ([Numeric expressions](https://docs.unity.com/en-us/engine/6000.6/manual/working-with-gameobjects/unity-components/inspector-manage-components/inspector-numeric-fields.md)) | Python 表达式和单位（`1cm`），以 `#` 开头建立驱动 | — | 支持基本算术（社区） |
| 多字段一起改 | 靠表达式 | 从第一个字段纵向拖过其他字段，然后一起横向调 | — | — |
| 其他 | 聚焦时全选内容，Esc 撤回，非法输入在失焦时回到上一个合法值 | Ctrl+滚轮改值，悬停按 Minus 取反 | 有 revert 图标 | — |

icicle 的 `dragNumber` 已经有「移动超过阈值才算拖动，否则当作点击聚焦」以及「一次拖动合并为一步撤销」，这是对的。缺的是：拖动的热区（Unity 用标签，标签比输入框更宽），修饰键，表达式，Esc 撤回，以及拖动时的光标反馈。

### 4.5 视口叠加工具条

- **Unity Overlays**：工具、Tool Settings、Grid/Snap、视图选项、方向 gizmo、相机，全部是可以停靠到边或角的 Overlay。按 `` ` `` 在光标处打开 Overlay 菜单，Ctrl+`` ` `` 隐藏或显示全部 Overlay。还有「transient」Overlay，只在选中相关对象时出现 ([Foundations: Overlays](https://www.foundations.unity.com/patterns/overlays))。
- **Blender 编辑器头部的约定**（[HIG Editors](https://developer.blender.org/docs/features/interface/human_interface_guidelines/editors/)）：左边依次是编辑器类型、模式切换、菜单，中间是主数据选择器和搜索，「Display options (e.g. overlays, drawing modes, X-Ray, sorting, ...) should go to the right」。工具栏在左（T），侧栏在右（N）。左下角有 Adjust Last Operation 面板，用来事后调整刚执行的操作参数。
- **UE 5.6**：分段菜单加快捷控件，工具条随上下文变宽变窄，所有资产编辑器的工具条长得一样。
- **Godot 4.6**：新增 Select-only 模式，只选中物体，不显示变换 gizmo ([4.6](https://godotengine.org/releases/4.6/))。
- **PlayCanvas**：Launch 按钮放在视口右上角。

结论：视口的顶部或底部放一条**薄的头部条**，**左边放模式和工具，右边放显示选项**。只有和当前选中物体相关的上下文控件才浮在视口上，而且要能折叠。实心宽条会让人觉得视口被挡住（UE 5.6 的预览反馈）。

### 4.6 反馈、通知与撤销

- VS Code 通知指南：「only sending notifications when absolutely necessary」「Show one notification at a time」。进度通知要能取消、能看到日志。模态对话框只用于「need immediate user interaction」([Notifications](https://code.visualstudio.com/api/ux-guidelines/notifications))。
- Unity：模态窗口会阻塞所有其他窗口，连脚本重编译都会等它关闭 ([Windowing](https://www.foundations.unity.com/patterns/windowing))。Unity 6.3 的对话框可以加「不再提示」勾选框 ([6.3 what's new](https://docs.unity.com/en-us/engine/current/manual/whats-new/unity63))。
- 撤销：Fyrox 把撤销历史做成 Command Stack 面板，Unity 在工具栏放 Undo History，Blender 有 Adjust Last Operation。PlayCanvas 是多人协作，「Undo only steps back through your own changes」。

---

## 5. 被广泛抱怨的反模式

| # | 反模式 | 证据 | 对策 |
|---|---|---|---|
| 1 | **Play 中的改动在退出时静默丢失** | Unity：「reset when you exit Play mode」。UE：「not saved by default」 | 醒目的模式提示，加上显式的「保留改动」动作 |
| 2 | **模式提示把内容也染了色** | Unity 的 tint 会染到颜色字段，官方标 By Design（[issue](https://issuetracker.unity3d.com/issues/playmode-tint-is-applied-to-color-and-gradient-fields-when-in-play-mode)）。Godot 去掉蓝色底色，因为它影响白平衡判断 | 只在界面外框上提示，不碰视口内容和颜色控件 |
| 3 | **为了极简压低对比度** | Godot Modern 主题在开发版被抱怨，发布前调高了对比度。UE5 被说「too monochromatic and dark」 | 文本 4.5:1、非文本 3:1 作为硬下限，并写成测试 |
| 4 | **小而无标签的图标** | UE5 的「tiny text-less grey buttons」。Figma 早期把混合模式藏在图标按钮后面，拖慢了用户 | 不常用或含义不明的操作配文字，图标必须有 tooltip 和可访问名称 |
| 5 | **浮动面板盖住内容** | Figma UI3 撤回浮动面板。UE 5.6 预览版的工具条被说挡住视口 | 面板默认贴边。浮动是用户主动选择的，不是默认 |
| 6 | **随意打破肌肉记忆** | Figma 把 W/H 位置改回去。UE5 移走 Level Blueprint 按钮后用户找不到，「UE4 Classic Layout」只恢复了窗口位置，工具栏还是新的 | 改位置要有理由。旧入口要能通过命令面板找到 |
| 7 | **不稳定的界面**（只在悬停时出现、跳动、弹出） | Figma 放弃仅悬停显示的 UI，因为它「too unstable」。Blender HIG「Keep the UI calm」 | 布局在普通交互中不跳动，过渡动画要克制，并支持 Reduce Motion（Blender 5.0） |
| 8 | **模态框和通知轰炸** | VS Code 指南。Unity 的模态框阻塞重编译 | 用非阻塞的通知和状态栏，模态只用在必须立刻作答的地方 |
| 9 | **布局拖乱后回不去** | 主流工具都提供重置，说明这是常见问题 | 单个面板「回到默认位置」，加上全局「重置布局」 |
| 10 | **布局跟着项目文件走，打开别人的项目会换掉自己的 UI** | Blender 为此提供 Load UI 开关（推断这是摩擦点） | 布局存在用户级。项目里只放可选的预设 |
| 11 | **快捷键耗尽或互相冲突** | Blender 2.80 主动削减默认快捷键。VS Code 指南要求不覆盖已有快捷键 | 快捷键要有作用域，并做冲突检测 |
| 12 | **按名词组织的菜单** | Blender HIG：「Emphasize actions, not things」 | 菜单和右键菜单优先列出动作，标签用动词 |

---

## 6. 设计原则（后续决策可以直接引用）

### 信息架构（IA）

- **IA-1 默认布局沿用通用四件套**：左边层级树，中间视口，右边 Inspector，下边资产和日志。不要创新。（第 2.1 节，各家一致）
- **IA-2 视口优先**：默认布局里视口面积最大。资产区默认可以收起成抽屉（UE Content Drawer），需要时快捷键展开，失焦后自动收回。
- **IA-3 Edit 和 Play 一眼可辨**：Play 时界面外框（工具条底色、视口描边、视口标签）用一个专门的模式色表示，**不染视口内容和颜色控件**。（Unity tint 的正反两面，Godot 的白平衡理由）
- **IA-4 Play 中的改动有显式去向**：默认不回写 Edit。提供「把这个改动带回 Edit」的动作，对应 UE 的 Keep Simulation Changes。可以在 Play 中点选和检查实体（Godot 的 Game bar）。这些能力都通过 Inspection Protocol 实现。
- **IA-5 Inspector 支持**：搜索过滤，非默认值标记加一键恢复，组件可以折叠，高级项默认折叠，属性状态指示，选择历史前进后退，最小宽度下不横向滚动，没有选中时显示有用的空状态。
- **IA-6 补齐 Console 或日志面板和撤销历史**，状态栏给它们入口（错误计数可以点击）。状态栏左边放全局信息，右边放上下文信息，文字要短。
- **IA-7 每个面板都有稳定的头部**：头部显示面板名，以及该面板的少量动作（不超过三个，参照 VS Code 对 View 动作的建议「avoid noise」）。

### Dock

- **D-1 标签 + 分割 + 停靠是基本能力。浮动可选，默认不用。** 浮动面板不是起始状态（Figma 的教训）。
- **D-2 拖拽要有明确的落点预览**：拖动时实时显示落点轮廓，分为插入到标签、停靠到边、拆分区域三类，Esc 取消。（Unity 的「shows its outline」，dockview 的 overlay）
- **D-3 两级重置**：每个面板可以「回到默认位置」，全局可以「重置布局」，并且默认布局不能被删除或损坏。（VS Code，Godot）
- **D-4 自动持久化**：重启后恢复上次的布局。布局存在用户级，以 Project 为键。命名预设可以导出导入。版本升级后布局结构不兼容时，静默回到默认布局，不报错。
- **D-5 面板可以最大化和恢复**（Blender 的 Ctrl+Space，Unity 右键标签最大化），并提供一个隐藏全部面板、只留视口的模式（Figma Minimize UI，VS Code Zen，Blender Focus Mode）。
- **D-6 视口内只做薄的二级工具条**：可以贴边、贴角、折叠成图标，不做能随意漂浮的大面板。（Unity Overlays，UE 5.6 的反馈）
- **D-7 弹出成 OS 窗口放到后面再做**：先在单窗口内把 Dock 做好。主流工具都支持弹出窗口，但对 icicle 来说它涉及 canvas 和 Worker 的结构，单独评估。

### 视觉（Visual）

- **V-1 中性深灰，不带色相**。用三到四层明度表达层次（应用框架、面板、控件、输入框内凹），不用阴影。（Unity Foundations，Godot 4.6）
- **V-2 只用一个强调色（蓝）**，同时表示选中和焦点。选中区分「有焦点」和「无焦点」两种状态。红和黄只用于错误和警告。模式色（Play）是唯一额外的强调色。
- **V-3 所有颜色都是 token**，按「组件.部位.状态」命名，禁止在样式里写死颜色。（Unity「Avoid using hard-coded colors」，VS Code theme color）
- **V-4 对比度有硬下限**：文本至少 4.5:1，非文本（边框、图标、分隔线、焦点环）至少 3:1。这条要写成自动检查。（Unity Accessibility，Godot 的教训）
- **V-5 字体用 Inter（或系统 UI 字体回退），正文 12–13px，最小 11px**。行高统一在 18–22px，紧凑但不拥挤。面板标题不全部大写，或只把它当作小号的标签使用。
- **V-6 图标用 16px 单色线性风格（如 Lucide），有效区域 14px**。彩色只用于语义。图标按钮一律带 tooltip 和可访问名称。不常用或含义不明的操作直接配文字。
- **V-7 焦点环可见，并且和 hover 不同**（1px 强调色描边）。点击热区不小于 24×24 CSS px，控件本身小于这个尺寸时扩展热区。
- **V-8 保持安静**：普通交互不引起明显的颜色变化或布局跳动，动效克制，并遵守 `prefers-reduced-motion`。

### 交互（Interaction）

- **I-1 命令面板**（Ctrl/Cmd+Shift+P，Ctrl+K 也可以作为搜索入口）：所有菜单项和按钮动作都能在面板里找到，每条命令旁显示快捷键，最近用过的排在前面。命令按「类别: 动词短语」命名。（VS Code，Godot，Blender，Bevy）
- **I-2 统一的命令注册表**：菜单、工具条、右键菜单、快捷键、命令面板都从同一张表派生。快捷键有作用域（全局、视口、树、Inspector），文本输入框获得焦点时不触发单键快捷键（Blender HIG 对文本编辑器的规定）。提供冲突检测和一张可查看的快捷键表。
- **I-3 视口快捷键贴近行业习惯**：W/E/R 或 1/2/3 切换移动、旋转、缩放，F 聚焦，坐标系切换，WASD 飞行。Play 时视口获得焦点就把按键交给游戏，Esc 或固定的组合键交还给编辑器。（PlayCanvas，Unity，UE Shift+F1）
- **I-4 右键菜单以动作为先**：只显示和当前对象有关的动作，分组排列，动作多时放进子菜单。标签用动词。
- **I-5 数值字段**：标签和字段本身都能拖动改值，光标随之变化。Shift 提高精度，Ctrl 吸附到步长。点击后进入输入并全选，支持算术表达式，Esc 撤回，非法输入回到上一个合法值。一次拖动合并为一步撤销（已有）。多选时显示「混合值」。
- **I-6 视口头部**：左边是模式和工具，右边是显示选项（Gizmo 坐标系、网格、调试绘制）。Run、Pause、Step、Stop 放在居中的显眼位置，用图标加 tooltip，状态变化时颜色也要变（结合 IA-3）。
- **I-7 不打断用户**：错误进状态栏和日志，必要时用一条非阻塞的 toast，一次只显示一条。模态框只用于确认破坏性操作。长时间操作显示进度，并且可以取消。
- **I-8 每个关键操作都有鼠标和键盘两条路径**（Bevy 的冗余原则）。Dock 的标签和分割条也要能用键盘操作。

---

## 7. 对照 icicle 现状的直接含义

| 现状 | 对应原则 | 要做的 |
|---|---|---|
| 固定 grid，不能调整大小或移动 | D-1、D-3、D-4 | 换成 Dock。默认布局与现在一致，外加重置和持久化 |
| 模式只靠状态栏文字 | IA-3、I-6 | 给界面外框加模式色，让 Run 和 Stop 按钮状态明显 |
| Play 中的改动没有去向 | IA-4 | 先确认协议里是否已有「读 Play App 的实体并写回 Edit」所需的方法，没有就补 |
| 颜色有一部分写死（`#3d5a80`、`#e87b7b`、`#1b1d21`） | V-3 | 全部改成 token，补上选中有焦点/无焦点、焦点环、模式色、警告色 |
| 没有焦点样式 | V-7、I-8 | 统一使用 `:focus-visible` 描边 |
| `13px system-ui` | V-5 | 优先 Inter，统一字号阶梯和行高 |
| 文字按钮 Run、Pause 等 | V-6、I-6 | 改成图标加 tooltip，保留可访问名称（E2E 选择器也可以继续用 role 和 name 定位） |
| 视口只有一个 `f` 快捷键，没有命令系统 | I-1、I-2、I-3 | 建命令注册表，从它派生菜单、快捷键和命令面板 |
| `dragNumber` 只能在输入框上拖，没有修饰键 | I-5 | 扩大拖动热区，加修饰键、表达式、Esc 撤回 |
| 没有日志面板和撤销历史 | IA-6 | 日志需要的协议能力（订阅日志）要先核实 |
| 错误显示在视口底部的 alert 里 | I-7 | 保留视口内的「最近一次错误」，同时写入日志面板，状态栏显示计数 |

---

## 8. 未核实与缺口

- Unity 和 Godot 默认布局里各面板的确切位置，Unity Search 的默认快捷键 Ctrl+K：依据常识和截图，本次抓取的页面没有逐项写出。
- UE5 拖拽停靠的落点视觉、UE 的完整布局重置入口：Epic 文档页抓取时只返回目录，没有拿到正文。
- Babylon.js Editor v5 的布局能否持久化：只核对了依赖（flexlayout-react），没有读源码。
- Figma 的数值拖动行为只有论坛描述，官方帮助中心没有找到对应条目。
- Unity Foundations 中 44×44 的点击目标和编辑器 16–20px 高的控件存在矛盾，Foundations 自己的解释是扩展热区。本文取 WCAG 2.2 AA 的 24×24 作为下限，这是推断，不是 Unity 的规定。

## 来源

**Unity**：[Customize workspace](https://docs.unity.com/en-us/engine/current/manual/extending-the-editor/customizing-your-workspace) · [Overlays](https://docs.unity.com/en-us/engine/current/manual/working-with-scenes/scenes-manage-gameobjects/overlays) · [Game view](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-windows-views-reference/game-view) · [Preferences: Colors](https://docs.unity3d.com/Manual/preferences-colors.html) · [Search](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-navigating-managing/editor-searching/search-overview) · [Shortcuts](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-navigating-managing/shortcuts-manager) · [Numeric expressions](https://docs.unity.com/en-us/engine/6000.6/manual/working-with-gameobjects/unity-components/inspector-manage-components/inspector-numeric-fields.md) · [Toolbar reference](https://docs.unity3d.com/Manual/toolbar-reference.html) · [New in 6.3](https://docs.unity.com/en-us/engine/current/manual/whats-new/unity63) · [2019.3 beta](https://blog.unity.com/en/technology/unity-2019-3-beta-is-now-available) · Editor Foundations：[Color](https://www.foundations.unity.com/fundamentals/color-palette)、[Typography](https://www.foundations.unity.com/fundamentals/typography)、[Iconography](https://www.foundations.unity.com/fundamentals/iconography)、[Accessibility](https://www.foundations.unity.com/fundamentals/accessibility)、[Windowing](https://www.foundations.unity.com/patterns/windowing)、[Overlays](https://www.foundations.unity.com/patterns/overlays)、[Numeric field](https://www.foundations.unity.com/components/numeric-field) · [Issue tracker：tint 影响颜色字段](https://issuetracker.unity3d.com/issues/playmode-tint-is-applied-to-color-and-gradient-fields-when-in-play-mode)

**Unreal Engine**：[Editor interface](https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-editor-interface) · [Interface and navigation](https://dev.epicgames.com/documentation/unreal-engine/unreal-engine-interface-and-navigation?lang=en-US) · [Playing and simulating](https://dev.epicgames.com/documentation/en-us/unreal-engine/playing-and-simulating-in-unreal-engine) · [Details panel](https://dev.epicgames.com/documentation/en-us/unreal-engine/level-editor-details-panel-in-unreal-engine) · [FStarshipCoreStyle](https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/SlateCore/FStarshipCoreStyle) · [MoveTabToSidebar](https://dev.epicgames.com/documentation/unreal-engine/API/Runtime/Slate/SDockingTabStack/MoveTabToSidebar) · [5.6 released](https://forums.unrealengine.com/t/unreal-engine-5-6-released/2538952.md) · [Inside Unreal: UE5's New UX](https://forums.unrealengine.com/t/livestream-unreal-engine-5s-new-ux-inside-unreal/610763) · 社区：[UE5 界面抱怨帖](https://forums.unrealengine.com/t/why-does-the-new-version-of-ue5-have-such-a-terrible-interface/488797)、[5.6 Preview 反馈](https://forums.unrealengine.com/t/unreal-engine-5-6-preview/2508377?page=2)

**Godot**：[4.6 release](https://godotengine.org/releases/4.6/) · [4.6 dev 3（Modern 主题）](https://godotengine.org/article/dev-snapshot-godot-4-6-dev-3/) · [Game embedding](https://docs.godotengine.org/en/stable/tutorials/editor/game_embedding.html) · [Customizing editor](https://docs.godotengine.org/en/stable/tutorials/editor/customizing_editor.html) · [Inspector dock](https://docs.godotengine.org/en/stable/tutorials/editor/inspector_dock.html) · [Default key mapping](https://docs.godotengine.org/en/4.6/getting_started/editor/default_key_mapping.html) · [EditorCommandPalette](https://docs.godotengine.org/de/stable/classes/class_editorcommandpalette.html) · [Issue「Lower contrast in modern theme」](https://github.com/godotengine/godot/issues/112258)

**Blender**：[HIG Best practices](https://developer.blender.org/docs/features/interface/human_interface_guidelines/best_practices/) · [HIG Editors](https://developer.blender.org/docs/features/interface/human_interface_guidelines/editors/) · [2.80 UI](https://developer.blender.org/docs/release_notes/2.80/ui/) · [4.0 UI](https://developer.blender.org/docs/release_notes/4.0/user_interface/) · [5.0 UI](https://developer.blender.org/docs/release_notes/5.0/user_interface/) · 手册源文件：[areas](https://projects.blender.org/blender/blender-manual/raw/branch/main/manual/interface/window_system/areas.rst)、[workspaces](https://projects.blender.org/blender/blender-manual/raw/branch/main/manual/interface/window_system/workspaces.rst)、[regions](https://projects.blender.org/blender/blender-manual/raw/branch/main/manual/interface/window_system/regions.rst)、[fields](https://projects.blender.org/blender/blender-manual/raw/branch/main/manual/interface/controls/buttons/fields.rst)

**Bevy / Fyrox / PlayCanvas / Babylon.js**：[Bevy design constraints](https://bevyengine.github.io/bevy_editor_prototypes/design-constraints.html) · [Bevy design book](https://bevyengine.github.io/bevy_editor_prototypes/print.html) · [Bevy's Fifth Birthday](https://bevy.org/news/bevys-fifth-birthday/) · [Bevy's Sixth Birthday](https://bevy.org/news/bevys-sixth-birthday/) · [Fyrox editor overview](https://fyrox-book.github.io/beginning/editor_overview.html) · [PlayCanvas interface](https://developer.playcanvas.com/user-manual/editor/interface/) · [PlayCanvas new UI (2020)](https://blog.playcanvas.com/a-new-ui-for-the-playcanvas-editor) · [Babylon.js Editor composing scene](https://editor.babylonjs.com/documentation/basics/composing-scene) · [Babylon.js Editor package.json](https://raw.githubusercontent.com/BabylonJS/Editor/master/editor/package.json)

**Figma / VS Code / 其他**：[Our approach to designing UI3](https://www.figma.com/blog/our-approach-to-designing-ui3/) · [Behind our redesign: UI3](https://www.figma.com/blog/behind-our-redesign-ui3/) · [Figma quick actions](https://help.figma.com/hc/en-us/articles/23570416033943-Use-quick-actions) · [VS Code UX overview](https://code.visualstudio.com/api/ux-guidelines/overview) · [Command Palette](https://code.visualstudio.com/api/ux-guidelines/command-palette) · [Views](https://code.visualstudio.com/api/ux-guidelines/views) · [Status Bar](https://code.visualstudio.com/api/ux-guidelines/status-bar) · [Notifications](https://code.visualstudio.com/api/ux-guidelines/notifications) · [Context menus](https://code.visualstudio.com/api/ux-guidelines/context-menus) · [User interface](https://code.visualstudio.com/docs/getstarted/userinterface) · [Custom layout](https://code.visualstudio.com/docs/configure/custom-layout) · [Keybindings](https://code.visualstudio.com/docs/configure/keybindings) · [Theme color](https://code.visualstudio.com/api/references/theme-color) · [dockview DnD](https://dockview.dev/docs/core/dnd/overview) · [Dear ImGui Docking](https://github.com/ocornut/imgui/wiki/Docking) · [WCAG 2.2 Target Size (Minimum)](https://www.w3.org/TR/WCAG22/#target-size-minimum)
