# WebGPU 上的 GPU 计时与呈现帧率

问题：在本仓库用到的三种 WebGPU 实现上（Electron 45 的 Chromium、Playwright 的 Chromium、gpu-node 层的 dawn.node），怎样测 GPU 帧时间和实际呈现帧率；不支持时怎么降级；主流引擎的统计叠层显示哪些数字。

调研日期 2026-11-23。版本：Electron 45.4.1（Chromium 156.0.8078.100）、Playwright 1.65.1 的 Chrome for Testing 159.0.8154.6、`webgpu`（dawn.node）0.6.2。实测机器：Intel Arc B580（Mesa 26.0.8 Vulkan）、lavapipe（llvmpipe）、SwiftShader；无显示器，Chromium 与 Electron 都是 headless。复现脚本和原始结果在 [`gpu-timing-experiment/`](gpu-timing-experiment/)。

## 结论

1. **三种宿主都能直接用 `timestamp-query`，不需要任何开关。** 本机上 dawn.node（lavapipe 和硬件）、Playwright Chromium（硬件和 SwiftShader）、Electron 45（硬件和 SwiftShader）的 adapter 都报告 `timestamp-query`。`allow_unsafe_apis` 与它无关。引擎的 `createGpuSession` 已经把 adapter 的全部 feature 都加进 `requiredFeatures`，所以设备上已经开着这个 feature。
2. **默认会量化到 2^16 ns = 65.536 µs。** 关掉量化的办法：Chromium/Electron 用 `--enable-unsafe-webgpu`、`--enable-webgpu-developer-features` 或 `--disable-dawn-features=timestamp_quantization`；dawn.node 用 `webgpu.create(["disable-dawn-features=timestamp_quantization"])`。现状如下：
   - 测试配置下的 Playwright Chromium 带 `--enable-unsafe-webgpu`，不量化。
   - Editor 用真实 GPU 跑时，只有设了 `ICICLE_EDITOR_UNSAFE_WEBGPU=1` 才加这个开关，所以默认量化。用 SwiftShader 跑测试时会加，不量化。
   - dawn.node 默认量化。
3. **帧时间够用，单个小 pass 不够用。** 整帧几毫秒的 GPU 时间，量化误差在 ±0.07 ms 以内。而 B580 上很多 pass 只有几十微秒，量化后要么读成 0，要么读成 65.5 µs。要做逐 pass 细分，就得关掉量化。
4. **读回要异步，并用环形槽位。**
   - 每帧在自己的槽位里写一对时间戳，用 `resolveQuerySet` 解析，再拷到 `MAP_READ` 缓冲，然后 `mapAsync`。
   - `resolveQuerySet` 的目标偏移必须是 256 的倍数。实验里第一次就是在这里报的错。
   - 结果一般晚 1 帧到，GPU 吃紧时晚 2～3 帧以上。槽位还被占着的那一帧就不计时。
5. **Web 平台没有画布的「呈现时间」回调。** WebGPU 规范没有，HTML 的 rAF 也没有。三个信号各自的含义：
   - rAF 的时间戳是「这一帧开始更新渲染」的时刻，不是上屏时刻。
   - `onSubmittedWorkDone` 表示这批 GPU 工作做完了，也不是上屏时刻。
   - 实测在 GPU 吃紧时（每帧 39 ms），headless Chromium 的 Worker rAF 仍按 60 Hz 触发，提交的帧在队列里越积越多，submit 到完成的延迟涨到 1.3 s。所以 rAF 频率不能当作呈现帧率。
6. **推荐的「呈现帧率」是一个滑动窗口量：窗口内完成的帧数（按 `onSubmittedWorkDone`）除以窗口时长。** 在 GPU 吃紧的实验里，它和 GPU 吞吐吻合：25.7～25.9 fps，而 1000/38.8 ms ≈ 25.8。再加上「在途帧数 ≥ 2 时本帧不提交渲染」的背压，rAF 驱动下实际提交的帧率就等于完成帧率，延迟也不会堆积。合成器丢帧这类上屏之后的损失，程序拿不到；需要人工核对时，可以用 Chromium 的 `--show-fps-counter`。
7. **不支持 `timestamp-query` 时，GPU 时间显示为「—」，不要拿 `onSubmittedWorkDone` 的延迟顶替。** 平凡帧里这个延迟也有 1～3 ms，里面混着 IPC 和排队时间。呈现帧率和 CPU 帧时间不依赖这个 feature，照常显示。
8. **主流引擎的叠层大多同时显示 FPS、CPU 帧时间和 GPU 帧时间（毫秒），并按时间窗口平均；FPS 的定义各家不同。**
   - Godot 视口里的 FPS 是 1000 / GPU 时间，是一个估计值。
   - Babylon 的「Absolute FPS」是 1000 / 帧总耗时，帧率面板另外显示 `engine.getFps()`。
   - Unity、Unreal 的 FPS 是实际帧率。

## 1. `timestamp-query` 的可用性与量化

### 规范怎么说

- 这是可选 feature，开启后，`GPURenderPassDescriptor` 和 `GPUComputePassDescriptor` 可以带 `timestampWrites: { querySet, beginningOfPassWriteIndex?, endOfPassWriteIndex? }`。两个下标至少给一个，且不能相等；querySet 的类型必须是 `"timestamp"`（[WebGPU §20.4](https://gpuweb.github.io/gpuweb/#timestamp)）。
- 时间戳的语义：值以纳秒为单位、写成 64 位无符号整数，「Timestamp values are implementation-defined」。物理设备偶尔会重置计数器，可能出现负的差值，这类点「can safely be discarded」（§20.4）。
- 精度：「their precision must be reduced」。当前队列时间戳要经过 `coarsen time`，而且 `crossOriginIsolatedCapability` 固定为 false。原因是设备时间线运行在多个 origin 共享的进程里，COOP/COEP 起不到隔离作用（§20.4、§2.1.7.2）。按 HR-Time 的规定，这相当于 100 µs 级别的粗化。
- `resolveQuerySet` 的校验：目标缓冲要有 `QUERY_RESOLVE` 用途，`destinationOffset` 必须是 256 的倍数，并且 `destinationOffset + 8 × queryCount ≤ size`（[§13.6](https://gpuweb.github.io/gpuweb/#dom-gpucommandencoder-resolvequeryset)）。一个 querySet 的 `count ≤ 4096`。
- 规范只允许在 pass 的首尾写时间戳。pass 内部写时间戳是 Chromium 的实验 feature `chromium-experimental-timestamp-query-inside-passes`，只在 unsafe 模式下暴露（见下）。

### Chromium / Dawn 的实现

- **Dawn 默认量化。** 设备默认打开 `timestamp_quantization` toggle（[Adapter.cpp](https://dawn.googlesource.com/dawn/+/refs/heads/main/src/dawn/native/Adapter.cpp) 中的 `deviceToggles.Default(Toggle::TimestampQuantization, true)`）。量化掩码是 `kTimestampQuantizationMask = 0xFFFF0000`，注释写的是「granularity of ~0.1ms」（[Constants.h](https://dawn.googlesource.com/dawn/+/refs/heads/main/src/dawn/common/Constants.h)）。所以实际粒度是 65 536 ns，比规范说的 100 µs 细。
- **量化和换算是 `resolveQuerySet` 里额外加的一个 compute 步骤。** 如果 GPU 的计时周期不是 1 ns，或者需要量化，Dawn 会在 `resolveQuerySet` 时编码一次 `EncodeTimestampsToNanosecondsConversion`（[CommandEncoder.cpp](https://dawn.googlesource.com/dawn/+/refs/heads/main/src/dawn/native/CommandEncoder.cpp)）。这是每次 resolve 都要付的固定开销，和 query 数量关系不大。这是由此推出的结论，没有单独测过。
- **Chromium 在 GPU 进程里决定是否量化。** [`webgpu_decoder_impl.cc`](https://chromium.googlesource.com/chromium/src/+/main/gpu/command_buffer/service/webgpu_decoder_impl.cc) 里，`safety_level() == kSafe` 时强制打开 `timestamp_quantization`，否则强制关掉。[`dawn_instance.cc`](https://chromium.googlesource.com/chromium/src/+/main/gpu/command_buffer/service/dawn_instance.cc) 的取值规则是：
  - `--enable-unsafe-webgpu` 对应 `kUnsafe`；
  - `--enable-webgpu-developer-features` 或 experimental features 对应 `kSafeExperimental`；
  - 都没有时是 `kSafe`。
  另外，`gpu_preferences.disabled_dawn_features_list`（即 `--disable-dawn-features=`）会传给设备，本机实测它也能关掉量化。
- **`TimestampQuery` 属于「安全」feature。** 它和 `IndirectFirstInstance`、`ShaderF16` 在同一组，默认暴露。`ChromiumExperimentalTimestampQueryInsidePasses`、`MultiDrawIndirect` 和 `ChromiumExperimentalSamplingResourceTable` 只在 `kUnsafe` 下暴露（同一文件的 `IsFeatureExposed`）。顺带一提：这意味着 Electron Editor 默认不带 unsafe 时，引擎的 Capability Tier 拿不到 T2。
- **历史。** Chrome 120/121 的发布说明写过，timestamp query 量化到 100 µs，用 WebGPU Developer Features 可以关掉；当时 feature 本身还需要 unsafe 开关（[New in WebGPU 120](https://developer.chrome.com/blog/new-in-webgpu-120)、[121](https://developer.chrome.com/blog/new-in-webgpu-121)）。现在的实现见上面两条：粒度是 65.536 µs，feature 不再需要开关。

### 本机实测

实验内容：一个命令编码器里放 1024² 全屏三角形的 render pass 和 65 536 线程的 compute pass，各用 4 种负载、各重复 4 次，每个 pass 都带 `timestampWrites`，一次 resolve 后读回。在所有非零值中统计最少的末尾零比特数。

| 宿主与开关 | adapter | `timestamp-query` | 末尾零比特 | B580 上 render k=1 的实测 |
|---|---|---|---|---|
| dawn.node 默认 | Intel B580 / llvmpipe | 有 | 16（65.536 µs） | 65.5 / 0 / 0 / 0 µs |
| dawn.node `disable-dawn-features=timestamp_quantization` | 同上 | 有 | 0（ns） | 28.4 / 23.4 / 23.3 / 23.4 µs |
| dawn.node `enable-dawn-features=allow_unsafe_apis` | llvmpipe | 有 | 16 | 不影响量化 |
| Chromium 159 测试开关（带 `--enable-unsafe-webgpu`） | B580 / SwiftShader | 有，另有 inside-passes | 0 | 32.7 / 26.4 / 26.3 / 26.3 µs |
| Chromium 159 不带 unsafe | B580 | 有 | 16 | 0 / 65.5 / 65.5 / 65.5 µs |
| Chromium 159 + `--enable-webgpu-developer-features` | B580 | 有 | 0 | 与 unsafe 相同；adapter `description` 也不再脱敏 |
| Electron 45 Editor 默认（无 unsafe） | B580 | 有 | 16 | 量化 |
| Electron 45 `ICICLE_EDITOR_UNSAFE_WEBGPU=1` / SwiftShader 测试开关 | B580 / SwiftShader | 有，另有 inside-passes | 0 | 不量化 |
| Electron 45 + `--disable-dawn-features=timestamp_quantization`（无 unsafe） | B580 | 有 | 0 | 不量化，也不暴露 unsafe feature |

其他观察：

- 每组测得的值都是单调的，没有出现 0，页面主线程和 Worker 的结果一样。
- 第一次 pass 普遍偏大，即冷启动，后面才稳定：B580 上 render k=256 稳定在 1454 µs，抖动小于 0.1 µs。
- SwiftShader 和 llvmpipe 也报告了这个 feature，时间是 CPU 光栅化的真实耗时。CI 走 SwiftShader 也能测到数值，只是没有性能意义。

## 2. `timestampWrites` 的用法、开销与读回

### 用法

- **整帧。** 有两种写法。
  - 第一个 pass 写 `beginningOfPassWriteIndex`，最后一个 pass 写 `endOfPassWriteIndex`。
  - Babylon.js 的做法：在帧开头和帧末尾各编码一个**空 compute pass**，专门用来打时间戳（[webgpuTimestampQuery.ts](https://github.com/BabylonJS/Babylon.js/blob/master/packages/dev/core/src/Engines/WebGPU/webgpuTimestampQuery.ts) 里的 `WebGPUDurationMeasure.start/stop`）。这样夹在中间的 copy 也算在内。本仓库的 Render Graph 有 `copy` 类 pass，它没有 pass descriptor，写不了 timestampWrites，所以这种写法更合适。
- **逐 pass。** 每个 raster/compute pass 分配一对下标，即 `2 × pass 数` 个 query，单个 querySet 上限 4096。本仓库的 Render Graph 每帧用一个编码器、提交一次（`packages/gpu/src/render-graph.ts` 的 `beginRenderPass`/`beginComputePass` 处），给每个 pass 的 descriptor 加上 `timestampWrites` 就行。
- **只能算同一次 submit 内的差值。** 跨 submit 的差值会把 CPU 空闲时间也算进去。纹理页、几何池这类单独的 submit 不计入帧时间。
- **要过滤异常差值。** 负值、0、离谱的大值都丢掉，规范明确允许出现这些值。

### 开销

- 规范没有规定开销，这里也没有单独测启用和不启用的差别。
- 实测：给每个 pass 都加了 timestampWrites 后，B580 上测出的 pass 时间仍然稳定。
- 每次 resolve 有一个固定的 Dawn 换算 compute 步骤，见 §1。
- Babylon 的做法是同时只允许一个整帧测量在途，读回期间的帧不计时（`_measureDurationState` 状态机）。这说明主流做法是用「采样」来控制开销，而不是每帧都测。

### 读回延迟（实测）

| 场景 | 数值 |
|---|---|
| 单次小 resolve + `mapAsync`，从 submit 起算，Chromium/Electron 上的 B580 | p50 约 2.3～2.6 ms |
| 同上，dawn.node 上的 B580 | p50 约 0.2 ms |
| 同上，SwiftShader / llvmpipe | 约 13 ms / 4.6 ms |
| rAF 帧循环、3 槽环形，GPU 不吃紧 | 结果晚 1 帧（个别 2 帧）到 |
| 每帧 GPU 约 39 ms，GPU 吃紧 | headless Chromium 晚 4～68 帧，且 107/120 帧因槽位被占而不计时；Electron 晚 3～7 帧 |

最佳实践，综合规范约束、Babylon 的做法和实测：

- 用 N 个槽位（建议 3）的环形缓冲：一个 `QUERY_RESOLVE | COPY_SRC` 缓冲，每槽占 256 字节对齐的一段；每槽一个 `COPY_DST | MAP_READ` 读回缓冲。
- 每帧只在空闲槽位上计时；`mapAsync` 返回后再释放槽位。槽位全忙就跳过这一帧，不阻塞，也不新建缓冲。
- 显示值取约 1 秒窗口的均值或中位数（Babylon 用 `lastSecAverage`，Godot 视口取历史缓冲的平均）。这样 65.5 µs 量化带来的单样本误差也会被平均掉。这一条是推断：起止点相对量化格的相位是随机的，均值大体无偏。

## 3. 不支持时的降级

- 用 `adapter.features.has("timestamp-query")` 判断，结果在 GPU 会话建立时就定了。没有这个 feature 时，带 `timestampWrites` 的 pass 会产生校验错误，所以编码前必须先看设备上有没有这个 feature。
- 不支持时，GPU 帧时间显示为「—」或不可用，不要拿别的量顶替。
  - `onSubmittedWorkDone` 从 submit 到完成的延迟里混着排队时间和进程间通信。平凡帧（GPU 只花 0.036 ms）在 Chromium/Electron 上 p50 也有 1～3 ms；GPU 吃紧时，它反映的是积压的队列长度。
  - 它可以当「GPU 侧延迟」的上界看，但不是 GPU 帧时间。
- CPU 帧时间（`performance.now()` 前后差）和呈现帧率（§4）不依赖这个 feature，照常显示。
- `performance.now()` 的粒度：在 cross-origin isolated 的页面和 Worker 里实测是 5 µs，dawn.node 下约 0.03 µs。
- 本仓库三种宿主都支持这个 feature，所以降级分支只在外部浏览器或其他 GPU 上才会走到。

## 4. Worker + OffscreenCanvas 下的「实际呈现帧率」

### 三个信号的含义

- **rAF 时间戳。** 在 `DedicatedWorkerGlobalScope` 里，只要它的 owner set 中有 Document，rAF 就能用（[HTML: animation frames](https://html.spec.whatwg.org/multipage/imagebitmap-and-animations.html#animation-frames)）。回调拿到的是「update the rendering」开始时的 `now`，它和 vsync 对齐，代表浏览器在什么时候请你画下一帧，不代表画面什么时候上屏。WebGPU 规范只在「update the rendering of that dedicated worker」这一步让当前纹理过期并交给画布（[§21.3](https://gpuweb.github.io/gpuweb/#abstract-opdef-updating-the-rendering-of-a-webgpu-canvas)），没有任何呈现完成的回调。
- **`onSubmittedWorkDone()`**：「resolves once this queue finishes processing all the work submitted up to this moment」（[§19.2](https://gpuweb.github.io/gpuweb/#dom-gpuqueue-onsubmittedworkdone)）。它表示 GPU 做完了这批工作，不包括合成和上屏。同一队列上的多个调用按调用顺序 resolve。
- **呈现回调**：WebGPU 和 HTML 里都没有给画布用的这种回调（`requestVideoFrameCallback` 只用于 `<video>`）。Chromium 的 `--show-fps-counter` 会画一个显示合成器帧率的 HUD（[cc/base/switches.cc](https://chromium.googlesource.com/chromium/src/+/main/cc/base/switches.cc)），只能用来人工核对，程序读不到。

### 实测（headless，60 Hz 虚拟 vsync）

| 场景 | rAF 间隔 | submit→完成 | 完成帧率（窗口计数） | GPU 帧时间（时间戳） |
|---|---|---|---|---|
| Chromium 159，GPU 轻 | 16.665 ms | p50 3.1 ms | 60.0 | 0.036 ms |
| Chromium 159，GPU 每帧约 39 ms | **仍为 16.665 ms** | p50 706 ms、最大 1.3 s（不断积压） | **25.7** | 38.8 ms |
| Electron 45，GPU 每帧约 39 ms | p50 16.67、p90 83 ms、最大 100 ms（成批节流） | p50 233 ms、最大 332 ms | **25.9** | 38.9 ms |
| SwiftShader Chromium，GPU 每帧约 45 ms | 16.665 ms | 最大 1.47 s | 21.7 | 44.6 ms |

要点：

- **rAF 频率不等于呈现帧率。** GPU 跟不上时，headless Chromium 的 Worker rAF 完全没有背压。Electron 有节流，但节流是成批发生的。
- **完成帧率与 GPU 吞吐吻合。** 前提是用窗口计数，而不是看相邻两次完成的间隔：`onSubmittedWorkDone` 的回调会成批到达（Electron 中相邻间隔的 p50 是 0.04 ms），逐帧间隔没有意义。
- 局限：没有真实显示器，所以没有验证真实 vsync 和合成器丢帧。Windows 和 macOS 也没有测。

### 推荐做法

- **呈现帧率。** 在 1 秒滑动窗口里数「写入画布的帧」中 `onSubmittedWorkDone` 已 resolve 的个数，除以窗口时长。显示时标明它是「完成帧率」。
- **背压。** 在途帧（已提交、未完成）达到 2 时，本次 rAF 不提交渲染。这样 rAF 实际触发渲染的频率就等于完成帧率，输入到画面的延迟也不会像实验里那样涨到秒级。这是推荐，不是现状：目前 `drive()` 每次 rAF 都会 Step。是否把渲染和 Step 解耦，属于引擎的决策。
- **同时显示 rAF 帧率。** 它代表「被要求的帧率」，两者不一致就说明 GPU 是瓶颈。

## 5. 主流引擎的统计叠层

| 引擎 | 叠层 / 命令 | 显示的数字 |
|---|---|---|
| Unity | Game 视图的 Statistics 窗口（[文档](https://docs.unity.com/en-us/engine/current/manual/analysis/graphics-performance-profiling/profiling/rendering-statistics)） | Hardware：FPS、Global Frametime、GPU Frametime、CPU Main Thread 与 Render Thread 的占比。Scene：Triangles、Vertices、SetPass Calls、Draw Calls 及其细分。另有 Memory 和 Animation/Meshes 计数。 |
| Unreal | `stat fps`、`stat unit`（[文档](https://dev.epicgames.com/documentation/en-us/unreal-engine/stat-commands-in-unreal-engine)） | `stat fps` 显示 FPS。`stat unit` 显示 Frame、Game、Draw、RHIT、GPU（ms）和 DynRes。`stat unitgraph` 画成曲线，`stat gpu` 按 pass 列出 GPU 时间。 |
| Godot 4 | 3D 视口 View → View Frame Time，以及 View Information（[源码 node_3d_editor_viewport.cpp](https://github.com/godotengine/godot/blob/master/editor/scene/3d/node_3d_editor_viewport.cpp)） | `CPU Time: x ms`、`GPU Time: x ms`、`FPS: n`，都取历史缓冲的平均。**FPS = 1000 / GPU 时间**，是估计的上限，不是实际帧率。另显示 Objects、Primitives、Draw Calls。 |
| Bevy 0.20 | `FrameTimeDiagnosticsPlugin`、`FpsOverlayPlugin`、`RenderDiagnosticsPlugin`（[docs.rs](https://docs.rs/bevy/latest/bevy/render/diagnostic/struct.RenderDiagnosticsPlugin.html)） | 显示 FPS、frame_time（ms）、frame_count。`RenderDiagnosticsPlugin` 给出每个渲染 pass 的 CPU/GPU 时间和管线统计，但 GPU 计时「only on Vulkan and DX12」，在 WebGPU 上只记 CPU 时间。 |
| Babylon.js | Inspector 的 Statistics 面板（[源码 statisticsTabComponent.tsx](https://github.com/BabylonJS/Babylon.js/blob/master/packages/dev/inspector/src/components/actionTabs/tabs/statisticsTabComponent.tsx)） | FPS（`engine.getFps()`）。Count：网格、活动网格、索引、面、骨骼、粒子、Draw calls、灯光、顶点、材质、纹理。Frame steps duration（上一秒均值）：Absolute FPS（1000 / 帧总耗时）、各阶段 ms、Frame total、Inter-frame、**GPU Frame time** 与其平均值；WebGPU 上用上面的空 compute pass 时间戳实现。另有 System info。 |

共同点：

- 都同时给 FPS 和毫秒数，并按时间窗口平均。
- GPU 时间都单独成项，拿不到时不显示，也不拿别的量顶替。
- 计数类数字（draw calls、三角形）总是放在旁边。
- FPS 的定义各家不同：有实际帧率，也有用帧时间反推的估计值。叠层上应当写明是哪一种。

## 对本仓库的建议

1. **Inspection 数据。** GPU 会话或 Render Graph 采集以下数据，作为 Inspection Method 暴露：
   - 整帧 GPU 时间：用首尾两个空 compute pass 打时间戳；
   - 逐 pass GPU 时间：可选；
   - CPU 帧时间；
   - rAF 帧率；
   - 完成帧率。
   不支持 timestamp-query 时，GPU 字段为空，不填 0。
2. **读回。** 3 槽环形，槽位全忙就跳过这一帧，结果按 1 秒窗口聚合，丢弃负值、0 和离群值。
3. **量化。** 叠层只显示整帧时间时，可以不管量化。要做逐 pass 细分的话，Editor 主进程可以无条件追加 `--disable-dawn-features=timestamp_quantization`：Editor 只加载本地 dev server，不需要防跨站计时攻击；这个开关也不会把 unsafe feature 一起打开。
4. **gpu-node 测试。** 测试只断言「有值、非负、单调」，不断言具体时长。需要细粒度时，在 `createNodeGpu` 里加 `disable-dawn-features=timestamp_quantization`。
5. **呈现帧率。** 叠层上标「完成帧率」，同时显示 rAF 帧率。在途帧背压另作决策。

## 来源

- W3C WebGPU 编辑稿 <https://gpuweb.github.io/gpuweb/>：§2.1.7.2、§13.6 resolveQuerySet、§19.2 onSubmittedWorkDone、§20.4 Timestamp Query、§21.3 HTML 规范钩子。
- HTML Living Standard，Animation frames：<https://html.spec.whatwg.org/multipage/imagebitmap-and-animations.html#animation-frames>
- Dawn 源码：`src/dawn/native/Toggles.cpp`（`timestamp_quantization`）、`Adapter.cpp`、`CommandEncoder.cpp`、`src/dawn/common/Constants.h`，均为 main 分支，<https://dawn.googlesource.com/dawn>
- Chromium 源码：`gpu/command_buffer/service/webgpu_decoder_impl.cc`、`dawn_instance.cc`、`cc/base/switches.cc`，均为 main 分支，<https://chromium.googlesource.com/chromium/src>
- Chrome 博客 New in WebGPU 120 / 121
- 引擎资料见 §5 表内链接：Unity、Unreal 官方文档，Godot、Babylon.js 源码，Bevy docs.rs。
- 本地实验：[`gpu-timing-experiment/`](gpu-timing-experiment/)。
  - `run-node-all.sh` 生成 `results-node.jsonl`。
  - `run-browser-electron.sh` 生成 `results-browser-electron.jsonl`。这一份是在 GPU 加压档还是 k=6144（约 14.6 ms，不吃紧）时跑的。
  - `run-gpu-bound.sh` 生成 `results-gpu-bound.jsonl`，加压档 k=16384 约 39 ms，SwiftShader 用 k=64。
  - 浏览器和 Electron 的实验要先在 worktree 里把 Electron 二进制装好（`node node_modules/.pnpm/electron@45.4.1/node_modules/electron/install.js`）。
