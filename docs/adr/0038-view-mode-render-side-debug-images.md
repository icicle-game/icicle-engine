# View Mode：按 View 的渲染侧调试画面，用 View uniform 分支、复用 Draw Bucket 的重心坐标线框，以及 tonemap 之后的全屏 Pass 实现

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

View Mode 是某个 View 改画成的调试画面：`lit`（默认）、`unlit`、`lighting`、`wireframe`、`litWireframe`、`normals`、`depth`、`instances`，顺序由 `viewModes`（`packages/render/src/extract/view-mode.ts`）定义，也是菜单顺序和 uniform 里的编号。它与 ADR-0027 的 View Override、Highlight 同类，是渲染侧状态：不进 World、不进 Scene、不影响 World Hash，会出现在 `render.screenshot` 里，随 App 销毁而消失，App 重建后由客户端重新设置。

- **状态与协议**：`ViewModePlugin` 持有 `Map<Entity | null, ViewMode>`，`null` 是默认目标；设成 `lit` 即删条目。选择器与 View Override 相同：`render.set_view_mode { camera?, mode }` 不给 `camera` 时作用于主画面上 order 最小的 View（含 View Override 在没有 Camera 时补上的 View），给了就作用于那个 Camera 的 View，显式条目优先于默认条目。每帧 Extract 在 View Override 之后把它写进每个 `CameraView` 的 `Mode`，handler 当场也解析一次。`render.view_info` 的每个 View 多一个 `mode`，不另加 getter。Graph Snapshot 只反映 Pass 的变化，`SnapshotView` 不报模式，gpu 包不知道 View Mode。
- **(A) View uniform 分支**：forward+ 的 `View.mode.x` 存模式编号；`icicle_draw::view_mode` 由 `viewModes` 生成 `mode_*` 常量，并提供 `neutral_lit`（`icicle::pbr` 的中性灰表面在半球光和带阴影的太阳下的受光色）。opaque 与 outline 的入口模块按 `mode.x` 分支：`unlit` 用全白半球光只取 `indirect`，描边取描边色本身；`lighting` 输出 `neutral_lit`；`wireframe` 输出深色底。整次 draw 的模式相同，分支是 uniform 的。没有新 pipeline，切换不触发编译，`unlit`、`lighting` 的 Graph Snapshot 与 `lit` 相同。
- **(B) 线框**：新 Render Feature `icicle.wireframe` 排在 opaque 之后、outline 之前（outline 会写深度），用 `drawing()` 的 pipeline 覆盖参数，以一条只读位置的 pipeline 重画 prepass 的 Draw Bucket；顶点着色复用 `vertex()`，以 `vertex_index % 3` 给出重心坐标，片元用 `fwidth` 画 1.5 物理像素的边，深度测试 `equal`。`wireframe` 模式跳过 outline，也不画玻璃、水和粒子。
- **(C) 全屏调试 Pass**：新 Render Feature `icicle.view_mode` 排在 tonemap 之后、Highlight 之前，在 `normals`、`depth`、`instances` 模式下读 `icicle.sceneNormal`、`icicle.sceneDepth`、`icicle.sceneId`，在 viewport 里覆盖写目标，写的是显示值（sRGB 目标先解码）。深度为 0 或 id 为 0 的像素是黑色。法线是插值顶点法线，不含法线贴图；深度在近、远平面之间按对数映射成灰度，近亮远暗；实例按 id 的哈希取色。每个模式一个片元入口，pipeline key 是 `icicle.view_mode/<mode>/<format>`。Highlight 和 Debug Draw 仍画在它上面。
- **Render Path**：`icicle.forwardPlus` 的 feature 列表加 `icicle.view_mode`（以及线框的 `icicle.wireframe`），`icicle.2d` 加 `icicle.view_mode`。路径读不到某模式需要的资源，或没有对应 feature 时，那个 View 按 `lit` 渲染，`set_view_mode` 不报错：2D 只有 `instances` 生效，`unlit` 本来就是 2D 的样子。
- **每个 View 每次画只决定一次**：哪些效果要画，由 `ViewLook` 按 View Mode、Render Path 和 Scene 的后处理设置算出一份，包括环境光遮蔽、屏幕空间反射与间接光、体积雾、景深、动态模糊和看得穿的东西。各个 Feature 和替它们做准备的 Pass 读同一份，不会一个开一个关。新增 View Mode 时只改这一处。

## Considered Options

- **用 `render.set_path` 换 Render Path**：拒绝。路径被所有用它的 View 共享，没法按视口设置。
- **每个模式一组 `@if` 或 override 常量变体**：拒绝。pipeline 数量翻倍；异步编译会让切换时闪一下。
- **`line-list` 加线框索引**：拒绝。线宽 1px、光栅算法由实现决定、会 z-fighting，还要一份另算的间接参数。
- **几何着色器或 `primitive-index` feature**：前者 WebGPU 没有，后者不需要。
- **模式存进 Camera 组件或 World**：拒绝。会进 Scene 和 World Hash，和 Game 抢状态。
- **每个 Feature 自己判断模式和后处理**：试过。同一个问题问了三遍，答案还不一样：线框模式下玻璃和水不见了，烟还是全彩的。
- **在 `SnapshotView` 上报模式**：拒绝。会把渲染层的概念漏进 gpu 包。
- **本轮做过度绘制**：推迟。forward+ 的 opaque 用 `equal`，每个像素基本只着色一次，3D 的过度绘制图价值低、成本高；先在 2D 精灵上做。

## Consequences

- forward+ 的 `View.mode.x` 被 View Mode 占用。
- opaque 和 outline 的着色器带上 pbr 中性表面和分支，变大一些。
- 两条 Render Path 各多出 feature；去掉它们的 Project 对应模式不生效，与 Highlight 相同。
- `drawing()` 多一个 pipeline 覆盖参数；线框入口必须复用 `vertex()`，深度才能逐位相等。
- 给 `render.set_view_override` 加按 Window 选择的参数时，`render.set_view_mode` 要同时加，状态键随之改变。

## Implementation Notes

- View Mode、View Override、Ground Grid 与提取出的 Camera View 状态已统一收敛至 `RenderViews`（`packages/render/src/extract/views.ts`，由 `RenderViewsPlugin` 注册，移除独立的 `ViewModePlugin` / `ViewOverridePlugin` 微插件），`viewModes` 定义于 `packages/render/src/protocol.ts`。
- Extract 阶段合并为单个 `icicle.views.extract` System；`extract`、`setOverride`、`setMode` 与 `removeWindow` 共用同一解析路径同步刷新 `views` 及显式覆盖集合（以 `isOverridden(id)` 替代对象身份比较），避免先 `render.set_view_mode` 后 `render.set_view_override` 时模式滞后。
