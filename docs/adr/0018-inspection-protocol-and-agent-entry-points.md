# agent 接口：类型化库是第一入口，Inspection Protocol 是 Plugin，CLI、Relay 和 MCP 都只是它的客户端或传输

> 浏览器里的 Relay 已移除：Browser Host 只运行发布的 Web 游戏，不对外提供端点。`icicle rpc --url` 连接的是 `icicle serve`、`icicle desktop` 与 Editor 自己监听的 HTTP 端点。其余部分仍然有效。
>
> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

agent 操作引擎有四层入口，层层薄包装、不另起炉灶。第一层是类型化的 TS 库：`@icicle-engine/*` 的公开 API 加上 host-node 的 `runHeadless`，写测试和写游戏的 agent 直接调用它。第二层是 **Inspection Protocol**：JSON-RPC 2.0，是 App 上的一个 Plugin（ADR-0001），方法注册表和分发器放在 `core`。每个 **Inspection Method** 由拥有相应数据的 Plugin 注册（`world.*` 由 core 注册，`render.*` 由 render 注册），名字是 `<Namespace>.<snake_case 动词>`，并声明参数与结果的 JSON Schema 2020-12（由 core 里一个与 Component Schema 同思路的小 schema 构造器生成，同时给出 TS 类型和校验器）和效果类别 `read | write | control`；`read` 方法可以列出带上就使这次调用成为 `write` 的参数（如 `scene.save`、`render.screenshot`、`render.thumbnail` 的 `path`），`rpc.discover` 以 `x-icicle-write-params` 给出。方法不自己解读参数的 JSON：它拿到的是 core 的 `JsonFields`，按 Schema 的类型规则读，写成 `2` 还是 `2.0`、从线上来还是在进程内构造都一样，放不进的数字按参数名拒绝；默认值写在参数的 Schema 里（`default`），读取与 `rpc.discover` 用的是同一个。只写引擎自有目录（`.icicle/out/`、`.icicle/thumbnails/`）的调用仍是 `read`。`rpc.discover` 按名字排序返回 OpenRPC 文档，MCP 适配和 Editor 都由它生成界面，不手写。第三层是 `icicle` CLI：它只解析参数，然后用进程内客户端调同一组方法，所以 CLI 能做的事协议都能做。第四层 MCP 适配（`mcp` 包）放到骨架之后，只暴露少数元工具（发现、调用、截图、Headless run），不做一方法一工具。

请求一律在 App Thread 上、两次 Step 之间处理（ADR-0007）。每个请求和它挂起之后的每一段都是一个 World Turn（ADR-0007），与 Step、与别的请求都不重叠；Step 进行中从 System 里重入调用会得到 `icicle.busy` 错误。写方法不排队到下一次 Step，而是当场作为一次 Sync Point 生效：走与 Commands 回放相同的代码路径（同样的排序键、同样在回放时分配 Entity、同样产生 Lifecycle Message），所以调用方立刻拿到真实的 Entity，System 从下一次 Step 起看到变化，确定性也不受影响。所有写操作都可以合成一个原子的 `world.apply`，它返回一组逆操作；撤销是客户端的事。客户端增量同步靠 **Change Feed**：带游标的拉取是基本形态，任何传输都能用；在双向传输上，`rpc.subscribe` 只是在每次 Step 或写操作之后替客户端拉一次，有变化就用 JSON-RPC 通知推过去；推送失败就结束那个连接的全部订阅，Step 和写操作照常完成。一个订阅只有订下它的连接能用 `rpc.unsubscribe` 结束。

传输放在 Host 包里，全部只绑本机：进程内（库和 CLI）；Node 上的 stdio（按行分隔的 JSON）和 HTTP POST `127.0.0.1` 的 `/__icicle/rpc`（无第三方依赖）；浏览器里，页面主线程用 `postMessage` 把请求转进 App Worker，外部 agent 经 **Relay** 进来。开发期 Relay 是 Vite 插件（ADR-0008 预留的 `vite` 包），在 dev server 上开同样的 `/__icicle/rpc` 端点，再借 Vite 的 HMR 通道（`server.ws.on` / `import.meta.hot.send` 自定义事件）转给页面；Electron 里的 Relay 在主进程，用 `MessagePort` 转给渲染进程。于是 `icicle rpc --url …` 对 Node 进程、dev server 里的页面和 Editor 里的 App 是同一种用法。Inspection Protocol 在 Node Host 上默认启用；在 Browser Host 上必须显式开启，examples 只在开发构建里开启。HTTP 端点校验 `Host` 和 `Origin` 头，拒绝非本机来源，并提供只读模式（拒绝 `write` 和 `control` 调用）。连接有终点：Host 用一个 `AbortSignal` 结束它，之后它的订阅不再被读取，调用返回 `icicle.disconnected`。

## Considered Options

- **MCP server 作为第一入口**：拒绝。agent 写类型化代码比逐个调用工具省一到两个数量级的 token；工具一多 MCP 客户端就要截断或做工具搜索；MCP 规范在 2026-07-28 这一版还有破坏性变化。协议从一开始就用 JSON-RPC 2.0、JSON Schema 2020-12 和显式 handle，以后接 MCP 只是换个外壳。
- **按 Component 自动生成一方法一工具**：拒绝。方法数随游戏膨胀；通用的 `world.*` 加 `registry.schema` 已经能覆盖任意 Component。
- **写操作排队到下一次 Step 才生效**：拒绝。spawn 拿不到 Entity，agent 只能多 Step 一次再查；而两次 Step 之间 App Thread 本来就独占 World。
- **服务端保存撤销历史**：拒绝。多个客户端（Editor 和 agent）同时连着时，谁的历史、撤到哪里都说不清；引擎算出逆操作、客户端各自保存，语义最简单。
- **页面里开 WebSocket 回连本地进程**：拒绝。页面要知道端口，生产包里也会带上连接代码；dev server 已经有一条到页面的双向通道。
- **只靠 Playwright 的 `page.evaluate`**：保留为浏览器测试的用法，不作为 agent 的主通道。agent 不必为了连一个已经开着的页面再起一个浏览器。
- **Node 上用 WebSocket**：暂不采用。Node 24 没有内置 WebSocket 服务端，要引入依赖；stdio 已经双向，HTTP 加 Change Feed 游标也够用。

## Consequences

- 每个新子系统想被 agent 或 Editor 操作，就必须注册 Inspection Method。没有方法的能力，Editor 也不能有（ADR-0020）。
- Inspection Method 是 Registry（ADR-0017）里由 `core` 定义的一个种类，id 就是方法名。第三方 Plugin 的方法放在自己的 Namespace 下，与它的 Component 注册名同一个 Namespace；`rpc`、`app`、`world`、`registry`、`schedule`、`scene`、`log`、`perf`、`render`、`physics`、`input`、`asset` 是引擎保留的 Namespace。新增同名方法在 App 构建时报错；换实现走 Override（外层优先），契约是参数与结果 schema 兼容，所以换一个物理 Backend 也能保留同一组 `physics.*` 方法。
- 错误统一为 JSON-RPC error 对象：标准码之外用 -32000 段，`data` 里一定有一个稳定的 `kind` 字符串（如 `icicle.unknown_name`），按需附 `hint`、`path`、`candidates`。TS 库抛的 `IcicleError` 带同样的字段。
- 大数据不进响应：截图写文件、只返回路径和统计；查询分页。
- 日志是带帧号、不带墙钟时间的结构化记录，同样的输入产生同样的日志，可以 diff；耗时类计数由 Host 的时钟提供，与确定的计数分开返回。
- Editor 里 Relay 的位置由 ADR-0026 修订：它是 Project dev server 上的 Vite 插件 Relay，不在 Electron 主进程；Editor 界面经页面内的 `MessagePort` 连 Page Bridge。
