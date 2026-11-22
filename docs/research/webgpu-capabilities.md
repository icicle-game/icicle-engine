# WebGPU 2026 能力矩阵与无头实现

> 研究 ticket：icicle-game/icicle-engine#2 · 调查日期：2026-11-22
> 方法：读 W3C/gpuweb 规范源码（`gpuweb/gpuweb` main，2026-11-21）、Chrome "What's New in WebGPU" 系列、chromestatus、MDN browser-compat-data（BCD，2026-11-20）、Firefox / WebKit 源码，再在本机（Intel Arc B580 + Mesa 26.0.8 / lavapipe，Linux）上用 `webgpu@0.6.2`（dawn.node）和 Chrome for Testing 159 实测。标 **[实测]** 的结论来自本机探针脚本，标 **[未验证]** 的没找到一手来源能坐实。

## TL;DR

**GPU-driven 能依赖的东西（在三家浏览器的标准 API 里都有，或在 Chrome + Safari 有）：**

- **compute 剔除 → `drawIndexedIndirect` 这条链在核心 API 里就能走通。**`indirect-first-instance` 是 GPU-driven 的关键 feature：有了它，compute 写出的 `firstInstance` 就能当实例数据索引用；没开这个 feature 时，`firstInstance≠0` 的间接绘制会被**静默当成 no-op**。Chrome 和 Safari 提供它；Firefox 源码会把它透传出来，但 BCD 记为不支持。
- 核心 API 里的 storage buffer、32 位 atomics、`read_write` storage texture（只限 `r32float/r32uint/r32sint`）够写计算剔除、compaction、cluster 光照。
- 只有一个队列，`GPUDevice` 也不能跨 Worker 共享。所以"多核"只能放在 CPU 侧：ECS 在多个 Worker 里跑，结果写进 SharedArrayBuffer；**只有一个渲染 Worker** 持有 `GPUDevice` + OffscreenCanvas 负责提交（`writeBuffer` 直接接受 `AllowSharedBufferSource`）。

**缺什么，怎么绕：**

| 缺口 | 现状（2026-11） | 绕法 |
|---|---|---|
| multi-draw-indirect / draw-indirect-count | 未进规范（gpuweb PR #2315 仍是 draft）。Chrome 有 `chromium-experimental-multi-draw-indirect`，要开 unsafe flag | 每个"pipeline × 材质桶"发一次 `drawIndexedIndirect`，CPU 侧的 draw 数等于桶数，和物体数无关；instanceCount 由 GPU 写。RHI 留出 MDI 的接口位，feature 存在时换成一次调用 |
| bindless | gpuweb proposal 还是 Draft。Chrome 有 `chromium-experimental-sampling-resource-table`（unsafe flag，Win/Linux/Android 可用，macOS 还没有） | 按 format/尺寸分桶的 `texture_2d_array` + 材质参数放 storage buffer。可见性缓冲的材质解析按材质分桶 dispatch。纹理句柄抽象成 `(arrayId, layer)`，等 resource table 发布后内部替换即可 |
| 64 位 atomics | 规范已合并 `atomic-vec2u-min-max`，但**只支持 storage buffer、只有 min/max**，没有 texture atomics。Chrome 计划 157 发布，三家里只有 Chrome | 基线方案是硬件光栅可见性缓冲（写 `r32uint`/`rg32uint` 渲染目标，不需要 atomics）。软光栅/小三角形路径只在有这个 feature 时启用（打包 depth+id 后 `atomicStoreMax`） |
| subgroups | Chrome 134+；Safari 27.3（beta）；Firefox 未实现 | prefix-sum/compaction 写两份：subgroup 版和 workgroup shared memory 版。着色器组合系统必须支持按 feature 条件编译 |
| async compute / 多队列 | 规范只有 `device.queue`，多队列提案在 Milestone 4+ | Render Graph 按单队列设计，依赖顺序排好就行，不做跨队列同步 |
| push constants | `setImmediates` / `var<immediate>` 已进规范（上限 64B），**只有 Chrome 150+** | 先用 `firstInstance` / 动态偏移 / storage buffer 索引代替 |
| GPU 计时 | `timestamp-query` 只能在 pass 边界写（`timestampWrites`）；Chrome 默认量化到 100µs | Render Graph 每个节点对应一个 pass，正好拿来按节点计时；精确计时只在开发 flag 下做 |

**无头测试：**能跑 CI，而且有两条路径，都已在本机 [实测] 通过。
1. **Node + `webgpu` npm（Google 的 dawn.node）**：v0.6.2（2026-10-02），每周约 56 万下载，带 darwin/linux x64/arm64/win32 预编译包。在真 GPU 上 feature 很全；在 **lavapipe（Mesa 软件 Vulkan）上也能完整跑 compute + render-to-texture + readback，MDI 和 atomic-vec2u 也能用**，所以 CI 不需要 GPU。没有 canvas / DOM 图像接口。
2. **Headless Chrome（Playwright/Puppeteer）**：不加 flag 拿不到 adapter。加 `--enable-unsafe-webgpu --enable-unsafe-swiftshader` 会走 SwiftShader 回退 adapter（`isFallbackAdapter: true`），提供核心 API，没有 f16、dual-source、atomic64 和 MDI。在 Linux 真 GPU 上需要额外的 Vulkan flag。
- Deno 用的是 wgpu-core 29，仍然要加 `--unstable-webgpu`；Bun 还没有内置 WebGPU（相关 PR 都没合并）。两者都不适合做主测试运行时。

**对引擎设计的直接含义：**RHI 层必须是**能力分层（capability tier）**设计：Baseline 只用核心 API + 三家共有的 feature，增强层按 `adapter.features` 选路径（MDI、resource table、atomic64、subgroups、immediates、f16）。Shader 也要按 feature 变体。默认测试跑在 dawn.node + lavapipe 上，再用 headless Chrome 做端到端冒烟。

---

## 1. 平台与规范总状态

- **规范**：WebGPU 和 WGSL 在 W3C 都处于 **Candidate Recommendation Draft**（WebGPU 2026-11-16，WGSL 2026-11-06）。来源：https://www.w3.org/TR/webgpu/ 、https://www.w3.org/TR/WGSL/
- **规范里的 GPUFeatureName（main 分支）**：`core-features-and-limits, depth-clip-control, depth32float-stencil8, texture-compression-{bc,bc-sliced-3d,etc2,astc,astc-sliced-3d}, timestamp-query, indirect-first-instance, shader-f16, rg11b10ufloat-renderable, bgra8unorm-storage, float32-filterable, float32-blendable, clip-distances, dual-source-blending, subgroups, texture-formats-tier1, texture-formats-tier2, primitive-index, texture-component-swizzle, subgroup-size-control, texture-compression-unaligned, atomic-vec2u-min-max`。**没有** multi-draw-indirect，也没有 bindless。来源：https://github.com/gpuweb/gpuweb/blob/main/spec/index.bs （`enum GPUFeatureName`）
- **WGSL language extensions（不需要 enable，自动可用）**：`readonly_and_readwrite_storage_textures, packed_4x8_integer_dot_product, unrestricted_pointer_parameters, pointer_composite_access, uniform_buffer_standard_layout, subgroup_id, subgroup_uniformity, texture_and_sampler_let, texture_formats_tier1, linear_indexing, immediate_address_space, fragment_depth, buffer_view, swizzle_assignment`。来源：https://github.com/gpuweb/gpuweb/blob/main/wgsl/index.bs （Language Extensions 表）
- **提案状态**：已合并的有 subgroups、immediate-data、atomic-64-min-max、subgroup-id、buffer-view、transient-attachments、subgroup-size-control、primitive-index、texture-component-swizzle、compatibility-mode。仍是 Draft 的有 **bindless**、sized-binding-arrays、texel-buffers、subgroup-matrix、view-instancing、multisampled-array-textures。处于 Inactive 的有 pipeline-statistics-query、**timestamp-query-inside-passes**。来源：https://github.com/gpuweb/gpuweb/blob/main/proposals/README.md

### 浏览器平台覆盖（2026-11）

| 浏览器 | 当前版本 | WebGPU 默认开启的平台 | 来源 |
|---|---|---|---|
| Chrome/Edge | stable 158（2026-11-17）。**已改为两周一个版本** | Win/macOS/ChromeOS（113 起），Android 12+ Qualcomm/ARM（121 起），Linux Intel Gen12+（144 起），Linux NVIDIA Wayland（147-148 起） | https://chromiumdash.appspot.com/fetch_milestone_schedule?mstone=158 ；https://developer.chrome.com/blog/new-in-webgpu-121 ；https://developer.chrome.com/blog/new-in-webgpu-144 ；https://developer.chrome.com/blog/new-in-webgpu-147-148 |
| Firefox | 160.0.1 | Windows（141 起），Apple silicon macOS（Tahoe 从 145 起，更老的系统从 147 起）。**Linux、Intel Mac、Android 都还没有** | https://product-details.mozilla.org/1.0/firefox_versions.json ；BCD `api/GPU.json`；https://bugzilla.mozilla.org/show_bug.cgi?id=2006676 （"[meta] Release WebGPU on Linux"，NEW）；https://bugzilla.mozilla.org/show_bug.cgi?id=2004105 （Intel Mac，NEW） |
| Safari | 27.2 current，27.3 beta | 26 起覆盖 macOS/iOS/iPadOS/visionOS | https://github.com/mdn/browser-compat-data/blob/main/browsers/safari.json ；BCD `api/GPU.json` |

Firefox 对 service worker 的支持刚去掉 Nightly 门槛（bug 1942431 于 2026-11-03 FIXED）。来源：https://bugzilla.mozilla.org/show_bug.cgi?id=1942431

## 2. 能力矩阵

图例：✅ 默认可用（硬件支持时）· 🚩 需要 flag/实验 · ❌ 无 · ❓ 来源冲突。"dawn.node" 列是本机 [实测]（Arc B580 / lavapipe）。

| 能力 | 规范状态 | Chrome | Firefox | Safari | dawn.node `webgpu@0.6.2` |
|---|---|---|---|---|---|
| multi-draw-indirect | 未入规范（PR #2315 draft；issue #5175 在 Milestone 3） | 🚩 `chromium-experimental-multi-draw-indirect`（131 起，需 `chrome://flags/#enable-unsafe-webgpu`） | ❌ | ❌ | 🚩 `allow_unsafe_apis` 下名为 `multi-draw-indirect`，HW 和 lavapipe 上 `multiDrawIndirect` 都跑通 |
| indirect-first-instance | 已入规范 | ✅（113 起） | ❓ 源码会透传 wgpu 报告的 feature；BCD 记为 ❌ | ✅ 26 | ✅（HW/lavapipe/SwiftShader） |
| bindless / resource table | Draft proposal | 🚩 `chromium-experimental-sampling-resource-table`（Win/Linux/Android；macOS "coming soon"） | ❌ | ❌ | 🚩 可用：`createResourceTable` + `getResource<T>` 着色器编译通过 |
| sized binding arrays | Draft | 🚩（dawn 有 `sized_binding_array` WGSL 扩展） | ❌ | ❌ | 🚩 |
| subgroups | 已入规范 | ✅ 134 起 | ❌（源码标为 unimplemented，bug 1955417） | 27.3（beta）；WebKit 要求 Metal3 GPU family | ✅ |
| subgroup-size-control | 已入规范 | ✅ 152 | ❌ | ❌ | ✅ |
| 64 位 atomics（`atomic-vec2u-min-max`） | 已入规范；只支持 storage buffer、只有 min/max | 计划 157 发布（chromestatus）；Chrome 159 实测 adapter 有这个 feature | ❌（chromestatus 记为 "No signal"） | ❌（立场 Positive） | ✅ HW 和 lavapipe 上 `atomicStoreMax` 结果都正确 |
| texture atomics | 规范里没有 | ❌ | ❌ | ❌ | ❌ |
| shader-f16 | 已入规范 | ✅ 120 起；Linux NVIDIA 从 155-156 起 | ❓（同上） | ✅ 26 | ✅（SwiftShader 回退里没有） |
| timestamp-query | 已入规范（只在 pass 边界） | ✅ 121 起，量化到 100µs | ❓ | ✅ 26 | ✅ |
| storage texture `read_write` | 核心：r32f/u/i；tier2 扩展到 rgba8/16/32 等 | ✅ tier1/tier2 从 142 起 | ❌ tier | tier1 从 26.2 起；tier2 在 WebKit 源码里有（ARM64），BCD 记为 ❌ | ✅ tier1/2（lavapipe 上没有） |
| dual-source blending | 已入规范 | ✅ 130 | ✅ 155 | WebKit trunk 2026-11-04 才加；shipped Safari ❌ | ✅（SwiftShader 回退里没有） |
| clip distances | 已入规范 | ✅ 131 | 158，实际只有 Apple silicon macOS（BCD 注明不支持 Windows，bug 2073506） | WebKit trunk 从 2026-04 起有；BCD 记为 ❌ | ✅ |
| primitive-index | 已入规范 | ✅ 142 | ❌ | WebKit 源码里有（需要硬件支持 barycentric），BCD 记为 ❌ | ✅ |
| immediates（push constants） | 已入规范，`maxImmediateSize` 默认 64B | ✅ 150 | ❌ | ❌ | ✅（WGSL `immediate_address_space`） |
| 多队列 / async compute | 规范只有单个 `device.queue` | ❌ | ❌ | ❌ | ❌ |
| `GPUDevice` 跨 Worker 共享 | 不可序列化，不可转移 | ❌（单个 Worker 里可用，Service/Shared Worker 从 124 起支持） | ❌ | ❌ | n/a |
| 同步 `mapSync()`（仅 Worker） | 未入规范 | 🚩 `--enable-features=WebGPUMapSyncOnWorkers`（145） | ❌ | ❌ | — |

来源（逐行）：
- MDI：https://developer.chrome.com/blog/new-in-webgpu-131 ；https://github.com/gpuweb/gpuweb/pull/2315 ；https://github.com/gpuweb/gpuweb/issues/5175
- indirect-first-instance 语义（"firstInstance 非 0 且没开 feature 时当作 no-op"）：https://github.com/gpuweb/gpuweb/blob/main/spec/index.bs （drawIndirect 段）。Firefox 源码：https://github.com/mozilla-firefox/firefox/blob/main/dom/webgpu/Adapter.cpp 。BCD：https://github.com/mdn/browser-compat-data/blob/main/api/GPUSupportedFeatures.json
- bindless：https://github.com/gpuweb/gpuweb/blob/main/proposals/bindless.md ；https://toji.dev/2026/10/06/webgpu-bindless.html ；https://developer.chrome.com/blog/new-in-webgpu-155-156 （页首 Preview 提示）
- subgroups：https://developer.chrome.com/blog/new-in-webgpu-134 ；Firefox `Adapter.cpp`（Subgroups 那一支是 `unimplemented`，指向 bug 1955417）；Safari：BCD `feature_subgroups` 记为 27.3，WebKit https://github.com/WebKit/WebKit/blob/main/Source/WebGPU/WebGPU/HardwareCapabilities.mm
- subgroup-size-control：https://developer.chrome.com/blog/new-in-webgpu-151-152
- atomic64：https://github.com/gpuweb/gpuweb/blob/main/proposals/atomic-64-min-max.md ；https://chromestatus.com/feature/4882016087703552
- f16：https://developer.chrome.com/blog/new-in-webgpu-120 ；https://developer.chrome.com/blog/new-in-webgpu-155-156
- timestamp：https://developer.chrome.com/blog/new-in-webgpu-121 ；量化：https://developer.chrome.com/blog/new-in-webgpu-120
- storage texture tier：https://developer.chrome.com/blog/new-in-webgpu-142 ；格式表见 spec `#plain-color-formats`
- dual-source：https://developer.chrome.com/blog/new-in-webgpu-130 ；WebKit commit e53c6f0bb27f（2026-11-04 "Add support for dual-source-blending"）
- clip distances：https://developer.chrome.com/blog/new-in-webgpu-131 ；WebKit commit 594a51076d5f（2026-04-23）；Firefox：BCD
- immediates：https://developer.chrome.com/blog/new-in-webgpu-149-150
- 多队列：https://github.com/gpuweb/gpuweb/issues/1066 （Milestone 4+）
- Worker：https://github.com/gpuweb/gpuweb/issues/354 （"Create a proposal for multi-worker"，Milestone 4+）；spec IDL 里 `GPUDevice` 没有 `[Serializable]`
- mapSync：https://developer.chrome.com/blog/new-in-webgpu-145

## 3. 分项细节

### 3.1 Multi-draw-indirect 与间接绘制
- Chrome 实验 API：`multiDrawIndirect(buffer, offset, maxDrawCount)` 和 `multiDrawIndexedIndirect(...)`，需要 unsafe flag。https://developer.chrome.com/blog/new-in-webgpu-131
- 标准化的阻塞点：#5175 只要 Vulkan 1.0 级别的 `multiDrawIndirect` + `maxDrawIndirectCount`，刻意和 #1354 的 DrawIndirectCount（Vulkan 1.2）分开。原生 Vulkan 下测得 50 万 draw 时 MDI 5ms，逐个调用 18ms。社区报告 Chrome 实现里 `maxDrawCount > 65535×64` 会出错。https://github.com/gpuweb/gpuweb/issues/5175
- 观察到的命名差异：dawn.node 0.6.2 在 `allow_unsafe_apis` 下把它报告为 **`multi-draw-indirect`**（没有前缀）；Chrome 159 里仍是 `chromium-experimental-multi-draw-indirect`。[实测] 引擎在 feature-detect 时两个名字都要认。
- **设计含义**：GPU-driven 基线是"每个 (pipeline, 材质桶) 发一次 indirect draw"。compute 剔除负责写 instanceCount，并把可见实例 compact 到这个桶的连续区段。需要 `indirect-first-instance` 来指示区段起点；没有它就用每个桶一个动态 offset 的绑定。

### 3.2 Bindless / binding arrays
- 提案 API：`device.createResourceTable({size})`，`table.insert(view|sampler)` 返回索引，`beginRenderPass({resourceTable})`。WGSL 用 `getResource<T>(i)` / `hasResource<T>(i)`，索引**没有 uniformity 要求**。`setResourceUsage(table, resource, "none"|"readonly"|...)` 用来声明某个资源当前不会经由表访问（例如 shadow map 正在被写时），这是 WebGPU 自己做 hazard 跟踪的代价。两档 feature：`sampling-resource-table`（只放 sampled texture + sampler）和 `heterogeneous-resource-table`。https://github.com/gpuweb/gpuweb/blob/main/proposals/bindless.md
- Chrome 只开放了 sampling 那一档，heterogeneous 还没实现，以后可能在少数 Android 设备上拿不到。https://toji.dev/2026/10/06/webgpu-bindless.html
- 规范仓库在 2026-11-20/21 仍在修改 bindless 提案（`setResourceUsage` 语义、filterability），说明 API 还没定型。https://github.com/gpuweb/gpuweb/commits/main
- 本机 dawn.node 上 `createResourceTable` 和 `insert` 都能用，WGSL `enable chromium_experimental_resource_table; getResource<texture_2d<f32>>(0u)` 编译无报错。[实测]
- **设计含义**：可见性缓冲 + 延迟材质解析这条路，在标准 API 上要靠 texture array 分桶或 atlas。材质系统的纹理引用要设计成间接句柄，将来切换到 resource table 时，变化只限于 RHI 和着色器前导代码。

### 3.3 64 位 atomics
- WGSL 没有 u64 类型，所以用 `atomic<vec2u>` 代替。只有 `atomicStoreMin` / `atomicStoreMax`（不返回值），**只能用于 storage buffer，不能用于纹理**，只在 compute/fragment 阶段可用。之所以只给 min/max，是因为 Metal 的 64 位原子只支持 min/max。https://github.com/gpuweb/gpuweb/blob/main/proposals/atomic-64-min-max.md
- 设备覆盖面（提案引用的 gpuinfo 数据）：Vulkan `shaderBufferInt64Atomics` 在 Linux 上约 87.7%，Android 上约 31%。Metal 需要 Apple9 family。D3D12 需要 SM6.6。同上。
- Chrome：chromestatus 写的目标是 desktop/android 157。Chrome for Testing 159 的 adapter 报告了这个 feature（测试时带着 `--enable-unsafe-webgpu`，所以没法确认它在 stable 是否已默认开启）。https://chromestatus.com/feature/4882016087703552 [实测]
- **设计含义**：Nanite 式软光栅（打包 depth+id 后做 64 位 atomicMax）只能作为 Chrome 上的增强路径。基线用硬件光栅写 `r32uint`/`rg32uint` 可见性缓冲。

### 3.4 Subgroups
- Chrome 134 发布，在 compute 和 fragment 里可用，提供 `subgroup_invocation_id` / `subgroup_size`，adapter info 带 `subgroupMinSize/MaxSize`。https://developer.chrome.com/blog/new-in-webgpu-134
- 本机 subgroup 宽度：Intel Arc 16–32，lavapipe 8，null 后端报告 4–128。[实测] 算法不能假设固定宽度。

### 3.5 Storage texture 读写格式
- 核心 API 里，`read-write` 访问只支持 `r32uint / r32sint / r32float`。`rgba8/16/32` 等格式在核心 API 里只有 write-only / read-only。https://github.com/gpuweb/gpuweb/blob/main/spec/index.bs （`#plain-color-formats` 表）
- `texture-formats-tier1`：加入 r/rg/rgba16 unorm/snorm 渲染和 storage，以及一批 8/16 位格式的 storage（只读或只写）。`texture-formats-tier2`：给 rgba8/16/32、r8、r16 等格式加上 `read-write`。Chrome 官方称 tier2 "对把 Unreal Engine 移植到 Web 至关重要"。https://developer.chrome.com/blog/new-in-webgpu-142
- lavapipe 上没有 tier1/tier2。[实测] 因此 CI 跑软件 GPU 时，要么走基线路径，要么跳过相关测试。

### 3.6 Timestamp query
- 只能通过 pass 描述符的 `timestampWrites` 在 pass 开始和结束时写入。pass 内部的写入（`timestamp-query-inside-passes`）是 Inactive 提案，Chrome 有 `chromium-experimental-timestamp-query-inside-passes`。https://github.com/gpuweb/gpuweb/blob/main/proposals/README.md [实测 Chrome 159 adapter]
- Chrome 默认把时间戳量化到 100µs，开 `chrome://flags/#enable-webgpu-developer-features` 才能拿到原始精度。Dawn 里对应的 toggle 是 `timestamp_quantization`。https://developer.chrome.com/blog/new-in-webgpu-120

### 3.7 多队列与 Worker
- 规范里 `GPUDevice` 只有一个 `queue`。多队列提案 #1066 和 #1073 都处于 open、Milestone 4+ 状态。https://github.com/gpuweb/gpuweb/issues/1066
- 所有 WebGPU 接口都是 `[Exposed=(Window, Worker)]`，但能序列化的只有 `GPUCompilationMessage`、`GPUCompilationInfo` 和 `GPUPipelineError`，`GPUDevice`、`GPUBuffer`、`GPUTexture` 都不行。spec IDL：https://github.com/gpuweb/gpuweb/blob/main/spec/index.bs
- 多 Worker 共享 device 的提案（#354）没有进展。Dawn 维护者 Kangz 说："a huge effort……需要新的机制在不 postMessage 的情况下共享对象"，他寄希望于 WASM shared-everything-threads。https://github.com/gpuweb/gpuweb/issues/354
- `GPUQueue.writeBuffer` 的数据参数类型是 `AllowSharedBufferSource`，所以渲染 Worker 可以直接从 SharedArrayBuffer 视图上传，不用先复制。spec IDL 同上。
- **设计含义**：多核调度只在 CPU 侧做（ECS system 并行、命令/实例数据并行生成到 SAB）。GPU 提交集中在一个渲染 Worker 里。Render Graph 不建模多队列。注意 SharedArrayBuffer 要求页面是 cross-origin isolated（COOP/COEP），这一条是 Web 平台常识，本次没有单独查来源。

## 4. 无头实现与 CI

### 4.1 `webgpu`（dawn.node，Google 官方）
- npm `webgpu@0.6.2`，发布于 2026-10-02，源码仓库 https://github.com/dawn-gpu/node-webgpu ；8 月以来发了 0.5.0、0.6.0、0.6.1、0.6.2。最近一周下载 559,578 次。https://registry.npmjs.org/webgpu ；https://api.npmjs.org/downloads/point/last-week/webgpu
- tarball 里带 `dist/{darwin-universal,linux-x64,linux-arm64,win32-x64,win32-arm64}/dawn.node`，Windows 还附带 dxcompiler。不用本地编译，`--ignore-scripts` 安装后就能用。[实测]
- 用法：`import {create, globals} from 'webgpu'; Object.assign(globalThis, globals); const gpu = create([...])`。选项包括 `backend=null|vulkan|metal|d3d12|opengl|...`、`adapter=<name>`、`enable-dawn-features=allow_unsafe_apis,...`。https://github.com/dawn-gpu/node-webgpu#readme
- 已知限制：没有 canvas、HTMLImageElement、VideoFrame 这类 Web 平台集成，只能渲染到纹理再读回。只要还持有 `create()` 返回值的引用，Node 进程就不会退出（https://issues.chromium.org/issues/387965810）。README 自己也建议"网页测试更适合用 puppeteer"。同上。
- 软件 GPU：dawn.node 官方文档写了用 SwiftShader 或 lavapipe 跑 CTS 的方法（`VK_ICD_FILENAMES=.../lvp_icd.json`）。https://dawn.googlesource.com/dawn/+/refs/heads/main/src/dawn/node/README.md
- **[实测] 本机结果**（探针：枚举 feature/limits，跑一次 compute（atomic64）、一次 render-to-texture（MDI 或 drawIndirect），再 copy 回 CPU）：

  | 环境 | 结果 |
  |---|---|
  | Arc B580 / Vulkan（默认） | 23 个 feature（含 subgroups、f16、timestamp、atomic-vec2u-min-max、tier2、dual-source、clip-distances、primitive-index、subgroup-size-control）。compute 和像素读回都正确，37ms |
  | 同上 + `allow_unsafe_apis` | 另外出现 `multi-draw-indirect`、`chromium-experimental-sampling-resource-table`、`chromium-experimental-subgroup-matrix`，以及 WGSL `texel_buffers`、`sized_binding_array`；MDI 绘制正确 |
  | **lavapipe（`VK_ICD_FILENAMES=/usr/share/vulkan/icd.d/lvp_icd.json`）** | adapter 是 `llvmpipe`。feature 基本和 HW 一样，**缺 texture-formats-tier1/2**；subgroup 宽 8。atomic64、MDI、渲染读回全部正确，49ms |
  | `backend=null` | 能拿到 adapter 和 feature 列表，但不执行工作，只适合测 API 校验路径 |
  | `backend=opengl` | 没有 adapter（本机） |

### 4.2 Headless Chrome（Playwright / Puppeteer）
- 官方给的 Linux 配方：`--headless=new --use-angle=vulkan --enable-features=Vulkan --disable-vulkan-surface --enable-unsafe-webgpu`。https://developer.chrome.com/blog/supercharge-web-ai-testing
- **[实测] Chrome for Testing 159 + playwright-core**：
  - 不加 flag：`requestAdapter()` 返回 null。
  - 只用上面的官方配方：本机仍然拿不到 adapter。
  - 加上 `--enable-features=Vulkan,VulkanFromANGLE,DefaultANGLEVulkan --ignore-gpu-blocklist`（参考 https://github.com/gpuweb/gpuweb/issues/5022 ）后拿到 Intel Arc adapter，feature 和 dawn.node HW 基本一致，另外有 `chromium-experimental-multi-draw-indirect` 和 `chromium-experimental-timestamp-query-inside-passes`。
  - `--enable-unsafe-webgpu --enable-unsafe-swiftshader --use-webgpu-adapter=swiftshader`：拿到 SwiftShader 回退 adapter（`isFallbackAdapter:true`），有 subgroups、timestamp、indirect-first-instance、clip-distances，**没有** shader-f16、dual-source、atomic-vec2u、MDI、tier1/2。clear + readback 正确。**这是无 GPU 的 CI runner 上最可靠的浏览器路径。**
- 浏览器路径能覆盖 OffscreenCanvas、Worker、canvas 呈现和截图，dawn.node 覆盖不到这些。

### 4.3 Deno / Bun
- Deno 2.9.8（2026-10-21）基于 `wgpu-core = 29.0.1`（wgpu 最新是 30.0.2），WebGPU 仍属于 unstable feature，必须加 `--unstable-webgpu`。https://github.com/denoland/deno/blob/main/runtime/features/data.rs ；https://github.com/denoland/deno/blob/main/Cargo.toml ；BCD `api/GPU.json`（deno 列）
- Bun 没有内置 `navigator.gpu`：基于 Dawn 的 PR #48821（2026-11-13）和基于 wgpu-core 30 的 PR #42768 都没合并。社区包 `bun-webgpu@0.1.7`（Dawn FFI）最后发布于 2026-04-28。https://github.com/oven-sh/bun/pull/48821 ；https://github.com/oven-sh/bun/pull/42768 ；https://registry.npmjs.org/bun-webgpu
- **结论**：Deno 可以作为"第二实现"（wgpu，接近 Firefox 的实现）做交叉验证，但 flag 不稳定；Bun 现在不能用。主力用 Node + dawn.node。

### 4.4 推荐 CI 分层（由上面推出）
1. **单元/集成（每次提交）**：Node + `webgpu` + lavapipe（Ubuntu runner 装 Mesa Vulkan 软件驱动）。RHI 必须在 tier1/2 缺失的情况下也能跑，正好顺带验证 baseline 路径。
2. **端到端冒烟**：Playwright + Chrome headless + SwiftShader，验证 Worker/OffscreenCanvas/截图链路。
3. **黄金图像**：软件光栅和硬件的像素结果会有差异，所以比对要带容差，并按 adapter 分别存基线。在有 GPU 的自托管 runner 上跑增强路径（MDI、atomic64、bindless）。

## 5. 对 icicle-engine 的建议（供 ADR 引用）
- **能力分层**：`Baseline` = 核心 API + `indirect-first-instance`（缺了就降级成按桶动态 offset）；`Enhanced` = subgroups / f16 / timestamp / tier1-2 / dual-source / clip-distances；`Experimental` = MDI / resource table / atomic64 / immediates。分层在 adapter 选择时决定一次，Render Graph 节点按层选实现。
- **着色器系统**必须支持按 feature 生成变体（`enable` 指令 + 代码分支），否则 subgroups/f16/atomic64 的回退会让代码重复。
- **线程模型**：一个渲染 Worker 拥有 `GPUDevice`；ECS Worker 通过 SAB 交换数据。不设计多队列和多 device。
- **测试基座**：RHI 的入口参数是 `GPU`，而不是全局 `navigator.gpu`，这样 Node（dawn.node）和浏览器能注入同一套测试。

## 6. Open uncertainties
1. **Firefox 的可选 feature 到底开放了哪些**：Firefox `Adapter.cpp` 把 timestamp-query、indirect-first-instance、shader-f16 等映射为 "implemented"，也就是 wgpu 报告了就暴露；但 BCD 记为不支持。没有 Windows/macOS 上的 Firefox 实机可测。[未验证]
2. **Safari 的 tier2、clip-distances、primitive-index、dual-source**：WebKit trunk 源码里都有，BCD 说已发布的 Safari 没有。具体从哪个版本开始提供不确定。[未验证]
3. **`atomic-vec2u-min-max` 是否已在 Chrome stable 默认开启**：chromestatus 目标是 157，但没有对应的 "What's New" 文章；本机测试带着 unsafe flag，无法区分。[未验证]
4. **Chrome Linux 上 AMD 显卡的默认支持状态**：官方只写了 Intel Gen12+ 和 NVIDIA Wayland。[未验证]
5. **Dawn 间接绘制校验的开销**：Dawn 对 indirect buffer 做校验的性能成本本次没查到一手资料，GPU-driven 管线的实际开销要在原型里实测。[未验证]
6. **bindless 的 API 形状**：proposal 在 2026-11-20 还在改（`setResourceUsage` 语义），Chrome 实验 API 和最终规范可能不一样。
7. **lavapipe 在 GitHub Actions 托管 runner 上的可用性和版本**：只在本机（Mesa 26.0.8）验证过；托管 runner 的 Mesa 版本可能更旧，feature 集合可能不同。[未验证]
8. dawn.node 0.6.2 对应哪个 Dawn 修订版、和 Chrome stable 差几周，没有查。
