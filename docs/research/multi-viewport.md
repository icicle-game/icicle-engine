# 一个 App 渲染到多个视口

调研日期：2026-11-23。WebGPU 规范取 gpuweb `main`（提交 `ca61f22`）的 `spec/index.bs`，HTML 取 WHATWG 当天的 Living Standard；Bevy 取 `v0.20.1`，Godot 取 `4.7.2-stable` 的源码；Unity 取 6000.6 手册与 API 文档、`UnityCsReference` 的 `master`；Unreal 取 5.9 文档。浏览器行为另有实测（见“实验”），实验代码在 [`multi-viewport-experiment/`](multi-viewport-experiment/)。

## 结论

- **WebGPU 层面没有障碍。** 规范里 `configure()` 只要一个 `GPUDevice`，不限制同一设备配置几个 context；呈现发生在 Worker 事件循环的 “update the rendering” 步骤，同一个 Worker 的所有 OffscreenCanvas 在同一步里推给各自的占位 canvas。实测（Chromium 159，Intel 真 GPU 与 SwiftShader）：一个 App Worker、一个设备、2 或 4 块转移来的 canvas，每帧一个 command encoder、一次 `submit` 画全部，60 帧/秒不掉；140 张截图里 139 张所有 canvas 显示同一帧号（唯一一张差一帧，出现在启动后的第一张）；某块 canvas 一帧不调 `getCurrentTexture()` 就保持上一帧画面，不会变黑；Worker 里改 `width/height`，占位 canvas 的布局尺寸跟着变。
- **主流引擎的共同做法**：每个视口是“一个相机 × 一个目标”的独立 View；场景数据（World / Scene）只有一份，**每帧的 World→渲染数据提取共享**；**可见性剔除、视锥相关的光照 cluster、方向光阴影级联按 View 重做**；与相机无关的点光 / 聚光阴影图在各 View 间共享（Bevy 源码明写）。编辑器的多视口都是同一进程、同一设备里的多个渲染目标，没有谁为每个视口复制一份场景。
- **编辑器交互**：Godot 和 Unreal 是固定的 1～4 分屏（视口数量上限 4），Unity 是“任意多个 Scene 窗口自由停靠”。每个视口各有：自己的编辑器相机、透视 / 正交切换、顶 / 前 / 侧预设视角、着色模式（Lit / Unlit / Wireframe 等）和叠加层开关。视口专属快捷键（数字小键盘切视角、F 聚焦）作用于**有焦点 / 接收输入的那个视口**，撤销、保存这类是全局的。看不见或没被要求刷新的视口不渲染（Godot 隐藏视口停 process，Unreal 关掉 Realtime 的视口只在相机移动时更新，Unity 只为“可见的” Scene 视图调用渲染，Bevy 跳过没有相机指向的窗口）。
- **对本引擎的推荐**：把“window”从一个变成**按 id 区分的多个 Window 目标**，每个 Window 由一块转移进**同一个 App Worker**的 OffscreenCanvas 支撑，共用一个 GPU Session、一次 Extract、一张 Render Graph、一次 `submit`；`render.set_window_size`、`render.set_view_override`、`render.view_info`、`render.screenshot`、`render.pick` 都加可选的 `window` 参数，缺省是现在的主窗口，现有客户端和 agent 不受影响；View Override 从“一个”变成“每个 Window 一个”；Debug Draw 图层加按 Window 过滤（每个视口的 gizmo 只画在自己那块）。Editor 第一步在现有的**单个视口 Panel 里**做 1 / 2 / 4 分屏（Godot / Unreal 式），不必先改“Panel 单实例”；以后要把视口拆成多个可独立停靠的 Panel 或弹出窗口，渲染侧不用再改。只在 Edit Mode 的 App 上开多视口，Play Mode 仍是 Game 自己的 Camera 画一个窗口。具体改动见“本引擎要改什么”。

## WebGPU：一个设备、多个 canvas

### 规范事实

- **一个设备可以配置任意多个 context。** `GPUCanvasConfiguration` 只要求 `device` 和 `format`，`configure()` 的步骤只校验纹理描述符，然后“Replace the drawing buffer”，没有任何“一个设备只能绑一个 canvas”的约束（[WebGPU §21.4 GPUCanvasConfiguration](https://gpuweb.github.io/gpuweb/#canvas-configuration)、[`configure()`](https://gpuweb.github.io/gpuweb/#dom-gpucanvascontext-configure)）。每个 context 有自己的 drawing buffer，`getCurrentTexture()` 返回的纹理“underlying storage pointing to this.[[drawingBuffer]]”，所以开销是**每块 canvas 一份（或实现决定的若干份）与其尺寸相同的缓冲**，外加呈现时的合成。
- **呈现时机。** “updating the rendering of a WebGPU canvas” 发生在事件循环的 “update the rendering or user interface of that Document” 或 “**update the rendering of that dedicated worker**” 子步骤：先 “Expire the current texture”，再把 drawing buffer 记为 `[[lastPresentedImage]]`（[WebGPU §21.3 HTML Specification Hooks](https://gpuweb.github.io/gpuweb/#canvas-hooks)）。HTML 规范对应写着：“The bitmap of the OffscreenCanvas object is pushed to the placeholder canvas element as part of the OffscreenCanvas's relevant agent's event loop's update the rendering steps”（[HTML §4.12.5.3 OffscreenCanvas](https://html.spec.whatwg.org/multipage/canvas.html#the-offscreencanvas-interface)）。而 dedicated worker 的事件循环在一次渲染机会里先 “Run the animation frame callbacks”，再 “Update the rendering of that dedicated worker”（[HTML §8.1.7.3 Processing model](https://html.spec.whatwg.org/multipage/webappapis.html#event-loop-processing-model)）。所以：**同一个 Worker 的一次 `requestAnimationFrame` 回调里画的所有 canvas，在同一个 update-the-rendering 步骤里一起推出去**。规范没有承诺多块 canvas 在页面合成时原子地同时上屏，这一点只能实测（见下）。
- **`getCurrentTexture()` 要在渲染它的同一个任务里调**，否则可能被可选的 expiry 任务提前销毁（规范的 note）。同一帧内重复调用返回同一个纹理。
- **不调用就不出新帧。** drawing buffer “outlives the [[currentTexture]] and contains the previously-rendered contents even after the canvas has been presented. It is only cleared in Replace the drawing buffer”。所以一个视口这一帧不画（不调 `getCurrentTexture()`），占位 canvas 就继续显示上一帧；而一旦调用，拿到的是**新的、视为透明黑的** drawing buffer，必须把整个目标重画一遍——这意味着“一块 canvas 里的四个分格只重画其中一格”做不到，跳过只能以整块 canvas 为单位。
- **尺寸变化。** 设 canvas 的 `width` 或 `height`（哪怕值不变）就运行 “update the canvas size”：Replace the drawing buffer（内容丢失），按新尺寸重算纹理描述符；超过 `maxTextureDimension2D` 时在下一次 `getCurrentTexture()` 报验证错误（[WebGPU §21.4.1 Canvas Context sizing](https://gpuweb.github.io/gpuweb/#context-sizing)）。OffscreenCanvas 有占位元素时，占位元素的 natural size “will only be updated during the OffscreenCanvas's relevant agent's event loop's update the rendering steps”（HTML §4.12.5.3）。占位元素自己不能再改 natural size，也不能再有 rendering context，`transferControlToOffscreen()` 对同一元素只能调一次（HTML [`transferControlToOffscreen()`](https://html.spec.whatwg.org/multipage/canvas.html#dom-canvas-transfercontroltooffscreen)）。
- **只有 dedicated worker 能这样呈现。** Service / Shared Worker 没有 update-the-rendering 步骤，转移来的 OffscreenCanvas 也不能发给它们（WebGPU §21.3 的 note）。本引擎的 App Worker 是 dedicated worker，`drive(app, requestAnimationFrame, …)` 用的就是 Worker 自己的 rAF（`packages/host-browser/src/app-worker.ts`）。

### 实验

`multi-viewport-experiment/`：页面（COOP/COEP，`crossOriginIsolated === true`）建 N 块 160×90 的 canvas，全部 `transferControlToOffscreen()` 后一次 `postMessage` 给同一个 module Worker；Worker 用一个 adapter、一个 device 以 `rgba8unorm`（与引擎相同）配置全部 context，每个 rAF 把第 i 块清成 `(frame % 256, 40·i, 0)`——红色通道就是帧号。主线程对整页截一张图，读出各块中心像素比较红色值。Playwright 1.65.1 自带的 Chromium 159.0.8154.6（无头 shell），参数与仓库的 browser 测试相同。

| 场景 | Intel Xe（Vulkan） | SwiftShader |
| --- | --- | --- |
| N=1，一次 submit | 60.5 帧/秒，录制 + 提交 0.106 ms/帧 | — |
| N=2，一次 submit | 60.0 帧/秒，0.112 ms/帧；10/10 和 60/60 张截图两块同帧 | — |
| N=4，所有 canvas 一个 encoder、一次 submit | 60.0 帧/秒，0.105 ms/帧；9/10（首张 `35/35/34/34`）和 60/60 张截图四块同帧 | 60.0 帧/秒，0.151 ms/帧；10/10 同帧 |
| N=4，每块 canvas 各一个 encoder，一起 submit | 60.0 帧/秒，0.110 ms/帧；10/10 同帧 | — |
| 第 1 块停止调用 `getCurrentTexture()` 500 ms | 第 0 块 +30 帧，第 1 块 +0 帧；第 1 块像素停在最后一帧 `125,40,0`，不变黑 | 同左 |
| Worker 里把第 1 块设为 320×120 | 占位 canvas 布局尺寸 160×90 → 320×120，画面继续刷新 | 同左 |

读法：

- 多一块 canvas 的 CPU 开销在测量噪声以内（清屏负载下 0.1 ms/帧量级）；真正的开销是每个视口各自的 GPU 工作（剔除、各 Pass）和各自尺寸的渲染目标，与“是不是同一块 canvas”无关。
- 同一个 Worker 同一帧画的 canvas 在绝大多数截图里同帧上屏；唯一的例外出现在启动后第一张，差一帧。规范不保证跨 canvas 原子合成，引擎不应依赖它（视口之间没有需要逐帧对齐的内容，这对编辑器无所谓）。
- 一个视口可以单独“不出帧”而保留旧画面，这是给隐藏视口、非实时视口省 GPU 的基础。
- 没有测：有窗口（非无头）环境下被遮挡窗口的 rAF 节流；Firefox / Safari。上一次 Dock 调研已经实测过：canvas 交给 Worker 后在同文档内移动、离开文档再插回、移进同源弹窗都不会断开，唯一不行的是重新 transfer。

## 主流引擎

### Bevy 0.20

- **目标**：相机组件 `RenderTarget` 枚举是 `Window(WindowRef) | Image | TextureView | None`，默认主窗口；多窗口就是生成第二个 `Window` 实体，再让一个相机 `RenderTarget::Window(WindowRef::Entity(second_window))`（[`camera.rs` L893](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_camera/src/camera.rs#L893)、[`examples/window/multiple_windows.rs`](https://github.com/bevyengine/bevy/blob/v0.20.1/examples/window/multiple_windows.rs)）。同一窗口内分屏用相机的 `Viewport { physical_position, physical_size, … }`，窗口尺寸变化时由用户系统重算（[`examples/3d/split_screen.rs`](https://github.com/bevyengine/bevy/blob/v0.20.1/examples/3d/split_screen.rs)）。
- **每窗口一个 surface**：渲染世界里每个窗口实体有 `ExtractedWindow` 和 `SurfaceData`（wgpu surface + 配置）；`prepare_windows` 逐个窗口取 swapchain 纹理，尺寸或 present mode 变了才重新 configure；**没有相机以它为目标的窗口直接跳过**，不取纹理（[`view/window/mod.rs` L258–L285](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_render/src/view/window/mod.rs#L258-L285)）。所有窗口共用一个 `RenderDevice`。
- **共享与按 View 重做**：主世界到渲染世界的 Extract 每帧一次，所有相机共享；可见性按 View 算——`check_visibility` “for each view also compute the VisibleEntities for that view”（[`visibility/mod.rs` L743](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_camera/src/visibility/mod.rs#L736-L760)）；光照 cluster 是挂在相机上的组件，`ClusterConfig::None` 的注释是 “Disable cluster calculations for this view”（[`bevy_light/src/cluster/mod.rs` L104–L143](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_light/src/cluster/mod.rs#L104-L143)）；方向光阴影级联按 View 存（`cascades: EntityHashMap<Vec<Cascade>>`），注释写明 “For point and spotlights, we reuse the same depth attachment for all views. However, for directional lights, we want a new depth attachment for each view”，以及 “Spot light shadow maps are shared across all cameras”（[`bevy_pbr/src/render/light.rs` L1676、L1972](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_pbr/src/render/light.rs#L1972-L1974)）。

### Godot 4.7

- **Viewport 是绘制表面**：“SubViewports are a kind of Viewport that can be added to the scene so that there are multiple surfaces to draw on”；“There can only be one active camera per Viewport”；新建的 Viewport 默认**共用父 Viewport 的 World3D**，可选 own world 隔离；每个 Viewport 有自己的 Debug Draw 模式和 Update Mode（Never / Once / Always / When Parent Visible）（[Using Viewports](https://docs.godotengine.org/en/stable/tutorials/rendering/viewports.html)）。
- **3D 编辑器**：`Node3DEditor` 启动时就建好 `VIEWPORTS_COUNT = 4` 个 `Node3DEditorViewport`，每个各带一个 `SubViewport` 和一个 `Camera3D`，共用被编辑场景的 World（[`node_3d_editor_plugin.h` L608](https://github.com/godotengine/godot/blob/4.7.2-stable/editor/scene/3d/node_3d_editor_plugin.h#L608)、[`.cpp` L6759–L6768、L10805](https://github.com/godotengine/godot/blob/4.7.2-stable/editor/scene/3d/node_3d_editor_plugin.cpp#L6759-L6768)）。布局菜单是 1 / 2 / 2 Alt / 3 / 3 Alt / 4 个视口（Ctrl+1…Ctrl+4），切换布局只是 show / hide 这 4 个视口（[`.cpp` L7252–L7300、L10760–L10765](https://github.com/godotengine/godot/blob/4.7.2-stable/editor/scene/3d/node_3d_editor_plugin.cpp#L7252-L7300)）；视口隐藏时 `set_process(false)`（[`.cpp` L3277–L3281](https://github.com/godotengine/godot/blob/4.7.2-stable/editor/scene/3d/node_3d_editor_plugin.cpp#L3277-L3281)）。
- **每视口各自的选项**：透视 / 正交（Numpad 5）、顶 / 前 / 右 / 左视图（Numpad 7 / 1 / 3 / Alt+3）、聚焦选中（F）、显示模式（Normal / Wireframe / Unshaded / Overdraw…，落到该视口 `SubViewport::set_debug_draw`）都在每个视口自己的 View 菜单里（[`.cpp` L6794–L6815、L10679–L10692、L4744](https://github.com/godotengine/godot/blob/4.7.2-stable/editor/scene/3d/node_3d_editor_plugin.cpp#L10679-L10692)；[Introduction to 3D](https://docs.godotengine.org/en/stable/tutorials/3d/introduction_to_3d.html)）。
- **快捷键归属**：这些视口快捷键在 `Node3DEditorViewport::_sinput` 里判断，它连在该视口 surface 控件的 `gui_input` 信号上，所以只有接收输入的那个视口响应（[`.cpp` L2054、L2872–L2884、L3887](https://github.com/godotengine/godot/blob/4.7.2-stable/editor/scene/3d/node_3d_editor_plugin.cpp#L3887)）。

### Unity 6.6

- **任意多个 Scene 视图**：每个 Scene 视图是一个可停靠的 `EditorWindow`；`SceneView.sceneViews` 是 “The list of all open Scene view windows”，`lastActiveSceneView` 是 “The SceneView that was most recently in focus”；每个实例有自己的 `camera`、`cameraMode`（绘制模式）、`orthographic`、`in2DMode`、`drawGizmos`、`sceneViewState`（[SceneView API](https://docs.unity.com/en-us/engine/current/script-reference/unityeditor/sceneview)）。
- **按视图渲染**：SRP 的 `RenderPipeline.Render` “In the Unity Editor, Unity calls this method once per frame for each Scene view or Game view that is visible”（[RenderPipeline.Render](https://docs.unity.com/en-us/engine/current/script-reference/unityengine/rendering/renderpipeline/render)）——也就是每个可见 Scene 视图各走一遍 SRP（各自剔除），不可见的不渲染。
- **视角**：Orientation 叠加层中间的立方体切 Perspective / Orthographic，点轴向锥体把相机吸到顶 / 左 / 前视图（[Orientation overlay](https://docs.unity.com/en-us/engine/6000.6/manual/working-with-scenes/scenes-manage-gameobjects/overlays/overlay-orientation)）。
- **快捷键**：分 Global（“always available”，如 Ctrl/Cmd+Z）与 Contextual（“only work when you use a particular view or set of tools”）（[Introduction to keyboard shortcuts](https://docs.unity.com/en-us/engine/6000.6/manual/unity-editor/editor-navigating-managing/shortcuts-manager/keyboard-shortcut-concepts)）；窗口上下文由 `ContextManager` 的 `focusedWindow` 决定，即有焦点的那个窗口（[`ContextManager.cs` L75–L93](https://github.com/Unity-Technologies/UnityCsReference/blob/master/Modules/ShortcutManagerEditor/ContextManager.cs#L75-L93)）。

### Unreal 5.9

- **布局与类型**：Level Editor 视口面板是可单独最大化的多视口网格，四分屏是透视、顶、前、侧各一个；Alt+G / H / J / K 在透视、前、侧、顶之间切换（[Using Editor Viewports](https://dev.epicgames.com/documentation/en-us/unreal-engine/using-editor-viewports-in-unreal-engine)）。视口工具栏的省略号菜单里选布局、切 Immersive；Camera Options 里选透视或正交（顶、底、左、右、前、后）；View Modes 选 Lit / Unlit / Wireframe 等（[Viewport Toolbar](https://dev.epicgames.com/documentation/unreal-engine/viewport-toolbar)）。注意：同一套文档的另一页（Static Mesh Editor）给出的 Alt 键映射不同，具体键位以编辑器内为准。
- **Realtime**：“The Realtime Viewport toggles whether the current viewport should update every frame … When disabled, the viewport only updates when you move around the scene.”（Viewport Toolbar）
- **渲染组织**：`FSceneView` 是 “a single view into an FScene. A scene can be rendered with different views in different calls to FSceneRenderer::Render (**multiple editor viewports**) or with multiple views in the same call to FSceneRenderer::Render (**splitscreen in game**)”；`FSceneViewState` 存跨帧的每视图私有状态（[Graphics Programming Overview](https://dev.epicgames.com/documentation/en-us/unreal-engine/graphics-programming-overview-for-unreal-engine)）。即：编辑器每个视口各自一次场景渲染（各自 InitViews 可见性），游戏分屏则一个 view family 里多个 view 共享一次渲染。API 参考里另有标为 Experimental 的 `IRendererModule::BeginRenderingViewFamilies`，在一次场景渲染里画多个 view family。

### 汇总：哪些共享、哪些按视口重做

| 工作 | Bevy | Godot | Unity | Unreal | 本引擎现状 |
| --- | --- | --- | --- | --- | --- |
| 场景数据 | 一个 World | 共用 World3D | 一个 Scene | 一个 FScene | 一个 World |
| 每帧提取 / 上传 | 一次 | — | — | — | `Extract` 一次 |
| 可见性剔除 | 每 View | 每 Viewport | 每次 Render | 每 View | `icicle.cull` 每 View |
| 光照 cluster | 每 View | — | — | 每 View | 无光照 cluster（只有太阳） |
| 方向光阴影 | 每 View 级联 | — | — | — | 级联跟相机距离走，每 View |
| 点 / 聚光阴影 | 跨 View 共享 | — | — | — | — |
| 呈现 | 每窗口一个 surface | 每 Viewport 一个表面 | 每个 EditorWindow | 每视口 FViewport | 一个 canvas |

（“—”表示所查的一手资料没有说到。）

## 编辑器交互的共性

| | Godot | Unreal | Unity |
| --- | --- | --- | --- |
| 布局 | 固定 1 / 2 / 3 / 4 分屏，视口最多 4 个 | 预设布局（单格到四格），可最大化 / Immersive | 任意多个 Scene 窗口，自由停靠 |
| 每视口相机 | 各自 Camera3D | 各自 | 各自 `SceneView.camera` |
| 透视 / 正交 | Numpad 5 | Camera Options | Orientation 立方体 |
| 顶 / 前 / 侧 | Numpad 7 / 1 / 3 | Alt+G/H/J/K、菜单 | 点轴向锥体 |
| 着色模式 | 每视口 Display 模式 | 每视口 View Mode | 每视图 `cameraMode` |
| 快捷键 | 接收输入的视口 | — | 有焦点的窗口；另有全局快捷键 |
| 不刷新的视口 | 隐藏即停 | Realtime 关闭时只在移动时更新 | 只渲染可见视图 |

共同点：视口是“编辑器相机 + 显示选项”的组合，不进场景、不进存档；视口快捷键跟着焦点视口走，全局命令（撤销、保存、运行）不受焦点影响。这与 ADR-0027 的 View Override（渲染侧、不进 World）完全对得上，只是要从“一个”变成“每视口一个”。

## 本引擎现在怎么绑窗口目标与 View Override

- `Host.presentationTarget`（`packages/core/src/plugin.ts`）是**单个** `Pick<GPUCanvasContext, "configure" | "getCurrentTexture" | "canvas">`；`browserHost(scope, canvas?)` 在 App Worker 里对唯一一块 OffscreenCanvas 调 `getContext("webgpu")`（`packages/host-browser/src/host.ts`）。没有 canvas 时（Node、无头）渲染器自己建一张 `window` 纹理。
- `RenderPlugin.start`（`packages/render/src/extract/render-plugin.ts`）：一个 `size`、一个 `own` 纹理、一个 `presented`；`render.set_window_size` 写 `renderer.resize`，下一帧在 `window()` 里改 `canvas.width/height` 或重建 `own`；`renderFrame` 把 `views.targets.window` 记为 `renderer.target`，整帧 `graph.render(views)` 一次。
- `ViewTargets = { window, images?, paths }`（`extract/camera.ts`）：Camera 的 `target` 只有 `"window" | "image"` 两种，`extractViews` 把 window 上的 View 排在 image 之后。
- View Override（`extract/view-override.ts`）：`ViewOverrideState.override` **只有一个**；没给 `camera` 时替换“目标是 window、order 最小”的 View，window 上没有 Camera 时补一个 id 为 `view-override` 的 cameraless View（仅当注册了 `icicle.forwardPlus`）。`render.view_info` 用 `target: "window" | "image"` 报目标。
- `render.screenshot` / `render.pick` 以“整个 window”或某个 View 为单位；`render.debug_draw` 的所有图层画进**每个**运行 `icicle.debug_draw` 的 View，`render.set_highlight` 同理。
- Page Bridge（`packages/host-browser/src/page-bridge.ts`）只在建 App Worker 时 `transferControlToOffscreen()` 一块 canvas（`HostOptions.canvas(appId)`），App 重建时 `cloneNode()` 一块新 canvas 顶替旧的；Editor 的 `fitWindow`（`packages/editor/src/viewport.ts`）观察这块 canvas 调 `render.set_window_size`，`editor-camera.ts` 调 `render.set_view_override`。
- ADR-0005：一帧所有 View 共用一张 Render Graph、一个 command encoder、一次 submit。ADR-0036：视口 Panel 单实例、不可关闭、canvas 不归 Solid 管，“一个窗口”不变。

## 本引擎要改什么（第二个 Window 目标）

1. **Host 契约**：`presentationTarget` 改成按 Window id 的集合，并能在 App 运行中增删（例如 `presentationTargets: ReadonlyMap<string, …>` 加一个变更通知，或 `onWindow(add/remove)`）。主窗口 id 固定（如 `"main"`），Node / 无头 Host 照旧没有 canvas、用自建纹理——多 Window 在无头里同样成立，agent 能不开浏览器测多视口。
2. **Page Bridge / App Worker**：OffscreenCanvas 只能经 `postMessage` 转移，不能走 JSON 的 Inspection Protocol，所以“加一个视口”是 **Host Method**（ADR-0026 的 `host.*` 一类），如 `host.add_window {appId, window}` / `host.remove_window`：Page Bridge 用 `HostOptions.canvas(appId, window)` 造 canvas、transfer、经 App Worker 的消息通道送进去。`host.rebuild_app` 要对每块 canvas 各做一次现有的 `cloneNode` 顶替。
3. **Renderer**：`size`、`own`、`resize`、`window()`、`target` 都变成按 Window 的 Map；`ViewTargets.window` 变 `windows`；每个 Window 各自 `configure`（同一个 device，规范允许、实验已验证）。整帧仍是一张图、一次 submit。设备丢失重建时对每个 context 重新 `configure`。
4. **哪个 Camera 画到哪个 Window**：Game 的 Camera 不知道编辑器窗口，`target: "window"` 继续指主窗口（Camera 组件暂不加 window 字段）。其他 Window 上的 View 全部来自 View Override 补的 cameraless View。
5. **View Override 每 Window 一个**：`ViewOverrideState.override` → `Map<window, override>`；`render.set_view_override {window?, override}`，cameraless View 的 id 变成 `view-override:<window>`；`render.view_info` 每个 View 多报 `window`（`target` 仍分 window / image）。
6. **其他 `render.*`**：`render.set_window_size {window?, width, height}`；`render.screenshot` / `render.pick` 加 `window?`（缺省主窗口，`view` 参数照旧可用）；`render.debug_draw` 的图层加可选 `windows`（缺省所有 Window，gizmo 图层只画在拖动它的视口里，因为 gizmo 的屏幕尺寸按那个视口的相机算）；Highlight 是选择的映射，所有视口共享即可。
7. **不刷新的视口**：加 `render.set_window_enabled {window, enabled}`（或把现有 `render.set_enabled` 加 `window?`）：禁用的 Window 不产生 View、不调 `getCurrentTexture()`，占位 canvas 保留最后一帧（实验第 3 行）。Editor 在视口格子不可见时关掉它；这也顺带解决 ADR-0036 记下的“隐藏的视口不暂停渲染”。
8. **Editor**：先在现有的单个视口 Panel 里做 1 / 2 / 4 分屏（Godot / Unreal 式），格子是 CSS grid 里的多块 canvas，每格一个 Window、一个编辑器相机（透视 / 正交、顶 / 前 / 侧预设）、一个 `fitWindow`。"焦点视口" = 最近一次在其上按下指针的格子，视口快捷键（F 聚焦、视角预设）发给它，撤销 / 保存 / 运行仍全局。canvas 只增不重建（被收起的格子隐藏并禁用），符合 ADR-0036 “canvas 不能重建”。以后要把视口拆成多个可停靠 Panel 或弹出窗口，渲染侧和协议不再变，只改 Panel 注册表的“单实例”约定和 Layout 版本。

## 考虑过的其他做法

- **一块 canvas、多个 View 按 viewport 矩形分格**（Bevy 分屏式）：渲染侧改动最小——View Override 加 key 和 `viewport` 矩形即可，不动 Host 和 Page Bridge。但：`getCurrentTexture()` 每次给的是清空的 drawing buffer，任何一格变化都要整块重画，做不到按格跳过；格子不能独立停靠、浮动或弹出；格子间的分隔条、各格的 DOM 叠加（工具栏、菜单）要和引擎画面对齐；分格尺寸是整块 canvas 的分数，四舍五入要客户端和引擎两边一致。适合游戏分屏，不适合以 Dock 为中心的编辑器。
- **每个视口一个 App**：拒绝。Edit Mode 的 World 只有一份（ADR-0020/0027），多个 App 要同步编辑、各自占一份 GPU 资源。
- **渲染到 image 目标再拷到页面的 2D canvas**（`transferToImageBitmap` 回传）：多一次拷贝和一跳消息延迟，而直接多 canvas 的开销已经很小。
- **把编辑器视口做成 World 里的 Camera 实体画到 image**：已被 ADR-0027 拒绝（进 World Hash 和 Scene）。

## 未验证

- 有窗口的 Electron / Chromium 里，部分被遮挡的窗口对 Worker rAF 的节流；Firefox、Safari 的多 canvas 行为。
- 4 个真实场景视口（不是清屏）的 GPU 时间与显存：每个 Window 有自己尺寸的深度、HDR、`icicle.sceneId` 等 transient 目标，不同尺寸之间 Render Graph 的纹理池无法复用；需要在实现后用 Graph Snapshot 的逐 Pass 计时量。
