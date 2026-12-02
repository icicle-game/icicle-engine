# wgpu-native 的能力与发行物（调研，2026-12-02）

以最新发行版 **v29.0.1.1**（2026-06-23，基于 wgpu-core 29.0.1）为准。来源是 gfx-rs/wgpu-native 在该标签上的源码与发行包、gfx-rs/wgpu 的 CHANGELOG 与源码、webgpu-native/webgpu-headers、Dawn 的发行头文件；能便宜验证的都在本机实测过（Intel Arc B580 + lavapipe，Mesa 26.0.8；Windows 版在 Wine 10 下跑）。下文链接里的 `lib.rs`、`conv.rs` 都指 [wgpu-native v29.0.1.1](https://github.com/gfx-rs/wgpu-native/tree/v29.0.1.1/src)。

## 先说结论

1. **能用，但 FFI 层很薄、很"脆"。** wgpu-core 本身是规范的实现，问题主要在 wgpu-native 这一层：约 40 个标准函数直接 `unimplemented!()`，另有十几处出错时走 `panic!`；Rust 的 `extern "C"` 函数里 panic 不能跨边界展开，**结果是整个进程 abort**（实测退出码 134）。最要命的几条：提交含无效对象的命令缓冲、在已丢失的设备上提交、`popErrorScope` 栈空、`getMappedRange` 出错、没设 uncaptured-error 回调时出现任何校验错误，都直接杀进程。Node 模块必须在 C++ 侧把这些路径全部挡住，或者**自己编 wgpu-native 并把这些 panic 改成走错误回调**（本机从源码编 Linux 版 46 秒、用 llvm-mingw 交叉编 Windows 版 29 秒，都成功，见"发行物"）。
2. **T2 需要的两样都有：** multi-draw-indirect（含 count 版本）和 binding array（对应 Dawn 的 `chromium-experimental-sampling-resource-table`，但接口完全不同），在 Intel 与 lavapipe 上实测出图正确，Windows 版在 Wine 下也正确。
3. **Surface 从 Xlib 窗口 / HWND 直接建**，Xlib 实测可用；窗口变大后 `getCurrentTexture` 给 `SuccessSuboptimal`（不是 `Outdated`），要自己重配。
4. **异步没有 Future**：所有回调模式被忽略，`WaitAny` 不可用；回调在调用 `wgpuInstanceProcessEvents` / `wgpuDevicePoll` / `wgpuQueueSubmit` 的那个线程上同步触发。Node 里用 uv 定时器调 `ProcessEvents`（不阻塞）驱动即可，dawn.node 也是这个思路。
5. **选 lavapipe**：`forceFallbackAdapter = true` 就选中它（Vulkan，名字叫 `llvmpipe`），或枚举适配器按 `adapterType == CPU` 挑。注意 `powerPreference: "low-power"` 会选到 **OpenGL 后端**的适配器，应在实例上只开 Vulkan。
6. **Windows 包**：有 MSVC 版（DLL + 导入库 + 静态库 + pdb）和 GNU 版（DLL + `.dll.a` + 静态 `.a`）。llvm-mingw 链接三种方式（GNU 导入库、MSVC 导入库、GNU 静态库）都成功，Wine 下都跑通；GNU 版 DLL 只依赖 UCRT 与系统 DLL，MSVC 版多要一个 `VCRUNTIME140.dll`。

## 版本与发布节奏

- 版本号 = wgpu-core 版本 + 第四位 wgpu-native 自己的修订号。近两年的发行：v22.1.0.1–.5（2024-08/09）、v24.0.0.1/.2（2025-02）、v24.0.3.1（2025-03）、v25.0.2.1/.2（2025-05、2025-08）、v27.0.2.0（2025-10）、v27.0.4.0（2025-12）、v27.0.4.1 与 v29.0.0.0（2026-04）、v29.0.1.1（2026-06）。大致每 2–4 个月一版，**跟 wgpu 有滞后**：wgpu 已到 v30.0.2（2026-11-12），wgpu-native 的 trunk 仍锁在 wgpu-core 29.0.1，v29.0.1.1 之后 trunk 只有 14 个提交，其中一个修了 `mapAsync` 传 `WGPU_WHOLE_MAP_SIZE` 的问题（[d84d8ac](https://github.com/gfx-rs/wgpu-native/commit/d84d8acde2848c9af9ac4b9ac7455d0294da0e7e)，未发版）。
- wgpu 29.0.2–29.0.4 的修复（包括"相同 pipeline layout 时 late binding 不更新"、Vulkan 内存模型校验错误）都不在 v29.0.1.1 里（[wgpu CHANGELOG v29.0.4](https://github.com/gfx-rs/wgpu/blob/v29.0.4/CHANGELOG.md)）。自己编时可以 `cargo update -p wgpu-core` 拿到。
- 许可证：MIT OR Apache-2.0（`Cargo.toml`）。依赖许可证由 `deny.toml` 限定为 Apache-2.0、BSD-2/3、CC0、ISC、MIT、Unicode-3.0、Unlicense、Zlib。**发行 zip 里不带任何许可证文件**，便携包要自己放 LICENSE.MIT / LICENSE.APACHE（和依赖的许可证汇总）。

## 头文件

### `webgpu.h`：就是标准 webgpu-headers

- `ffi/webgpu-headers` 是 webgpu-native/webgpu-headers 的子模块，固定在 `673658b`（2026-05-07）。发行包里的 `include/webgpu/webgpu.h` 与它逐字节相同。它比 webgpu-headers 的 main 落后 10 个提交（新增的 `subgroup-size-control`、`texture-compression-unaligned`、`atomic-vec2u-min-max` 等几个特性名与 WGSL 语言特性）。
- Dawn 的 `webgpu.h`（取自 Dawn 发行 `v20261201.210833` 的 `dawn-headers`）是同一套标准的超集：标准的 202 个函数 Dawn 全有，枚举值一致（标准里 22 个 `WGPUFeatureName` 的值完全相同）；Dawn 另有 77 个函数（`ResourceTable*`、`MultiDraw*`、`SharedTextureMemory*`、`Device{Tick,ForceLoss,InjectError,SetLoggingCallback}`、`*WriteTimestamp` 等，清单见 `results/dawn-only-functions.txt`）和 70 个特性名。所以 **C 层面我们的模块能用一套标准声明，扩展部分各写各的**。
- 每个发行包带 `wgpu-native-meta/webgpu.yml`（webgpu-headers 的机器可读描述），可以拿来生成绑定代码，类似 dawn.node 用 `dawn.json`。trunk 上已有 `wgpu.yml`（扩展部分的同类描述，#606），尚未发版。

### `wgpu.h`：扩展

全部 26 个函数（[ffi/wgpu.h](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/ffi/wgpu.h)）：

| 类别 | 内容 |
|---|---|
| 设备轮询 | `wgpuDevicePoll(device, wait, submissionIndex*)` 返回队列是否空；`wgpuQueueSubmitForIndex` 返回 `WGPUSubmissionIndex`，可以只等某次提交 |
| 日志 | `wgpuSetLogCallback(cb, userdata)`、`wgpuSetLogLevel(Off..Trace)`（全局，不分实例） |
| 适配器 | `wgpuInstanceEnumerateAdapters(instance, {backends}, out)` 同步列出全部适配器 |
| 实例选项 | `WGPUInstanceExtras`：`backends` 位掩码（Vulkan/GL/Metal/DX12/BrowserWebGPU）、`flags`（Debug、Validation、GPUBasedValidation、ValidationIndirectCall、**AutomaticTimestampNormalization**、WithEnv 读 `WGPU_DEBUG` 等环境变量）、DX12 编译器 FXC/DXC 与 `dxcPath`、DX12 交换链方式、GLES 版本与 fence 行为、`displayHandle`（Xlib/XCB/Wayland，GL 后端在 Wayland 上必需） |
| 设备选项 | `WGPUDeviceExtras.tracePath`（API 录制） |
| 原生限制 | `WGPUNativeLimits`（链在 `WGPULimits` 后）：`maxNonSamplerBindings`、`maxBindingArrayElementsPerShaderStage`、`maxBindingArraySamplerElementsPerShaderStage`、`maxMultiviewViewCount` |
| 原生功能 | `WGPUNativeFeature_*` 共 49 个（下节） |
| 绘制 | `wgpuRenderPassEncoderMultiDrawIndirect` / `MultiDrawIndexedIndirect`、`…Count` 两个、`wgpu{Render,Compute}PassEncoderWriteTimestamp`、pipeline statistics query、`wgpuCommandEncoderClearTexture` |
| 资源 | binding array 用 `WGPUBindGroupLayoutEntryExtras.count` 与 `WGPUBindGroupEntryExtras`（缓冲/采样器/视图数组）；`WGPUSamplerDescriptorExtras`（border color）；`WGPUPrimitiveStateExtras`（线框/点、保守光栅化）；`WGPUSurfaceConfigurationExtras.desiredMaximumFrameLatency`；`WGPUSurfaceSourceSwapChainPanel`（WinUI） |
| 着色器 | `wgpuDeviceCreateShaderModuleSpirV`、`WGPUShaderSourceGLSL`、`wgpuDeviceCreateShaderModuleTrusted`（关掉边界检查等运行时检查） |
| 其他 | `wgpuGenerateReport`（各类对象计数）、`wgpuQueueGetTimestampPeriod`、`wgpuDevice{Start,Stop}GraphicsDebuggerCapture`、`wgpuGetVersion`、Metal 原生句柄 |

## 发行物

| 平台 | 资产 | 内容 |
|---|---|---|
| linux x86_64 / aarch64 | `wgpu-linux-*-{release,debug}.zip` | `libwgpu_native.so`（9.3 MB）+ `libwgpu_native.a`（52 MB）+ 头文件 |
| windows x86_64 | `wgpu-windows-x86_64-msvc-*.zip` | `wgpu_native.dll`（9.1 MB）、`wgpu_native.dll.lib`、`wgpu_native.lib`（静态）、`wgpu_native.pdb` |
| windows x86_64 | `wgpu-windows-x86_64-gnu-*.zip` | `wgpu_native.dll`（13.9 MB）、`libwgpu_native.dll.a`、`libwgpu_native.a`（静态） |
| windows i686 / aarch64 | 只有 MSVC 版 | |
| macOS x86_64 / aarch64、iOS、Android | 各有 | 不在本地图范围内 |

实测（`results/exports.txt`、`results/list-wine.txt`、`results/render-wine.txt`）：

- **Linux 的 `.so` 要 glibc ≥ 2.28**（`objdump -T` 里最高的是 `GLIBC_2.28`；发行说明写的是在 AlmaLinux 8 / manylinux_2_28 上编的）。`DT_NEEDED` 只有 libdl、libgcc_s、libpthread、libm、libc、ld-linux；Vulkan、EGL、wayland-egl 都是运行时 `dlopen`。导出 228 个 `wgpu*` 符号，与两个头文件声明的 228 个函数一一对应（包括那些一调就 abort 的）。
- **Windows GNU 版 DLL** 导入的是 UCRT（`api-ms-win-crt-*`）和系统 DLL（kernel32、user32、gdi32、opengl32、setupapi、ws2_32、userenv、combase、oleaut32、bcryptprimitives、ntdll），不依赖 libgcc/libwinpthread，和 llvm-mingw（默认 UCRT）配得上。MSVC 版另外需要 `VCRUNTIME140.dll`。
- **llvm-mingw 链接**：`x86_64-w64-mingw32-clang probe.c` 分别链 GNU 的 `libwgpu_native.dll.a`、MSVC 的 `wgpu_native.dll.lib`、GNU 的静态 `libwgpu_native.a`（加 `-lws2_32 -luserenv -lbcrypt -lntdll -lopengl32 -lgdi32 -luser32 -lsetupapi -loleaut32 -lole32 -lruntimeobject -lsynchronization`），三种都链接成功，在 Wine 10（`DISPLAY=:0`，Vulkan 经 winevulkan 转到本机）下对 Intel 与 lavapipe 都画对。静态链接的 exe 多依赖一个 llvm-mingw 的 `libunwind.dll`（要么随包带，要么链静态 libunwind）。Wine 里还列出一个 D3D12 适配器（vkd3d 伪装的 "Intel HD Graphics 4000"），不可当真。**没测 HWND Surface**（需要在 Wine 里开窗，略过）。
- **自己编**：本机 rustc 1.99（stable）`cargo build --release` 46 秒出 Linux 的 `.so`/`.a`。`--target x86_64-pc-windows-gnu` 用 llvm-mingw 作链接器时缺 `libgcc_eh`/`libgcc`；放一个把 llvm-mingw 的 `libunwind.a` 拷成 `libgcc_eh.a`、再加一个空 `libgcc.a` 的目录（`RUSTFLAGS=-L 该目录`）后 29 秒编成，产物只依赖 UCRT 与系统 DLL，Wine 下跑 probe 正确。环境变量：`CARGO_TARGET_X86_64_PC_WINDOWS_GNU_LINKER=x86_64-w64-mingw32-clang`、`CC_x86_64_pc_windows_gnu=x86_64-w64-mingw32-clang`、`AR_x86_64_pc_windows_gnu=llvm-ar`。

## 功能（features）

本机三个适配器报告的全部功能见 `results/list-linux.txt`（Intel Vulkan 60 个、lavapipe 57 个、Intel GL 25 个）。

| 我们关心的 | wgpu-native 里叫什么 | Intel | lavapipe | 备注 |
|---|---|---|---|---|
| `timestamp-query` | 标准 `TimestampQuery` | 有 | 有 | 解析出的值是**原始 tick**，不是纳秒：Intel 上 `wgpuQueueGetTimestampPeriod` = 52.08 ns/tick，lavapipe = 1。要么乘周期，要么建实例时加 `WGPUInstanceFlag_AutomaticTimestampNormalization`（解析时多跑一个 compute pass，周期变 1） |
| pass 内写时间戳（Dawn `chromium-experimental-timestamp-query-inside-passes`） | `WGPUNativeFeature_TimestampQueryInsidePasses` + `wgpu{Render,Compute}PassEncoderWriteTimestamp` | 有 | 有 | 实测可用 |
| `subgroups` | **只有** `WGPUNativeFeature_Subgroup`（另有 `SubgroupVertex`、`SubgroupBarrier`） | 有 | 有 | 标准名 `WGPUFeatureName_Subgroups` 不会被报告，requestDevice 时传它会被**悄悄丢掉**（实测：设备建成了，但两个名字都查不到）。`WGPUAdapterInfo.subgroupMinSize/MaxSize` 永远是 0 |
| `shader-f16` | 标准 `ShaderF16` | 有 | 有 | |
| `indirect-first-instance` | 标准 `IndirectFirstInstance` | 有 | 有 | |
| `multi-draw-indirect`（Dawn） | **不需要功能**：`wgpuRenderPassEncoderMultiDrawIndirect(pass, buf, offset, count)` 总能用 | 有 | 有 | wgpu v27 起去掉了 `MULTI_DRAW_INDIRECT` 功能，只要设备支持间接绘制就可用，驱动不支持时逐条模拟（[wgpu CHANGELOG v27.0.0](https://github.com/gfx-rs/wgpu/blob/v29.0.1/CHANGELOG.md#multi-draw-indirect-is-now-unconditionally-supported-when-indirect-draws-are-supported)） |
| multi-draw-indirect 带 count buffer | `WGPUNativeFeature_MultiDrawIndirectCount` + `…MultiDrawIndirectCount(pass, buf, off, countBuf, countOff, maxCount)` | 有 | 有 | 有这个功能也说明非 count 版本不是模拟的。Dawn 把 count 合在同一个函数的可选参数里 |
| `chromium-experimental-sampling-resource-table`（Dawn） | 没有同名物，最接近的是 binding array：`TextureBindingArray` + `SampledTextureAndStorageBufferArrayNonUniformIndexing` + `PartiallyBoundBindingArray`（+ 采样器数组也走 `TextureBindingArray`） | 有 | 有 | 见下 |

**sampling resource table 与 binding array 的对应。** Dawn 的扩展是一个独立对象：`wgpuDeviceCreateResourceTable`、`ResourceTableInsert/Remove/Update`、`{Render,Compute}PassEncoderSetResourceTable`，管线布局用 `WGPUPipelineLayoutResourceTable.usesResourceTable` 声明，WGSL 里按下标取资源。wgpu 的是普通 bind group 里的数组绑定：布局条目链 `WGPUBindGroupLayoutEntryExtras{count}`（**标准的 `bindingArraySize` 字段被忽略**），绑定条目链 `WGPUBindGroupEntryExtras{textureViews/samplers/buffers}`，WGSL 写 `binding_array<texture_2d<f32>, N>`，非一致下标要 `SampledTextureAndStorageBufferArrayNonUniformIndexing`，不填满要 `PartiallyBoundBindingArray`。另外**必须在 requiredLimits 里链上 `WGPUNativeLimits` 把 `maxBindingArrayElementsPerShaderStage` 调上去**，它默认是 0，不调的话建布局就报 "limit is 0"（实测）。更新方式也不同：资源表可以逐槽插删，binding array 要重建 bind group。目前引擎只把 resource table 当作 T2 的门槛（`packages/gpu/src/gpu-session.ts`），着色器里没用，所以换芯时 T2 的判定可以改成"有 binding array 那几项功能"。

实测（`results/render-linux.txt`、`results/render-wine.txt`）：一个 2×1 的渲染目标，用一次 `MultiDrawIndirect`（或 `MultiDrawIndirectCount`）发两条绘制，`firstInstance` 分别是 0、1，片元着色器用 flat 的 instance index 作非一致下标去 `textureLoad(texs[i])`，两张 1×1 纹理分别是红、绿；Intel 与 lavapipe、Linux 与 Wine 下结果都是左红右绿。

**请求"适配器有的全部功能"会失败。** 适配器会报告 `RayQuery`、`CooperativeMatrix` 这类实验功能，而 wgpu-native 建设备时固定 `experimental_features: disabled()`（[conv.rs:497](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/conv.rs#L497)），requestDevice 报错 "experimental features are not enabled"（实测）。我们的 `createGpuSession` 现在正是把适配器全部功能都请求上，换芯后要过滤。

## 限制（limits）

不传 `requiredLimits` 时设备拿到的是 WebGPU 默认值（按适配器裁剪，[utils.rs](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/utils.rs#L52)），与规范一致。完整对照（`results/limits-table.md`）：

| limit | 设备默认 | Intel Arc B580 (Vulkan) | lavapipe | Intel (GL) |
|---|---|---|---|---|
| maxTextureDimension2D | 8192 | 16384 | 16384 | 16384 |
| maxTextureDimension3D | 2048 | 2048 | 4096 | 2048 |
| maxTextureArrayLayers | 256 | 2048 | 2048 | 2048 |
| maxBindGroups | 4 | 8 | 8 | 8 |
| maxBindGroupsPlusVertexBuffers | **4294967295** | 4294967295 | 4294967295 | 4294967295 |
| maxBindingsPerBindGroup | 1000 | 1024 | 1000000 | 4294967295 |
| maxSampledTexturesPerShaderStage | 16 | 85 | 124976 | 16 |
| maxStorageBuffersPerShaderStage | 8 | 85 | 48 | 16 |
| maxStorageTexturesPerShaderStage | 4 | 85 | 48 | 32 |
| maxUniformBufferBindingSize | 65536 | 1073741824 | 65536 | 65536 |
| maxStorageBufferBindingSize | 134217728 | 2147483644 | 134217728 | 2147483644 |
| maxBufferSize | 268435456 | 2147483647 | 2147483647 | 2147483647 |
| maxColorAttachmentBytesPerSample | 32 | 128 | 128 | 128 |
| maxComputeWorkgroupStorageSize | 16384 | 49152 | 32768 | 65536 |
| maxComputeInvocationsPerWorkgroup | 256 | 1024 | 1024 | 1024 |
| maxImmediateSize | 0 | 256 | 256 | 256 |
| native.maxBindingArrayElementsPerShaderStage | **0** | 33554432 | 1000000 | 0 |

`maxBindGroupsPlusVertexBuffers` wgpu 没有实现（[conv.rs:542](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/conv.rs#L542) 是注释掉的 TODO），报的是"未定义"哨兵值，JS 侧要换成合理数（规范最小 24）。

## 从原生窗口建 Surface

- 支持的来源（[lib.rs:2786](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/lib.rs#L2786)、[conv.rs:1863](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/conv.rs#L1863)）：`WGPUSurfaceSourceXlibWindow{display, window}`、`XCBWindow`、`WaylandSurface`、`WindowsHWND{hinstance, hwnd}`、`MetalLayer`（只在 macOS/iOS）、`AndroidNativeWindow`、WinUI `SwapChainPanel`。不认识的来源 → panic。Xlib 的 screen 号固定填 0。GLFW 可直接给出 `glfwGetX11Display/glfwGetX11Window`、`glfwGetWin32Window`（官方 triangle 示例就是这么做的）。
- 实测 Xlib 窗口（`probe/surface.c`、`results/surface-linux.txt`，Intel 与 lavapipe 结果相同）：格式 `bgra8unorm-srgb`、`bgra8unorm`；present mode `immediate`、`mailbox`、`fifo`、`fifo-relaxed`；alpha `opaque`、`inherit`（没有 premultiplied）；usage `RenderAttachment|TextureBinding|CopySrc`（0x15）。
- 尺寸变化：窗口从 320×240 拉到 480×360 而不重配，`getCurrentTexture` 返回 **`SuccessSuboptimal`**，纹理仍是旧尺寸；重配后回到 `SuccessOptimal`。所以应在 `Suboptimal`/`Outdated`/`Lost` 都重配，并且每帧比较窗口尺寸。窗口 unmap 后仍返回 `SuccessOptimal`。`Occluded`（wgpu-native 扩展值 0x00030001）只有 macOS 的 Metal 会给。
- `wgpuSurfaceConfigure` 出错（例如尺寸 0，窗口最小化时）、`wgpuSurfaceGetCurrentTexture` 在 wgpu-core 返回 Err（未配置、设备丢失等）都是 `handle_error_fatal` → **abort**（[lib.rs:4054](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/lib.rs#L4054)、[lib.rs:4211](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/lib.rs#L4211)）。拿到的表面纹理没 present 就释放时会 discard，失败也 abort。
- `present` 失败返回 `WGPUStatus_Error` 并打 warn 日志，不 abort。`desiredMaximumFrameLatency` 默认 2，可用 `WGPUSurfaceConfigurationExtras` 改成 1 以降延迟。

## 异步模型，以及在 Node 事件循环里怎么驱动

源码与实测（`results/async-linux.txt`）一致：

- **回调模式被完全忽略。** 所有异步函数返回的 `WGPUFuture.id` 都是 0（[lib.rs:398](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/lib.rs#L398)），`wgpuInstanceWaitAny` 是 `unimplemented!()`，`wgpuGetInstanceLimits` 报 `timedWaitAnyMaxCount = 0`。
- **同步触发**：`requestAdapter`、`requestDevice`、`popErrorScope` 的回调在调用返回前就已触发。
- **延后触发**：`mapAsync`、`onSubmittedWorkDone` 的回调在 wgpu-core 做 device maintain 时触发，可能发生在：`wgpuInstanceProcessEvents`（= 对所有设备 `poll(Poll)`，不阻塞）、`wgpuDevicePoll(wait=false/true)`、以及 **`wgpuQueueSubmit` 内部**（实测：先登记 `onSubmittedWorkDone`，再提交一个空命令缓冲，回调在 submit 里就触发了）。回调跑在**调用这些函数的线程**上：另开线程调 `wgpuDevicePoll(wait=true)`，`mapAsync` 回调就在那个线程上执行（实测）。
- `wgpuDevicePoll(device, true, NULL)` 阻塞到队列空；带 `submissionIndex` 只等那一次提交。`ProcessEvents` 只是不等待地轮询。
- **建议的 Node 驱动方式**：所有 WebGPU 调用都在 JS 主线程。每个异步操作在 C++ 侧记一条"待完成"；有待完成项时开一个 uv 定时器（或 idle/check 句柄），每轮调 `wgpuInstanceProcessEvents`，空了就停，不让事件循环空转、也不阻止进程退出。回调里不直接调 JS，只把结果放进队列，在同一轮末尾统一 resolve Promise——因为回调可能在 `queue.submit` 等任意调用内部触发。这与 dawn.node 用 `ProcessEvents` 的做法同构。若要更低延迟，可以另开线程 `wgpuDevicePoll(wait=true)`，回调里只 `uv_async_send`，但这时回调在别的线程上，要小心。
- 错误回调会**持锁调用**：uncaptured-error 与 device-lost 回调在 `ErrorSinkRaw::handle_error` 里调用，此时设备的错误汇聚互斥锁正被持有（[lib.rs:603-640](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/lib.rs#L601)，parking_lot 锁不可重入）。在这两个回调里再调会产生错误或动错误作用域的 API（比如 `pushErrorScope`）会自锁。所以这两类事件也必须先排队、出了调用再派发给 JS。

## 错误、错误作用域与设备丢失

- **uncaptured error**：只能在 `WGPUDeviceDescriptor.uncapturedErrorCallbackInfo` 里设，触发是**同步、内联**的：`createBuffer` 校验失败就在 `createBuffer` 里回调（实测）。命令编码器里的错误到 `wgpuCommandEncoderFinish` 才报（实测）。**不设这个回调时默认处理器直接 panic → abort**（[lib.rs:413](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/lib.rs#L413)，实测 `probe abort nohandler`）。
- **错误作用域**：`push/popErrorScope` 正常工作，类型 `Validation`/`OutOfMemory` 分得对。但：作用域栈是**按设备**的，规范（webgpu-headers 的 Errors.md）要求按线程；过滤器 `Internal` → panic；**栈空时 pop → `unwrap()` panic → abort**（[lib.rs:2716](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/lib.rs#L2716)，实测），规范要求 reject。设备丢失后 pop 不会报 lost。
- **无效对象**：创建失败返回非空的"错误对象"（与规范一致），可继续传递；但**带着无效对象的命令缓冲一旦 `wgpuQueueSubmit` 就 abort**（`queue_submit` 出错走 `handle_error_fatal`，[lib.rs:3089](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/lib.rs#L3089)，实测：一个 pipeline 因 bind group layout 无效而无效，`Finish` 报了 uncaptured error，接着 submit 直接杀进程）。规范里这只是一个校验错误。
- **设备丢失**：`deviceLostCallbackInfo` 的回调只在某个后续调用的错误链里出现 `DeviceError::Lost` 时触发，原因**固定填 `Destroyed`**，消息是 "Device lost"。`wgpuDeviceDestroy` 只把设备标为无效，**不触发 lost 回调**（wgpu-native 从不调 wgpu-core 的 `device_set_device_lost_closure`），`ProcessEvents`/`Poll` 之后也不触发；实测要等到下一次 `createCommandEncoder` 之类出错才触发。之后**对丢失的设备 `queue.submit` 会 abort**（实测）。`wgpuDeviceGetLostFuture` 未实现。驱动层真丢设备（TDR）时同样只能靠后续调用出错发现。
- 另外：设备对象最后一个引用释放时会**阻塞等 GPU 全部做完**（[lib.rs:184](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/lib.rs#L184)）。

## 选 lavapipe

本机 `wgpuInstanceEnumerateAdapters` 列出 3 个：Intel Arc B580（Vulkan，DiscreteGPU）、`llvmpipe (LLVM 21.1.8, 256 bits)`（Vulkan，**CPU**，vendorID 0x10005）、Intel（OpenGL，被标成 IntegratedGPU）。`requestAdapter` 的结果（`results/list-linux.txt`）：

| 请求 | 选中 |
|---|---|
| 不带选项 / `high-performance` | Intel Vulkan |
| `low-power` | **Intel OpenGL**（GL 适配器被标成集成显卡） |
| `forceFallbackAdapter: true` | **lavapipe** |
| `backendType: OpenGL` | Intel OpenGL |

办法：(1) `forceFallbackAdapter = true`；(2) 枚举后按 `adapterType == CPU` 或设备名含 `llvmpipe` 挑（等价于现在给 Dawn 的 `adapter=llvmpipe`）；(3) 进程环境 `VK_DRIVER_FILES`/`VK_ICD_FILENAMES` 指向 `lvp_icd.json`。无论哪种，**建实例时用 `WGPUInstanceExtras.backends = Vulkan`** 把 GL 后端关掉，免得 `low-power` 或默认选择落到 GL 上（GL 后端没有 binding array、subgroup 等）。wgpu-native 不读 `WGPU_ADAPTER_NAME`/`WGPU_BACKEND` 之类环境变量（那是 Rust `wgpu` crate 的工具函数），只有 `InstanceFlag_WithEnv` 读调试相关的几个。

## 线程安全

wgpu-core 的全局对象是线程安全的；wgpu-native 的句柄是 `Arc`，内部状态用 `parking_lot::Mutex`，所以对象可在任意线程使用。偏离 webgpu-headers 的 Multithreading/Errors 文档之处：错误作用域栈按设备而不是按线程；回调在"恰好在轮询的那个线程"上执行（包括 `queueSubmit` 内部）。日志回调是进程全局的。对 Node 模块来说，最简单的做法是所有调用都留在主线程。

## 与 WebGPU 规范的已知不一致（会影响我们的）

**会让进程 abort 的**（Node 模块必须在 C++ 侧拦住，或自编时改掉）：

1. 未实现（`unimplemented!()`，[src/unimplemented.rs](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/unimplemented.rs) 与 lib.rs 里的几个）：所有对象的 `*SetLabel`（即 JS 里给 `.label` 赋值）、`wgpuBufferGetMapState`、`wgpuInstanceWaitAny`、`wgpuShaderModuleGetCompilationInfo`、`wgpuDeviceCreate{Render,Compute}PipelineAsync`、`wgpuDeviceGetAdapterInfo`、`wgpuDeviceGetLostFuture`、`wgpuInstance{Get,Has}WGSLLanguageFeature(s)`、`wgpuGetProcAddress`、`wgpuTextureGetTextureBindingViewDimension`、`wgpuBuffer{Read,Write}MappedRange`、`wgpu{Get,Has}InstanceFeature(s)`、`ExternalTexture*`。实测 SetLabel、GetMapState、WaitAny、GetCompilationInfo、CreateComputePipelineAsync 都 abort（`results/abort-linux.txt`）。**引擎用到了其中三个**：`packages/gpu/src/pipeline-cache.ts` 的 `getCompilationInfo()`、`createRenderPipelineAsync`、`createComputePipelineAsync`。模块里要用同步创建 + 错误作用域来模拟（错误消息里有 naga 的行列信息）、`mapState` 自己记、`label` 只在创建时传、`device.adapterInfo` 从适配器抄。
2. 没设 uncaptured-error 回调时的任何校验错误；`popErrorScope` 栈空；错误过滤器 `Internal`。
3. `queue.submit` 遇到任何校验错误（包括命令缓冲引用了无效对象）或设备已丢失。
4. `getMappedRange` 出错（未映射、越界、对齐不对）；规范是抛 `OperationError`。
5. `surface.configure` 出错（如尺寸 0）、`getCurrentTexture` 底层出错、表面纹理 discard 失败。
6. 顶点缓冲布局里有空槽（`stepMode` 未定义且无属性），[lib.rs:2252](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/lib.rs#L2252)；各种非法枚举值、空指针（`expect("invalid ...")`）。JS 侧要先校验。

**行为不同的**：

7. 回调模式、Future、`WaitAny` 都不可用；回调可能在 `submit` 里触发（上一节）。
8. `destroy()` 不触发 `device.lost`；lost 的原因总是 `Destroyed`。
9. 未知或未映射的 `requiredFeatures` 被悄悄丢掉而不是报错：标准的 `subgroups`、`core-features-and-limits`、`texture-formats-tier1/2`、`texture-component-swizzle` 都既不报告也不生效（[conv.rs:1448](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/conv.rs#L1448)）。适配器报告的实验功能请求了反而失败。
10. 时间戳是原始 tick（见功能表）。
11. `queue.writeBuffer` 后不提交直接 `mapAsync`，读到的是旧数据（实测读到 0 而不是刚写的 1,2,3,4）：wgpu-core 把 writeBuffer 攒到下次 submit 才执行。规范里 writeBuffer 排在 mapAsync 之前。引擎的 `readBack` 总是先编码复制再 submit，不受影响，但测试里要留意。
12. `bindingArraySize`（标准字段）被忽略；binding array 需要原生限制。
13. `maxBindGroupsPlusVertexBuffers` 是哨兵值；`subgroupMinSize/MaxSize` 是 0。
14. 颜色附件的 `depthSlice` 未实现（只打 warn，渲染到 3D 纹理的某一层不行，[lib.rs:1228](https://github.com/gfx-rs/wgpu-native/blob/v29.0.1.1/src/lib.rs#L1228)）。引擎目前没用 `depthSlice`。
15. 着色器是 WGSL 经 naga 翻译，语言覆盖面与 Tint 不同（另一张调研票在做 naga 报告，这里不展开）。

## 对后续实现的提示

- 第 1–6 条决定了模块要么在 C++ 侧做大量"先校验再调用"，要么**自编 wgpu-native 并打补丁**：把 `handle_error_fatal` 的调用点改成 `handle_error`、`popErrorScope` 栈空改成回调错误状态、补上 SetLabel / GetMapState / 异步管线（wgpu-core 都有对应能力，只是 FFI 没接）。本机 Linux 与 Windows（llvm-mingw）都能 1 分钟内编完，且可顺便升到 wgpu-core 29.0.4。补丁量估计不大，但要长期跟上游 rebase。
- 呈现路径：GLFW 窗口 → `glfwGetX11Display/Window` 或 `glfwGetWin32Window` → `wgpuInstanceCreateSurface`，不必让 GLFW 建 GL 上下文（`GLFW_CLIENT_API = GLFW_NO_API`）。

## 复现

- `probe/probe.c`：`probe list`（适配器、功能、限制、requestAdapter 各选项）、`probe async <i>`（回调时机、线程、错误作用域、设备丢失）、`probe render <i> [count]`（multi-draw-indirect + binding array + 时间戳）、`probe abort <case>`（哪些调用让进程 abort）。`features.inc` 由头文件生成：`grep -oE '(WGPUFeatureName|WGPUNativeFeature)_[A-Za-z0-9]+ = 0x[0-9A-Fa-f]+' webgpu.h wgpu.h | grep -v Force32 | sed -E 's/^[^:]*://; s/^(\S+) = (\S+)/{\2, "\1"},/'`。
- Linux：`cc -std=c11 -D_GNU_SOURCE -I<rel>/include probe.c -L<rel>/lib -lwgpu_native -Wl,-rpath,<rel>/lib -lpthread`；`surface.c` 另加 `-lX11`，需要 X 显示。
- Windows：`x86_64-w64-mingw32-clang -I<rel>/include probe.c <rel>/lib/libwgpu_native.dll.a -o probe.exe`，Wine 下运行需要 `DISPLAY`（否则 winevulkan 不加载，枚举到 0 个适配器）。
- 当时的文件在 `~/.cache/icicle-wgpu/src/`（源码与发行包）和 `~/.cache/icicle-wgpu/rnative/`（probe、自编产物）。
