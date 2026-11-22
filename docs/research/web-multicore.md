# 研究：Web 平台多核并行与 Worker 数据共享

> Ticket: icicle-game/icicle-engine#3 · 调研日期 2026-11-22 · 兼容性数据取自 `@mdn/browser-compat-data` 8.1.10（2026-11-19 发布）
> 来源以一手资料为主（HTML/ECMAScript/WebGPU spec、MDN/BCD、Chrome/Node/Unity/Godot 官方文档、gpuweb 与各 ECS 仓库源码/issue）。另有一组本机实测数据（见 §4），标注为「实测」。

## TL;DR

**一句话：** 浏览器里真正吃满多核只有一条路：`SharedArrayBuffer`（SAB）+ `Atomics`，前提是页面 cross-origin isolated。WebGPU 目前**不能**多线程共用一个 `GPUDevice`，任何 GPU 对象都不能跨 Worker 传递。所以 GPU 命令只能由**一个** Worker 串行编码；CPU 侧的并行只能花在模拟和「准备字节」上。

**线程划分建议**

| 线程 | 职责 | 理由 |
|---|---|---|
| **Main（UI 线程）** | DOM/UI、输入事件采集、`ResizeObserver`、音频/网络胶水；只把输入写进 SAB 环形缓冲（或用 `postMessage` 发出）；**永不阻塞**，也不跑 ECS | 浏览器主线程上调用 `Atomics.wait` 会抛 `TypeError`，只能用 `Atomics.waitAsync`（[MDN wait](https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/Atomics/wait)）。输入事件只在主线程上产生。 |
| **Engine/Sim Worker（协调者）** | 持有 ECS `World`，负责调度 system；只有它能做结构性变更（spawn/despawn/add/remove component）；把并行 system 以 fork-join 方式派给 Job Pool；每帧 extract 出渲染快照 | 协调者必须能用 `Atomics.wait` 阻塞地 join，所以不能放在主线程。bitECS 和 becsy 都规定结构变更走单写者加命令队列（§5）。 |
| **Job Pool Workers（`hardwareConcurrency - 2` 个左右）** | 在 SAB 列存（SoA）组件数据上并行跑无结构变更的 system 分片，结构变更写进各自的命令缓冲 | 实测在 Chrome 上 fork-join 一次空任务的中位数约 20–35µs（§4），任务粒度要 ≥ ~0.1ms 才划算 |
| **Render Worker** | 独占 `GPUDevice` 和 `OffscreenCanvas`（`transferControlToOffscreen`），读取 extract 快照，直接 `queue.writeBuffer(SAB 视图)` 上传，然后编码命令并提交 | WebGPU 对象不可序列化、不可共享（[gpuweb#354](https://github.com/gpuweb/gpuweb/issues/354)），所以一个 device 只能待在一个线程上。WebGPU 在 Worker 与 OffscreenCanvas 上已全面可用（§3）。 |

**组件数据放在哪里**
- **POD 组件**（数值、向量、实体引用）以 **SoA typed array 列** 放在 SAB 上（可用 growable SAB）。Sim、Job、Render 三类线程共享同一份内存，零拷贝。
- **非 POD 数据**（字符串、JS 对象、闭包、资源句柄）放不进 SAB，留在 Sim Worker 内。对应组件或 system 标记为「只能在协调者线程运行」（即 becsy 的 `restrictedToMainThread` 概念）。
- **渲染快照**：放在单独的 SAB 区域里，做 double/triple buffering，用 atomic index 交换。Render Worker 永远不直接读正在被写的 ECS 列（Bevy 式 extract）。
- **GPU 侧数据**（实例缓冲、indirect args、场景常量）只存在于 Render Worker 的 `GPUBuffer` 中。CPU 并行最多只能「准备好字节」。

**对引擎设计的直接含义**
1. **必须设计降级模式。** 拿不到 COOP/COEP 时（itch.io 之类第三方平台、广告和支付 iframe、Safari 不支持 `credentialless`），SAB 不可用。届时退化为 Main + 1 个 Engine Worker（sim 和 render 同线程，OffscreenCanvas 照常可用，因为它**不需要** cross-origin isolation），Job Pool 关闭。Godot 4.3 就是吃过这个亏才恢复了单线程 Web 导出（§1.4）。
2. **并行 GPU 命令录制在 Web 上不可得。** 这进一步说明 GPU-driven rendering（GPU culling、indirect draw、尽量少的 API 调用）是必选项，而不是锦上添花：WebGPU explainer 自己承认 IDL binding 比 C 调用慢得多（[explainer §3.6](https://gpuweb.github.io/gpuweb/explainer/)）。
3. **调度器的阻塞点只能放在 Worker 里。** 用同一套代码跑 Node（`worker_threads`，主线程可以 `Atomics.wait`）和浏览器时，要把「平台差异」收敛到一个 Worker 适配层（§6）。
4. **线程数不能信 `navigator.hardwareConcurrency`。** Safari 把它钳到 4 或 8（[BCD/WebKit 233381](https://webkit.org/b/233381)），Worker 池大小要可配置，并做自适应。

---

## 1. SharedArrayBuffer + Atomics 的可用前提（COOP/COEP）

### 1.1 规则
- 共享内存要求页面是 secure context **且** cross-origin isolated。可用 `self.crossOriginIsolated` 检测（Window 与 WorkerGlobalScope 都有）。[MDN SAB](https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/SharedArrayBuffer)
- 不满足时，全局的 `SharedArrayBuffer` 构造器被隐藏，用 `postMessage` 发送 SAB 会抛错。`Atomics` 对象则始终存在。[MDN SAB](https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/SharedArrayBuffer)
- SAB 不是 Transferable：`postMessage` 后接收方得到一个新的 SAB 对象，但底层是**同一个** data block。`WebAssembly.Memory({shared:true})` 也受同样的约束。[MDN SAB](https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/SharedArrayBuffer)
- Growable SAB：构造时指定 `maxByteLength`，之后可以 `grow()`，新增部分清零；**只能增长、不能缩小**（出于安全考虑）。[MDN SAB](https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/SharedArrayBuffer) 支持版本：Chrome 111 / Firefox 128 / Safari 16.4 / Node 20（BCD）。
- 获得 isolation 的经典做法是在主文档上发送 `Cross-Origin-Opener-Policy: same-origin` 和 `Cross-Origin-Embedder-Policy: require-corp`（或 `credentialless`）。[web.dev COOP/COEP](https://web.dev/articles/coop-coep)
- Isolation 还会附带两项能力：`performance.now()` 精度从 ≥100µs 提升到 5µs 级，并解锁 `performance.measureUserAgentSpecificMemory()`。[web.dev COOP/COEP](https://web.dev/articles/coop-coep)

### 1.2 对部署的影响
- **COEP `require-corp`**：所有跨源 `no-cors` 子资源（图片、脚本、iframe）必须带 CORP 头，或者以 CORS 方式加载（`crossorigin` 属性）。第三方 CDN、广告和统计脚本只要不配合就会被拦截。[MDN COEP](https://developer.mozilla.org/en-US/docs/Web/HTTP/Reference/Headers/Cross-Origin-Embedder-Policy)、[web.dev](https://web.dev/articles/coop-coep)
- **COEP `credentialless`**：跨源 `no-cors` 资源不需要 CORP 即可加载，但请求不带 cookie。[MDN COEP](https://developer.mozilla.org/en-US/docs/Web/HTTP/Reference/Headers/Cross-Origin-Embedder-Policy) 支持情况：Chrome 96 / Firefox 119 / **Safari 不支持**（BCD）。所以 Safari 上只能用 `require-corp`。
- **COOP `same-origin`**：打开的跨源窗口会进入另一个 browsing context group，双方不能互相访问，也不能 `postMessage`。OAuth 弹窗、支付弹窗、`window.opener` 类流程会受影响。[web.dev](https://web.dev/articles/coop-coep)
- 嵌入的 iframe 需要 `allow="cross-origin-isolated"`，并且整条父子链都要 isolated。[web.dev](https://web.dev/articles/coop-coep)
- 上线前可以先用 `Cross-Origin-Embedder-Policy-Report-Only` 观察会坏掉什么。[web.dev](https://web.dev/articles/coop-coep)

### 1.3 新路径：Document-Isolation-Policy（DIP）
- 只需一个响应头 `Document-Isolation-Policy: isolate-and-require-corp | isolate-and-credentialless`，就能让**单个文档**获得 crossOriginIsolated，不需要 COOP/COEP。它按 frame 生效，不要求子 frame 支持 COEP，也不限制跨源弹窗的通信。[Chrome blog](https://developer.chrome.com/blog/document-isolation-policy)
- 支持情况：Chrome/Edge 137（桌面），Chrome Android 146；Firefox 与 Safari 均不支持，BCD 将其标为 experimental。
- 它依赖 out-of-process iframe，Chromium 开发者在 intent 讨论中指出它在 Android WebView 和 iOS 上暂时无法工作。[blink-dev Intent to Ship](https://groups.google.com/a/chromium.org/g/blink-dev/c/cFuPRXcpc84)（来自搜索摘要，未逐字核对原帖）

### 1.4 托管平台现实（Godot 的教训）
- Godot 4 曾全面依赖 SAB 线程。官方事后承认「underestimated the difficulty of configuring cross-origin isolated websites」，原因是「most Web games are being published on third-party publishing platforms where the game authors may not even be able to set the required headers」。他们还提到 isolation 会让远程调用受限（「Adieu game monetization」），以及 itch.io 的方案依赖 `credentialless`，而它「not supported by Safari or Firefox for Android」。因此 4.3 恢复了单线程导出。[Godot blog: Web export in 4.3](https://godotengine.org/article/progress-report-web-export-in-4-3/)
- 单线程版本的代价：音频混音和帧率绑在一起，低端设备上会出现爆音。[同上](https://godotengine.org/article/progress-report-web-export-in-4-3/)
- 无法控制响应头时（如 GitHub Pages）的变通方案是 `coi-serviceworker`：用 Service Worker 注入 COOP/COEP。首次访问需要 reload 一次，脚本必须同源托管，可配置为先试 `credentialless` 再降级到 `require-corp`。[coi-serviceworker README](https://github.com/gzuidhof/coi-serviceworker)。Godot 的「Ensure Cross-Origin Isolation Headers」选项走的是同一思路（PWA Service Worker 注入）。[Godot blog](https://godotengine.org/article/progress-report-web-export-in-4-3/)
- Unity 6.x 的 Web 多线程同样要求 `COOP: same-origin`、`COEP: require-corp`、`CORP: cross-origin`。[Unity Web multithreading](https://docs.unity.com/en-us/engine/current/manual/platform-specific/webgl/develop/web-multithreading/intro)

**结论：** 引擎必须在运行时检查 `crossOriginIsolated`，并支持两档运行模式：isolated 时启用 SAB 和 Job Pool；非 isolated 时用 1 个 Engine Worker，或者全部放在 Main 上。开发服务器和示例部署默认带上 COOP/COEP，文档里要写清楚各平台的配置方法。

## 2. `Atomics.wait` / `Atomics.waitAsync` / `Atomics.pause`
- `Atomics.wait` 是阻塞调用，**不能在浏览器主线程上使用**；当前线程不可阻塞时会抛 `TypeError`。[MDN Atomics.wait](https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/Atomics/wait)
- `Atomics.waitAsync` 不阻塞，**可以在主线程上使用**，返回 `{async, value}`：`async=false` 时 `value` 是 `"not-equal"` 或 `"timed-out"`；`async=true` 时 `value` 是一个只会 fulfill（结果为 `"ok"` 或 `"timed-out"`）、永不 reject 的 Promise。它只接受 SAB 上的 `Int32Array` 或 `BigInt64Array`。MDN 标注为 Baseline 2025（2025-11 起全浏览器可用）。[MDN waitAsync](https://developer.mozilla.org/en-US/docs/Web/JavaScript/Reference/Global_Objects/Atomics/waitAsync)
  - 版本：Chrome 90 / **Firefox 145** / Safari 16.4 / Node 16（BCD）。MDN 列出的 spec 是 ECMAScript 2027 草案中的 `sec-atomics.waitasync`。
- `Atomics.pause()`（用于自旋等待提示）：Chrome 133 / Firefox 137 / Safari 18.4 / Node 24（BCD）。
- **Node 差异**：Node 主线程**可以** `Atomics.wait`（实测：在 Node 24.20 主线程调用 `Atomics.wait(i,0,0,10)` 返回 `"timed-out"`，没有抛错）。所以同一份调度代码在 Node 里能跑通，不代表在浏览器主线程也能跑。

**含义：** Main ↔ Engine 之间可以用 `waitAsync`（实测往返约 5–10µs，§4）或 `postMessage` 通信。所有阻塞式 join 都放在 Engine/Job Worker 里。

## 3. OffscreenCanvas 与 WebGPU 在 Worker 中

### 3.1 OffscreenCanvas
- 在主线程上对 `<canvas>` 调用 `transferControlToOffscreen()` 得到 `OffscreenCanvas`，再把它 transfer 给 Worker。[MDN OffscreenCanvas](https://developer.mozilla.org/en-US/docs/Web/API/OffscreenCanvas)
- 转移后，原 canvas 成为 placeholder：「its natural size can no longer be changed, and it cannot have a rendering context」。它的内容「is updated on the OffscreenCanvas's relevant agent's event loop's update the rendering steps」。[HTML spec §4.12.5](https://html.spec.whatwg.org/multipage/canvas.html#the-offscreencanvas-interface) 也就是说，提交节奏由 Worker 自己的 rendering update 决定。
- Worker 里有 `requestAnimationFrame`：Chrome 69 / Firefox 99 / Safari 16.4。Chrome 的嵌套 Worker 中不支持（BCD，crbug 41483010）。所以 Render Worker 必须由主线程直接创建，不能由 Engine Worker 嵌套创建。
- `transferControlToOffscreen`：Chrome 69 / Firefox 105 / Safari 16.4（BCD）。
- **OffscreenCanvas 不需要 cross-origin isolation**（它是普通的 Transferable）。降级模式下仍然可以把渲染放到 Worker 里。
- 未核实：placeholder 的呈现与主线程 DOM 绘制之间的精确同步语义（spec 片段只说在 OffscreenCanvas 所属 agent 的 update-the-rendering 中更新）。如果 UI 叠加层（DOM HUD）需要与 3D 帧严格对齐，要实测。

### 3.2 WebGPU 在 Worker / OffscreenCanvas 上
- 规范 IDL 中所有 GPU 接口都是 `[Exposed=(Window, Worker), SecureContext]`。[gpuweb spec source](https://github.com/gpuweb/gpuweb/blob/main/spec/index.bs)
- `WorkerNavigator.gpu` 与 `OffscreenCanvas.getContext("webgpu")` 支持情况（BCD）：Chrome 113 起（ChromeOS/macOS/Windows），144 起加上 Linux（仅 Intel Gen12+）；Chrome Android 121；Safari/iOS 26；Firefox 141 起部分支持（141 支持 Windows，145 起支持 Apple silicon 上的 macOS Tahoe，147 起支持更早的 macOS，Linux 和 Intel Mac 尚不支持，service worker 中也不可用）。
- 结论：凡是支持 WebGPU 的浏览器，都能在 Dedicated Worker 中用 WebGPU 并呈现到 OffscreenCanvas。

### 3.3 WebGPU 对象能否跨 Worker 传递或共享：**不能**
- WebGPU explainer：「does not _yet_ allow multithreaded use of a single `GPUDevice`」。设想中的方案是：`GPUTexture` 等句柄对象可以 `postMessage`；`GPUBuffer` 做成 `[Serializable]`，带少量共享状态；整个方案「tentatively gated on cross-origin isolation」。「同步跨线程传递对象」被列为 Unsolved（候选方案有 `SharedObjectTable`、同步 `receiveMessage`、数字 ID 导出）。[WebGPU explainer §3.6](https://gpuweb.github.io/gpuweb/explainer/)
- 现状：spec IDL 里带 `Serializable` 的只有 `GPUCompilationMessage`、`GPUCompilationInfo`、`GPUPipelineError` 这类信息对象，资源对象都不可序列化。[spec source](https://github.com/gpuweb/gpuweb/blob/main/spec/index.bs) 在 Chrome 中 `postMessage(GPUTexture)` 会抛 `GPUTexture object could not be cloned`。WG 成员 Kangz 的原话是「No WebGPU object can be transferred at the moment」。[gpuweb#4244](https://github.com/gpuweb/gpuweb/issues/4244)
- 跟踪 issue [gpuweb#354 "Create a proposal for multi-worker"](https://github.com/gpuweb/gpuweb/issues/354) 自 2019 年起一直 open。2024-02 Kangz 表示「We didn't make any progress on this as a group」，原因之一是对 Wasm 有用的版本还需要 Wasm shared-everything 之类的机制。多线程支持在 1.0 前就从 spec 中移除了。[gpuweb PR #2824](https://github.com/gpuweb/gpuweb/pull/2824)
- 2026-02，WG 拒绝了一个专门的 `GPUBufferSnapshot` 提案，理由是「we have plans to address this need with multithread support in the future」，并建议在 Chromium 中暂时用 `ImageBitmap` 跨 Worker 传 GPU 结果。提案者实测 Firefox 上该路径明显更慢，因为 Firefox 的 ImageBitmap 走 CPU 内存。[gpuweb#5549](https://github.com/gpuweb/gpuweb/issues/5549)
- **可用的 CPU→GPU 路径**：`GPUQueue.writeBuffer` 和 `writeTexture` 的数据参数类型是 `AllowSharedBufferSource`，可以**直接传 SAB 视图**。[spec source](https://github.com/gpuweb/gpuweb/blob/main/spec/index.bs) `getMappedRange()` 返回普通 `ArrayBuffer`（同上），映射内存不能和其他 Worker 共享，需要拷贝。
- 可以在多个 Worker 中各自 `requestDevice()`，但不同 device 之间的资源不互通（只能经过 ImageBitmap/CPU 中转）。对单个渲染管线来说这意义不大。

**含义：** 一个 Render Worker 独占 device，其他线程通过 SAB 准备好 instance data 和 indirect 参数的字节，Render Worker 一次 `writeBuffer` 上传。GPU-driven 设计（compute culling、`drawIndirect`/`multiDrawIndirect`）可以把单线程编码的成本压到最低。这是 Web 上唯一现实的「渲染并行」。

## 4. Worker 池与任务调度的开销量级

### 4.1 公开资料
- `postMessage` 的成本与消息复杂度强相关，大致与 `JSON.stringify` 结果的长度成正比。Surma 给出的预算：最慢的设备上，≤100KiB 能满足 100ms 响应预算，≤10KiB 不会威胁 16ms 帧预算。Transfer `ArrayBuffer`「extremely fast and independent of the size」。[Surma, Is postMessage slow? (2019)](https://surma.dev/things/is-postmessage-slow/)
- structured clone 本质上是拷贝，Chrome 早年演示中 32MB ArrayBuffer 的拷贝要数百 ms。[Chrome blog: Transferable objects](https://developer.chrome.com/blog/transferable-objects-lightning-fast)（年代较早，数量级仅供参考）

### 4.2 实测（本机，2026-11-22）
环境：Intel i5-14490F（16 逻辑核，P/E 混合），Linux；HeadlessChrome 155（页面带 COOP/COEP，`crossOriginIsolated === true`，计时精度 5µs）；Node 24.20.0。方法：自写基准，module Worker；每项取中位数和 p99；Chrome 跑 3 次，下表为数值范围。脚本未入库，方法如下所述，可以复现。

| 指标 | Chrome 155（3 次） | Node 24 |
|---|---|---|
| 新建 Worker 到收到首条消息（顺序创建，中位数） | 4.5–5.4 ms | 21 ms |
| `postMessage` 往返，小对象（中位数 / p99） | 10–15µs / 20–40µs | 10.7 / 43µs |
| `postMessage` 往返，4 MiB ArrayBuffer **clone** | ~6.0–6.2 ms / 8–9 ms | 2.3 / 6.9 ms |
| `postMessage` 往返，4 MiB ArrayBuffer **transfer** | 15µs / 4–4.8 ms | 39µs / 2.3 ms |
| 两个 Worker 之间 `Atomics.wait/notify` ping-pong 往返 | 5µs / 10µs | 3.6 / 7.4µs |
| 主线程 `waitAsync` 与阻塞 Worker 往返 | 5–10µs / 15µs | 6.6 / 22µs |
| Fork-join：协调者 Worker 派发空任务给 14 个 Worker 并 join（纯 wait/notify） | 20–35µs / 115–190µs | 20 / 96µs |
| 同上，先自旋（`Atomics.pause`，≤2000 次）再 wait | 5µs / 110–705µs | 4.2 / 273µs |

解读：
- **一次 fork-join 屏障约 25µs。** 一帧 16.6ms 里，几十个并行阶段（约 1ms 量级的开销）可以接受，几百个不行。所以并行粒度应该是「system 或 chunk 级、每个任务 ≥0.1ms」，不能是 entity 级。
- 自旋把中位数压到约 5µs，但 p99 变差且耗电。适合帧内连续阶段之间的短暂自旋，帧间空闲时必须回到 `wait`。
- 大块数据一律走 SAB 或 transfer，**不要**每帧 clone（4MiB 往返就要约 6ms）。
- Worker 创建要几 ms，池必须在启动时预热，不能按需创建。
- 局限：只测了一台 x86 桌面机和 Chromium 内核。Safari、Firefox、移动端、大小核调度下的尾延迟**未测**，应在 CI 里加跨浏览器基准。

## 5. 现有多线程 JS ECS 与引擎的做法

### bitECS（0.4.0）
- 组件存储完全由用户决定（SoA typed array、普通数组、AoS 皆可）。[bitECS README](https://github.com/NateTheGreatt/bitECS)
- 官方 Multithreading 文档的立场：「`bitECS` does not provide an explicit multithreading API」。推荐做法：组件用 **SAB 支撑的 SoA TypedArray**；用 `query(world, [...], asBuffer)` 得到 SAB 支撑的 `Uint32Array` 实体列表，再按区间切分给多个 Worker。`addEntity`/`removeEntity`/`addComponent` 等**不能在 Worker 里调用**，只能通过命令队列回传主线程执行；并行分片时必须自己保证不会有读写冲突。[bitECS docs/Multithreading.md](https://github.com/NateTheGreatt/bitECS/blob/main/docs/Multithreading.md)
- 没有公开的多线程性能数据。

### becsy（0.16.1，2026-10）
- README 的定位是「make it nearly effortless to write performant, multi-threaded code」。[becsy README](https://github.com/LastOliveGames/becsy)
- **但多线程并未实现**：`World` 构造时 `threads > 1` 会抛 `'Multithreading not yet implemented'`，`ThreadedPlan.execute()` 是空实现。[becsy src/dispatcher.ts](https://github.com/LastOliveGames/becsy/blob/main/src/dispatcher.ts)、[src/planner.ts](https://github.com/LastOliveGames/becsy/blob/main/src/planner.ts)。文档的 threading 页内容只有「TBW」。[becsy docs threading](https://lastolivegames.github.io/becsy/guide/architecture/threading)
- 可借鉴的是已经写好的**规划器**：按组件写访问把 system 归入 lane（写同一组件的 system 合并到同一 lane），组件可以声明 `restrictedToMainThread`（被强制放进 lane 0），最后按「独立性」合并到 `threads + 1` 条 lane，还有一个 replicated lane（id = -1）。[src/planner.ts](https://github.com/LastOliveGames/becsy/blob/main/src/planner.ts)。构造 `Buffers` 时会传入「是否多线程」的标志（`new Buffers(threads > 1)`，推测用于切换到 SAB，未展开核实）。

### Thyseus（TS archetypal ECS，最后提交于 2024-05）
- 0.16 重构时**放弃**了自管的共享内存（`Memory`）方案，理由是「requires too much work on our end, is the source of most of our bugs, and also makes it extremely difficult for others to contribute」。线程改为显式的 `Thread<T>`（以模块为单位），并且「How does `Thread<T>` work with systems? — It doesn't, yet.」[thyseus#55](https://github.com/JaimeGensler/thyseus/issues/55)
- 教训：在 JS 里手写一个基于 SAB 的通用内存分配器加 struct 序列化，维护成本很高。

### 原生引擎编译到 Wasm
- **Unity 6.x Web**：多线程只覆盖 native C/C++ 引擎代码和 **Burst** 编译的 job。托管 C# 线程不支持（「lack of a multithreaded garbage collection feature in WebAssembly」），GC 每帧只在帧末跑一次。[Unity docs](https://docs.unity.com/en-us/engine/current/manual/platform-specific/webgl/develop/web-multithreading/intro)
- **Godot 4.3+**：同时提供线程版（需要 isolation）和单线程版（不需要 isolation）。[Godot blog](https://godotengine.org/article/progress-report-web-export-in-4-3/)。至于哪个是默认值，本次没有直接核对 Godot 文档。
- **Bevy**：Wasm 多线程至今仍是一个 open 的跟踪 issue（2022 年创建）。[bevy#4078](https://github.com/bevyengine/bevy/issues/4078)

**共性：** 能并行的只有「POD 数据加纯计算」，结构变更与 GC 管理的对象都留在单一线程上。没有任何一个成熟的 JS ECS 交付了自动多线程调度。这块需要 icicle 自己做。

## 6. Node `worker_threads` 与浏览器 Worker 的对齐
- 构造：Node 的 `new Worker(filename | URL)` 只接受 `file:`/`data:` URL，没有 `type:'module'` 选项，模块类型由扩展名或 package.json 决定；浏览器端写作 `new Worker(url, {type:'module'})`（Chrome 80 / Firefox 114 / Safari 15，BCD）。[Node docs](https://nodejs.org/api/worker_threads.html)
- 消息：Worker 侧 Node 用 `parentPort.postMessage` / `.on('message')`，浏览器用 `self.postMessage` / `onmessage`。`MessagePort` 与浏览器实现一致（自 14.7 起继承 `EventTarget`），但 Node 中设置 `.onmessage` 会自动 `start()`。`BroadcastChannel` 是全局的。[Node docs](https://nodejs.org/api/worker_threads.html)
- SAB：Node 中 SAB 在两个线程间可见，「cannot be listed in `transferList`」。[Node docs](https://nodejs.org/api/worker_threads.html) Node 不需要 COOP/COEP（实测：`typeof SharedArrayBuffer === 'function'`）。
- Node 独有、浏览器没有：`receiveMessageOnPort`（同步取一条消息）、`markAsUntransferable`、`resourceLimits`、`setEnvironmentData`、`postMessageToThread`。[Node docs](https://nodejs.org/api/worker_threads.html) **主线程 `Atomics.wait` 可用**（实测），而浏览器主线程不可用。
- Node 24 没有全局 `Worker`（实测 `typeof Worker === 'undefined'`）。
- **对齐方式：** 定义一个很薄的 `ThreadHost` 接口（spawn(url) → {post, onMessage, terminate}，worker 侧提供 {post, onMessage}），两端各写约 20 行实现（本次基准脚本就是这么做的）。在共享层只使用两边的交集：SAB、`Atomics`、structured clone、transfer `ArrayBuffer`。规则「协调者不在主线程」同时适用于两端，这样 Node 上的测试就能覆盖浏览器的约束。

## 7. 前瞻（不影响当前设计，但值得盯）
- **TC39 Structs / Shared Structs**（含 `Atomics.Mutex`/`Condition`）：Stage 2（2024-10 推进）。它让 JS 对象级的共享内存成为可能，可以缓解「非 POD 数据只能留在单线程」的限制。[proposal-structs](https://github.com/tc39/proposal-structs)、[tc39/proposals](https://github.com/tc39/proposals)
- **Wasm Shared-Everything Threads**：Phase 1。[WebAssembly/proposals](https://github.com/WebAssembly/proposals)。gpuweb 认为它是 WebGPU 多线程的前置机制之一。[gpuweb#354](https://github.com/gpuweb/gpuweb/issues/354)
- **WebGPU multi-worker**：没有时间表（[gpuweb#354](https://github.com/gpuweb/gpuweb/issues/354)）。按 explainer 的设想，即使落地也会要求 cross-origin isolation。

## Open uncertainties
1. **Safari 与 Firefox 上的调度开销和尾延迟未测**，移动端（大小核、热降频）也未测。Safari 的 `hardwareConcurrency` 被钳到 4/8，真实可用核数未知。需要跨浏览器基准。
2. **OffscreenCanvas 帧与主线程 DOM 的同步语义**：spec 片段只说明在 OffscreenCanvas 所属 agent 的 update-the-rendering 中更新，没核实是否保证与主线程合成同帧。DOM HUD 与 3D 对齐需要实测。
3. **DIP 在 Android Chrome 146 上的实际可用性**和在 Android WebView 上的情况：BCD 记为 146，而 blink-dev 帖子说 WebView/iOS 暂不可行，后一点来自搜索摘要，未逐字核对。
4. **Firefox WebGPU 在 Linux 与 Intel Mac 上不可用**（BCD），时间表未知。对 Worker 中的 WebGPU 影响相同。
5. **主流游戏托管平台的 COOP/COEP 支持现状**（itch.io、Poki、CrazyGames、微信/抖音小游戏 WebView 等）：只拿到 Godot 文中关于 itch.io 依赖 `credentialless` 的二手描述，未逐一核实。
6. **`GPUQueue.writeBuffer` 直接从 SAB 上传时**，浏览器是否多一次中间拷贝，以及大数据量下的吞吐，未测。
7. **becsy、bitECS 都没有公开的多线程性能数据**，Thyseus 已经停止维护。没有任何可以直接引用的「JS ECS 多线程加速比」，需要自己做原型验证。
8. Surma 的 postMessage 数据来自 2019 年，Chrome 关于 transfer 的博文更早，绝对数值可能已经过时。本文 §4.2 的实测仅覆盖 Chromium 与 Node。
