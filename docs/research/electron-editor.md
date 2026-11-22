# 研究：Electron 承载编辑器的技术要点

> Ticket: icicle-game/icicle-engine#35 · 调研日期 2026-11-22 · 本机实测用 Electron 45.4.1（npm `latest`，2026-11-19 发布）
> 来源以一手资料为主：electronjs.org 文档、博客与 release schedule，electron/electron 的 issue/PR，Chrome WebGPU 博客，Playwright、Electron Forge、Godot、Unreal、Bevy、Defold 官方文档。另有一组本机实测数据（§8），标为「实测」。没有核对到一手出处的说法标为「未核实」。
> 相关决定：ADR-0002（两个 Host）、ADR-0007（App Thread）、ADR-0018（Inspection Protocol 与传输）、ADR-0020（Editor 只是 Inspection 客户端）。本文给 #36「决策：Electron 编辑器形态」提供事实依据。

## TL;DR

**一句话**：Electron 45 的渲染进程就是一个完整的 Chromium 156：WebGPU、Worker 里的 WebGPU + OffscreenCanvas、cross-origin isolation 与 SharedArrayBuffer 都实测可用。所以编辑器里的引擎实例应该是**渲染进程里的 Browser Host**，不是 Node Host。dawn.node 在 Electron 内嵌的 Node（主进程、utilityProcess、`ELECTRON_RUN_AS_NODE`）里实测**不能用**：`getMappedRange()` 抛 `External buffers are not allowed`（V8 memory cage）。这条把「utilityProcess + dawn.node 跑引擎」直接排除。

**推荐的进程结构**（与 ADR-0020 一致，补上 Electron 侧的细节）

| 进程 | 内容 | 依据 |
|---|---|---|
| **Main** | 窗口与菜单、`protocol.handle('app')` 发页面并加 COOP/COEP 头、文件对话框、**Relay**（外部 agent 的 `/__icicle/rpc` 端点，桥到渲染进程的 MessagePort）、给 App 提供 Host IO（受限的文件读写）。不持有 World，不解析协议语义，只转发 | 主进程负责窗口和原生 API（[process model](https://www.electronjs.org/docs/latest/tutorial/process-model)）；ADR-0018 #18 |
| **Engine renderer**（一个 `WebContentsView`，承载视口） | 页面主线程只做 Page Bridge 与输入转发；App 跑在它创建的 **App Worker** 里（Browser Host），拿到转移过来的 OffscreenCanvas 直接画；Task Pool Worker 用 SAB | 实测 Worker 内 WebGPU + OffscreenCanvas + `crossOriginIsolated` 都为 true（§8） |
| **Editor UI renderer**（另一个 `WebContentsView`，或与上面同一个页面） | 只 import `core` 的 `InspectionClient`，经 MessagePort 发 JSON-RPC | ADR-0020 的依赖方向 |
| （可选）utilityProcess | 只放不碰 GPU 的 Node 工作：资产导入、文件监视、打包。不要放 dawn.node | utilityProcess 用于 CPU 密集或易崩溃的组件（[process model](https://www.electronjs.org/docs/latest/tutorial/process-model)）；dawn.node 实测失败（§2.3） |

**传输**：Editor UI ↔ App 用 `MessageChannelMain` 建的直连端口（主进程只发一次端口，之后不经过主进程）。实测两个渲染进程之间小消息往返约 33µs，1MB 约 3ms，16MB 约 30–42ms（§8）。截图和 Scene 这类大数据不走响应体，按 ADR-0018 #12 写文件、返回路径。**不要**往 `MessagePortMain`（utilityProcess 或主进程那端）的 transfer list 里放 `ArrayBuffer`：实测接收端拿到 `null`。

**COI / SAB**：不要用 `file://`。用 `protocol.registerSchemesAsPrivileged([{scheme:'app', privileges:{standard:true, secure:true, supportFetchAPI:true}}])` + `protocol.handle('app', …)`，对每个文档响应加 `Cross-Origin-Opener-Policy: same-origin` 和 `Cross-Origin-Embedder-Policy: require-corp`，实测 `crossOriginIsolated === true`，Worker 里也是。注意 Electron 41 曾回归（[#50242](https://github.com/electron/electron/issues/50242)），由 [#50789](https://github.com/electron/electron/pull/50789) 修复并回移到 41/42。所以 E2E 里要有一条断言 `crossOriginIsolated` 的测试。

**WebGPU 开关**：Electron 45 在 Linux（Intel Arc B580，Mesa 26）上不加 `--enable-unsafe-webgpu` 就能拿到硬件 adapter，但前提是 Vulkan 已启用。无显示器的 ozone headless 模式下必须 `--enable-features=Vulkan` 加 `--use-angle=vulkan`（§8）。Chrome 自己的 Linux WebGPU 是分硬件灰度的：Chrome 144 先放 Intel Gen12+，147/148 加上 Wayland 上的新 NVIDIA 驱动（[144](https://developer.chrome.com/blog/new-in-webgpu-144)、[147-148](https://developer.chrome.com/blog/new-in-webgpu-147-148)）。AMD 和更老的 GPU 可能仍要 `enable-unsafe-webgpu`（未核实）。`--enable-features` 只认最后一次出现，多处设置会互相覆盖（§8，实测）。

**打包**：Electron Forge（`@electron-forge/cli` 8.0.1）或 electron-builder（26.18.0）都能用。两者都按磁盘上的 `node_modules` 收集依赖，Forge 明确要求 pnpm 设 `node-linker=hoisted`（[Forge docs](https://www.electronforge.io/llms-full.txt)）。建议用 Vite 把 main、preload、renderer 和 Worker 全部打成 bundle，打包时运行时依赖接近为零，绕开 pnpm 的符号链接问题。这是推断，没有实做打包。

**E2E**：Playwright `_electron`（1.65.1，标为 experimental，支持 Electron 21+，[docs](https://playwright.dev/docs/api/class-electron)）实测能在无显示器的 Linux 上启动 Electron 45、执行页面脚本、拿到 WebGPU adapter，也能在主进程里 `evaluate`。但 ozone headless 下 `page.screenshot()` 只给 1×1 的图，所以像素断言要走引擎自己的 `render.screenshot`（WebGPU 读回），或在 CI 里装 Xvfb。Editor 的 E2E 主体应当是**协议级断言**：通过 Relay 或 `__icicle.call` 调方法，而不是点 DOM。

---

## 1. 版本现状（2026-11-22）

| 项 | 值 | 来源 |
|---|---|---|
| Electron stable | **45.4.1**（2026-11-19） | `npm view electron`；dist-tags `beta`=45.0.0-beta.7（已过期），`alpha`=46.0.0-alpha.12 |
| 45 的内核 | Chromium **156.0.8078.100**，Node **24.22.3**，V8 15.6 | 实测 `process.versions`（schedule 上写的是 Chromium 156 / Node 24.22.0） |
| 仍受支持的大版本 | 43（EOL 2027-01-05）、44（EOL 2027-03-02）、45（EOL 2027-04-27） | [releases.electronjs.org/schedule](https://releases.electronjs.org/schedule) |
| 下一个 | **46**：beta 2026-10-23，stable 计划 **2026-12-03**，Chromium 160，**Node 26.13.1**；47 计划 2027-02-11（Chromium 164） | 同上 |
| 节奏 | 每 8 周一个大版本，支持最近 3 个 stable 大版本 | [electron-timelines](https://www.electronjs.org/docs/latest/tutorial/electron-timelines) |
| 工具 | `@electron-forge/cli` 8.0.1，`electron-builder` 26.18.0，`@electron/rebuild` 4.2.1，Playwright 1.65.1，`webgpu`（dawn.node）0.6.2 | `npm view`（2026-11-22） |

含义：编辑器的 Electron 版本要跟着每 8 周升级（约 6 个月 EOL），等于每 8 周换一次 Chromium。引擎的 Browser Host 本来就以「当前 Chromium」为目标（ADR-0002），两者节奏一致。Electron 46 会把主进程 Node 升到 26，主进程代码不要依赖 Node 24 特有的行为。

## 2. 引擎实例跑在哪：Browser Host（渲染进程）vs Node Host（主进程 / utilityProcess）

### 2.1 Browser Host 放在渲染进程：可行（实测）

- 渲染进程是完整的 Blink：`navigator.gpu`、`Worker`、`OffscreenCanvas.getContext('webgpu')` 都有。实测在 sandbox + contextIsolation 的窗口里，页面和专用 Worker 都拿到了 `intel / xe-2hpg` adapter（22 个 feature）；Worker 里在转移来的 OffscreenCanvas 上 configure、清屏、submit 并 `onSubmittedWorkDone` 成功（§8）。
- 这与 ADR-0007 的 App Thread 模型逐项对应：页面主线程 = Page Bridge，App Worker = App Thread，Task Pool = 若干 Worker + SAB。Electron 没有引入额外的线程约束。
- 视口不需要传帧：App 直接画到嵌在编辑器里的 canvas 上（ADR-0020 的结论，这里得到实测确认）。

### 2.2 引擎页与编辑器 UI：同页还是分进程

两种都能满足「只走协议」：

| 方案 | 优点 | 代价 |
|---|---|---|
| **A. 同一个渲染进程**：编辑器 UI 在页面主线程，App 在该页面的 Worker 里 | 最简单；UI 与 App 之间是同进程的 `postMessage`；canvas 布局直接由 DOM 决定 | GPU 设备丢失、OOM 或渲染进程崩溃时，UI 跟着一起没（未保存的编辑状态也没了） |
| **B. 两个 `WebContentsView` 放进同一个 `BaseWindow`**：UI 一个，引擎视口一个 | 崩溃隔离：引擎页挂了 UI 还在，可以重建 App、重新 `scene.load`。这正是 Godot 的思路：「The game always runs in a separate process, no matter the embedding mode used」（[Godot game embedding](https://docs.godotengine.org/en/stable/tutorials/editor/game_embedding.html)）。Play Mode 的 App 可以开在第三个 view 里，停止时直接销毁 | 视口位置要由主进程按 UI 的布局去设 `setBounds`（多一条 UI→main 的布局消息，这是窗口管理，不是引擎操作）；跨进程消息约 33µs 往返 |

实测 B 的两个 view 是不同 PID，`MessageChannelMain` 直连可用（§8）。`BrowserView` 自 Electron 30 起废弃，改用 `WebContentsView` + `BaseWindow.contentView.addChildView()`（[迁移博客](https://www.electronjs.org/blog/migrate-to-webcontentsview)）。

### 2.3 Node Host（dawn.node）放进 Electron：不可行（实测）

- 实测在 Electron 45 的**主进程**、**utilityProcess** 和 **`ELECTRON_RUN_AS_NODE=1`** 下加载 `webgpu@0.6.2`：`requestAdapter`/`requestDevice` 都成功，但 `buffer.getMappedRange()` 抛出 `Error: External buffers are not allowed`。同一台机器上系统 Node 24.20 跑同一段代码成功（§8）。
- 原因是 Electron 21 起启用的 V8 memory cage：「Attempting to wrap external memory with an ArrayBuffer will crash at runtime」，原生模块必须把数据拷进 V8 堆，或用 V8 的分配器（[Electron blog: V8 Memory Cage](https://www.electronjs.org/blog/v8-memory-cage)）。dawn.node 的 `getMappedRange` 正是把 GPU 映射内存包成 ArrayBuffer。
- 官方给的出路之一是「Bundle a Node.js build … and run memory-intensive work in a child process」（同上）。对 icicle 来说，这意味着：编辑器若要 Node Host（例如跑 golden 测试、Headless run），只能用 `child_process.spawn` 启动一个**真正的 Node**，并随应用打包一份 Node 二进制。这不是视口方案，ADR-0010 的 golden 测试本来也在 CLI/CI 上跑，编辑器不需要它。
- utilityProcess 本身是「a child process with Node.js and Message ports enabled」，经 Chromium Services API 启动，必须在 `app.ready` 之后 fork（[utilityProcess docs](https://www.electronjs.org/docs/latest/api/utility-process)）。它适合放不碰 GPU 的 Node 工作。

### 2.4 结论

引擎实例 = 渲染进程里的 Browser Host。utilityProcess 不承载引擎。Node Host 留给 CLI/CI（ADR-0002 不变）。

## 3. Cross-origin isolation、SAB、Worker、OffscreenCanvas

- **`file://` 不行**：`loadFile`/`file://` 页面无法通过 `extraHeaders` 获得 isolation，Electron 维护者认为这与 Chrome 行为一致，以 not planned 关闭（[#35905](https://github.com/electron/electron/issues/35905)，[#31789](https://github.com/electron/electron/issues/31789)）。安全清单也要求「Avoid the `file://` protocol and prefer custom protocols」（[security](https://www.electronjs.org/docs/latest/tutorial/security) #18）。
- **自定义协议 + 响应头**：`protocol.registerSchemesAsPrivileged` 必须在 `ready` 之前调用，且只能调一次；`standard` 让相对 URL 正常解析，非 standard scheme 没有 Web Storage；`protocol.handle(scheme, req => Response)` 可以返回带任意头的 `Response`（[protocol docs](https://www.electronjs.org/docs/latest/api/protocol)）。实测 `standard + secure + supportFetchAPI` 加两条 COOP/COEP 头后，页面与 Worker 的 `crossOriginIsolated` 都为 `true`，`SharedArrayBuffer` 可构造；去掉这两条头就是 `false` / `undefined`（§8）。
- **开发期（Vite dev server）**：dev server 的响应也要带同样两条头（Vite `server.headers`）。这是推断，没有实测。
- **回归风险**：Electron 41.0.0 在 macOS 上出现「设了头也不 isolated」的回归。原因是 Chromium 把 COI 改为由 renderer 侧的 agent cluster key 决定，而 Electron 的 `allow_universal_access_from_file_urls` 被错误地套用到所有 scheme（[#50242](https://github.com/electron/electron/issues/50242)）。修复 PR [#50789](https://github.com/electron/electron/pull/50789) 于 2026-04-30 合入，并回移到 41-x-y / 42-x-y。教训：每次升级 Electron，都要有一条 E2E 断言 `crossOriginIsolated`。
- **别用的捷径**：`app.commandLine.appendSwitch('enable-features','SharedArrayBuffer')` 这类开关在社区帖子里常见（如 [#41763 评论](https://github.com/electron/electron/issues/41763)），但它绕过了 isolation 语义，安全清单也明确「Do not use `enableBlinkFeatures`」「Do not enable experimental features」。走正规的 COOP/COEP 即可。
- **SAB 不能跨进程**：SAB 只在同一 agent cluster（同一渲染进程内的页面与 Worker）里共享。通过 IPC 发送 SAB 会报 「An object could not be cloned」，维护者认为这符合预期（[#50291](https://github.com/electron/electron/issues/50291)）；实测经 MessagePort 发往另一个渲染进程或 utilityProcess 也收不到（§8）。所以 Task Pool 必须和 App Worker 在**同一个**渲染进程里，ADR-0007 已经是这样设计的。
- **未修 bug**：Electron 45 在 macOS 上，任何 `sandbox: false` 的 preload 都会让每个页面报一条 `SharedArrayBuffer` deprecation（[#55804](https://github.com/electron/electron/issues/55804)，open）。只是噪音，但再给一个保持 `sandbox: true` 的理由。

## 4. IPC、MessagePort 与大数据

- 主进程没有 Blink，所以用 `MessageChannelMain`/`MessagePortMain`，它们用 Node 风格的事件（`.on('message')`），并且「queues messages until the `.start()` method has been called」。端口只能经 `webContents.postMessage` / `ipcRenderer.postMessage` 传，「the usual IPC methods like `send` and `invoke` cannot be used to transfer `MessagePort`s」。开启 contextIsolation 时，端口先到 preload 的 isolated world，要用 `window.postMessage('…','*', event.ports)` 转给页面主世界（[MessagePorts in Electron](https://www.electronjs.org/docs/latest/tutorial/message-ports)）。
- 实测有一个竞态：preload 收到端口后立刻 `window.postMessage`，如果页面脚本还没挂上 `message` 监听，端口就丢了。页面要在脚本最开头就挂监听（§8）。
- 实测延迟（Linux，Electron 45，§8）：

| 路径 | 小消息往返 | 1MB | 16MB | 64MB |
|---|---|---|---|---|
| renderer → main `ipcRenderer.invoke` | 43–79µs | — | — | — |
| renderer ↔ renderer，直连 MessagePort，结构化克隆 | 33µs | 2.8ms | 42ms | 165ms |
| 同上，`ArrayBuffer` 放进 transfer list | — | 3.1ms | 30ms | 122ms |
| renderer ↔ utilityProcess，MessagePort，结构化克隆（Uint8Array） | 42–52µs | 3.7ms | 55ms | 215ms |
| renderer → utilityProcess，`ArrayBuffer` 放进 transfer list | — | **接收端收到 `null`** | 同左 | 同左 |

  跨进程的 transfer 仍然是拷贝（只是少一次序列化），大约 0.5–1 GB/s。这对 Inspection 消息绰绰有余，ADR-0020 的「拖动 gizmo 每帧最多一次 `world.mutate_components`」在 33µs 级别的往返下毫无压力。整帧画面或 World 快照则不该走消息：按 ADR-0018 写文件返回路径，或者干脆不跨进程（视口本来就在引擎页里画）。
- 外部 agent 的入口：ADR-0018 #18 定的是主进程上的 Relay。主进程是 Node，可以开 `127.0.0.1` 上的 HTTP（只做拉取），把请求转进引擎页的 MessagePort。主进程到渲染进程的 IPC 往返在 50µs 级，不会成为瓶颈。Relay 校验 `Host`/`Origin`，见 ADR-0018 #25。

## 5. 安全基线

[安全清单](https://www.electronjs.org/docs/latest/tutorial/security) 共 20 条。和编辑器直接相关的几条：

- `nodeIntegration: false`（Electron 5 起默认）、`contextIsolation: true`（12 起默认）、`sandbox: true`（20 起默认）。三项都保持默认，实测 WebGPU、Worker、COI 在 sandbox 下全部正常。
- #17「Validate the sender of all IPC messages」、#20「Do not expose Electron APIs to untrusted web content」：preload 只用 `contextBridge` 暴露最小接口，比如「接收端口」和「Host IO：读写项目目录内的文件」。Host IO 只给引擎页，不给 UI 页。UI 想存盘，就调协议方法 `scene.save`，由 App 用 Host IO 写文件，这样不会出现编辑器专用的写盘通道。
- #13/#14 限制导航与新窗口，#7 定义 CSP，#19 Fuses：打包时用 Forge 的 Fuses 插件关掉 `RunAsNode` 等。注意 Playwright 需要 `nodeCliInspect` fuse 不为 false（[Playwright docs](https://playwright.dev/docs/api/class-electron)），所以测试构建和发行构建的 fuse 配置要分开。
- 编辑器只加载自己的 `app://` 内容，不加载远程页面，所以清单里的 #1、#2、#11、#12 基本自动满足。

## 6. pnpm workspace 中的组织与打包

- **Forge**：从 v7.7.0 起支持 pnpm，但「Its module resolution algorithm is naive and doesn't take into account symlinked dependencies … If you are using pnpm, please set `node-linker=hoisted`」（[Forge docs](https://www.electronforge.io/llms-full.txt)）。Vite 插件仍标为 experimental（v7.5.0 起），需要分别为 main、preload、renderer 写 Vite 配置，并把原生模块标为 external（[Forge Vite plugin](https://www.electronforge.io/config/plugins/vite)）。
- **electron-builder**（26.x）：负责安装包、签名公证和 `electron-updater`（[electron.build](https://www.electron.build/index.html)）。它对 pnpm 的支持历史上反复出问题（社区报告过 24.13.1 的 pnpm 回归；`node-linker=hoisted` 的修复见 dmg-builder changelog #8885），具体到 26.x 未核实。
- **建议的组织方式**（推断，未实做）：`packages/editor`（UI，只依赖 `core` 的协议客户端子路径）+ `apps/editor-electron`（main、preload、引擎页入口；只有引擎页入口依赖 `host-browser` 和游戏 Plugin）。用 Vite 把所有入口（包括 Worker）打成 bundle，产物不需要运行时 `node_modules`，这样 pnpm 的隔离 linker 不必为整个仓库改成 hoisted；需要的话，只在 Electron 应用目录单独设 `node-linker=hoisted`。source-first 的 workspace 包（ADR-0009）在 bundle 时直接内联。
- **Linux 开发环境的坑**（实测）：直接运行 `node_modules/electron/dist/electron` 时因 `chrome-sandbox` 不是 root 所有且没有 4755 权限而 FATAL 退出。本机测试用 `--no-sandbox` 绕过。发行包里由打包工具处理；开发和 CI 要么设 SUID，要么在 CI 里加 `--no-sandbox`（只在测试中这样做）。根因（发行版对非特权 user namespace 的限制）未核实。
- 依赖的 install script 默认不跑：`electron` 的 postinstall（下载二进制）需要显式允许（pnpm 用 `onlyBuiltDependencies` 之类的允许清单），否则 `node_modules/electron/dist` 不存在。本机 npm 的 `install-scripts` 策略下实测如此，pnpm 的行为未在本仓库实测。

## 7. 无头 / CI 下的 E2E（Playwright `_electron`）

- 状态：「Playwright has **experimental** support for Electron automation」，支持 Electron v21+；`_electron.launch({args, env, executablePath})`、`firstWindow()`、`electronApp.evaluate()`（在主进程里执行，参数是 `require('electron')`）。原生对话框不会被拦截，需要在主进程里 stub `dialog.showOpenDialog`（[Playwright docs](https://playwright.dev/docs/api/class-electron)）。
- 实测（无 X/Wayland 显示器，§8）：
  - `--ozone-platform=headless` 下 Electron 45 能启动，但默认的 GL 初始化失败；加 `--use-angle=vulkan` 加 Vulkan feature 后 WebGPU adapter 正常。`--use-angle=swiftshader` 时 WebGPU adapter 为 `null`；再加 `--enable-unsafe-webgpu` 后拿到 SwiftShader fallback adapter，但在 Worker 里 `requestDevice` 失败（`A valid external Instance reference no longer exists`）。
  - **坑**：Playwright 启动 Electron 时自带 `--enable-features=CDPScreenshotNewSurface,…`，会覆盖命令行里的 `--enable-features=Vulkan`，导致 adapter 为 `null`。在主进程里 `app.commandLine.appendSwitch('enable-features','Vulkan,CDPScreenshotNewSurface')` 后恢复正常。规则是 `--enable-features` 只保留最后一次的值，所以要把所有 feature 合成一个字符串。
  - ozone headless 下 `page.screenshot()` 和 `webContents.capturePage()` 都只得到 1×1 的图，所以像素级比对要么用 Xvfb，要么走引擎的 `render.screenshot`（WebGPU 读回，不依赖合成器）。本机没有 Xvfb，Xvfb 路径未实测。
- 建议的测试分层：
  1. 协议级（主体）：Playwright 起 Electron，经 `electronApp.evaluate` 或 Relay 调 Inspection 方法并断言结果和 World Hash，与 agent 用的路径完全相同。
  2. 少量 UI 冒烟：点「运行」「单步」「保存」，断言协议侧的状态变化。
  3. 像素：继续由 Node Host + lavapipe 的 golden 负责（ADR-0010）；Electron 里只断言 `render.screenshot` 返回的 `likelyBlank=false`。
- GPU 可用性：CI 上通常没有可用的 Vulkan 设备。SwiftShader 路径在 Worker 里 `requestDevice` 失败（见上）。是否能让 Electron 用 lavapipe（例如 `VK_ICD_FILENAMES` 指向 lavapipe，加上 `--use-angle=vulkan` 和 `--enable-unsafe-webgpu`）没有实测，是最大的 CI 不确定点。

## 8. 本机实测记录

环境：Linux 7.0 x86_64，Intel Arc B580（Mesa 26.0.8），无显示器（`DISPLAY` 为空，无 Xvfb），系统 Node 24.20.0。Electron 45.4.1 来自 npm，`webgpu@0.6.2`，`playwright-core@1.65.1`。所有 Electron 运行都带 `--no-sandbox --ozone-platform=headless`。窗口一律 `sandbox: true, contextIsolation: true`，页面由 `protocol.handle('app')` 提供。脚本在会话 scratchpad 里，没有提交。

| 检查 | 结果 |
|---|---|
| `process.versions` | electron 45.4.1 / chrome 156.0.8078.100 / node 24.22.3 / v8 15.6.75.57 |
| 页面 `crossOriginIsolated` / `typeof SharedArrayBuffer`（带 COOP/COEP） | `true` / `function` |
| 同上，去掉 COOP/COEP | `false` / `undefined` |
| 页面 `navigator.gpu.requestAdapter()`（`--use-angle=vulkan --enable-features=Vulkan`，**不加** `enable-unsafe-webgpu`） | `intel / xe-2hpg`，非 fallback，22 个 feature |
| 专用 Worker：COI、adapter、OffscreenCanvas `getContext('webgpu')` 清屏并提交 | 全部成功 |
| 不启用 Vulkan feature（`vulkan: disabled_off`） | adapter `null` |
| `--use-angle=swiftshader`（加或不加 unsafe） | 不加：`null`；加：SwiftShader fallback adapter，Worker 里 `requestDevice` 失败 |
| dawn.node 在 Electron 主进程 / utilityProcess / `ELECTRON_RUN_AS_NODE` | `getMappedRange()` 抛 `External buffers are not allowed` |
| dawn.node 在系统 Node 24.20 | 成功 |
| IPC 与 MessagePort 往返 | 见 §4 的表 |
| 两个 `WebContentsView` 放在同一个 `BaseWindow` | 两个不同 PID，直连 MessagePort 正常，两边都 COI |
| Playwright `_electron`：`firstWindow`、页面 evaluate、主进程 evaluate | 正常；须合并 `enable-features`（§7）；截图 1×1 |

未实测：macOS 和 Windows（只有 Linux 机器）；有真实显示器时 Linux 上是否必须 `--enable-features=Vulkan`；Xvfb；lavapipe；打包后的应用。

## 9. 「编辑器只是运行时协议的客户端」的先例

| 系统 | 做法 | 对 icicle 的启示 |
|---|---|---|
| **Chrome DevTools** | DevTools 前端仓库就是「the client side of Chrome DevTools」，通过 CDP 和浏览器通信；协议有 TS 类型定义，以 npm `devtools-protocol` 发布（[devtools-frontend](https://github.com/ChromeDevTools/devtools-frontend)，[devtools-protocol](https://github.com/ChromeDevTools/devtools-protocol)） | 最成熟的「UI 只是协议客户端」先例：同一协议同时服务 DevTools、Puppeteer/Playwright 和 agent。它的 TS 类型由协议定义生成，这与 ADR-0018 的 `InspectionMethods` 声明合并是同一思路 |
| **Godot** | 运行中的游戏总是一个独立进程：「The game always runs in a separate process, no matter the embedding mode used」。Scene dock 有 Remote/Local 两棵树，Remote 下「you can inspect or change the nodes' parameters in the running project」。Game 视图可以在运行中的游戏里选节点，但「changes made to the running game this way are not preserved when the game is stopped」（[game embedding (4.7)](https://docs.godotengine.org/en/stable/tutorials/editor/game_embedding.html)，[debugging tools](https://docs.godotengine.org/en/stable/tutorials/scripting/debug/overview_of_debugging_tools.html)） | 「编辑世界」和「运行世界」分开，运行中的修改不回写。这对应 ADR-0020 的 Edit/Play 两个 App。不同之处：Godot 的编辑世界在编辑器进程内（不是协议客户端），只有运行世界走调试协议 |
| **Unreal Remote Control API** | HTTP 加 WebSocket（默认 `ws://127.0.0.1:30020`）；`remote/object/call`、`remote/object/property`、`remote/batch`；`generateTransaction: true` 会让远程调用进入编辑器的 Undo History；编辑器里可写的属性要 `EditAnywhere`，-game/PIE 里要 `BlueprintVisible`；标为 Beta（[HTTP ref](https://dev.epicgames.com/documentation/en-us/unreal-engine/remote-control-api-http-reference-for-unreal-engine)，[WebSocket ref](https://dev.epicgames.com/documentation/en-us/unreal-engine/remote-control-api-websocket-reference-for-unreal-engine)） | 远程写操作可以进入撤销历史，并有 batch。区别是 Unreal 把撤销放在服务端（编辑器的 transaction），icicle 选的是客户端栈加 `world.apply` 返回逆操作（ADR-0018 #8） |
| **Bevy** | BRP 基于 JSON-RPC 2.0，有 `world.query/get_components/insert/mutate/spawn/despawn`、`+watch` 流式方法、`registry.schema`、`rpc.discover`（OpenRPC），HTTP 传输由单独的 `RemoteHttpPlugin` 提供（[bevy 0.20.1 remote](https://docs.rs/bevy/latest/bevy/remote/index.html)）。编辑器愿景文档把「investigate a separate process model using Bevy Remote Protocol」列为待调研；它同时又说「the editor will not try and inspect the running process」，并在 Open Questions 里问编辑器如何与游戏通信（[bevy_editor_prototypes](https://bevyengine.github.io/bevy_editor_prototypes/print.html)） | 协议形状已被 icicle 借鉴；Bevy 自己还没决定编辑器是否只走 BRP，所以 icicle 的「编辑器 ⊂ 协议」比 Bevy 走得更远，没有现成实现可抄 |
| **Defold** | 编辑器（JVM）和引擎是两个进程。调试版引擎自带「engine service」HTTP（`/ping`、`/info`、`/state`、`/openapi.json`、`POST /post/<socket>/<message>`，用于 hot reload、reboot、resize）；编辑器有自己独立的 editor server。端口动态分配，编辑器启动调试引擎时向它请求端口（[engine service](https://defold.com/manuals/engine-service/)） | 引擎侧的开发服务带 OpenAPI 自描述，和 `rpc.discover` 同构。但 Defold 的场景编辑仍在编辑器自己的数据模型里，引擎只负责运行 |
| **Unity**（反例） | 编辑器与 Play Mode 在同一进程、同一托管域里运行（未逐字核对官方文档） | 正是 ADR-0020 拒绝的「Editor 直接持有 App」形态 |

小结：「运行中的游戏在独立进程、编辑器经协议观察和修改」很普遍（Godot、Unreal、Defold、Chrome DevTools）。但**连「编辑世界」本身也只能经协议访问**的成熟游戏编辑器，没有找到先例，最接近的是 Chrome DevTools。这意味着 icicle 要自己承担协议完备性的成本：ADR-0020 已经把顺序定成「先协议方法，后界面」。

## 10. Open uncertainties

1. **Linux 上不同 GPU 的 WebGPU**：只在 Intel Arc（Xe2）上实测过。Chrome 的 Linux 放量从 Intel Gen12+ 开始，NVIDIA 只覆盖 Wayland 上的新驱动，AMD 状态不明。Electron 里是否沿用 Chrome 的同一份 blocklist 和放量配置，未核实。编辑器可能需要一个「GPU 不受支持时加 `--enable-unsafe-webgpu` 重启」的开关。
2. **有显示器时 Linux 是否仍需 `--enable-features=Vulkan`**：只在 ozone headless 下测过。Chrome 144 博客说「WebGPU uses Vulkan and the rest of Chromium stays on OpenGL」，按理应自动启用 WebGPU 专用的 Vulkan，但未在 X11/Wayland 上验证。
3. **CI 上的 Electron WebGPU**：SwiftShader 路径在 Worker 里 `requestDevice` 失败；lavapipe 和 Xvfb 都没测过。如果都不行，Electron E2E 只能在有 GPU 的 runner 上跑，或者只做协议级、不涉及 GPU 的断言。
4. **macOS / Windows**：都没实测。#50242 那类 COI 回归最早就出现在 macOS 上。
5. **dawn.node 能否适配 memory cage**：如果上游把 `getMappedRange` 改成在 V8 堆里分配（V8 memory cage 博客里的方案 2），Node Host 也能进入 utilityProcess。目前没有看到相关计划（未查 Dawn issue）。在那之前，编辑器里要用 Node Host，只能另起一个真正的 Node 进程。
6. **electron-builder 26.x 与 pnpm 隔离 linker 的兼容性**：未核实。本文推荐「全部 bundle 加可选的局部 hoisted」，但没有实做打包。
7. **ArrayBuffer 放进 `MessagePortMain` transfer list 收到 `null`**：是 Electron 的 bug 还是有意限制，文档没写（文档只提到能传端口），没有查到对应 issue。用结构化克隆（不放进 transfer list）是可靠的。
8. **方案 A 和方案 B（§2.2）的取舍**，以及 Play Mode 的 App 放在哪个 view，留给 #36 决定。本研究只确认两者在技术上都可行。
