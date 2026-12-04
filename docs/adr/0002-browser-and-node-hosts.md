# 运行时目标：Browser Host 与 Node Host 并列为一等目标

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

引擎同时把浏览器和 Node 当作一等运行时目标。Browser Host 是游戏发行的形态；Node Host（GPU 用 Google 的 dawn.node，线程用 `worker_threads`）用于测试、CLI、CI 和 agent 的 Headless run，跑的是同一套渲染管线、同一套多 Worker 调度，不是 mock。引擎核心不碰任何 Host 专属的全局对象（`navigator.gpu`、`window`、DOM、`fs`），GPU 入口、线程生成、呈现目标、输入和文件 IO 全部由 Host 注入。之所以这样选，是因为 agent 和 CI 要在没有显示器、甚至没有 GPU 的机器上（lavapipe 软件 Vulkan）一条命令跑完「起 App → Step N 帧 → 截图 → hash」，而 dawn.node 已经实测能在 lavapipe 上完整跑 compute、indirect 和读回。

## Considered Options

- **只支持浏览器，无头一律走 headless Chrome**：可行，但每次测试都要冷启动浏览器，CI 也离不开 SwiftShader。headless Chrome 保留为 Browser Host 的端到端冒烟测试，不作为 agent 的主要循环。
- **Deno / Bun 作为无头运行时**：Deno 的 WebGPU 还需要 `--unstable-webgpu`，Bun 没有内置 WebGPU。拒绝。
- **Node 只跑纯逻辑，GPU 部分 mock 掉**：渲染和 GPU-driven 管线恰恰是最需要被 agent 验证的部分。拒绝。

## Consequences

- 浏览器端目标是任何在 secure context 里提供 WebGPU 的浏览器，不支持 WebGL 回退。cross-origin isolation 是「有则启用多核」的增强，不是运行前提，所以缺少它时必须能降级运行。
- 行走骨架只在 Chromium（含 headless）和 Node Host 上验收；Safari、Firefox 留到骨架之后验证。
- Node Host 不是发行目标，不做原生（非 Web）发行构建。
