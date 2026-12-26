# Editor 的进程结构：一个页面、App 各在 Worker 里，页面由 Project 的 dev server 提供，App 的增删走 Host Method

> 进程结构（dev server 所在的进程与启动方式）已被 ADR-0045 取代，其余部分仍然有效。
>
> Editor 改为原生 GPU 桌面程序后，浏览器里的 Page Bridge、Relay、Edit Mode 的 App 与 `host.*` 已移除：Host Method 只由 Native Host 提供。以后若做浏览器里的 Editor，从那时的需求重新设计。

Editor 是一个窗口、一个渲染进程里的一个页面。页面主线程上跑 Editor 界面和 Browser Host 的启动代码（Page Bridge），Edit Mode 的 App 和 Play Mode 的 App 各自在页面创建的 App Worker 里（各带自己的 Task Pool 和 OffscreenCanvas），视口就是页面里的 canvas。这个页面不打包进 Electron，而是由 Project 的 Vite dev server 提供：dev server 装着 `vite` 包的 icicle 插件，它同时负责编译 Game 模块、加 COOP/COEP 头（共享内存要求 cross-origin isolated）、做 Relay（`/__icicle/rpc[/<appId>]`、`GET /__icicle/apps`），并经同一条 HMR 通道替 Browser Host 写项目目录内的文件、通知 Game 代码变更。Electron 主进程只做窗口、菜单、原生对话框、Linux 上合并 `--enable-features`（开 Vulkan），以及页面崩溃后重载；它不持有 World，也不转发协议消息。dev server 跑在启动 Electron 的那个真正的 Node 进程里，不在 Electron 内嵌的 Node 里。

Editor 界面对 App 的每个操作都经 `InspectionClient` 发给 Page Bridge，界面拿到的端口与外部 agent 经 Relay 连到的是同一个端点，只是传输是页面内的 `MessagePort` 而不是 HTTP。App 本身的创建、丢弃和重建不属于任何 App，所以不能是 Inspection Method；它们是 **Host Method**（`host.*`）：由 Host（这里是 Page Bridge）在同一个端点上提供，`host.apps` 列出 App、`host.create_app {appId, mode, scene, paused?}`、`host.dispose_app`、`host.rebuild_app`（存 Scene → 用新的 Game 模块建 App → 读 Scene，失败时保留旧 App）。Relay 不解析消息，`host.*` 和其他方法一样转给页面。于是"运行""停止""代码改了重建"这些 Editor 操作，外部 agent 也能用同样的调用完成。界面与主进程之间只剩 Shell 通道：原生对话框（返回的路径再交给 Host Method）和窗口标题，不承载任何引擎操作。

## Considered Options

- **两个或三个 `WebContentsView`（界面一个进程、App 各一个进程）**（#35 研究给出的方案 B，Godot 的做法）：暂不采用。好处是崩溃隔离，但 Game 代码本来就只在 Worker 里跑：死循环可以 `terminate()` Worker，异常被 Host 接住，设备丢失由 GPU Session 处理，GPU 进程本来就被所有 view 共用。剩下的只有整个渲染进程 OOM，用自动存的恢复 Scene 兜底。代价却很实在：视口位置要由主进程按界面布局 `setBounds`；编辑态下鼠标在视口 view 上，界面拿不到输入，要么做透明叠层（没实测），要么把 DOM 事件转发回界面；Play 视口要在 view 之间换层。界面和 App 之间只隔着一个端口，以后真要拆进程，只改启动代码。
- **Relay 和 Host IO 放在 Electron 主进程，界面经主进程中转的 `MessageChannelMain` 端口连 App**（ADR-0018/0020/0024 原来的写法）：改掉。浏览器开发期本来就需要 Vite 插件 Relay 和经 Relay 的文件写入；Editor 也要编译 Game 的 TS 源码，本来就要一个 dev server。复用它，Electron 侧就没有任何 Relay、IO 或协议代码，也只剩一套 Relay 实现要测。
- **Vite 跑在 Electron 主进程里**：拒绝。Electron 的 V8 memory cage 不允许原生模块把外部内存包成 ArrayBuffer（dawn.node 已经因此失败），Vite 的原生绑定是否受影响没验证；骨架只做开发态，用真正的 Node 起 dev server 没有这个问题。
- **页面经 `app://` 自定义协议提供，Game 模块预先打包**：骨架不做。Game 代码要能改了就重建，这需要 dev server 的模块图；`app://` 加 COOP/COEP 留给以后的发行打包。
- **Play 时复用 Edit Mode 的 App（原地运行，停止时恢复）**：已由 ADR-0020 拒绝。
- **"运行/停止/重建"做成 Editor 内部调用**：拒绝。那是 Editor 专用的后门，agent 就做不到 Editor 能做的事。

## Consequences

- 包布局（ADR-0008）新增两行：`editor`（Editor 界面，运行时只依赖 `core`，并且只能 import 它的协议客户端子路径；第三方依赖 `solid-js`、`@solidjs/web`，见 ADR-0034，`dockview-core`，见 ADR-0036，图标 `@lucide/solid`，以及界面字体 `@fontsource-variable/inter` 和 `@fontsource-variable/jetbrains-mono`）与 `editor-electron`（主进程、preload、页面启动代码、启动脚本和 Electron E2E；依赖 `core`、`host-browser`、`vite`、`editor`，第三方依赖另有编译 Editor 界面的 `@solidjs/vite-plugin`）。Game 模块不是任何包的依赖，由 dev server 按 Project 的 Project Manifest 加载。
- 同一个 Editor 页面在普通 Chromium 里也能打开（只少了原生对话框），所以 Playwright 和 agent 用浏览器就能测它；Electron 专属的部分只有 Shell 通道。
- Host IO 不再经 Electron 主进程：Browser Host 在开发期的读走 `fetch`、写和变更通知走 dev server，Editor 与浏览器里的 example 完全相同，文件访问限制在 Project 根目录内。
- 渲染进程崩溃会同时带走界面和撤销历史。Editor 在每个 Undo Group 提交后（去抖）用 `scene.save` 写一份恢复用 Scene，主进程重载页面后由界面提示恢复。
