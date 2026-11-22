# 研究：为 AI agent 设计的引擎形态

- Ticket：#7（map #1）
- 日期：2026-11-22
- 范围：引擎给 agent 的第一入口应该是什么（库 / CLI / MCP / 运行时检查协议），以及哪些 agent 能力应进入行走骨架（walking skeleton）。
- 写法：每条事实后面给出来源。标 **[推断]** 的是本文的推论，标 **[未核实]** 的是没能在一手资料里确认的内容。

---

## TL;DR

**第一入口：类型化的 TypeScript 库，配一个薄的 CLI。** 引擎内部有一套 BRP 风格的运行时检查协议（runtime inspection protocol，JSON-RPC 2.0），库、CLI 和将来的 MCP 都是它的调用方。MCP server 只是这套协议上的一层薄适配，不做第一入口。

理由：
1. 引擎本身是 TS 写的，开发它的 agent 天然在写 TS。Anthropic 和 Cloudflare 都发现，让模型写代码调用类型化 API，比让它逐个调用工具更省 token，链式操作也更可靠（Anthropic 的案例从约 150,000 token 降到约 2,000 token）。[Anthropic: Code execution with MCP](https://www.anthropic.com/engineering/code-execution-with-mcp)、[Cloudflare: Code Mode](https://blog.cloudflare.com/code-mode/)
2. Playwright 官方建议 coding agent 用 CLI 加 skills，因为 "CLI invocations are more token-efficient"；MCP 留给需要持久状态的 agent 循环。[playwright-mcp README](https://github.com/microsoft/playwright-mcp)
3. 工具一多 MCP 就不好用：Godot-MCP 有 386 个工具，只好自建 `search_tools`，还注明有些客户端只把约 40–80 个工具转给模型。Unreal 官方 MCP 默认把 `tools/list` 收缩成 4 个元工具（`list_toolsets`、`describe_toolsets`、`describe_tools`、`call_tool`）。[Godot-MCP README](https://github.com/yanhuifair/Godot-MCP)、[Unreal MCP 文档](https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-mcp-in-unreal-editor)
4. 可用 MCP 的人都可以用 CLI 或协议，反过来却不成立。底层协议做对了（自描述、schema、确定性 step、截图返回文件路径），MCP 适配层只要几百行。**[推断]**

**进入行走骨架的 agent 能力（必须有）：**

| # | 能力 | 最小形态 | 依据 |
|---|---|---|---|
| 1 | **引擎自己掌控时间与随机数** | `app.step(n)`，固定 `dt`；`Time` 与 `Rng` 都是 ECS 资源，不读 `performance.now()` 或 `Math.random()` | Bevy `CiTestingSetup.fixed_frame_time` 和 `TimeUpdateStrategy::ManualDuration`；three.js 只能注入猴补丁来冻结时钟 |
| 2 | **组件 schema 注册表（单一来源）** | 一份字段声明同时生成 SoA 布局、TS 类型和 JSON Schema 2020-12 | BRP `registry.schema`；MCP 的 `inputSchema`/`outputSchema` 默认方言就是 2020-12 |
| 3 | **运行时检查协议，最小方法集** | `rpc.discover`、`registry.schema`、`world.query`、`world.get_components`、`world.spawn_entity`、`world.insert_components`、`world.despawn_entity`、`app.step`、`render.screenshot` | BRP 的方法命名，见 §1.1 |
| 4 | **截图：写文件 + 返回统计** | 返回 PNG 路径、尺寸、`likelyBlank` 和 hash，不直接回传 base64 | Chrome DevTools MCP 设计原则；godot-mcp-runtime |
| 5 | **带容差的黄金图像比对** | 每像素阈值加差异像素占比上限，能在软件 Vulkan（lavapipe）上跑 | three.js e2e：`pixelThreshold=0.1`、`maxDifferentPixels=0.1%` |
| 6 | **按帧号排的脚本化输入与事件** | `[(frame, event)]` 文件驱动无头运行，到点截图或退出 | Bevy `CiTestingConfig` |
| 7 | **结构化日志 + 每帧状态 hash** | JSONL，每条带 `frame`；`world.hash()` 用于 save/load 往返和回放一致性 | Factorio FFF #270、#340 |
| 8 | **文本场景格式** | JSON，带稳定的实体与组件 ID，键和数组有确定顺序，省略默认值 | Godot TSCN |

**延后（不进骨架）：** 完整的 MCP server（含工具搜索和 skills）、完整的输入录制与回放加 desync 二分、跨浏览器的确定性（需要自带数学库）、热重载、MCP Tasks 扩展、认证。

---

## 1. 现有引擎的 agent 接口

### 1.1 Bevy Remote Protocol（BRP）：运行时检查协议的范本

- **协议**：基于 JSON-RPC 2.0。`RemotePlugin` 只提供协议本身，HTTP 传输要另加 `RemoteHttpPlugin`。[docs.rs bevy_remote 0.20.1](https://docs.rs/bevy_remote/latest/bevy_remote/)
- **地址与端口**：默认 `127.0.0.1:15702`（`DEFAULT_PORT`），启用 render 子应用时另开 `15703`。默认不发 CORS 头，可以用 `with_header` 加。[bevy http.rs](https://github.com/bevyengine/bevy/blob/main/crates/bevy_remote/src/http.rs)
- **内置方法**（原文名称）：`world.get_components`、`world.query`、`world.spawn_entity`、`world.despawn_entity`、`world.remove_components`、`world.insert_components`、`world.mutate_components`、`world.reparent_entities`、`world.list_components`、`world.get_resources`、`world.insert_resources`、`world.remove_resources`、`world.mutate_resources`、`world.list_resources`、`world.trigger_event`、`registry.schema`、`rpc.discover`。另有 `+watch` 变体，例如 `world.get_components+watch` 推送上一 tick 里新增、改变或移除的组件。[docs.rs bevy_remote](https://docs.rs/bevy_remote/latest/bevy_remote/)
- **自描述**：`rpc.discover` 返回 OpenRPC 文档。`registry.schema` 返回从类型名到 `JsonSchemaBevyType` 的映射，可按 crate 过滤。[同上]
- **扩展方式**：`RemotePlugin::default().with_method("ns/method", handler)` 注册方法，运行时也能改 `RemoteMethods` 资源。handler 是一个独占 `&mut World` 的 system。[同上]
- **教训**：组件键用的是完整 Rust 类型路径，例如 `bevy_transform::components::transform::Transform`。Bevy 0.20 把 `Tonemapping` 移到别的模块后，迁移指南要求用户同时更新场景文件里和 BRP 组件键里的类型路径。[Bevy 0.19→0.20 迁移指南](https://bevy.org/learn/migration-guides/0-19-to-0-20/)
  → **icicle 的组件名应显式声明、稳定，并带版本，不要从模块路径派生。** **[推断]**
- **还缺什么**：BRP 本身没有 `step` 和截图方法。确定性 step 与截图由另一套机制 `bevy_dev_tools::ci_testing` 提供（见 §3.1）。传闻有 `world.inspect` 系列方法（PR #25883），但没能确认它进了 0.20。**[未核实]**

### 1.2 Unreal MCP（Epic 官方，UE 5.9 文档，Experimental）

- 插件在编辑器里运行 MCP server，默认地址 `http://127.0.0.1:8000/mcp`。只支持 Streamable HTTP 和 SSE，**不支持 stdio**。状态是 Experimental。[Unreal MCP 文档](https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-mcp-in-unreal-editor)
- **工具来自反射**：在 C++ 里写 `UFUNCTION(meta = (AICallable))`，或在 Python 里加 `@toolset_registry.tool_call`，doc comment 或 docstring 直接变成 schema。元数据 `AIAccessMode`（`Read`/`Write`/`Execute`）映射到 MCP 的 `readOnlyHint`。`AIRuntimeCallable` 表示在 cooked 游戏里也暴露。[同上]
- **控制工具数量**：默认 `bEnableToolSearch = true`，`tools/list` 只返回 4 个元工具，agent 按需展开。工作流指导放在 agent skills（`AgentSkillToolset.GetSkills`）里，不塞进工具描述。[同上]
- **安全**：没有认证层，靠只绑 `127.0.0.1` 和 `Origin` 白名单防 DNS rebinding。工具调用在 game thread 上逐个执行，客户端不应并发调用。[同上]
- 对 icicle 的启示：**从组件和 system 的元数据自动生成工具，而不是手写几百个工具**；读写权限要在声明里标出来。

### 1.3 Unity MCP（官方，`com.unity.ai.assistant`，open beta）

- 结构分三层：AI 客户端经 stdio 连到 `~/.unity/relay/` 下的 relay 二进制（以 `--mcp` 启动），relay 再经 IPC（Unix socket 或命名管道）连到编辑器里的 MCP bridge，bridge 里有 `McpToolRegistry`。[Unity MCP overview](https://docs.unity3d.com/Packages/com.unity.ai.assistant@2.0/manual/unity-mcp-overview.html)
- 自定义工具可以用 attribute、接口或运行时 API 注册，编辑器启动时自动发现。外部客户端直连需要用户在 Project Settings 弹窗里批准。[同上]
- 要求 Unity 6 以上；入门博客发布于 2026-05-11。[Unity 博客](https://unity.com/blog/unity-ai-mcp-how-to-get-started)
- 内置工具的具体名称没能从一手文档拿到。**[未核实]**

### 1.4 Godot：社区 MCP（没有官方实现）

- **Erodenn/godot-mcp-runtime**：43 个工具，每个返回一个声明了 output schema 的 JSON 对象；测不出来的值返回 `null` 加警告，不做估计。`run_project` 运行时注入一个 `McpBridge` autoload，起一个只绑 localhost 的 TCP 监听，用完自动清理。截图在响应里内联一张 960×540 预览，完整 PNG 写到磁盘，并附 `stats.likelyBlank`，看不了图的调用方也能判断画面是否渲染出来。输入是批处理的动作序列，每个动作回报命中了哪个 Control、触发了哪些 signal、画面有什么变化。[README](https://github.com/Erodenn/godot-mcp-runtime)
- **yanhuifair/Godot-MCP**：30 个类别共 386 个工具。四条通路：直接读写 `.tscn`/`.tres`、Godot CLI、编辑器 bridge（TCP 9876）、运行时 bridge（127.0.0.1:9877）。提供 `runtime_freeze`、`runtime_step`（暂停状态下前进 N 帧）、`runtime_resume`，以及 `--read-only` 模式（屏蔽 223 个写工具）。[README](https://github.com/yanhuifair/Godot-MCP)
- **Coding-Solo/godot-mcp**：用得最广的基础实现，`run_project` 支持无头运行并抓取输出。[README](https://github.com/Coding-Solo/godot-mcp)
- 共同点：**暂停 → 单步 → 截图 → 检查场景树** 是 agent 验证改动的核心循环。

### 1.5 类比：Chrome DevTools MCP 与 Playwright MCP

- **Chrome DevTools MCP** 共 63 个工具，分 Input、Navigation、Emulation、Performance、Network、Debugging、Memory 等类，部分类别需要 opt-in，另有 `--slim` 模式。`take_snapshot` 从 a11y 树导出带 uid 的文本快照，文档说优先用它而不是截图。`take_screenshot` 和 `take_snapshot` 都有 `filePath` 参数，可以写文件，不必把数据放进响应。[tool-reference](https://github.com/ChromeDevTools/chrome-devtools-mcp/blob/main/docs/tool-reference.md)
- 它的**设计原则**原文：「Return semantic summaries. "LCP was 3.2s" is better than 50k lines of JSON.」「for heavy assets (screenshots, traces, videos), return a file path or resource URI, never the raw data stream.」「Give agents composable tools (Click, Screenshot), not magic buttons.」「Return actionable errors that include context and potential fixes.」「Output must be readable by machines (structured) AND humans (summaries).」[design-principles.md](https://github.com/ChromeDevTools/chrome-devtools-mcp/blob/main/docs/design-principles.md)
- **Playwright MCP** 默认用 a11y 树快照（`browser_snapshot`），坐标式操作要 `--caps=vision` 才开。能力按 `--caps` 分组按需开启。[README](https://github.com/microsoft/playwright-mcp)
- **映射到引擎** **[推断]**：引擎里对应 a11y 快照的是 **ECS 世界的结构化快照**（实体 ID、名称、关键组件）。agent 应先读结构，最后才看像素。uid 对应稳定的实体 ID。

---

## 2. MCP 当前规范（2026-07-28）里与设计有关的部分

最新修订是 **2026-07-28**，相对 2025-11-25 有破坏性变化。[MCP spec](https://modelcontextprotocol.io/specification/latest)、[changelog](https://modelcontextprotocol.io/specification/2026-07-28/changelog)

- **协议变成无状态**：去掉了 `initialize` 握手和 `Mcp-Session-Id`。每个请求在 `_meta` 里带协议版本和客户端能力，服务端必须实现 `server/discover`。要跨调用保持状态，就由服务端签发一个显式 handle，当作普通工具参数传回来。[changelog](https://modelcontextprotocol.io/specification/2026-07-28/changelog)、[tools § Stateful Tools](https://modelcontextprotocol.io/specification/2026-07-28/server/tools)
  → 引擎侧的会话（比如「我起的那个无头 world」）应设计成 `worldId` 这样的 handle。这与 BRP 风格协议天然兼容。**[推断]**
- **工具定义**：有 `inputSchema` 和可选的 `outputSchema`，未声明 `$schema` 时默认 **JSON Schema 2020-12**。2026-07-28 起允许使用任意 2020-12 关键字，`structuredContent` 可以是任意 JSON 值。若声明了 `outputSchema`，服务端**必须**返回符合它的结构化结果。[tools](https://modelcontextprotocol.io/specification/2026-07-28/server/tools)
- **结果的内容类型**：`text`、`image`（base64 加 mimeType）、`audio`、`resource_link`、嵌入的 `resource`。截图可以直接作为 `image` 内容返回，也可以用 `resource_link` 指向文件。[同上]
- **错误分两类**：协议错误（JSON-RPC error）和工具执行错误（`isError: true`）。后者应包含能让模型自行纠正的信息，客户端也**应当**把它交给模型。[同上]
- `tools/list` **应当**按确定顺序返回，这样有利于 prompt cache。列表结果带 `ttlMs` 和 `cacheScope`。[changelog](https://modelcontextprotocol.io/specification/2026-07-28/changelog)
- **已废弃**：Roots、Sampling、Logging。日志建议改走 stderr 或 OpenTelemetry；`_meta` 里规定了 `traceparent`/`tracestate` 的传递约定。Tasks 移出核心，成了扩展 `io.modelcontextprotocol/tasks`，改为轮询 `tasks/get`。[同上]
- **扩展**：Tasks、Skills over MCP、MCP Apps。[MCP spec](https://modelcontextprotocol.io/specification/latest)
- **TS SDK**：v2 拆成 `@modelcontextprotocol/server`、`client`、`core` 等包，2026-10-23 发布 2.4.0，支持 2026-07-28 和 2025-11-25 两个版本，新增 Skills over MCP（`loadSkills`）。v1 线还在维护（1.32.2）。[SDK v2.4.0 release](https://github.com/modelcontextprotocol/typescript-sdk/releases/tag/v2.4.0)
- 规范要求宿主在调用工具前取得用户同意，工具注解默认不可信。[MCP spec § Security](https://modelcontextprotocol.io/specification/latest)

**结论**：MCP 的数据模型（JSON-RPC 2.0、JSON Schema 2020-12、handle 式状态、结构化内容加图像）和 BRP 风格协议几乎可以一对一映射。只要内部协议从一开始就用 JSON-RPC 2.0 加 2020-12 schema 加显式 handle，以后加 MCP 就只是传输与命名的适配。**[推断]**

---

## 3. 工具调用 vs 写代码：入口形态的证据

| 证据 | 结论 | 来源 |
|---|---|---|
| 工具定义预加载、中间结果都要经过模型，两者都耗 token；改成「把 MCP server 呈现为 TS 文件目录，agent 写代码调用」后，示例从约 150k 降到约 2k token（98.7%） | 代码 API 优于逐个调用工具 | [Anthropic, 2025-11-04](https://www.anthropic.com/engineering/code-execution-with-mcp) |
| 「Convert the MCP tools into a TypeScript API, and then ask an LLM to write code that calls that API.」模型见过的真实 TS 远多于工具调用样例 | 同上；执行环境要沙箱化（V8 isolate） | [Cloudflare Code Mode, 2025-09-26](https://blog.cloudflare.com/code-mode/) |
| CLI 调用更省 token，避免加载大量工具 schema 和冗长的 a11y 树；coding agent 宜用 CLI 加 skills | CLI 是 coding agent 的首选 | [playwright-mcp README](https://github.com/microsoft/playwright-mcp) |
| 「More tools don't always lead to better outcomes」；用 namespacing；提供 `response_format: concise/detailed`；Claude Code 默认把工具响应限制在 25,000 token；错误信息要可操作 | 工具要少而有针对性，响应要可控 | [Anthropic: Writing tools for agents, 2025-09-11](https://www.anthropic.com/engineering/writing-tools-for-agents) |
| Unreal 用工具搜索元工具；Godot-MCP 有 386 个工具，客户端只转发约 40–80 个 | 工具多了就必须做渐进披露 | §1.2、§1.4 |
| Claude Code 最佳实践：「give it a check to run」；没有可运行的检查，agent 只能停在「看起来完成了」 | 引擎必须提供一条命令就能跑的验证（测试、截图比对） | [Claude Code best practices](https://code.claude.com/docs/en/best-practices) |

**对 icicle 的含义** **[推断]**：
- **库**是最深的入口：开发引擎的 agent 和做游戏的 agent 都在写 TS，类型签名就是文档。
- **CLI**（如 `icicle run --frames 120 --script input.json --shot out/ --hash`）把「起无头 world → 按脚本 step → 截图、hash → 退出码」封装成一次调用，是 agent 的验证循环，也是 CI 入口。
- **运行时协议**用来连接正在运行的实例（浏览器页面或无头进程），做 query、mutate 和单步。
- **MCP** 放到最后，作为协议的适配器。工具应少而深（几个通用工具加元数据驱动），不要一个组件一个工具。

---

## 4. 无头运行与确定性

### 4.1 引擎必须自己掌控时间

- Bevy 的 CI 截图测试用 `CiTestingConfig`：`setup.fixed_frame_time` 经 `TimeUpdateStrategy::ManualDuration` 固定每帧时长，`events: [(frame, event)]` 在指定帧上截图（`Screenshot`、`NamedScreenshot`、`ScreenshotAndExit`）、移动相机、退出或发自定义事件，配置文件格式是 RON。[bevy ci_testing/config.rs](https://github.com/bevyengine/bevy/blob/main/crates/bevy_dev_tools/src/ci_testing/config.rs)
- three.js 没有这种机制，e2e 测试只能**注入脚本**：用固定种子覆盖 `Math.random`，把 `performance.now`/`Date.now` 冻结为 0，接管 `requestAnimationFrame` 只跑一帧，把视频 `playbackRate` 设为 0。[three.js deterministic-injection.js](https://github.com/mrdoob/three.js/blob/dev/test/e2e/deterministic-injection.js)
- Godot 的 Movie Maker 模式（`--write-movie`、`--fixed-fps`）做非实时的离线渲染，输出帧节奏完美，与硬件快慢无关。[Godot docs](https://docs.godotengine.org/en/stable/tutorials/animation/creating_movies.html)
- → **icicle 从一开始就把 `Time`（固定步长、手动推进）和 `Rng`（带种子）做成 ECS 资源**。rAF 只是一种驱动器，`app.step(n)` 才是唯一的推进原语。这样同一套代码既能在浏览器实时跑，也能无头逐帧跑。**[推断]**

### 4.2 JS 和 WGSL 浮点的确定性边界

- ECMA-262：`Number::add`/`multiply` 等按 IEEE 754-2019 binary64 执行，`Math.sqrt` 和 `Math.fround` 是精确定义的（`fround` 用 roundTiesToEven 转 binary32）。但 `Math.sin`、`Math.exp`、`Math.atan2`、`**`（`Number::exponentiate`）等是 **implementation-approximated**：规范只推荐理想行为，实现可以有差异。[ECMA-262](https://tc39.es/ecma262/)
  → **同一浏览器、同一版本内可以确定；跨引擎（V8、SpiderMonkey、JSC）不保证一致。** 要跨浏览器确定，模拟代码就不能用这些 `Math.*`，要自带实现或查表。**[推断]**
- WGSL：「An implementation may reassociate operations」，也允许做 FMA 融合，而且「WGSL does not specify a rounding mode」。[WGSL spec §15.7](https://www.w3.org/TR/WGSL/)
  → **GPU 计算结果在不同实现和适配器之间不能逐位复现。** gameplay 状态不能依赖 GPU 回读，渲染测试必须带容差。**[推断]**
- Glenn Fiedler 指出，浮点确定性只能在同一编译器、同一指令集下有条件地实现，debug 和 release 构建之间都可能不一致。[Gaffer: Floating Point Determinism](https://gafferongames.com/post/floating_point_determinism/)、[Deterministic Lockstep](https://gafferongames.com/post/deterministic_lockstep/)

### 4.3 多线程确定性与存档往返

- Factorio FFF #415 记录了一个 2017 年引入的**线程确定性 bug**，要四个条件同时出现才会暴露。[FFF #415](https://factorio.com/blog/post/fff-415)
- Factorio FFF #340 讲了两次 desync：一次是序列化占位符用了 `nil`，导致 Lua 表的迭代顺序在各端不同；另一次是**缓存的派生状态没有存档**，读档时重算出了不同的值。[FFF #340](https://factorio.com/blog/post/fff-340)
- Factorio FFF #270：有了正确的 save/load，就能测试「存档再读档后没有可观察的变化」，回放系统也依赖这一点。[FFF #270](https://factorio.com/blog/post/fff-270)
- → 骨架里应有一个 **`world.hash()`**（对所有组件存储按实体 ID 排序后 hash），以及一个 **save → load → hash 相等**的测试。多 Worker 调度上线后，再加「1 线程和 N 线程跑同一脚本，hash 一致」的测试。这正好把 #3、#4、#10 的并行设计和确定性需求连到一起。**[推断]**

---

## 5. 截图与黄金图像比对

- three.js 的 e2e 阈值：`pixelThreshold = 0.1`（单像素误差），`maxDifferentPixels = 0.1`（最多 0.1% 的像素不同）。基准图存为 JPG（质量 95）。失败时输出 actual、expected 和 diff 三张图。CI 用 Mesa lavapipe（`VK_DRIVER_FILES=/usr/share/vulkan/icd.d/lvp_icd.x86_64.json`）配合 Chromium 参数 `--enable-unsafe-webgpu --enable-features=Vulkan --disable-vulkan-surface --ignore-gpu-blocklist`。另外有约 60 个例子因为太慢或不稳定放进了 exceptionList。[three.js test/e2e/puppeteer.js](https://github.com/mrdoob/three.js/blob/dev/test/e2e/puppeteer.js)
- Chrome 官方文档：无头 Chrome 默认禁用 GPU，Linux 上需要 `--headless=new --use-angle=vulkan --enable-unsafe-webgpu`（外加 `--enable-features=Vulkan --disable-vulkan-surface`）；可在 `chrome://gpu` 确认 WebGPU 状态；WebGPU 只在 secure context 里可用（localhost 算 secure context）。[Chrome WebGPU troubleshooting](https://developer.chrome.com/docs/web-platform/webgpu/troubleshooting-tips)、[Supercharge Web AI testing](https://developer.chrome.com/blog/supercharge-web-ai-testing)
- Node 侧有 Dawn 的绑定：npm 包 `webgpu`（dawn-gpu/node-webgpu），最新 v0.6.2，发布于 2026-10-02。[GitHub dawn-gpu/node-webgpu](https://github.com/dawn-gpu/node-webgpu)。运行时目标与无头实现的取舍归 #2 和 #9。
- godot-mcp-runtime 的截图附带 `likelyBlank` 判定。[README](https://github.com/Erodenn/godot-mcp-runtime)

**建议** **[推断]**：
1. `render.screenshot` 用 `GPUBuffer` 回读，写 PNG 文件，返回 `{path, width, height, hash, likelyBlank, meanColor}`。不返回 base64，除非调用方明确要内联预览，这与 Chrome DevTools 的原则一致。
2. 黄金图像按「适配器类别」分基准（例如 lavapipe 一套、硬件 GPU 一套），比对带容差，阈值先抄 three.js 的。
3. 比像素便宜的**语义断言**要先于图像比对：render graph 的 pass 列表、每个 pass 的 draw 和 dispatch 数、剔除后的可见实例数。它们都是结构化数据，跨 GPU 稳定，失败时也更容易定位。

---

## 6. 结构化日志、事件与回放

- MCP 已废弃协议内的 Logging，建议改用 stderr 或 OpenTelemetry，并在 `_meta` 里约定 `traceparent` 的传递。[MCP changelog](https://modelcontextprotocol.io/specification/2026-07-28/changelog)
- Chrome DevTools MCP：大数据写文件，响应只放摘要。[design-principles.md](https://github.com/ChromeDevTools/chrome-devtools-mcp/blob/main/docs/design-principles.md)
- Factorio 的 desync 报告不直接给出原因，而是把双方当时的存档都附上，靠对比状态来定位。[Factorio wiki: Desynchronization](https://wiki.factorio.com/Desynchronization)、[FFF #188](https://factorio.com/blog/post/fff-188)

**建议** **[推断]**：
- 日志统一为 JSONL：`{frame, t, level, system, event, data}`。错误信息要说明怎么修，例如「组件 `Transform` 未注册；已注册的组件有：…」。
- 骨架里的回放只做到**输入脚本加种子加固定 `dt`，可重放并得到相同 hash**。逐帧 hash 序列加二分定位第一次分歧，放到骨架之后再做。

---

## 7. 场景和预制体的文本格式（可 diff）

- **Godot TSCN**：五段（`gd_scene` 头、`ext_resource`、`sub_resource`、`node`、`connection`）。文件有 `uid://`，移动文件后引用不断。4.6 起节点有 `unique_id`，改名或移动后依然能追踪。等于默认值的属性不写，文件更紧凑。官方说它「mostly human-readable and easy for version control systems to manage」。注意编辑器保存时会**丢掉注释**，4.6 起废弃 `load_steps`。[Godot TSCN 文档](https://docs.godotengine.org/en/stable/engine_details/file_formats/tscn.html)
- **Bevy BSN**：场景是叠加在默认值上的 **patch**，只写你关心的字段。0.19 只支持代码里的 `bsn!` 宏，还没有官方的 `.bsn` 资产加载器。0.20 改了语法，场景引用要加 `@` 前缀。[Bevy 0.19](https://bevy.org/news/bevy-0-19/)、[0.19→0.20 迁移](https://bevy.org/learn/migration-guides/0-19-to-0-20/)
- Unity 的 YAML 场景和 prefab 要靠专门的合并工具（UnityYAMLMerge / Smart Merge）；本次抓取被重定向，没能读到原文。**[未核实]**

**建议** **[推断]**：用 JSON（agent 和 JSON Schema 都原生支持），格式要点如下：
1. 实体用稳定的字符串 ID，组件用注册名，不用 TS 类名或模块路径。
2. 键排序固定，实体按 ID 排序，保证同一状态序列化结果逐字节相同，diff 最小。
3. 默认值省略（借鉴 TSCN 和 BSN 的 patch 语义）。
4. 文件头带 `format` 版本号。
5. 场景文件的 JSON Schema 由组件注册表自动生成。agent 写场景时就能先做 schema 校验，再加载。

---

## 8. 组件 schema 反射

- BRP：`registry.schema` 依赖 Rust 的 `Reflect`。`world.query` 加 `"option": "all"` 返回所有可反射的组件；`strict` 模式下遇到不可反射的组件直接报错。[docs.rs bevy_remote](https://docs.rs/bevy_remote/latest/bevy_remote/)
- Unreal：反射元数据（`AICallable`、`AIAccessMode`）加 doc comment 生成工具 schema。[Unreal MCP 文档](https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-mcp-in-unreal-editor)
- TS 在运行时没有类型信息，**schema 必须是运行时值**。可选方案：
  - Zod 4 的 `z.toJSONSchema()` 默认输出 draft-2020-12，也支持 draft-07、draft-04、openapi-3.0，循环引用默认用 `$defs` 拆开。[Zod docs (ctx7 /colinhacks/zod)](https://github.com/colinhacks/zod/blob/main/packages/docs/content/json-schema.mdx)
  - 自定义的轻量字段 DSL（例如 `{ x: f32, y: f32, tint: vec4 }`）。

**建议** **[推断]**：ECS 组件用**自定义字段 DSL**。原因是 SoA 存储本来就要知道 `f32`、`u32`、`vec3` 这样的布局信息，同一份声明就能派生 TS 类型（类型推导）、TypedArray 布局和 JSON Schema 2020-12，热路径不经过验证库。Zod 一类库只用在协议和 CLI 参数这种冷路径上，用不用都行。具体形态由 #11（ECS 内核）决定。

---

## 9. 让 agent 易于开发引擎本身

| 做法 | 依据 |
|---|---|
| **每次改动都有可运行的检查**：单测、类型检查、lint，再加无头截图比对，都是一条命令；`AGENTS.md` 里写清楚「如何跑单个测试文件」 | [Claude Code best practices](https://code.claude.com/docs/en/best-practices)：「give it a check to run」，并举例写 `pnpm vitest run path/to/file.test.ts` |
| **深模块，接口小而稳定**：每个包只从 `index.ts` 导出公共 API，内部自由重构 | Ousterhout《A Philosophy of Software Design》中的 deep module 概念（书，没有在线一手链接）；本仓库已加载 `codebase-design` skill |
| **类型就是文档**：公共 API 完整标注类型并写 TSDoc；Code Mode 和 Unreal 都把 doc comment 直接变成 agent 看到的 schema | [Cloudflare Code Mode](https://blog.cloudflare.com/code-mode/)、[Unreal MCP](https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-mcp-in-unreal-editor) |
| **错误信息可操作**：说明上下文和怎么修 | [Anthropic tools](https://www.anthropic.com/engineering/writing-tools-for-agents)、[Chrome DevTools MCP 原则](https://github.com/ChromeDevTools/chrome-devtools-mcp/blob/main/docs/design-principles.md) |
| **结果有两种形态**：机器读结构化数据，人读摘要 | 同上 |
| **工作流写进 skills**，不塞进 API 或工具描述 | Unreal `AgentSkillToolset`；MCP Skills 扩展；TS SDK 2.4 的 `loadSkills` |
| **测试循环要快**：纯 ECS 和逻辑测试不碰 GPU（Node 下毫秒级）；GPU 测试单独分层，可以在 lavapipe 上跑 | three.js CI 实践 **[推断]** |

---

## 10. 安全

- Unreal MCP：没有认证，只绑 `127.0.0.1`，靠 `Origin` 白名单防 DNS rebinding；文档明确提醒 cooked 游戏里暴露的工具并不是只读的。[Unreal MCP](https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-mcp-in-unreal-editor)
- BRP：默认绑 localhost，默认不发 CORS 头。[bevy http.rs](https://github.com/bevyengine/bevy/blob/main/crates/bevy_remote/src/http.rs)
- Godot-MCP：`--read-only` 模式。[README](https://github.com/yanhuifair/Godot-MCP)
- MCP 规范：服务端**必须**校验输入、做访问控制和限流。[tools § Security](https://modelcontextprotocol.io/specification/2026-07-28/server/tools)

**建议** **[推断]**：检查协议只在开发构建里启用（构建开关），只绑 localhost，校验 `Origin`，方法声明 `access: read | write | execute`（照搬 Unreal），并提供只读模式。浏览器内的实例只经 `window.__icicle` 或 `postMessage` 暴露，由 Playwright 或 CDP 驱动，不在页面里开监听端口。

---

## 11. 第一入口的取舍矩阵

| 入口 | 优点 | 缺点 | 定位 |
|---|---|---|---|
| **TS 库**（`@icicle/*`） | 最深的接口；agent 直接写代码，token 效率最高；类型即文档；同时服务开发引擎和做游戏 | 不能直接连运行中的实例 | **第一入口** |
| **CLI**（`icicle run/step/shot/inspect/schema`） | 一条命令完成验证循环；CI 和 agent 共用；输出可以是 JSON | 每次调用冷启动 | **骨架内**，是库的薄包装 |
| **运行时检查协议**（JSON-RPC 2.0，BRP 风格） | 能连运行中的实例；自描述（`rpc.discover`、`registry.schema`）；是 CLI 和 MCP 的共同底座 | 要做传输层（浏览器内 vs Node） | **骨架内**，先做进程内调用，再接一种传输 |
| **MCP server** | 任何 MCP 客户端零配置可用；2026-07-28 版无状态，和协议同构 | 工具多时 token 成本高；规范仍在快速变化（这一版就有破坏性改动） | **骨架之后**，作为协议的适配器 |

**行走骨架里 agent 接口的最小可验收标准** **[推断]**：一条 CLI 命令无头启动一个 2D/3D 同场景的 world，固定 `dt` 跑 N 帧，在第 K 帧截图（写 PNG 并返回统计），输出 `world.hash()`，和黄金图像在容差内一致，退出码 0。`rpc.discover` 列出所有方法，`registry.schema` 返回所有组件的 JSON Schema 2020-12。

---

## Open uncertainties

1. **浏览器内实例的传输方式**：走 Playwright 或 CDP 的 `page.evaluate` 调 `window.__icicle.rpc(...)`，还是在 Worker 里开 WebSocket 回连本地进程？取决于 #2（无头实现）和 #9（运行时目标）。Dawn 的 Node 绑定（`webgpu@0.6.2`）能否稳定支撑骨架的 GPU-driven 管线（indirect、计算剔除），本次没有验证。**[未核实]**
2. **lavapipe 或 SwiftShader 上 WebGPU 的功能覆盖**（例如 `indirect-first-instance`、timestamp query），会直接影响 CI 里能跑哪些 GPU 测试。归 #2。**[未核实]**
3. **跨浏览器确定性是否算需求**：如果只要求同一浏览器同一版本内确定，`Math.*` 可以照常用；如果要做 lockstep 或跨端回放，就要自带数学库。建议归 #9 或 #11 决定。
4. **多 Worker 调度下的确定性**：system 并行时，命令缓冲（commands）合并顺序和实体 ID 分配必须确定，否则 hash 测试会抖动。归 #4、#10、#11。
5. **Unity MCP 内置工具名单**和 **Smart Merge 原文**没能抓到。不影响结论。
6. **BRP 的 `world.inspect`**（PR #25883）是否已合并进 0.20，没能确认。
7. **MCP 规范还在变**：2026-07-28 这一版就有破坏性变化（去掉了会话和 initialize），这也是 MCP 不应做第一入口的理由之一。适配层要跟着 TS SDK v2 走，并兼容 2025-11-25。
8. 文中的效率数字（Anthropic 的 98.7%，Playwright 关于 CLI 更省 token 的说法）都是厂商自己的案例或说法，没有独立基准。
