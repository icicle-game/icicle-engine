# 地面网格是按 Window 的渲染侧状态，由 Render Feature `icicle.grid` 在片元着色器里画

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

视口的地面网格（Ground Grid）由 `render.set_grid {window?, grid: {plane, cell?, subdivisions?} | null}` 按 Window 设置，状态不进 World，也不进 Scene，和 View Override、View Mode 一样是渲染侧状态：会出现在 `render.screenshot` 里，随 App 销毁而消失，App 重建后由客户端重新设置，删除 Window 时一并删除。`render.view_info` 的每个 Window 报告它的 `grid`（补全默认值 `cell = 1`、`subdivisions = 10`，没有时为 `null`）。状态存在 `RenderViews.grids`（Window id → 设置）。

Render Feature `icicle.grid`（`packages/render/src/extract/grid.ts`）排在 `icicle.view_mode` 之后、`icicle.highlight` 之前，是一个全屏片元 Pass，以 alpha 混合写目标的显示值（sRGB 目标先解码），不写深度：

- 从 View 的 clip-from-world 逆矩阵求视线与所选平面的交点；交点在近平面后方或视线几乎平行于平面时 `discard`。
- 线画在间距 `cell·subdivisions^k`（k ≥ 0）的各级上，用 `fwidth` 把线宽换算成屏幕像素。同时画相邻三级：最细一级是像素间距不小于 4 px 的那一级。每级按像素间距淡入（4 px 时为 0，32 px 时完全不透明），并按像素间距从 32 px 到 `32·subdivisions` px 连续地由次线（1 px、alpha 0.25）变成主线（1.5 px、alpha 0.5），所以缩放时各级之间没有跳变。线是中性灰 `(0.55, 0.55, 0.55)`。
- 经过原点的两条坐标轴线用固定的轴色（与 Editor 的 `axis.*` token 相同：X `#ff5a5f`、Y `#7ed321`、Z `#4c9cff`），1.5 px 宽。
- 按掠射角 `smoothstep(0.05, 0.2, |dot(V, N)|)` 和沿平面到 View 原点垂足的距离 `1 - smoothstep(0.6R, R, d)` 淡出，`R = max(100·cell, 30·h)`，`h` 是 View 原点到平面的距离，正交投影时取 viewport 纵向的米数。
- 路径发布了 `icicle.sceneDepth` 时读它，场景更近的像素不画网格（反向深度，与 Debug Draw 相同）；没有发布时用一张 1×1 的空深度，不遮挡，2D 就是这样。

`icicle.forwardPlus` 和 `icicle.2d` 都带这个 Feature。平面由客户端选择；Editor 在透视和俯视下用 xz，前视用 xy，右视用 yz，2D 路径用 xy。没有设置网格的 Window 不加 Pass，所以游戏渲染路径的 Graph Snapshot、截图和 World Hash 都不变。

## Considered Options

- **用 Debug Draw 拼线段**：拒绝。只有 1 px 的 line-list，也没有逐顶点透明度，画不出不闪烁、会淡出的无限网格。
- **画在页面的叠加 canvas 上**：拒绝，理由与 ADR-0027 拒绝叠加层 gizmo 相同：与引擎帧不同步，没有深度遮挡，截图里也看不到。
- **引擎按投影自动选平面**：拒绝。让客户端选平面，agent 才能直接控制，Feature 也不用知道相机预设。
- **另建一个 Resource 存网格**：拒绝。`render.view_info`、`render.remove_window` 和 Feature 都已经拿着 `RenderViews`，`modes` 和 `windows` 也放在那里。

## Consequences

- `render.*` 多了 `set_grid`，`view_info` 的 `windows[]` 多了 `grid`。
- 两条默认 Render Path 的 Feature 列表各多一项；自己拼 Render Graph 的测试要为 `icicle.grid` 放一个空 Feature。
- 网格不提供颜色参数；需要时再加。
