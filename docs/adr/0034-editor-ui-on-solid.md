# Editor 界面用 Solid 2；逻辑模块的状态写入同步可见；Editor 包是 ADR-0009 的编译器例外

> **Note:** 已被 [ADR-0059](0059-editor-app-and-window-textures.md) 与 [ADR-0062](0062-ui-renderer-tree-and-interaction.md) 取代：Solid Editor 已退役，界面由引擎自绘。

`packages/editor` 的界面改用 Solid 2，原地替换 Preact，包名、`exports` 和 `startEditor` 等对外 API 不变。

- **版本**：`solid-js` 和 `@solidjs/web` 2.0.3，`@solidjs/vite-plugin` 3.0.1，catalog 里精确钉版本。升级时跑一遍完整闸门（`pnpm verify` 和 `pnpm test:electron`）。
- **编译**：Solid 插件只挂在 `editorPage()` 上，`include` 限定为 Editor 包的 `.tsx`，外加 `@lucide/solid` 发布的 `dist/source/**/*.jsx`（它只发布未编译的 JSX，留给使用方的 Solid 编译器按同一版本编译），并设 `performanceTracks: false`、`refresh: false`。Game 模块的编译结果不受影响，Project 自己的页面也不会被注入任何东西。
- **逻辑与界面的边界**（写在 `state.ts` 的注释里）：
  1. 逻辑模块（`src/*.ts`，不含 JSX）的可观察状态只用 `state()`：权威值放在普通变量里，写完立刻读到新值；读取经一个版本号 signal 被追踪，同一 tick 的多次写合并成一次 flush。派生值写成普通函数，不用 `createMemo`，因为 memo 在 flush 之前读到的是旧值。逻辑模块里不建 `createRoot`。
  2. 逻辑方法只能从事件处理函数、effect 的 apply、`await` 之后，或者 owner 之外调用。在组件体或 memo 的 compute 里调用会写 signal，Solid 2 会直接抛错。工厂函数构造时不调用 `set`。
  3. 组件自己的 UI 状态照常用 `createSignal`/`createStore`，只有逻辑模块会读回的状态才用 `state()`。例外：要比组件活得久的 UI 状态（如 Edit App 重建后面板重新创建时要保留的折叠、过滤和滚动位置）挂在 Session 级对象上（`keptWith`），也用 `state()`，因为每次重新创建的组件都要读回它。
  4. 不用 Solid 的异步 memo 和 transition：它们依赖"已提交值"，与 `state()` 读最新值的模型不一致。
- **测试**：Editor 包的全部测试在 vitest 的 `editor` 项目里跑（happy-dom 加 Solid 插件），包括不 import Solid 的纯函数模块。

**ADR-0009 的例外**：只有 `packages/editor` 可以依赖打包器，而且只限两件事：用 Solid 编译器编译 TSX，以及 Vite 原生处理的 `.css` import（ADR-0036 加了第三件：`editorPage()` 提供的 `virtual:dockview.css`）。其他只有打包器才懂的 import（`?raw`、`?url` 等）仍然禁止。理由是没有 Headless run 或 Task Pool Worker 会加载 Editor。护栏有两道：包图测试保证 Solid 只出现在 `editor` 和 `editor-electron` 的依赖里；`plain-node-load` 把 Editor 列为 browserOnly。

## Considered Options

- **留在 Preact**：被用户的约束排除。
- **Solid 1.9**：拒绝，否则 2.0 的破坏性变化要付两遍。
- **另起新包，迁完后切换**：拒绝。并存两套 UI 只换来对照的便利，代价是包图加一行再删一行、`editor-electron` 切依赖、两套 UI 都要维护。
- **机械替换成 `createSignal`，在命令式边界上调 `flush()`**：拒绝。每一处读改写都得人工审计，而且 `flush()` 会在逻辑执行到一半时重入地跑所有 effect。
- **逻辑模块完全不依赖框架，自带 observable，界面写适配层**：拒绝。等于多出第二套响应式机制，`Session` 下每个嵌套模块都要写适配。它唯一的好处是测试能留在 Node 环境，而测试搬进 happy-dom 的成本几乎为零。
- **逻辑模块里用 memo 做派生值**：拒绝，flush 之前读到的是旧值。

## Consequences

- 在组件体或 memo 的 compute 里调用逻辑方法会抛错。
- effect 必须处理错误（`{ effect, error }`），界面根部有 `<Errored>`：effect 里一个未接住的错误会让整页的响应式停摆。
- Edit App 的视口在 Editor 根组件的一个 memo 里接管，每次重建时随 memo 重跑清理上一轮的 effect 和 `ResizeObserver`。
- E2E 的选择器集中在 `packages/editor-electron/src/test/editor-ui.ts`。
- Editor 的逻辑模块在裸 Node 里能加载，但拿到的是 `solid-js` 的 server 构建，没有响应性。
