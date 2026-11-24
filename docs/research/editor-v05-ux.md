# 研究：视口编辑、Game 视图、性能分析与动画时间轴的交互惯例

> 调研日期 2026-11-24。对象：Unity 6（手册 6000.x 与 `UnityCsReference` 6000.0 / master）、Unreal Engine 5（文档标注 5.9，个别页只有 4.27 版）、Godot 4.4–4.6（源码 4.4 / 4.5 / 4.6 分支与 master）、Blender 4.5 LTS（手册与 v4.5.0 源码），以及 Bevy、three-vrm、UniVRM、VRM Add-on for Blender、VRM 1.0 规范、Chrome Trace Event Format、Chrome DevTools 和 VS Code。
> 来源以一手资料为主：官方手册、引擎和插件的源码、规范。没在一手来源里核对到的标为「未核实」。
> 用途：为地图「编辑器 v0.5」的 #425（视口编辑）、#429（Game 视图与 Console）、#430（性能分析面板）、#431（动画时间轴与 VRM）四张 grilling 票提供依据。每个主题都列出 Editor 需要、而当前 Inspection Protocol 还没有的引擎数据（ADR-0020：先有 agent 能力，再有 Editor）。

## 与已有资料的分工

下面这些内容已有研究，本文不再重复，只在需要时引用：

| 已有资料 | 已覆盖 | 本文补什么 |
|---|---|---|
| `research/editor-ux-survey` | Dock、信息架构、视觉、命令面板、快捷键作用域、数值字段拖动、Edit/Play 的区分与模式色、「保留 Play 改动」、Godot Game bar 的概况 | Gizmo 和吸附的细节、地面网格、暂停时检查运行中游戏的具体做法、Game 视图的分辨率预设、Console 过滤与折叠 |
| `research/gpu-timing` | `timestamp-query` 的可用性、65.536 µs 量化及关闭开关、环形读回、完成帧率、统计叠层 | 性能分析**面板**（帧历史、时间线、逐 Pass、逐 System、导出），以及逐 Pass 计时对协议的要求 |
| `research/multi-viewport` | 一个 App 多个 Window、分屏交互 | 用 Play App 的第二个 Window 做「Play 中的 Scene 视图」 |
| `research/shading-debug-views` | View Mode | 地面网格和 View Mode、Highlight、Debug Draw 的绘制顺序 |

## TL;DR

1. **Gizmo 的惯例很统一。** W/E/R 切换移动、旋转、缩放，在 Unity、UE 和 Godot 4.4/4.5 都一样。手柄的屏幕尺寸固定在约 80 px（Unity `k_KHandleSize = 80`，Godot `manipulator_gizmo_size = 80`，Blender 75 px），icicle 的 `handlePixels = 80` 已经对齐。旋转 gizmo 是三个轴环加一个视平面外环（Unity 1.1 倍、UE、Blender；Godot 4.7 才补上）；缩放 gizmo 是轴端方块加中心等比方块。**数字键 1/3/5/7 已经被相机预设占用，X 已经是本地/全局切换**，所以推荐 Q（只选择）/W/E/R，不用 PlayCanvas 的 1/2/3。
2. **吸附：按住 Ctrl 临时吸附，按住 Shift 精细。** Unity 和 Godot 都是 Ctrl 临时吸附（Godot 是反转当前吸附状态），Godot 和 Blender 都是 Shift 精细。默认步长：移动 1、旋转 15°（Unity 和 Godot 一致，Blender 是 5°）、缩放 Godot 10% / Unity 1。默认是**相对增量**（从起点按步长走）。Unity 只在全局方向下才提供「对齐到绝对网格」。
3. **地面网格应该做成渲染侧的 Render Feature，不要用 Debug Draw 拼。** Godot 用 CPU 生成线段，再在着色器里按距离和掠射角淡出，细分级别取 `log(距离)/log(steps)`。Blender 和 Ben Golus 的 Pristine Grid 都在片元着色器里用屏幕导数做抗锯齿、按三级步长平滑过渡。icicle 的 Debug Draw 只有 1 px 的 `line-list`、每个形状一种颜色、没有逐顶点透明度，画不出不闪烁、会淡出的无限网格。
4. **暂停时点选：目前最大的缺口在引擎，不在 Editor。** Godot 暂停后**仍然渲染、仍然接受输入**，所以能在运行中的游戏里点选节点、换用检查相机。icicle 的实时 Driver 暂停后就不再 Step，而渲染发生在 Step 里，所以暂停中的 Play App 改了 View Override、Highlight 或 Debug Draw，**画布都不会更新**（`render.screenshot` 会为截图重画一次，但只画进 capture 纹理）。要做「暂停 → 点选 → 换相机看」，需要一个「只渲染、不推进 World」的能力。
5. **Game 视图不缺协议。** Unity 的分辨率条目分 `AspectRatio` 和 `FixedResolution` 两类，Godot 有 Fixed Size / Keep Aspect Ratio / Stretch to Fit 三种模式。icicle 用现有的 `render.set_window_size` 加页面上的 CSS 等比缩放就能实现。「Play 时并排看 Scene 视图」可以给 Play App 加第二个 Window 并设 View Override（ADR-0039 已允许），只需要改 ADR-0039 里「Play 时只显示 Game 的单个画面」这一句 Editor 约定。
6. **Console：常见组合是「级别开关带计数 + 文本搜索 + 折叠重复 + Play 时清空」。** Godot 只折叠**连续的**相同消息（文本和类型都相同），Unity 折叠所有相同条目，VS Code 调试控制台默认折叠相同行。搜索都是不区分大小写的子串匹配。`log.read` 已经能按 `level`、`source`、`since` 读，所以过滤和折叠都可以在客户端做。缺的是 Unity 的 **Error Pause**（记录一条错误就暂停），它要由 Driver 提供。
7. **性能分析面板的通行布局：上面是帧历史条，点一帧，下面看这一帧的时间线（按线程分轨）或层级表。** 历史长度：Unity 默认 300 帧（300–2000），Godot 3600 帧（60–10000），Bevy 120 帧。GPU 分析都默认关闭或只能按需打开（Unity 的 GPU 模块因「high overhead」默认不启用，Godot 的 profiler 默认不运行）。**协议现状是：`perf.profile` 只给最后一个 Step，没有帧号，也没有游标；`render.frame_stats` 只给 1 秒均值；没有逐帧 GPU 时间，也没有逐 Pass GPU 时间。** 所以要先补一个带游标的逐帧记录流。
8. **导出用 Chrome Trace Event Format 的 JSON。** 最少需要 `name`、`ph:"X"`、`ts`/`dur`（微秒）、`pid`、`tid`，再加 `M` 事件给线程命名。Perfetto UI 能直接打开。Bevy 的 `trace_chrome` 也是这条路。
9. **动画时间轴：除了 Godot，各家都有播放速度、循环和秒/帧切换。** icicle 现在只有 Inspector 里的 Clip 下拉和时间滑条（ADR-0033 的姿态预览），没有播放、关键帧和速度控制。缺的引擎数据是：**关键帧时间**（`asset.info` 只给每个 Channel 的 `keys` 个数）；**Edit Mode 下的表情预览**（`animation.preview` 只写 Transform 和 MorphWeights，而 `icicle.vrm.expressions`、Look At、Spring Bone 在 Edit Mode 都是 `edit: "skip"`，Expressions 权重到不了 Morph Target）；以及**求值后的表情权重**（引擎已经实现 override 和 isBinary，但没有方法能读出结果）。
10. **VRM 表情面板的参照是 VRM Add-on for Blender 和 UniVRM。** Blender 插件给每个表情一个 0–1 的 Preview 滑条，直接写 shape key、材质颜色和 UV，还能导出进 VRMA。UniVRM 的 Scene 叠层滑条**只在 Play mode 可用**，Edit mode 下要在表情资产的 Inspector 里另开一个预览场景。icicle 可以沿用 ADR-0033 的「派生子树上的临时预览」思路，把表情也纳入预览。

---

## 1. 视口编辑：Gizmo、吸附、数值输入、地面网格

### 1.1 现状

- `packages/editor/src/gizmo.ts` 只实现了移动 gizmo：三根轴线，每根在屏幕上长 80 px，抓取容差 6 px，短于 8 px 的轴（几乎正对相机）不画。图形用 `render.debug_draw` 的 polyline 画，命中测试和沿轴拖动的换算都在客户端，用 `render.view_info` 的矩阵完成（ADR-0027）。
- 命令表（`editor-commands.ts`）中，`X` 是 `view.localAxes`（全局/本地切换），`F` 聚焦，数字 `5/7/1/3` 是透视/顶/前/右四个相机预设（作用域是视口），`H`、`Shift+H`、`Alt+H` 用于隐藏和隔离。`F5`、`F6`、`F7` 分别是运行、暂停、单步。**Q、W、E、R 都还没有被占用。**
- Debug Draw（`packages/render/src/extract/debug-draw.ts`）只支持 `polyline` 和 `arc` 两种形状，管线是 `line-list`、带 alpha 混合，每个形状只有一种颜色，可以选择是否做深度测试，也可以按 Window 过滤。没有面片，没有线宽。
- 没有地面网格，没有吸附，没有旋转和缩放 gizmo。

### 1.2 Gizmo 对比

| | Unity 6 | UE5 | Godot 4.4–4.6 | Blender 4.5 |
|---|---|---|---|---|
| 切换键 | Q 视图，W 移动，E 旋转，R 缩放，T Rect，Y 合一 ([Tools.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.0/Editor/Mono/Tools/Tools.cs)) | Q 选择，W/E/R，Space 循环 ([Viewport toolbar](https://dev.epicgames.com/documentation/en-us/unreal-engine/viewport-toolbar)) | 4.4/4.5：Q 选择，W/E/R。4.6：Q 改为 Transform（合一），V 为 Select ([4.6 源码](https://github.com/godotengine/godot/blob/4.6/editor/scene/3d/node_3d_editor_plugin.cpp)) | G/R/S 进入模态变换，X/Y/Z 锁轴，Shift+轴锁平面，R R 进入 trackball ([Axis locking](https://docs.blender.org/manual/en/4.5/scene_layout/object/editing/transform/control/axis_locking.html)) |
| 移动手柄 | 三根箭头，加三个平面方块（边长为手柄尺寸的 0.25 倍，朝相机一侧翻转）。按住 Shift 时中心变成视平面方块 ([PositionHandle.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Handles/PositionHandle.cs)) | 箭头、平面方块，中心手柄可三轴自由移动 ([Transforming actors](https://dev.epicgames.com/documentation/en-us/unreal-engine/transforming-actors-in-unreal-engine)) | 箭头 0.35，平面方块 0.25（距中心 0.2），以 gizmo_scale 为单位 ([constants.h](https://github.com/godotengine/godot/blob/master/editor/scene/3d/node_3d_editor_constants.h)) | 箭头、双轴方块，中心小白圆在视平面内移动 ([Gizmos](https://docs.blender.org/manual/en/4.5/editors/3dview/display/gizmo.html)) |
| 旋转手柄 | 三个轴环，加一个 1.1 倍的屏幕空间外环，加内部自由旋转球 ([RotationHandle.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Handles/RotationHandle.cs)) | 四段弧，外圈白弧绕视线旋转，弧间区域是 arcball | 只有三个轴环，半径 1.1。视平面外环和 trackball 到 4.7 才加 ([4.7 源码](https://github.com/godotengine/godot/blob/4.7/editor/scene/3d/node_3d_editor_plugin.cpp)) | 三个轴环，加白色外环绕视线旋转，内部圆盘做 trackball |
| 缩放手柄 | 轴端方块，加中心立方体做等比缩放 ([ScaleHandle.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Handles/ScaleHandle.cs)) | 轴端立方体，轴间三角形做双轴缩放，中心立方体做等比缩放 | 轴端方块 0.15，有平面手柄 | 在大小两个白圆之间拖动，做等比缩放 |
| 屏幕尺寸 | 80 px 除以该深度下每单位世界长度的像素数 ([HandleUtility.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Handles/HandleUtility.cs)) | 未核实 | `manipulator_gizmo_size` 默认 80；视口高度低于 400 px 时等比缩小 ([editor_settings.cpp](https://github.com/godotengine/godot/blob/master/editor/settings/editor_settings.cpp)) | Gizmo Size 默认 75 px ([userdef_default.c](https://github.com/blender/blender/blob/v4.5.0/release/datafiles/userdef/userdef_default.c)) |
| 悬停与选中 | 选中轴变黄 (246,242,50)，悬停预选色 (201,200,144) ([Handles.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Handles/Handles.cs)) | 未核实 | 悬停时用同色相、饱和度 ×0.25 的偏白色。不透明度 0.9 | 主题色 |
| 全局/本地 | X 切换。Z 切换 Pivot/Center | 工具栏在 World、Local、Parent、Explicit 之间循环，Ctrl+`；Scale 始终在 Local 空间 | T 切换。变换中按 X/Y/Z 一次为全局约束、两次为局部约束、三次取消 ([viewport.cpp](https://github.com/godotengine/godot/blob/master/editor/scene/3d/node_3d_editor_viewport.cpp)) | 逗号打开方向菜单，句号打开 Pivot 菜单（默认 Median Point）([Pivot point](https://docs.blender.org/manual/en/4.5/editors/3dview/controls/pivot_point/index.html)) |
| 多选 | Center 模式取所选对象的中心 | 在 Details 中输入的值作用于全部所选对象 | gizmo 放在所选对象原点的平均位置，Local 模式取最后一个所选对象的朝向，没有 pivot 模式切换 | Pivot 有 5 种 |

### 1.3 吸附对比

| | Unity 6 | UE5 | Godot | Blender |
|---|---|---|---|---|
| 默认步长 | 移动 1，旋转 15°，缩放 1；master（7000 alpha）新增独立移动增量 0.25 ([SnapSettings.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.0/Editor/Mono/Grids/SnapSettings.cs)) | 位置、旋转、缩放三套网格，各自在工具栏开关并选值；预设有 Decimal、Pow2 等 ([Actor snapping](https://dev.epicgames.com/documentation/en-us/unreal-engine/actor-snapping-in-unreal-engine))。默认值未核实 | 移动 1 m，旋转 15°，缩放 10%，按项目保存 ([plugin.cpp](https://github.com/godotengine/godot/blob/master/editor/scene/3d/node_3d_editor_plugin.cpp)) | 旋转 5°（精细 1°），默认只对移动生效 ([DNA_scene_defaults.h](https://github.com/blender/blender/blob/v4.5.0/source/blender/makesdna/DNA_scene_defaults.h)) |
| 临时吸附 | 按住 Ctrl/Cmd ([Snap increments](https://docs.unity.com/en-us/engine/6000.0/manual/working-with-scenes/scenes-manage-gameobjects/grid-snapping/snap-increments)) | X 键点按为开关、按住为临时 | 按住 Ctrl/Cmd 反转当前吸附状态；Y 为开关 | 变换中按住 Ctrl 切换；Shift+Tab 为开关 |
| 精细 | — | — | 按住 Shift：移动步长 /10，旋转 /3（即 5°），缩放 /2 | Shift 让变换以 1/10 速度进行 ([Precision](https://docs.blender.org/manual/en/4.5/scene_layout/object/editing/transform/control/precision.html)) |
| 相对还是绝对 | 绝对网格吸附只在全局或 Grid 方向下可用，其余情况是从起点出发的相对增量 ([EditorSnap.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Grids/EditorSnap.cs)) | 未核实 | 相对增量（`motion.snapf`） | 两者都有：Increment 是相对，Grid 是绝对 ([Snapping](https://docs.blender.org/manual/en/4.5/editors/3dview/controls/snapping.html)) |
| 顶点与表面 | 按住 V 顶点吸附，Shift+Ctrl 表面吸附 | 按住 V 顶点吸附，Z 切换表面吸附，End 落到下方表面 | PageDown 贴地；B 顶点吸附到 4.7 才有 | 有 Vertex、Edge、Face 等多种目标 |
| 其他快捷键 | `\` 切换吸附；Ctrl+[ 和 Ctrl+] 调网格尺寸 ([GridShortcuts.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.0/Editor/Mono/Grids/GridShortcuts.cs)) | — | — | — |

**拖动中的数值输入**：Blender 在 G/R/S 中可以直接打数字，Tab 切换到下一个轴，`=` 进入表达式模式，可以写单位 ([Numeric input](https://docs.blender.org/manual/en/4.5/scene_layout/object/editing/transform/control/numeric_input.html))。Godot 4.4 起有 Blender 式的即时变换，默认没有绑定快捷键，期间可以输入数字，Enter 确认；另有 Transform Dialog（平移、旋转角度、缩放比例，Pre 或 Post）。Unity 和 UE 的文档里没有查到拖动中输入数值的功能，数值都在 Inspector 或 Details 里输入（未核实是否完全没有）。

### 1.4 地面网格

| | 实现 | 默认值与行为 |
|---|---|---|
| Unity | 原生代码绘制（无限、淡出、主次线的细节未核实） | 网格尺寸 1，不透明度 0.5，平面为 Y；正交视图且视线贴近某根轴时（角度阈值 0.15），自动换成与视线正交的平面 ([SceneViewGrid.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.0/Editor/Mono/SceneView/SceneViewGrid.cs)) |
| Godot | CPU 生成线段网格，着色器负责淡出 | `grid_size` 200，`primary_grid_steps` 8，细分级别 0–2，bias -0.2。细分级别 = `log(相机距离)/log(steps) + bias`，小数部分用来把主线颜色插值成次线颜色，同时淡出次线。距离淡出用 `smoothstep(0.02, 0.3)`，掠射角淡出用 `smoothstep(0.05, 0.2, |V·N|)`。原点轴线用主题的 X/Y/Z 色单独画。默认只开 XZ 平面，正交视图三个平面都开 ([plugin.cpp](https://github.com/godotengine/godot/blob/master/editor/scene/3d/node_3d_editor_plugin.cpp)) |
| Blender | 片元着色器 | Scale 1.0，Subdivisions 10。用屏幕导数把线宽换算成像素，取相邻三级步长叠加并平滑过渡，带距离淡出和视角淡出，在遮挡物后方渐隐 ([overlay_grid_frag.glsl](https://github.com/blender/blender/blob/v4.5.0/source/blender/draw/engines/overlay/shaders/overlay_grid_frag.glsl)) |
| Ben Golus「Pristine Grid」 | 片元着色器 | 线宽 `clamp(target, uvDeriv, 0.5)`，保证至少 1 像素，再按覆盖率变暗。导数大于约 0.5 后退化成平均覆盖率，以此消除远处摩尔纹。无限网格版按 `log(dist)/log(div)` 取三级比例 ([gist](https://gist.github.com/bgolus/d49651f52b1dcf82f70421ba922ed064)、[无限网格 gist](https://gist.github.com/bgolus/455a3666188f12cf13189839480e7120))。Medium 原文返回 403，以上依据他本人 gist 中的着色器源码 |

### 1.5 推荐

- **键位**：Q 只选择（不显示 gizmo，对应 Godot 4.6 的 Select、UE 的 Q），W 移动，E 旋转，R 缩放。作用域限定在视口，文本输入框获得焦点时不触发。X 保持现在的全局/本地切换（与 Unity 一致）。不加 Pivot 模式：多选时 gizmo 放在原点平均位置，Local 取最后一个所选对象的朝向，和 Godot 一样。
- **形状**：
  - 移动：轴线，加三个平面方块。
  - 旋转：三个轴环，加一个 1.1 倍的视平面外环。
  - 缩放：轴端方块，加中心等比方块。
  - 屏幕尺寸沿用 80 px。悬停时把手柄提亮。
  - 平面方块和端点方块先用 polyline 画轮廓，现有 Debug Draw 就够用。要画实心方块，再给 Debug Draw 加一种三角形形状。
- **吸附**：
  - 默认关闭。按住 Ctrl 临时吸附，按住 Shift 精细。
  - 默认步长：移动 1、旋转 15°、缩放 0.1。
  - 默认用相对增量。「对齐到绝对网格」只在全局方向的移动上提供（Unity 的规则）。
  - 步长放在视口头部的吸附菜单里，保存为 Editor 的 Project 级设置，不进 World。
  - 顶点和表面吸附放到以后：需要 `render.pick` 之外的几何查询。
- **数值输入**：第一版只靠 Inspector（已经支持表达式和拖动）。拖动中直接打数字（Blender、Godot 4.4 的做法）作为 P1。
- **网格**：做成渲染侧 Render Feature `icicle.grid`，用片元着色器按 Pristine Grid 的思路画（屏幕导数抗锯齿、三级步长、距离和掠射角淡出），读 `icicle.sceneDepth` 处理遮挡。它是按 Window 的渲染侧状态，和 View Mode 同类（ADR-0027、ADR-0038）：
  - 不进 World，会出现在截图里。
  - 绘制顺序排在 `icicle.view_mode` 之前，或者在 tonemap 之后、highlight 之前，确保轮廓和 gizmo 在网格上方。
  - 3D 默认画 XZ 平面，主格 1 m、细分 10（米制，和 Blender 相同）。正交预设下换成与视线正交的平面（Unity、Godot）。2D Render Path 画 XY 平面。
  - 原点轴线用 `axis.x/y/z` 的颜色 token。

### 1.6 引擎数据缺口（视口编辑）

| 需要 | 现有 | 缺口与建议 |
|---|---|---|
| 旋转、缩放的拖动换算 | `render.view_info` 矩阵，`gizmo.ts` 的 `localAxes` 和 `parentDelta`，`world.mutate_components` 加 gesture 合并撤销 | 不缺，全部在客户端完成 |
| 实心手柄 | Debug Draw 只有 `polyline` 和 `arc` | 可选：给 `render.debug_draw` 加一种三角形形状。轮廓版本不缺 |
| 地面网格 | 无 | **新增**：`icicle.grid` Render Feature，加一个设置方法（例如 `render.set_grid {window?, enabled, plane?, cell?, subdivisions?}`），带协议测试和截图测试 |
| 顶点和表面吸附 | `render.pick` 只返回 Entity | 以后需要「像素处的世界坐标和法线」，可以从 `icicle.sceneDepth` 和 `icicle.sceneNormal` 读出，作为 `render.pick` 的可选输出。本轮不做 |

---

## 2. Play 中暂停检查、独立 Game 视图、Console

### 2.1 暂停时点选与检查

| | 暂停后 | 怎么点选 | 相机 | 改动 |
|---|---|---|---|---|
| Unity 6 | Pause、Step 按钮 ([Toolbar](https://docs.unity.com/en-us/engine/6000.6/manual/unity-editor/editor-navigating-managing/toolbar-lp/toolbar-reference)) | 在 Scene 视图中选择（是否有文档原文未核实） | Scene 视图的编辑器相机 | Inspector 可以改，退出 Play 后恢复 |
| UE5 | Pause 后 Play 变成 Resume；Frame Skip 只在暂停时可用 ([Play & Simulate](https://dev.epicgames.com/documentation/unreal-engine/playing-and-simulating-in-unreal-engine?lang=en-US)) | **Eject** 切到 Simulate 后，左键点视口里的 Actor 选中（UE5 文档写 F10，4.27 写 F8，两者不一致） | Eject 后就是编辑器相机，Possess 切回 | Details 改动立即生效，默认不保存；Keep Simulation Changes（K）才写回 |
| Godot 4.4+ | **暂停后仍然渲染、仍接受输入**，所以能选节点。F9 暂停，F10 前进一帧，Game speed 可调时间缩放 ([Game embedding](https://docs.godotengine.org/en/stable/tutorials/editor/game_embedding.html)) | Interaction mode 选 2D/3D 时屏蔽游戏输入、允许点选；可以列出点击位置下的所有节点 | **Camera override**：冻结游戏相机，换一个独立相机，可选 Manipulate In-Game 或 Manipulate From Editors | 选中的节点显示在编辑器 Inspector 里；Remote 树上的修改在停止后丢失，开 Synchronize Scene Changes 才能保留 |

结论：
- **点选在 Play App 里本来就能做**：`render.pick` 能指定 `window`，forward+ 和 2D 两条 Render Path 都写 `icicle.sceneId`，Play App 的默认 Render Path 也带 `icicle.highlight` 和 `icicle.debug_draw`。现在不行，只是因为 Editor 在 Play 时没有接上视口交互。
- **相机覆盖对应现成的 View Override**：在 Play App 的 `main` 上调用 `render.set_view_override`，就是 Godot 的 Camera override。也可以给 Play App 加第二个 Window，作为「Play 中的 Scene 视图」，和 Game 画面并排（ADR-0039 允许最多 4 个 Window）。
- **缺口是暂停时不出新帧。** `drive()` 在 `state.paused` 时直接返回，而渲染在 Step 里进行，所以暂停的 Play App 不会把新设的 View Override、Highlight、Debug Draw 画到画布上。`render.pick` 在 World 变化后会返回 `stale`。`render.screenshot` 对暂停的 App 会「renders that frame again without changing the World」，但只画进 capture 纹理。`app.step` 会推进 World（帧号、Simulation System），不能拿来当重画。
- **建议**：由 Driver 和渲染侧提供「暂停时，渲染侧状态有变化就只重画、不 Step」的能力。可以是 Driver 在暂停期间仍然请求帧、按渲染侧状态的版本号决定是否重画，也可以是一个显式的 `render.redraw`。复用截图已有的「重画上一帧、带上新的渲染侧状态」路径，画到 Window 的画布上。这样暂停后点选、高亮、换相机、gizmo 才能看见。

### 2.2 独立 Game 视图

| | 尺寸选项 | 缩放 | 其他 |
|---|---|---|---|
| Unity 6 | 条目分 `AspectRatio` 和 `FixedResolution` 两类。Standalone 内置 Free Aspect、16:10、16:9、1920×1080、1366×768、2560×1440、3840×2160；移动端有横竖屏各比例；可以自定义 ([GameViewSizes.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/GameView/GameViewSizes.cs)) | Scale 滑块，停止或暂停时可用滚轮、中键缩放 | Play Focused / Maximized / Unfocused；Game view 获得焦点时屏蔽编辑器快捷键；Stats、Gizmos 开关；Low Resolution Aspect Ratios ([Game view](https://docs.unity.com/en-us/engine/6000.0/manual/unity-editor/editor-windows-views-reference/game-view)) |
| UE5 | New Viewport Resolution 有常用尺寸，含手机和平板预设；New Window Width/Height 为 0 时用桌面分辨率；Safe Zone Preview ([PIE settings](https://dev.epicgames.com/documentation/unreal-engine/play-in-editor-settings-in-unreal-engine?lang=en-US)) | — | Selected Viewport、New Editor Window、Standalone 等启动方式 |
| Godot | 三种模式：**Fixed Size**（默认，用项目分辨率）、**Keep Aspect Ratio**、**Stretch to Fit**；`window_width_override` 和 `window_height_override` 大于 0 时替代固定尺寸 | — | 嵌入方式有浮动窗口（默认）、主窗口、禁用三种 |

**推荐**：
- Game 视图做成独立面板，和视口面板并列，可以分屏也可以叠成标签。
- 头部一个下拉，三类条目：「自由（跟随面板）」、宽高比（16:9、16:10、4:3、9:16）、固定分辨率（1920×1080、1280×720、项目里定义的设计分辨率）。外加缩放（适应面板、50%、100%、200%）。
- 固定分辨率时，用 `render.set_window_size` 设渲染尺寸，画布在面板里用 CSS 等比缩放、加黑边。
- 自由模式沿用现在的 `fitWindow`。
- Game 视图获得焦点时，单键快捷键交给游戏（survey 的 I-3）。

**引擎数据缺口**：基本没有。`render.set_window_size`、`host.add_window`、`render.set_view_override` 都已经有。要改的是 ADR-0039 里「Play 时只显示 Game 的单个画面」这一句 Editor 约定，以及 Panel 单实例的约定（Game 视图是另一种 Panel，不受影响）。唯一可能的缺口：项目的「设计分辨率」目前不在 Project 清单里，是否增加，交给项目模型票（#423）决定。

### 2.3 Console 过滤

| | 级别 | 搜索 | 折叠重复 | 清空 | 其他 |
|---|---|---|---|---|---|
| Unity 6 | Log、Warning、Error 三个开关，按钮上显示计数，超过 999 显示 999+ ([ConsoleWindow.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/ConsoleWindow.cs)) | 只做文本匹配，不区分大小写 | **Collapse**：所有相同条目合并成一条，带计数 | Clear 下拉中有 Clear on Play、Clear on Build、Clear on Recompile | **Error Pause**（记录一条错误就暂停 Play），Show Timestamp，每条显示 1–10 行（默认 2），堆栈详情区里的文件行号可以点击 ([Console](https://docs.unity.com/en-us/engine/6000.0/manual/unity-editor/editor-windows-views-reference/console-window/console)) |
| UE5 Output Log | Errors、Warnings、Messages 三个过滤器；按日志分类过滤（分类过滤只在社区教程里见到，未核实） | 有 | 未发现 | `bEnableOutputLogClearOnPIE` | 时间戳模式 ([UOutputLogSettings](https://dev.epicgames.com/documentation/unreal-engine/API/Developer/OutputLog/UOutputLogSettings?lang=en-US)，正文未逐字核实) |
| Godot 4 | Standard、Errors、Warnings、Editor 四个开关，按钮文字就是计数 ([editor_log.cpp](https://github.com/godotengine/godot/blob/4.5-stable/editor/editor_log.cpp)) | `containsn`，即不区分大小写的子串匹配 | **Collapse**：只合并与上一条文本和类型都相同的消息，在行首显示「(N)」；默认关闭 | Always Clear Output on Play 默认开启 ([Output panel](https://docs.godotengine.org/en/stable/tutorials/scripting/debug/output_panel.html)) | 最多 10000 行；4.6 起点击消息里的文件可以打开 |
| Chrome DevTools | Verbose、Info、Warning、Error | 文本、正则、`url:` | Group similar messages | Preserve log | 按来源上下文过滤 ([Console reference](https://developer.chrome.com/docs/devtools/console/reference)) |
| VS Code 调试控制台 | — | 有 | `debug.console.collapseIdenticalLines` 默认 true，带计数徽标 ([debug.contribution.ts](https://github.com/microsoft/vscode/blob/main/src/vs/workbench/contrib/debug/browser/debug.contribution.ts)) | — | — |

**icicle 现状**：
- `console-log.ts` 最多保留 1000 条。过滤只有一个下拉（全部 / 警告及以上 / 仅错误），状态栏显示错误和警告计数，有 Clear。
- Editor 订阅 `log.read` 时固定传 `{ level: "info" }`，所以 debug 级别看不到；记录里的 `data` 字段也被丢掉了。
- 引擎端日志环形缓冲是 10000 条。`log.read` 支持 `since`、`level`、`source`、`limit`。记录里没有墙钟时间，这是有意的（保证确定性）。

**推荐**：
- 把下拉换成四个级别开关（Debug、Info、Warn、Error），每个带计数，和 Unity、Godot 一样。打开 Debug 时，用 `level: "debug"` 重新订阅。
- 来源过滤：从已见过的 `source` 和 App（edit/play）中多选。
- 文本搜索：不区分大小写的子串匹配。
- 折叠：默认开启，只合并**连续**的相同消息（Godot 和 VS Code 的做法）。这样不打乱时间顺序，计数旁边显示帧号范围。
- 「Play 时清空」做成开关，默认开（Godot 的默认值）。
- 展开一条记录时显示它的 `data`。

**引擎数据缺口**：
- **Error Pause**：`log` 没有「记录到某个级别就暂停 Driver」的选项。现在只有 Step 抛异常时 Driver 才自动暂停。建议加一个归 Driver 的开关（例如 `app.set_pause_on { level: "error" }`），在 Step 结束时检查这一步写出的日志级别。
- 其余（按级别、来源过滤，游标续读）都有了。日志的调用位置或堆栈目前没有，Unity 和 Godot 4.6 都能从消息跳到源码，这一点可以留到以后。

---

## 3. 性能分析面板

### 3.1 各家布局

| | 顶部 | 选帧 | 详情 | GPU |
|---|---|---|---|---|
| Unity 6 Profiler | 每个启用的 module 一张帧图。CPU Usage 按类别堆叠（Rendering、Scripts、Physics、Animation、GC、VSync……）([CPU module](https://docs.unity.com/en-us/engine/6000.0/manual/analysis/profiler/visualizing-data/cpu/cpu)) | 点击帧图出现白线；方向键前后切帧；「Current frame」按钮回到最新帧并实时跟随 ([Navigating](https://docs.unity.com/en-us/engine/6000.0/manual/analysis/profiler/window-navigating)) | **Timeline**（所有线程分轨、对齐时间，可显示 job 调度的 flow 箭头），**Hierarchy**、Raw Hierarchy、Inverted Hierarchy。列为 Total%、Self%、Calls、GC Alloc、Time ms、Self ms | GPU Usage module **默认不启用**，原因是「high overhead」。只有 Hierarchy，列为 Total%、DrawCalls、GPU ms；Vulkan、Metal、WebGL 都不支持 ([GPU module](https://docs.unity.com/en-us/engine/6000.0/manual/analysis/graphics-performance-profiling/profile-rendering/profiler-gpu)) |
| Unreal Insights | Frames 面板，每帧一根柱 ([Frames panel](https://dev.epicgames.com/documentation/en-us/unreal-engine/using-the-frames-panel-in-unreal-insights-for-unreal-engine)) | 点柱子会把 Timing 视图限定到这一帧（来自搜索摘要，未核实） | Timing 视图每个线程一条轨道，Y 和 U 键分别开关 GPU 和 CPU 轨道。Timers 表可按 Instance、Game Frame、Rendering Frame 聚合，列为 Count、Incl、Excl，或 Max、Avg、Med、Min ([Timers](https://dev.epicgames.com/documentation/en-us/unreal-engine/using-the-timers-and-counters-tabs-in-unreal-insights-for-unreal-engine)) | GPU 轨道来自 `gpu` channel；编辑器内另有 ProfileGPU / GPU Visualizer |
| Godot 4 | Profiler 页上方是帧图；Visual Profiler 左边 CPU 帧图、右边 GPU 帧图 | 点击帧图会暂停并显示该帧，「Frame #」可以微调 ([editor_profiler.cpp](https://github.com/godotengine/godot/blob/master/editor/debugger/editor_profiler.cpp)) | 树表，列为 Name、Time、Calls。Measure 可选 Frame Time、Average、Frame %、Physics Frame %；Time 可选 Inclusive 或 Self | Visual Profiler 树表列为 Name、CPU、GPU。数据来自 `RENDER_TIMESTAMP("Render Opaque Pass")` 这类**累计时间戳**，用相邻两个时间戳之差作为一段的耗时，每帧最多 `max_timestamp_query_elements` 个，默认 256 ([rendering_device.cpp](https://github.com/godotengine/godot/blob/master/servers/rendering/rendering_device.cpp)、[editor_visual_profiler.cpp](https://github.com/godotengine/godot/blob/master/editor/debugger/editor_visual_profiler.cpp)) |
| Bevy | 没有编辑器内面板 | — | Tracy（GPU span 显示在单独的「RenderQueue」行），或 `trace_chrome` 生成 JSON，用 Perfetto 打开 ([profiling.md](https://github.com/bevyengine/bevy/blob/main/docs/profiling.md)) | `RenderDiagnosticsPlugin` 记录每个 pass 的 CPU/GPU 时间，但 GPU 计时只在 Vulkan 和 DX12 上有，WebGPU 上只有 CPU ([diagnostic/mod.rs](https://github.com/bevyengine/bevy/blob/main/crates/bevy_render/src/diagnostic/mod.rs)) |

### 3.2 历史长度、开销与控制

- **历史长度**：
  - Unity 默认 300 帧，可以设成 300–2000 ([Preferences](https://docs.unity.com/en-us/engine/6000.0/manual/analysis/profiler/preferences-reference))。
  - Godot `debugger/profiler_frame_history_size` 默认 3600，范围 60–10000；`profiler_frame_max_functions` 默认 64 ([editor_settings.cpp](https://github.com/godotengine/godot/blob/master/editor/settings/editor_settings.cpp))。
  - Bevy `DEFAULT_MAX_HISTORY_LENGTH = 120` ([bevy_diagnostic](https://github.com/bevyengine/bevy/blob/main/crates/bevy_diagnostic/src/lib.rs))。
- **开销控制**：Godot 的 profiler 默认不运行（「profiling is performance-intensive」，[The profiler](https://docs.godotengine.org/en/stable/tutorials/scripting/debug/the_profiler.html)）。Unity 的 GPU module 默认关闭。Unreal 按 channel 开关（`-trace=cpu,frame,gpu`）。
- **控制项**：
  - Unity：Record、上一帧/下一帧、Current frame（跟随最新）、Clear、Clear on Play，Target 选择 Play Mode / Edit Mode / Player，Save/Load，Deep Profile。
  - Godot：Start/Stop、Clear、Autostart。
  - Unreal：`Trace.Start`、`Stop`、`Pause`、`Resume`、`File`。

### 3.3 导出

- Unity：`.data`，用 Load 打开；Profile Analyzer 做多帧聚合和两组数据对比。
- Unreal：`.utrace`，Counters 可导出成 `.tsv`。
- Godot：在 Monitors 页「Export measures as CSV」，每帧一行，Visual Profiler 的数据不在里面。
- **Chrome Trace Event Format**（[规范](https://docs.google.com/document/d/1CvAClvFfyA5R-PhYUmn5OOQtYMH4h6I0nSsKchNAySU)）：
  - 最简形式是事件数组，或 `{traceEvents, displayTimeUnit}`。
  - 每个事件的字段：`name`、`cat`、`ph`、`ts`（微秒）、`pid`、`tid`、`args`。`ph:"X"` 的事件再加 `dur`（微秒）。
  - `ph:"M"` 的 `thread_name`、`process_name` 用来给轨道命名。
  - 同一线程上不嵌套而又重叠的事件，Perfetto 会放到 overflow 轨道 ([Perfetto other formats](https://perfetto.dev/docs/getting-started/other-formats))。

### 3.4 推荐

- **布局**：
  - 上方是帧历史条，每帧一根柱，按 Schedule 堆叠 CPU 时间，GPU 帧时间画成一条线或旁边一根柱；带 16.7 ms 和 33.3 ms 参考线。
  - 下方三个标签页：
    - **时间线**：每个线程一条轨道（App Thread、Task Pool Worker 1..n，来自 `StepProfileSpan.thread`），外加一条 GPU 轨道。
    - **System 表**：Schedule / System、次数、总 ms、平均 ms、最大 ms，可以按选中的一帧看，也可以按一段帧范围看。
    - **GPU Pass 表**：Pass、Feature、View、GPU ms、draw 数（draw 数来自 Graph Snapshot）。
- **控制**：录制开关（默认关）、跟随最新帧、点帧后停止跟随、←/→ 逐帧、清空、目标 App（Edit 或 Play）、导出 Chrome Trace JSON。「暂停面板」只停止取数据，和 `app.pause` 无关；但要提供一个「同时暂停 App」的按钮，以便逐帧（`app.step`）对照。
- **历史长度**：引擎端环形缓冲 300 帧（Unity 的默认值，60 Hz 下约 5 秒），Editor 端最多保留 2000 帧（Unity 的上限）。
- **开销**：逐 System 的 span 已经在有 Host 时钟时默认采集（`App` 的 `options.profile`）。逐 Pass GPU 计时要**显式开启**，因为每个 Pass 要 2 个 query，而且只有关掉量化才有意义（见 `research/gpu-timing`：单个小 Pass 只有几十微秒，量化后读成 0 或 65.5 µs）。
- **导出**：CPU span 转成 `ph:"X"`，`pid` 用 appId，`tid` 用线程；GPU Pass 放在一条单独的「GPU」轨道上，按帧起点对齐。要标明 GPU 时钟和 CPU 时钟不同域，对齐只是近似。

### 3.5 引擎数据缺口（性能分析）

| 需要 | 现有 | 缺口与建议 |
|---|---|---|
| 逐帧 CPU 记录（帧号、各 Schedule 耗时、System span） | `perf.profile` 只返回**最后一个 Step** 的 `{spans, schedules}`，**不带帧号**。`perf.read` 的 `timings` 也是最后一个 Step 的 | **新增**带游标的读取方法，例如 `perf.frames { since?, detail? }`：返回 `{cursor, frames:[{frame, startMs, stepMs, schedules, spans?}]}`，引擎端保留最近 300 帧，模式与 `log.read`、`world.changes` 相同，所以可以用 `rpc.subscribe`。另一条路是直接订阅 `perf.profile`：订阅每个 Step 后都会读一次，结果相当于逐帧推送。但它没有帧号，订阅方慢了会丢帧，暂停取数据后也无法补读，所以不推荐 |
| 逐帧 GPU 帧时间 | `render.frame_stats` 只给 1 秒窗口的 `gpuFrameMs` 均值，加上 `gpuSamples` | **新增**按帧号的 GPU 记录。读回比提交晚 1–3 帧以上，而且槽位被占的帧不计时，所以 GPU 记录要作为单独一路数据、按帧号关联，不能并进 CPU 帧记录里等它到齐 |
| 逐 Pass GPU 时间 | 无。`FrameTiming` 只在首尾各写一个空 pass 的时间戳；Graph Snapshot 的 `SnapshotPass` 只有 `draws`、`dispatches`、`drawBuckets` | **新增**：给每个 raster/compute pass 的 descriptor 加 `timestampWrites`（copy pass 没有 descriptor，不计）。一个 querySet 最多 4096 个 query，即最多 2048 个 pass。用渲染侧开关显式开启（例如 `render.set_gpu_profiling {passes: true}`）。结果放进上面那一路 GPU 记录，**不要进 Graph Snapshot**（GLOSSARY 规定 Frame Stats 这类与机器相关的数据不进 Graph Snapshot） |
| 关闭时间戳量化 | Editor 只在 `ICICLE_EDITOR_UNSAFE_WEBGPU=1` 时加 `--enable-unsafe-webgpu` | Editor 主进程无条件追加 `--disable-dawn-features=timestamp_quantization`（`research/gpu-timing` 的建议 3），它不会把 unsafe feature 一起打开。只改 Editor，不涉及协议 |
| 帧间隔（墙钟） | `render.frame_stats.requestedFps` 是 1 秒均值 | 包含在 `perf.frames` 的 `startMs` 里，客户端用相邻两帧相减即可 |

---

## 4. 动画时间轴、VRM 表情与姿态调试

### 4.1 时间轴对比

| | 预览是不是独立模式 | 传输控件与快捷键 | 速度 | 循环 | 时间单位 | 关键帧显示 |
|---|---|---|---|---|---|---|
| Unity 6 Animation window | **是**。Preview 时时间轴染蓝，Inspector 中被动画驱动的字段也变蓝；改了没存成 key 的字段变粉，移动 playhead 后丢失。Record 时染红，改动自动加 key ([Animating](https://docs.unity.com/en-us/engine/6000.0/manual/animation-section/animation-mecanim/animation-clips/animation-editor-guide/animeditor-animating-agame-object)) | 跳到开头、上一关键帧、Play、下一关键帧、跳到结尾、playhead 输入框；`,` 和 `.` 逐帧，Alt+`,` 和 Alt+`.` 跳关键帧 ([Using](https://docs.unity.com/en-us/engine/6000.0/manual/animation-section/animation-mecanim/animation-clips/animation-editor-guide/animeditor-using-animation-editor)) | Clip Inspector 预览窗格有 Speed 滑条 ([Animation clip](https://docs.unity.com/en-us/engine/6000.0/manual/assets-and-media/asset-types/models/importing/class-animation-clip)) | Loop Time 是 Clip 本身的属性 | 「秒:帧」；预览状态栏同时显示秒、百分比和帧号 | Dopesheet 每个属性一行菱形，或 Curves |
| UE Animation Sequence | 编辑器本身就是预览 | 首帧、上一帧、倒放、Record、Play/Pause、下一帧、末帧、Loop ([4.27 文档](https://dev.epicgames.com/documentation/en-us/unreal-engine/animation-sequence-editor?application_version=4.27)) | 视口速度：0.1×、0.25×、0.5×、0.75×、1×、2×、5×、10×，以及 Custom ([EAnimationPlaybackSpeeds](https://dev.epicgames.com/documentation/unreal-engine/API/Editor/Persona/EAnimationPlaybackSpeeds__Type)) | Loop 按钮 | 同时显示百分比、秒和帧 | Notifies 轨道、Curves |
| Godot 4 AnimationPlayer | **不是**：预览直接改写场景，靠 RESET 轨道和 Reset On Save 兜底 ([Introduction](https://docs.godotengine.org/en/stable/tutorials/animation/introduction.html)) | D 播放，A 倒放，S 暂停，Shift+D 从头播放 ([plugin.cpp](https://github.com/godotengine/godot/blob/master/editor/animation/animation_player_editor_plugin.cpp)) | 未见 | `loop_mode` 有 None、Linear、Pingpong 三种 | 吸附可按 Seconds 或 FPS | 菱形；两个 key 值相同时之间画线 |
| Blender | 不是 | Space 播放；Shift+Ctrl+Space 倒放；←/→ 逐帧；↑/↓ 跳关键帧；Shift+←/→ 跳到首尾 ([Animation editors](https://docs.blender.org/manual/en/latest/animation/animation_editors.html)) | 只由场景帧率决定（未见单独的速度控件，未核实） | Loop 有 Infinite、Stop at End、Bounce 等 | Ctrl+T 在帧和时间码之间切换 | 菱形，选中为黄色；hold 段画灰条 |

### 4.2 VRM 表情与姿态调试对比

- **VRM 1.0 规范**（[expressions.md](https://github.com/vrm-c/vrm-specification/blob/master/specification/VRMC_vrm-1.0/expressions.md)）：
  - 18 个预设表情，权重范围 [0,1]。
  - `isBinary` 以 0.5 为阈值。
  - `overrideMouth`、`overrideBlink`、`overrideLookAt` 取 none、block 或 blend，blend 时的系数是 `1 − saturate(Σ 覆盖方权重)`。
  - 规范伪代码只写了五个情绪表情，three-vrm 对所有表情的 override 求和 ([VRMExpressionManager.ts](https://github.com/pixiv/three-vrm/blob/dev/packages/three-vrm-core/src/expressions/VRMExpressionManager.ts))。**icicle 的 `evaluateExpressions` 和 three-vrm 一样，对所有表情求和**，被覆盖到的二值表情整个压掉。
- **UniVRM**：
  - Expression EditorTool 在 Scene 视图叠加 0–1 滑条，**只在 Play mode 可用**；Edit mode 下显示「expression preview in play mode」([VRM10ExpressionEditorTool.cs](https://github.com/vrm-c/UniVRM/blob/master/Packages/VRM10/Editor/EditorTool/VRM10ExpressionEditorTool.cs))。
  - Edit mode 下的预览要在表情资产的 Inspector 里，设一个 Preview Prefab，再拖 Preview Weight 滑条，结果 Bake 进单独的预览场景 ([VRM10ExpressionEditor.cs](https://github.com/vrm-c/UniVRM/blob/master/Packages/VRM10/Editor/Components/Expression/VRM10ExpressionEditor.cs))。
  - LookAt 工具：Edit mode 下可以拖动眼位 handle；Play mode 下额外显示目标 handle、Yaw/Pitch 文字，以及 yaw（绿）、pitch（红）两个实心扇形 ([VRM10LookAtEditorTool.cs](https://github.com/vrm-c/UniVRM/blob/master/Packages/VRM10/Editor/EditorTool/VRM10LookAtEditorTool.cs))。
  - SpringBone 碰撞体只在**选中时**画：外向的为品红，Inside 类型为紫色 ([VRM10SpringBoneCollider.cs](https://github.com/vrm-c/UniVRM/blob/master/Packages/VRM10/Runtime/Components/SpringBone/VRM10SpringBoneCollider.cs))。
- **three-vrm**：给 loader 传 `helperRoot` 就会创建 `VRMLookAtHelper`、`VRMSpringBoneJointHelper`、`VRMSpringBoneColliderHelper` ([debug.html](https://github.com/pixiv/three-vrm/blob/dev/packages/three-vrm/examples/debug.html))。
- **VRM Add-on for Blender**：
  - 每个表情有一个 Preview 值（0–1）。它不走 update 回调，而是在 setter 里直接写 shape key、MToon 颜色和 UV ([property_group.py](https://github.com/saturday06/VRM-Addon-for-Blender/blob/main/src/io_scene_vrm/editor/vrm1/property_group.py))。
  - LookAt 有 Enable Preview 和 Preview Target，开启后视线写进 look 系列表情的 Preview 值。
  - 导出 VRMA 时，表情的 Preview 值也会写进去 ([export docs](https://github.com/saturday06/VRM-Addon-for-Blender/blob/main/docs/en-us/ui/export_scene.vrma/index.md))。
  - SpringBone 在每次帧变化时推进，按事件次数推进，不按时间差，所以不确定 ([handler.py](https://github.com/saturday06/VRM-Addon-for-Blender/blob/main/src/io_scene_vrm/editor/spring_bone1/handler.py))。
- **VRMA**（[VRMC_vrm_animation](https://github.com/vrm-c/vrm-specification/blob/master/specification/VRMC_vrm_animation-1.0/README.md)）：
  - 是独立的 glTF 文件。人形骨骼只有旋转，Hips 另有平移。
  - 表情轨道按 preset 或 custom 名字对应一个 node，权重存在该 node translation 的 X 分量里；look 系列表情不能做成轨道，由 lookAt 负责。
  - glTF 没有帧率，规范建议按 30 FPS、线性插值制作。

### 4.3 icicle 现状

- Inspector 的 Pose Preview 区（`pose-preview.ts`）有 Clip 下拉和时间滑条，调用 `animation.preview`，订阅 `animation.preview_state`。没有播放、速度、循环、关键帧显示。
- `animation.preview` 只在 Edit Mode 可用，只写派生子树中 Animation Target 的 **Transform 和 MorphWeights**，不产生 Undo，可以恢复（ADR-0033）。
- `icicle.vrm.expressions`、Look At、Spring Bone 的 System 都是 `edit: "skip"`。所以在 Edit Mode 下，即使写了 `icicle.vrm.Expressions.weights`，Morph Target 也不会变。材质颜色绑定是在渲染侧提取时读 `Expressions` 求值的（`vrm-materials.ts`），这部分在 Edit Mode 下会生效。结果就是 Edit Mode 下表情只改颜色、不改形状。
- `icicle.vrm.Model` 和 `Expressions` 挂在用户的 Entity 上，不在派生子树里。在 Edit Mode 下直接写它，会进入 Scene、World Hash 和 Undo。
- `asset.info` 对 Animation Clip 的 describe 给出 `duration`，以及每个 Channel 的 `target`、`path`、`interpolation`、`keys`（**个数**）、`targetPath`，没有关键帧时间。对 VRM 的 describe 给出表情名、humanoid 和 lookAt。
- 仓库里没有 VRMA 导入器。
- Spring Bone 的碰撞体和关节是普通 Component（`icicle.vrm.SpringCollider`、`SpringJoint`，派生的 `SpringColliderWorld` 是世界坐标）。Look At 的 yaw/pitch 没有暴露出来。

### 4.4 推荐

- **时间轴面板**放在底部，不再塞在 Inspector 里：
  - 头部：Clip 选择、传输控件（回到开头、上一关键帧、播放/暂停、下一关键帧、到结尾）、循环开关、速度（0.25×、0.5×、1×、2×，参照 UE 的档位挑常用几档）、时间读数（秒，加上按 30 FPS 换算的帧号，可以切换；30 FPS 取自 VRMA 的建议）。
  - 主体：时间标尺加 dopesheet，每个 Animation Target 一行（按 `targetPath` 分组，可以折叠），关键帧画成菱形，顶部有一行汇总。
  - 快捷键（作用域限定在时间轴面板）：Space 播放/暂停，`,` 和 `.` 逐帧，Shift+`,` 和 Shift+`.` 跳关键帧（参照 Unity 和 Blender）。
- **Edit Mode 下播放由客户端驱动**：按 rAF 推进时间，乘以速度，连续调用 `animation.preview`，同一时刻只保留一个请求在途（现在的 `sliderTime` 逻辑已经这样做）。这样不需要新的引擎时钟，也不违背 ADR-0033「不用 Play App、不用 Animation Player」的决定。
- **Preview 是独立的状态，要有明显的提示**（Unity 的做法）：时间轴预览开着时，Inspector 给被预览写入的字段加一个标记，离开选择时清除（已有）。不做 Record：icicle 目前没有编辑 Clip 的需求。
- **Play Mode 下**：时间轴改成只读跟随，显示所选实体 `AnimationPlayer` 各槽的 Clip、time、weight（`world.get_components` 就能读）。
- **VRM 表情面板**放在 Inspector 的 VRM 区，或者作为时间轴旁的一个标签页：
  - 每个表情一个 0–1 滑条，标出 isBinary 和 override。滑条旁边显示**求值后**的有效权重，让「被 blink override 压掉」这类情况看得见。
  - Edit Mode 下作为临时预览，和姿态预览同属一个预览、同样不产生 Undo。
  - Play Mode 下直接写 `icicle.vrm.Expressions`。要说明清楚：动画 Clip 或 Look At 会在下一步覆盖它。
- **姿态调试**：
  - 叠加层（Debug Draw 的一层，只在选中 VRM 根时画，参照 UniVRM 的「选中才画」）：Spring 碰撞体（球、胶囊用 arc 和 polyline 拼）、关节尾端，以及 Look At 的方向和 yaw/pitch 扇形。
  - Edit Mode 下不跑 Spring Bone，保持 ADR-0033 的决定。Blender 插件的做法是每次搓帧都推进一次模拟，不确定，不学。

### 4.5 引擎数据缺口（动画与 VRM）

| 需要 | 现有 | 缺口与建议 |
|---|---|---|
| 关键帧时间（画菱形） | `asset.info` 只给每个 Channel 的 `keys` 个数 | **新增**：在 Animation Clip 的 describe 里加每个 Channel 的 `times`；或者新增 `animation.clip_keys {clip}`，按 Target 合并后返回时间列表，避免 `asset.info` 结果过大 |
| Edit Mode 下的表情预览 | `animation.preview` 只写 Transform 和 MorphWeights；`icicle.vrm.expressions` 在 Edit Mode 跳过；`Expressions` 挂在会进 Scene 的 Entity 上 | **新增**：一个归 VRM Plugin 的 Edit Mode 写方法，例如 `vrm.preview_expressions {entity, weights}`。它和姿态预览共用 ADR-0033 的「记原值、可恢复、不进 Undo」机制，在预览期间对预览目标做一次表情求值，写入派生子树的 MorphWeights。另外让 `animation.preview` 也采样驱动 `icicle.vrm.Expressions.weights` 的 Channel，这样以后 VRMA 的表情轨道能预览。需要修订 ADR-0033 |
| 求值后的表情权重 | `evaluateExpressions` 已经实现 override 和 isBinary，但没有暴露 | **新增**只读方法，例如 `vrm.expression_state {entity}`，返回每个表情的输入权重、有效权重，以及 isBinary、override 设置。可以订阅，Edit 和 Play 都能用 |
| Look At 的 yaw/pitch | 只有 `icicle.vrm.LookAt` 的 mode、target、point | 放进上面的 `vrm.expression_state`（或单独一个 `vrm.look_at_state`），给出当前 yaw/pitch 和眼睛的世界坐标 |
| Spring 碰撞体和关节的绘制 | `world.query` 能读 `SpringColliderWorld`（世界坐标，但在 Edit Mode 下不更新）和 `SpringJoint.tail`（在 chain 的 center 空间里） | 不缺：Play Mode 下客户端读出来，用 Debug Draw 画。Edit Mode 下碰撞体位置要从 `SpringCollider` 和 GlobalTransform 自己算 |
| Play Mode 下动画的当前时间 | `icicle.AnimationPlayer` 的 4 个槽（clip、time、speed、weight、mode） | 不缺 |
| VRMA 表情、Look At 轨道 | 没有 VRMA 导入器 | 归资产管线票（#417、#422）；时间轴这边只需要按 Channel 的 path 显示 |

---

## 5. 协议缺口汇总（按拥有数据的 Plugin）

| Plugin | 新增或修改 | 服务的面板 | 优先级 |
|---|---|---|---|
| `icicle.render` | `icicle.grid` Render Feature，加 `render.set_grid` | 视口 | P0 |
| `icicle.render` 和 Driver | 暂停时只重画、不 Step（渲染侧状态有变化就重画；或者显式的 `render.redraw`） | 暂停点选、Play 中的 Scene 视图 | P0 |
| `icicle.core`（perf） | `perf.frames {since}`：环形缓冲（300 帧）、带帧号、可订阅 | 性能分析 | P0 |
| `icicle.render`（Frame Stats） | 按帧号的 GPU 帧时间；逐 Pass GPU 时间，需显式开启 | 性能分析 | P0（整帧）/ P1（逐 Pass） |
| Editor 主进程 | 加 `--disable-dawn-features=timestamp_quantization` | 性能分析（逐 Pass） | P1 |
| `icicle.animation` | 关键帧时间（describe 里的 `times` 或 `animation.clip_keys`）；预览时采样 Expressions Channel | 时间轴 | P0 / P1 |
| `icicle.vrm` | `vrm.preview_expressions`（Edit Mode 临时预览）、`vrm.expression_state`（有效权重、Look At yaw/pitch） | VRM 表情面板 | P0 |
| Driver | `app.set_pause_on {level}`（Error Pause） | Console | P1 |
| `icicle.render`（Debug Draw） | 三角形或实心形状 | Gizmo 实心手柄 | P2 |

不需要新协议、Editor 自己就能做的：Gizmo 的旋转和缩放、吸附、Game 视图的分辨率预设和缩放、Console 的级别、来源、搜索、折叠过滤、Play 中点选（有了暂停重画之后）、Play 中的相机覆盖、Spring 和 Look At 叠加层的绘制（有了 state 方法之后）。

## 6. 未核实与缺口

- UE 的吸附默认值、gizmo 屏幕尺寸算法、轴颜色：引擎源码需要登录，偏好页抓不全。
- UE 的 Eject 快捷键：UE5 文档写 F10，4.27 写 F8。
- Unity 在 Play 中从 Scene 视图选中对象：没有找到文档原文，是众所周知的行为。
- Unity 网格是否无限、是否淡出：原生代码，看不到。
- UE Output Log 的分类过滤与折叠：API 页靠 JS 渲染，只核对了搜索摘要。
- Unreal Insights 点帧后限定 Timing 视图、GPU Visualizer 的树形布局：正文没有抓到。
- Blender 和 Godot 时间轴的播放速度控件：手册里没有找到，可能确实没有。
- 本文对 icicle「暂停时画布不更新」的判断来自读代码（`driver.ts` 的 `loop` 在 `paused` 时返回，渲染在 Step 内），没有写测试验证。

## 来源

**Unity**：[Tools.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.0/Editor/Mono/Tools/Tools.cs) · [PositionHandle.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Handles/PositionHandle.cs) · [RotationHandle.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Handles/RotationHandle.cs) · [ScaleHandle.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Handles/ScaleHandle.cs) · [HandleUtility.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Handles/HandleUtility.cs) · [Handles.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Handles/Handles.cs) · [SnapSettings.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.0/Editor/Mono/Grids/SnapSettings.cs) · [EditorSnap.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/Grids/EditorSnap.cs) · [GridShortcuts.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.0/Editor/Mono/Grids/GridShortcuts.cs) · [SceneViewGrid.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/6000.0/Editor/Mono/SceneView/SceneViewGrid.cs) · [GameViewSizes.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/GameView/GameViewSizes.cs) · [ConsoleWindow.cs](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Editor/Mono/ConsoleWindow.cs) · 手册：[Positioning GameObjects](https://docs.unity.com/en-us/engine/6000.0/manual/working-with-scenes/scenes-manage-gameobjects/positioning-game-objects)、[Snap increments](https://docs.unity.com/en-us/engine/6000.0/manual/working-with-scenes/scenes-manage-gameobjects/grid-snapping/snap-increments)、[Customize grid](https://docs.unity.com/en-us/engine/6000.0/manual/working-with-scenes/scenes-manage-gameobjects/grid-snapping/customize-grid)、[Game view](https://docs.unity.com/en-us/engine/6000.0/manual/unity-editor/editor-windows-views-reference/game-view)、[Toolbar](https://docs.unity.com/en-us/engine/6000.6/manual/unity-editor/editor-navigating-managing/toolbar-lp/toolbar-reference)、[Console](https://docs.unity.com/en-us/engine/6000.0/manual/unity-editor/editor-windows-views-reference/console-window/console)、[Profiler window](https://docs.unity.com/en-us/engine/6000.0/manual/analysis/profiler/window)、[Navigating](https://docs.unity.com/en-us/engine/6000.0/manual/analysis/profiler/window-navigating)、[Profiler preferences](https://docs.unity.com/en-us/engine/6000.0/manual/analysis/profiler/preferences-reference)、[CPU module](https://docs.unity.com/en-us/engine/6000.0/manual/analysis/profiler/visualizing-data/cpu/cpu)、[GPU module](https://docs.unity.com/en-us/engine/6000.0/manual/analysis/graphics-performance-profiling/profile-rendering/profiler-gpu)、[Animation window](https://docs.unity.com/en-us/engine/6000.0/manual/animation-section/animation-mecanim/animation-clips/animation-editor-guide/animeditor-using-animation-editor)、[Animating a GameObject](https://docs.unity.com/en-us/engine/6000.0/manual/animation-section/animation-mecanim/animation-clips/animation-editor-guide/animeditor-animating-agame-object)、[Animation clip](https://docs.unity.com/en-us/engine/6000.0/manual/assets-and-media/asset-types/models/importing/class-animation-clip)、[Profile Analyzer](https://docs.unity3d.com/Packages/com.unity.performance.profile-analyzer@1.2/manual/index.html)

**Unreal Engine**：[Viewport toolbar](https://dev.epicgames.com/documentation/en-us/unreal-engine/viewport-toolbar) · [Transforming actors](https://dev.epicgames.com/documentation/en-us/unreal-engine/transforming-actors-in-unreal-engine) · [Actor snapping](https://dev.epicgames.com/documentation/en-us/unreal-engine/actor-snapping-in-unreal-engine) · [Editor preferences](https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-editor-preferences) · [Playing and simulating](https://dev.epicgames.com/documentation/unreal-engine/playing-and-simulating-in-unreal-engine?lang=en-US) · [In-editor testing](https://dev.epicgames.com/documentation/unreal-engine/ineditor-testing-play-and-simulate-in-unreal-engine?lang=en-US) · [PIE settings](https://dev.epicgames.com/documentation/unreal-engine/play-in-editor-settings-in-unreal-engine?lang=en-US) · [UOutputLogSettings](https://dev.epicgames.com/documentation/unreal-engine/API/Developer/OutputLog/UOutputLogSettings?lang=en-US) · [Insights reference](https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-insights-reference-in-unreal-engine-5) · [Frames panel](https://dev.epicgames.com/documentation/en-us/unreal-engine/using-the-frames-panel-in-unreal-insights-for-unreal-engine) · [Timers and Counters](https://dev.epicgames.com/documentation/en-us/unreal-engine/using-the-timers-and-counters-tabs-in-unreal-insights-for-unreal-engine) · [Stat commands](https://dev.epicgames.com/documentation/en-us/unreal-engine/stat-commands-in-unreal-engine) · [Animation Sequence editor (4.27)](https://dev.epicgames.com/documentation/en-us/unreal-engine/animation-sequence-editor?application_version=4.27) · [EAnimationPlaybackSpeeds](https://dev.epicgames.com/documentation/unreal-engine/API/Editor/Persona/EAnimationPlaybackSpeeds__Type) · [Animation notifies](https://dev.epicgames.com/documentation/en-us/unreal-engine/animation-notifies-in-unreal-engine)

**Godot**：[4.4](https://github.com/godotengine/godot/blob/4.4/editor/plugins/node_3d_editor_plugin.cpp)、[4.6](https://github.com/godotengine/godot/blob/4.6/editor/scene/3d/node_3d_editor_plugin.cpp)、[4.7](https://github.com/godotengine/godot/blob/4.7/editor/scene/3d/node_3d_editor_plugin.cpp) 与 [master](https://github.com/godotengine/godot/blob/master/editor/scene/3d/node_3d_editor_plugin.cpp) 的 node_3d_editor_plugin.cpp · [node_3d_editor_viewport.cpp](https://github.com/godotengine/godot/blob/master/editor/scene/3d/node_3d_editor_viewport.cpp) · [node_3d_editor_constants.h](https://github.com/godotengine/godot/blob/master/editor/scene/3d/node_3d_editor_constants.h) · [editor_settings.cpp](https://github.com/godotengine/godot/blob/master/editor/settings/editor_settings.cpp) · [theme_classic.cpp](https://github.com/godotengine/godot/blob/master/editor/themes/theme_classic.cpp) · [editor_log.cpp](https://github.com/godotengine/godot/blob/4.5-stable/editor/editor_log.cpp) · [editor_profiler.cpp](https://github.com/godotengine/godot/blob/master/editor/debugger/editor_profiler.cpp) · [editor_visual_profiler.cpp](https://github.com/godotengine/godot/blob/master/editor/debugger/editor_visual_profiler.cpp) · [rendering_device.cpp](https://github.com/godotengine/godot/blob/master/servers/rendering/rendering_device.cpp) · [animation_player_editor_plugin.cpp](https://github.com/godotengine/godot/blob/master/editor/animation/animation_player_editor_plugin.cpp) · 手册：[Game embedding](https://docs.godotengine.org/en/stable/tutorials/editor/game_embedding.html)、[Output panel](https://docs.godotengine.org/en/stable/tutorials/scripting/debug/output_panel.html)、[The profiler](https://docs.godotengine.org/en/stable/tutorials/scripting/debug/the_profiler.html)、[Animation introduction](https://docs.godotengine.org/en/stable/tutorials/animation/introduction.html)、[Animation class](https://docs.godotengine.org/en/stable/classes/class_animation.html) · [4.4](https://godotengine.org/releases/4.4/)、[4.5](https://godotengine.org/releases/4.5/)、[4.6](https://godotengine.org/releases/4.6/) 发布说明

**Blender**：手册 [Axis locking](https://docs.blender.org/manual/en/4.5/scene_layout/object/editing/transform/control/axis_locking.html)、[Gizmos](https://docs.blender.org/manual/en/4.5/editors/3dview/display/gizmo.html)、[Orientation](https://docs.blender.org/manual/en/4.5/editors/3dview/controls/orientation.html)、[Pivot point](https://docs.blender.org/manual/en/4.5/editors/3dview/controls/pivot_point/index.html)、[Snapping](https://docs.blender.org/manual/en/4.5/editors/3dview/controls/snapping.html)、[Precision](https://docs.blender.org/manual/en/4.5/scene_layout/object/editing/transform/control/precision.html)、[Numeric input](https://docs.blender.org/manual/en/4.5/scene_layout/object/editing/transform/control/numeric_input.html)、[Overlays](https://docs.blender.org/manual/en/4.5/editors/3dview/display/overlays.html)、[Animation editors](https://docs.blender.org/manual/en/latest/animation/animation_editors.html)、[Timeline](https://docs.blender.org/manual/en/latest/editors/timeline.html)、[Dope Sheet](https://docs.blender.org/manual/en/latest/editors/dope_sheet/introduction.html) · 源码 v4.5.0：[userdef_default.c](https://github.com/blender/blender/blob/v4.5.0/release/datafiles/userdef/userdef_default.c)、[DNA_scene_defaults.h](https://github.com/blender/blender/blob/v4.5.0/source/blender/makesdna/DNA_scene_defaults.h)、[DNA_view3d_defaults.h](https://github.com/blender/blender/blob/v4.5.0/source/blender/makesdna/DNA_view3d_defaults.h)、[overlay_grid_frag.glsl](https://github.com/blender/blender/blob/v4.5.0/source/blender/draw/engines/overlay/shaders/overlay_grid_frag.glsl)

**VRM**：[VRM 1.0 expressions](https://github.com/vrm-c/vrm-specification/blob/master/specification/VRMC_vrm-1.0/expressions.md) · [lookAt](https://github.com/vrm-c/vrm-specification/blob/master/specification/VRMC_vrm-1.0/lookAt.md) · [VRMC_vrm_animation](https://github.com/vrm-c/vrm-specification/blob/master/specification/VRMC_vrm_animation-1.0/README.md) · UniVRM：[VRM10ExpressionEditorTool.cs](https://github.com/vrm-c/UniVRM/blob/master/Packages/VRM10/Editor/EditorTool/VRM10ExpressionEditorTool.cs)、[VRM10ExpressionEditor.cs](https://github.com/vrm-c/UniVRM/blob/master/Packages/VRM10/Editor/Components/Expression/VRM10ExpressionEditor.cs)、[VRM10LookAtEditorTool.cs](https://github.com/vrm-c/UniVRM/blob/master/Packages/VRM10/Editor/EditorTool/VRM10LookAtEditorTool.cs)、[VRM10SpringBoneCollider.cs](https://github.com/vrm-c/UniVRM/blob/master/Packages/VRM10/Runtime/Components/SpringBone/VRM10SpringBoneCollider.cs)、[API 更新说明](https://vrm.dev/en/api/api_update/) · three-vrm：[VRMExpressionManager.ts](https://github.com/pixiv/three-vrm/blob/dev/packages/three-vrm-core/src/expressions/VRMExpressionManager.ts)、[VRMExpression.ts](https://github.com/pixiv/three-vrm/blob/dev/packages/three-vrm-core/src/expressions/VRMExpression.ts)、[debug.html](https://github.com/pixiv/three-vrm/blob/dev/packages/three-vrm/examples/debug.html)、[VRMSpringBoneLoaderPlugin.ts](https://github.com/pixiv/three-vrm/blob/dev/packages/three-vrm-springbone/src/VRMSpringBoneLoaderPlugin.ts) · VRM Add-on for Blender：[property_group.py](https://github.com/saturday06/VRM-Addon-for-Blender/blob/main/src/io_scene_vrm/editor/vrm1/property_group.py)、[handler.py](https://github.com/saturday06/VRM-Addon-for-Blender/blob/main/src/io_scene_vrm/editor/spring_bone1/handler.py)、[VRMA 导出说明](https://github.com/saturday06/VRM-Addon-for-Blender/blob/main/docs/en-us/ui/export_scene.vrma/index.md)

**其他**：Ben Golus [Pristine Grid gist](https://gist.github.com/bgolus/d49651f52b1dcf82f70421ba922ed064)、[无限网格 gist](https://gist.github.com/bgolus/455a3666188f12cf13189839480e7120) · Bevy [profiling.md](https://github.com/bevyengine/bevy/blob/main/docs/profiling.md)、[bevy_diagnostic](https://github.com/bevyengine/bevy/blob/main/crates/bevy_diagnostic/src/lib.rs)、[render diagnostic](https://github.com/bevyengine/bevy/blob/main/crates/bevy_render/src/diagnostic/mod.rs) · [Chrome Trace Event Format](https://docs.google.com/document/d/1CvAClvFfyA5R-PhYUmn5OOQtYMH4h6I0nSsKchNAySU) · [Perfetto: other formats](https://perfetto.dev/docs/getting-started/other-formats) · [Chrome DevTools Console reference](https://developer.chrome.com/docs/devtools/console/reference) · [VS Code debug.contribution.ts](https://github.com/microsoft/vscode/blob/main/src/vs/workbench/contrib/debug/browser/debug.contribution.ts)

**本仓库**（读于 origin/main `09437e0`）：`packages/core/src/{perf,log,driver,animation,vrm,spring-bone,protocol-client,subscription}.ts` · `packages/render/src/extract/{render-plugin,debug-draw,vrm-materials}.ts` · `packages/gpu/src/{frame-stats,render-graph}.ts` · `packages/editor/src/{gizmo,console-log,app-sessions,pose-preview,viewport-stats,editor-commands,editor}.ts(x)` · `packages/editor-electron/src/electron-main.ts` · ADR-0027、0033、0038、0039
