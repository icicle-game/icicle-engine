# Editor 自己是一个 App：与被编辑的 App 同进程、共用一个 GPUDevice，只经协议操作它们，视口画面以 Window Texture 交接

> **Note:** 进程内传输已由 [ADR-0077](0077-idiomatic-dotnet11-modernization.md) 改为直接传 JSON 对象，不再序列化成字符串；外部 HTTP 与 MCP 不变。

现有 GPU Editor 是装进被编辑 App 的 Plugin，直接持有 `World`、往里生成 HUD 相机实体、直接调 `RenderViews`，约 41 处绕开 ADR-0020。重设计借机回到"Editor 只是 Inspection Protocol 的客户端"，并把它落到 Desktop Host 上：

**Editor 的界面跑在自己的 App 里，叫 Editor App。** 它的 appId 是 `editor`，Plugin 只有界面需要的最小 render 集合、`UiPlugin` 和 Editor 自己的 Plugin，不装 Game、不载入 Scene、不装 forward+、光照与后处理。它的 World 只放界面状态和自己的 HUD 相机，与被编辑的 World 毫无关系，所以"往被编辑的 World 里生成实体"这一类绕行从结构上消失。Editor 的 Plugin 构建时只拿到一个端点 `connect(appId) => Send`，拿不到任何别的 App、World 或 Renderer；它对别的 App 的每次读写都是一条 JSON-RPC 消息。

**Game 的 App 照旧，地址固定。** 同一个 Desktop Host 进程里有一张 App 表：`main` 是 Edit Mode 的 Edit App（`--url auto` 默认连它，与现状一致），`play` 是 Play 期间才有的 Play App，`editor` 是 Editor App。端点 `/__icicle/rpc/<appId>` 对每个 App 都开着，不带 appId 等同 `main`；Endpoint File 列出当前全部 appId。于是 Play 期间 agent 仍能访问 Edit App，也能访问 Editor App 本身（例如对它截整张编辑器图）。`host.apps` 的每项多一个 `role: "game" | "editor"`；Editor App 以 Play Mode 构建（它自己的 System 要跑），靠 `role` 与 Play App 区分。

**传输：进程内、同一线程、序列化的 `Send`。** Editor App 调 `connect("main")` 得到的，正是 HTTP 中间件对 `/__icicle/rpc/main` 调用的那个 `serveHost(hostMethods, serveInspection(app))`：消息是 JSON 字符串，结果也是，和 agent 走 HTTP 收发的字节相同。不新增传输，也没有对象直传的快捷路径。所有 App 都在 App Thread 上依次 Step：一帧里 Host 先分发输入，再 Step `main`、`play`，最后 Step `editor` 并呈现。Editor 的 System 只发起调用、不 await；结果在微任务里写进 Editor 的协议缓存，并标记界面需要重建。因为发起调用时目标 App 不在 Step 中，不会遇到 `icicle.busy`。增量同步用 Change Feed 游标，每个 Editor 帧对每个可见 App 拉一次，不用 `rpc.subscribe`。

**一个 Shared Device，视口画面用 Window Texture 交接，不回读。** Desktop Host（无头的 Node App Host 也一样）自己创建一个 `GPUDevice`，借给表里所有 App 的 GPU Session：新的 Host 字段 `gpuDevice?: () => Promise<GPUDevice>`，`createGpuSession` 收到借来的设备时记为 borrowed，App 销毁时不 `destroy()` 它；设备丢失时 Host 换一个新设备，各 App 按 ADR-0029 的路径重建渲染侧时再借一次。Editor 运行时，Game App 的 Window 不再呈现到原生窗口，而是呈现到 Host 做的 Window Texture：一种只在 Shared Device 上分配纹理的 `PresentationTarget`（`rgba8unorm`，`RENDER_ATTACHMENT | TEXTURE_BINDING | COPY_SRC`，尺寸跟着 Window 尺寸，`present()` 为空）。Host 对任意 Window Id 按需造这种目标，所以 `render.add_window` 直接可用。只有 Editor App 的 Host 带 `windowTextures?: { get(appId, window): Optional<GPUTexture> }`，界面里的图像节点 `{ windowTexture: { app, window } }` 每帧按键取当前纹理画进自己的帧。同一设备、同一队列，提交顺序就是读写顺序，单张纹理即可，不需要双缓冲和同步原语。原生窗口只由 Editor App 的 `main` Window 呈现，经 `GPUCanvasContext` 直接呈现到原生窗口 Surface（见 ADR-0074），不再回读上传。视口工具条下的背景模糊直接模糊 Editor 帧里已经画好的视口图像。

**每个 Viewport 是 Game App 的一个独立 Window，尺寸用现有方法设。** Edit 时视口 Panel 的 1 / 2 / 4 格依次是 Edit App 的 `main`、`viewport-2`、`viewport-3`、`viewport-4`；Play 时只有一格，是 Play App 的 `viewport`，Game View 是 Play App 的 `main`（ADR-0039）。Editor 布局算出格子的像素尺寸后调 `render.set_window_size {window, width, height}`，不需要"在一个 Window 里设视口矩形"。尺寸改变的那一帧，图像节点把旧尺寸的纹理拉伸到新格子，下一帧即对齐。不可见的格子用 `render.set_enabled {window, enabled: false}` 停画。

**输入：原生窗口的输入默认全给 Editor App。** 视口里的相机导航、点选、Gizmo 都由 Editor 收到指针后换成协议调用。只有 Play 时点进 Game View，Editor 调新的 Host Method `host.set_input_focus {appId: "play", window: "main", rect}`，此后键盘与指针都交给 Play App 的那个 Window，指针坐标从 `rect`（原生窗口逻辑像素）换算到该 Window 的像素；在 `rect` 外按下指针、按 Host 保留的 `Shift+F1`、或 Play App 被丢弃，焦点回到 `editor`，Editor 收到一条 `focus` 事件。

**各功能走哪条路：**

| 功能 | 做法 |
|---|---|
| Hierarchy | `world.hierarchy` 取顺序，`world.get_components` 取 SceneId 与图标所需组件，Change Feed 游标增量刷新 |
| Inspector | `registry.schema` / `scene.schema` 生成字段；`world.get_components` 读，`world.apply` 写；加删组件 `insert` / `remove` op |
| 选择 | Editor App 的客户端状态，按 SceneId 保存，所以跨 Edit / Play App 不用重映射；`editor.state` 对 agent 公开 |
| 拾取 | 在格子内抬起指针且位移小于 4 px 时调 `render.pick {window, x, y}`（Window 像素坐标）；`stale` 时下一帧重试一次 |
| 选中高亮 | `render.set_highlight {entities: SceneId[], color: 暖橙, windows: [该 App 的全部 Viewport Window]}` |
| 相机 | 每格的编辑器相机位姿、预设和速度在 Editor App 里，被编辑的 App 重建后留在原处，换 Project 才重读；只在变化时发 `render.set_view_override`，飞行时每帧至多一次；对焦用 `render.bounds` 按包围盒算距离 |
| Gizmo | 每格一层 `render.debug_draw {layer: "editor.gizmo:<window>", windows: [window]}`，由被编辑的 App 和物体同帧画出，也出现在该 Window 的截图里；命中与拖动换算在 Editor 里用自己发出的相机和 Window 尺寸完成，选中物的父矩阵读 `icicle.GlobalTransform`；缩放手柄沿物体的局部轴画 |
| 网格 | `render.set_grid {window}` |
| 撤销 | Undo Group 以一次手势为界：拖动开始时开组，拖动中每帧至多一次 `world.apply`，组记住第一帧返回的逆操作和最后一帧的正操作，抬起指针时关组；撤销是 apply 那组逆操作（带 `expect`，冲突时提示可强制）。Undo Group 只记 `main` 上的写；Play App 上的改动不入栈，停止时随它丢弃。每次关组后去抖 2 s 用 `scene.save` 写恢复用 Scene 到 `.icicle/editor/recovery.json` |
| Play | `host.create_app {appId: "play", mode: "play", sceneFrom: "main", paused?}`；再对 `play` 调 `render.add_window {window: "viewport"}`、设 View Override、Highlight、Gizmo 图层，对 `main` 停画它的格子；图像节点改取 `play` 的纹理。暂停、单步、继续是 `app.pause` / `app.step` / `app.resume`。停止是 `host.dispose_app {appId: "play"}`，再恢复 `main` 的格子。不再有呈现目标重绑 |
| 代码改了 | `host.rebuild_app {appId}`；Editor 看到 Instance Id 变了就重发该 App 的渲染侧状态（ADR-0027） |
| 存、开场景 | `scene.save` / `scene.load`，路径是 Project 路径 |
| 帧统计 | `render.frame_stats` 至多 4 Hz 轮询，不用 `host.now` |
| 窗口控制 | `host.window` 读，`host.window_control` 改（见下） |
| 超分设置 | `render.set_upscaling` 写，`render.view_info` 新增的请求态字段读 |
| Console | `log.read` 游标，按 App 分别拉 |

**每个 Editor Command 对 Game App 的作用都只是一串协议调用。** Editor Command 注册表就在 Editor App 里，`editor.run_command` 让 agent 直接按 id 运行它，这只是便利，不是唯一路径：任何命令的效果，agent 都能用它背后那串调用自己做到。主题是 Editor 的 User Preferences，持久化照旧是用户配置目录里的文件（ADR-0048），但列出与切换可以经 Editor App 的 `editor.*` 方法完成，不必重启；用户自定义主题由 agent 写好文件后用同一条命令切过去。主题 id 与文件格式由「Design Token 体系」决定。

**新增与扩展的协议能力：**

- `host.window {}` → `{width, height, scaleFactor, maximized, minimized, fullscreen, focused, inputFocus: {appId, window}}`（read）。
- `host.window_control {action: "minimize" | "maximize" | "fullscreen" | "restore" | "close" | "resize" | "start_move" | "start_resize", width?, height?, edge?}` → `{done: boolean}`（control）。`restore` 从最小化、最大化或全屏还原；`start_move` / `start_resize` 只在有指针按键按住时生效，否则 `done: false`；agent 要达到同样结果用 `resize` 与 `maximize`。
- `host.set_input_focus {appId, window, rect?: {x, y, width, height}}` → `null`（control）；`appId: "editor"` 时不带 `rect`。`{appId: null}` 单独给出时，把输入交还给呈现原生窗口的 App。
- `host.create_app` 新增参数 `sceneFrom?: string`：先对那个 appId 在内存里 `scene.save`，再载入新 App，不落盘；与 `scene` 互斥。`host.apps` 的每项新增 `role: "game" | "editor"`。
- `render.view_info` 的 `windows[]` 每项新增 `upscaling: {enabled, backend: "auto" | UpscalerKind, quality, renderScale?, sharpness}`，是 `render.set_upscaling` 请求的值；`views[].upscaler` 仍是解析后的结果。
- `render.debug_draw` 的形状新增 `width?: number`（设备像素，默认 1，`polyline` 与 `arc` 适用），新增 `{kind: "mesh", positions: vec3[], indices?: number[], color, depthTest?}` 填充三角形，用于 Gizmo 的锥头、方块与平面手柄。
- `render.set_highlight` 的 `entities` 改为 `EntityRef[]`，与 `render.bounds`、`render.set_hidden` 一致，可直接传 SceneId。
- Editor App 上的 Inspection Method，Namespace `editor`（加入引擎保留 Namespace）：`editor.state {}` → `{selection: string[], play: "stopped" | "running" | "paused", tool, space: "world" | "local", viewports: [{app, window, camera}], theme: {active, available: [{id, name, source: "builtin" | "user"}]}}`（read）；`editor.commands {}` → `[{id, title, shortcut?, enabled, params?}]`（read）；`editor.run_command {id, args?}` → `{result?}`（control），切主题即 `{id: "view.theme", args: {theme}}`。

盘点列出的五项缺口里，"视口矩形"由"每格一个 Window + `render.set_window_size`"消解，"呈现目标重绑"由"原生窗口只归 Editor App、Play/Stop 只换图像节点的纹理来源"消解，"不占实体的编辑器叠加层"由"界面在 Editor App 里、视口内叠加都是渲染侧状态"消解，三者都不需要新方法；"窗口控制"与"请求态超分读取"见上。Shared Device 与 Window Texture 是 Host 接口（TS），不是协议方法：agent 看画面仍用 `render.screenshot`，这与浏览器里 canvas 由页面直接摆放是同一层次的事。

**依赖方向强制这条边界。** Editor 放进新包 `packages/editor`（`@icicle-engine/editor`），包图允许边 `editor: ["core", "ui"]`；Biome `noRestrictedImports` 在这个包里禁止 `createApp`、`loadScene`、`saveScene`、`serveInspection`、`serveHost` 以及 `host-*` 包。App 表、Shared Device 与 Window Texture 在 `packages/host-node/src/app-host.ts`，Desktop Host 在它之上加原生窗口呈现、窗口控制与输入焦点；`cli` 的 `icicle editor` 只负责把 `main` 与 `editor` 两个 App 放进 App 表。

## Considered Options

- **Editor 仍是被编辑 App 里的 Plugin，只把调用改走进程内客户端**：拒绝。界面树、HUD 相机和 `UiRuntime` 仍在被编辑的 World 里，Edit Mode 的 World Hash 不变式仍被破坏，Play App 也得再装一份，Play/Stop 仍要重绑呈现目标；"Editor 碰不到 World"只能靠自觉。
- **各 App 各用自己的设备，由 Host 把各 Window 的回读结果在原生侧分层合成**：拒绝作为桌面方案。每个 Game Window 每帧多一次回读与上传，视口工具条下无法做背景模糊，整张编辑器截图还要 Host 另做合成。它保留为不能共享设备的 Host 的退路：浏览器里就是把 canvas 叠在 Editor 的 canvas 下面。
- **Editor App 跑在另一个进程或 `worker_threads` 里**：拒绝。原生 WebGPU 的 `GPUDevice` 不能跨线程或进程传递，视口画面只能回读后传帧，ADR-0020 已拒绝传帧；同线程依次 Step 也省去所有同步问题。
- **保留 `RenderViews.setViewportRect`，把视口画在 Edit App 主 Window 的一块区域里**：拒绝。这要求 Editor 界面和 3D 画面画在同一个 App 的同一个目标里，正是现在的绕行；多格视口和按格停画也做不到（ADR-0039 已拒绝一块 canvas 分格）。
- **进程内直接传对象、不序列化**：拒绝。省下的 JSON 开销很小（拖动每帧至多一次写），却可能漏出非 JSON 值或共享可变对象，Editor 与 agent 的一致性就没法靠构造保证。
- **Gizmo 画在 Editor 界面里、叠在视口图像上**：拒绝，ADR-0027 的理由照旧成立：比物体晚一帧、不进 `render.screenshot {window}`、没有深度遮挡。
- **Play 前先 `scene.save` 到 Project 里的临时文件再 `host.create_app {scene}`**：拒绝。每次 Play 都在 Project 里留文件，写到一半失败的状态也要处理；`sceneFrom` 一次调用、原子完成，agent 也省一步。
- **主题只能改文件、重启生效（ADR-0048 原样）**：拒绝。截图工具和 agent 要在一次运行里切暗/亮与自定义主题；切主题本来就是一条 Editor Command。
- **选择做成 Edit App 的渲染侧状态，好让 agent 看到**：拒绝。选择是客户端状态（ADR-0020）；多个客户端各有各的选择，agent 要看用户选了什么就读 `editor.state`。

## Consequences

- 本 ADR 重申并修订 ADR-0020：约束不变；"视口"一条改为"同进程 Shared Device 上的 Window Texture"，依赖规则落到 `packages/editor`。
- 取代 ADR-0026 的进程结构（Electron 页面、App 各在 Worker 里、Page Bridge 做 Host）；它的 Host Method 划分（`host.apps`、`create_app`、`dispose_app`、`rebuild_app`）保留并扩展，Browser Host 的 Page Bridge 不受影响。
- 修订 ADR-0027：Debug Draw 多线宽与填充三角形，Highlight 接受 EntityRef；Gizmo 仍由 Debug Draw 画。
- 修订 ADR-0039：Edit App 的格子 Window 依次叫 `main`、`viewport-2`、`viewport-3`、`viewport-4`；在 Desktop Host 上，Window 交给 Editor 的方式是 Window Texture 而不是 canvas。
- 修订 ADR-0048：User Preferences 仍存为用户配置目录里的文件，但运行中的 Editor 经 Editor App 的 `editor.*` 方法列出与切换主题，立即生效。
- 修订 ADR-0057：Desktop Host 从"一个 App、一个呈现目标"变为 App 表加 Shared Device，原生窗口只由 Editor App（或单独运行时的 Game App）呈现；新增 `host.window`、`host.window_control`、`host.set_input_focus`。`Host.windowControls` 已删除：窗口控制只经这些 Host Method，由 Desktop Host 的原生窗口模块实现。
- ADR-0018 与 ADR-0040 不变：进程内传输本来就在 ADR-0018 里；暂停的 Play App 与 Edit App 只在有写入或渲染侧状态变化时 Redraw，Window Texture 保留上一帧，Editor 照常合成。
- Game App 之间、Game App 与 Editor App 之间不再有设备隔离：一个 App 触发设备丢失，所有 App 的渲染侧一起重建，World 不受影响。Capability Tier 由 Shared Device 定，App 不能各自强制更低的 Tier。
- 无头截图与桌面窗口走同一条合成路径：Node App Host 同样提供 Shared Device 和 Window Texture，只是 Editor App 的 `main` 画进自建纹理。整张编辑器的截图就是对 `editor` 调 `render.screenshot`；交互状态用 `editor.run_command` 和对 `main` 的协议调用摆出来。
- 旧的 `editor-workbench.ts`、`editor-picking.ts`、`editor-undo.ts`、`pie-session.ts`、`editor-vfx-graph.ts`、`editor-material.ts` 和桌面驱动的 `sessionFactory` 随重写删除。
