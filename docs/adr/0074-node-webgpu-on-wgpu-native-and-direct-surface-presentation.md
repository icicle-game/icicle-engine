# Node 侧 WebGPU 改用自建 wgpu-native 模块，桌面窗口改走 GPUCanvasContext 直接呈现

> **Note:** N-API 绑定已由 [ADR-0077](0077-idiomatic-dotnet11-modernization.md) 取代：C# 用 `[LibraryImport]` 直接绑定 `libwgpu_native`。wgpu-native 的锁定、补丁与直接呈现仍以本文为准。

将 Node Host 与 Desktop Host 的 WebGPU 实现从 npm `webgpu`（Dawn）切换为仓库自建的原生 N-API 包 `@icicle-engine/webgpu-node`（`icicle-webgpu.node` + `libwgpu_native.so` / `wgpu_native.dll`），底层绑定至 `wgpu-native`（仅 Vulkan 后端）；同时将 Desktop Host 的窗口呈现从「离屏读回 + `.slice()` + GLFW OpenGL 3.3 上传」改为标准 `GPUCanvasContext` 直接呈现到原生窗口 Surface，彻底删除读回与 OpenGL 路径。Browser Host 继续使用浏览器内置 WebGPU，不受影响。

**为什么换掉 npm `webgpu` 与读回呈现。** npm `webgpu` 不暴露窗口 Surface，Desktop Host 只能每帧把渲染结果从 GPU 读回内存、拷贝进 JS 堆再经 OpenGL 上传到 GLFW 窗口。在 2560×1440 下这一套读回与上传每帧吃掉 10–13 ms 进程 CPU，画面稳定滞后 1–2 帧，编辑器帧率掉到刷新率以下。而自建 Dawn 需要庞大的构建工具链与数十分钟编译；`wgpu-native` 通过 Cargo + CMake 构建，产物小（Linux 约 13 MB、Windows 约 15 MB），原生支持 X11 / Win32 Vulkan Surface 与 `multi-draw-indirect`（Capability Tier T2），且可用 `llvm-mingw` 从 Linux 直接交叉编译 Windows x64。

**`@icicle-engine/webgpu-node` 的结构与边界。** 复用 Dawn `dawn.node` 的 C++ N-API 绑定与预生成的 IDL 胶水（`native/gen/` 提交入库，日常构建无需 Go），通过 `webgpu_cpp.h` 接到固定 tag 的 `wgpu-native` 上：
- **仅启用 Vulkan 后端**：Linux 与 Windows 统一使用 `WGPUInstanceBackend_Vulkan`（软件回退走 Mesa lavapipe / `llvmpipe`），避免 GL 后端缺少绑定数组/subgroup 以及 DX12 在 Wine 下的着色器编译问题。
- **补丁策略（`native/wgpu-native.patch`）**：将 `wgpu-native` 对非法输入或失效句柄直接中止进程的路径（标签设置、空 Error Scope 弹栈、提交/Surface 配置失败、`getMappedRange` 失败、QuerySet 重复释放等）改为返回标准 WebGPU 错误或空句柄。补丁还加了 `wgpuDevicePushThreadErrorScope`：只收调用线程错误的 Error Scope。wgpu 的 Error Scope 属于整个 Device，创建管线时若用普通的 scope，别的线程同时出的错会让好管线被判失败，自己又没人报告。
- **运行期与异步推进**：固定启用 `WGPUInstanceBackend_Vulkan` 与 `WGPUInstanceFlag_ValidationIndirectCall | WGPUInstanceFlag_DiscardHalLabels`（省去每帧 HAL 调试标签开销）；原生着色器模块改走 `wgpuDeviceCreateShaderModuleTrusted(..., WGPUShaderRuntimeChecks_None)` 跳过 Naga 软件越界与循环边界注入（仍完整执行 Naga WGSL 解析、类型与绑定校验，缓冲健壮性由 Vulkan 设备保障）。`GPUDeviceImpl` 侧以单 FIFO `_pendingOps` + 单微任务 + 单 `setTimeout(1)` 合并非阻塞轮询（每次仅调用一次 `wait=0` 的 `device_poll`），并暴露 `NativeGpuDevice.poll(): boolean` 供 Desktop Host 帧循环在每帧开始前主动排出已完成的异步操作；`GPUBufferImpl.mapAsync` 以代际计数保障 `unmap()`/`destroy()` 的 `AbortError` 语义不被并发重映射污染。
- **着色器报错定位**：naga 在着色器编译阶段（`createShaderModule` / `getCompilationInfo`）报出的无行号错误（`lineNum === 0`）不再按偏移 0 误标为第 1 行，保留原始诊断信息。

**Desktop Host 直接呈现契约。** GLFW 窗口一律以 `GLFW_NO_API` 创建，删除 OpenGL 3.3 上下文、函数加载器、全屏三角形着色器与 `presentFrame`：
- `PresentationTarget` 包装 `gpu.createCanvasContext(win.nativeHandle)`：格式取 Surface 首选（`bgra8unorm`），`alphaMode: "opaque"`，`presentMode` 优先 `mailbox`、驱动不支持时回退 `fifo`（如 NVIDIA Vulkan X11/XWayland），`usage` 按 Surface 能力掩码裁剪。
- 窗口像素尺寸变化或 `getCurrentTexture` 返回 `suboptimal`/`outdated` 时重新 `configure`；最小化（宽高为 0）时跳过本帧渲染与呈现；关窗前先 `unconfigure`。
- 每次 `present()` 后立即释放交换链纹理句柄，同时在 `GPUTexture` 上缓存不可变的宽高/格式/用途字段，避免呈现后查询尺寸触发失效句柄访问。
- 截图（`render.screenshot`）离屏渲染到 `rgba8unorm`（`RENDER_ATTACHMENT | COPY_SRC`）纹理、拾取（`render.pick` / `render.pick_rect`）离屏渲染到 `r32uint` / `rgba32uint` 纹理后再读回，均不受交换链格式与用途限制；Editor 的 Window Texture 交接（ADR-0059）与无窗口 `icicle run` / `editor-shot` 均保持离屏路径不变。

## Considered Options

- **自建 Dawn 并补出 Surface 绑定**：拒绝。依赖 depot_tools 与多 GB 源码树，编译耗时、升级与 Windows 交叉编译维护成本远高于 `wgpu-native`。
- **用 Rust（`napi-rs` 等）从零重写 Node WebGPU 绑定**：拒绝。需重做整套 WebGPU IDL 类型转换与参数校验，且与现有测试预期差异大；移植 `dawn.node` C++ 绑定能最大程度复用既有 WebIDL 胶水与语义。
- **保留 OpenGL 读回路径作为回退**：拒绝。同时维护两套呈现与窗口上下文路径会加倍测试矩阵，而 Vulkan Surface 在 Linux（X11/XWayland）、Windows 及 Wine 下均已实测跑通。
- **在 `wgpu-native` 中开放 DX12 / OpenGL 后端**：拒绝。仅留 Vulkan 让开发机真卡、CI 的 lavapipe、Windows 与 Wine 走同一套后端路径，减少跨后端分叉。

## Consequences

- **修订既有 ADR**：
  - 修订 ADR-0002、ADR-0004、ADR-0008、ADR-0010：Node Host 与 `gpu-node` 测试层的 WebGPU 入口由 npm `webgpu`（dawn.node）改为 `@icicle-engine/webgpu-node`（包图允许边与单包隔离规则同步更新）；`gpu-node` 仍默认走 lavapipe（需 `mesa-vulkan-drivers`），`ICICLE_GPU=hardware` 切真卡。
  - 修订 ADR-0057、ADR-0059：Desktop Host 彻底移除 OpenGL 3.3 与帧读回上传，改为 `GLFW_NO_API` + `GPUCanvasContext` 直接呈现；桌面便携包携带 `icicle-webgpu.node`、`libwgpu_native.so`/`wgpu_native.dll` 与对应许可证，不再包含 Dawn 二进制。
- **构建前提**：构建 `@icicle-engine/webgpu-node` 原生插件需要 CMake、Ninja、C++20 编译器与 Rust 工具链（`cargo`）；Windows x64 交叉编译通过 `llvm-mingw` + Rust `x86_64-pc-windows-gnullvm` 构建：Rust 侧开启 `-C target-feature=+crt-static` 使 `wgpu_native.dll` 静态链接 `libunwind`，C++ 插件侧通过 `MINGW` 静态运行时链接选项（`-static -static-libgcc -static-libstdc++`）使 `icicle-webgpu.node` 与 `icicle-desktop.node` 同样零非系统 DLL 依赖。
- **实测收益（RTX 5090，与 Dawn 交错对比）**：
  - 桌面直接呈现：2560×1440 编辑器每帧进程 CPU 从 13.3 ms 降至 2.5 ms（-81%），画面呈现滞后从 1–2 帧降为 0 帧，在 160 Hz 屏上稳锁 160 fps。
  - 无窗口与渲染 CPU：连同 HZB 逐层视图/BindGroup 缓存与 `DiscardHalLabels` 优化，在全部管线就绪的同等负载下，四个基准模板（`3d`、`showcase`、`virtual-geometry`、`physics-pile`）的连续帧 `run` 比 Dawn 快 13–56%（帧率高 15–72%），同步帧 `runsync` 快 24–151% 且 CPU 降低 16–55%。
