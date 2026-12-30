# 引擎自绘 GPU UI（`@icicle-engine/ui`）：确定性 Flexbox、2D 原生分辨率 HUD 与 3D 世界空间 UI

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

游戏项目 UI 不依赖浏览器 DOM、Electron 或 CEF 离屏浏览器，而以独立包 `@icicle-engine/ui`（包图依赖边 `["core", "gpu", "render"]`）提供纯 WebGPU 自绘 2D/3D GPU UI，确保浏览器发行与桌面原生发行在视觉、布局与交互上完全一致。

布局层内置纯 TypeScript 确定性 Flexbox 引擎（行/列主轴、`flexGrow`/`flexShrink`/`flexBasis`、`justifyContent`/`alignItems`、`padding`/`margin`/`gap`、`min`/`max` 约束与绝对定位），无原生/WASM 浮点不确定性，直接满足确定性契约。渲染层注册统一 `icicle.ui` Render Path：单个实例化 WebGPU 图元渲染器统一绘制圆角矩形、边框 SDF、九宫格切片、纹理图标与动态字形图集（覆盖 ASCII 与 CJK 字符），配合 GPU Scissor 栈实现嵌套裁剪与透明预乘合成。

同一套 UI 树支持两种输出形态：
- **屏幕空间 2D HUD**：挂载在主 Window 的 `icicle.tonemap` 之后，始终按显示分辨率（`displaySize`）渲染，文字与矢量边缘不受低分辨率超分与色调映射影响，并支持可选输出至独立 UI 纹理以兼容未来帧生成 UI 分离需求。
- **世界空间 3D UI**：挂载至离屏 `target: "image"` Camera，经现有 `TexturePages` 渲染目标通道输出为标准纹理材质贴附于任意 3D 平面或曲面网格，参与深度遮挡、自发光与后处理；动态 3D UI 材质自动标记 `reactive` 位写入 `icicle.reactiveMask` 消除时域超分文字重影，并通过 3D 射线 UV 转换将指针/键盘事件转发回 UI 树。

输入与中文 IME 组合事件通过 `Host.input`（`drain()` / `setImeState()` / `setCursor()`）解耦：浏览器端由 `host-browser` 主线程桥接指针、键盘与隐藏 `<input>` 的 `composition*` 事件；桌面端由 `host-desktop` 对接 GLFW 窗口与系统输入法（ADR-0057）；无头测试直接注入确定性输入队列。

## Considered Options

- **用 CEF OSR 或透明系统 WebView 承载游戏 UI**：拒绝。引入 120–160 MB 浏览器运行时或三端不一致的透明窗口合成延迟，且浏览器发行与桌面发行需要维护两套渲染路径。
- **直接将 GPU UI 代码放进 `packages/render`**：拒绝。`packages/importers` 依赖 `packages/render`，混放会让离线资产导入器被动耦合 UI 布局、字形与输入状态机；独立为 `@icicle-engine/ui` 与 `@icicle-engine/physics` 分包模式一致。
- **同步重写现有 SolidJS 编辑器为自绘 GPU UI**：拒绝。现有 `packages/editor` 已有逾 2.6 万行生产代码与完整 `dockview-core` 多窗停靠及 E2E 测试，且 IDE 级复杂文本编辑/多窗停靠需求远超游戏 UI；编辑器继续保留 SolidJS + `editor-electron`。

## Consequences

- `test/package-graph.test.ts` 与根 `tsconfig.json` 新增 `ui: ["core", "gpu", "render"]`。
- 浏览器端游戏 UI 不再受“禁止将 DOM 直接零拷贝转为 `GPUTexture`”的 Web 安全限制，2D HUD 与真 3D 世界空间 UI 双端 100% 统一。
- 游戏桌面原生发行包彻底摆脱 Chromium/CEF，仅保留 Node 24 与轻量原生渲染插件。
