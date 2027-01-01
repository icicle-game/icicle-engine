# 一个 App 多个 Window：按 id 的呈现目标共用一次 Extract 和一张 Render Graph，渲染侧状态按 Window；Editor 在单个视口 Panel 里分 1 / 2 / 4 格

App 的呈现目标从一个变成按 Window Id 区分的多个 **Window**，最多 `maxWindows = 4` 个，`main` 是启动时那个，一直存在、不能删除。Window Id 匹配 `^[a-z0-9][a-z0-9-]{0,31}$`。所有 Window 共用一次 Extract、一张 Render Graph 和一次 submit（ADR-0005）。

- **集合归渲染侧**：`Renderer.windows` 按加入顺序保存每个 Window 的尺寸、待生效的尺寸、启用状态、呈现目标、自建纹理和上一帧纹理；它放在 `start` 的闭包里，设备丢失重建（ADR-0029）后原样保留，呈现目标重新 `configure`，自建纹理在下次取用时重建。`render.add_window {window, width?, height?}` 和 `render.remove_window {window}` 增减 Window。有 `Host.presentationTargets.get(id)` 时向它呈现，否则画进自建纹理，所以 Node / lavapipe 下也能测多 Window。Host 不提供增减 Window 的方法。`host.rebuild_app` 把这些 Window 带到新 App：尺寸不变，因为它取自呈现目标，而 Window Texture 归 Host（ADR-0059），重建后还在；View Override、View Mode 和启用状态不带过去，由客户端重发（ADR-0027）。
- **Host 契约**：`Host.presentationTarget` 改为 `presentationTargets?: ReadonlyMap<string, PresentationTarget>`，按 Window Id；`PresentationTarget` 多了 `unconfigure`。不保留旧字段。
- **Web 发行只有一块 canvas**：`publish --target web` 的页面只挂 `main`，单线程与多线程一样；游戏再加的 Window 没有呈现目标，照上一条画进自建纹理，可以截图。多线程时 canvas 由页面交给 worker，只交这一块，给别的 Window 挂 canvas 会报错说明。自己写页面、单线程运行的嵌入者仍可用 `BrowserHost.AttachWindow` 挂多块。Godot 的 Web 导出同样没有第二个原生窗口。
- **View**：`CameraView.window` 记录 View 所在的 Window，image 上的 View 为 `undefined`。Camera 组件不加 window 字段，`target: "window"` 永远指 `main`；`main` 被禁用时这些 Camera 本帧没有 View。`ViewTargets.windows` 只放本帧启用且有 View 的 Window：`main` 以外的 Window 只有设了 View Override 才有 View，才会取纹理。View 的顺序是先 image，再按 Window 的加入顺序。
- **按 Window 的渲染侧状态**：View Override 每个 Window 一份，默认作用于该 Window 上显示 Scene 的 View（`RenderViews.SceneViewOf`）；`camera` 只能指 `main` 上的 Camera；没有 Camera 的 Window 得到一个 cameraless View，`main` 上叫 `view-override`，其他叫 `view-override:<window>`。这个 View 用画场景的那个 Camera 的 Render Path 和背景色；游戏运行时，画界面（`icicle.ui`）的 Camera 也在这个 Window 里各得一个 View，`main` 被禁用时也一样，否则全由界面组成的游戏在这里什么也看不见。`main` 同时在显示时，界面仍按 `main` 的尺寸排版，只在这个 Window 里等比缩放居中，所以不影响 `main` 里的点击位置。编辑时不带界面：`main` 自己已经显示它，其余各格只看场景。View Mode 的状态键是 `camera:<e>` 或 `window:<id>`，默认目标的规则同 View Override。Debug Draw 每个图层可带 `windows`，只画在这些 Window 的 View 上，不带则画在所有 View 上（含 image）。Highlight 可带 `windows`，只画在这些 Window 的 View 上，不带则画在所有 View 上（含 image）（修订：原为「Highlight 不按 Window 区分」）；Render Hiding 不按 Window 区分。删除 Window 时一并删掉它的 View Override 和 View Mode。按 Camera 设置的随它的 Camera 组件消失（ADR-0027）。
- **方法**：`set_window_size`、`set_view_override`、`set_view_mode`、`screenshot`、`pick` 都加可选 `window`，缺省 `main`，未知 id 报 `icicle.unknown_name`。`set_enabled {window}` 只开关一个 Window；App 级的 `set_enabled` 仍是总开关。`view_info` 的每个 View 多 `window`，结果多 `windows`（id、尺寸、启用、是否呈现到 canvas）。`screenshot` 结果多 `window`，非 `main` 的默认文件名是 `frame-<f>-<window>`。
- **禁用即不出帧**：禁用的 Window 没有 View、不调用 `getCurrentTexture()`，canvas 保留最后一帧；对它截图或拾取报 `icicle.bad_state`。
- **重画只碰一个 Window**：截图和拾取只重画 image 上的 View 和所选 Window 的 View，画进新建的 capture 纹理。其他 Window 的 canvas 纹理在上一帧呈现后已经过期，重画时绝不能碰。
- **Editor**：保持单个视口 Panel，在里面分 1 / 2 / 4 格，每格对应 Edit App 的一个 Window，有自己的编辑器相机、相机预设、View Mode、Gizmo 图层和拾取；不可见的格子和 Panel 禁用各自的 Window。Play 时视口 Panel 只显示一格：Play App 的 `viewport` Window，以编辑器相机作 View Override，游戏的界面也画在里面，Play 中的点选、Gizmo 图层和 Highlight 都只作用于它；Play App 的 `main` 显示在独立的 Game 视图 Panel 里，Game 视图不点选，焦点在它上面时只有全局命令生效（修订：原为「Play 时只显示 Game 的单个画面」）。

## Considered Options

- **一块 canvas 按 viewport 分格**：拒绝。每次 `getCurrentTexture()` 都是清空的缓冲，任何一格变化都要整块重画，做不到按格禁用；以后拆成多个 Panel 还得重做。
- **每个视口一个 App**：拒绝。多份 World、多份资源驻留，Editor 的编辑要同步到每个 App。
- **渲染到 image 再拷贝到各 canvas**：拒绝。多一次拷贝，且仍要一个调度所有 canvas 的地方。
- **只用 Host Method 增删 Window**：拒绝。违反先有 agent 能力（ADR-0020）；Node 下的 agent 无法测试多视口。
- **多个可停靠的视口 Panel 或弹出窗口**：本轮不做。要改 Panel 单实例约定和 Layout 版本；渲染侧不用变。Game 视图是另一种 Panel，不改 Panel 单实例的约定。

## Consequences

- `Host.presentationTarget` 改名为 `presentationTargets`，`browserHost` 的第二个参数改为按 Window Id 的表。
- ADR-0027 里「View Override 默认作用于主画面上 order 最小的 Camera」改为每个 Window 一份。
- ADR-0036 的「隐藏的视口不暂停渲染」作废，改为「不可见的格子和 Panel 禁用各自的 Window」。
- Layout 文件多一个可选字段 `viewport`，版本号不变。
- 四分屏时每个 Window 各跑一遍自己的 Pass，阴影级联算四份；Extract 和上传只做一次。
