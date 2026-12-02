# 研究：dawn.node 的结构，能否改接 wgpu-native

> Ticket: icicle-game/icicle-engine#819（地图 #817）· 调研日期 2026-12-02
> 一手来源快照：
> - **[D]** Dawn `77f9a9aa5f7180958480de17680c61a84c006842`（2026-10-02），路径相对 `src/dawn/node/`，除非写了别的前缀。这正是 npm `webgpu@0.6.2` 的构建来源：`dawn-gpu/node-webgpu` 标签 `v0.6.2`（`9e52a4b`，2026-10-02）里子模块 `third_party/dawn` 指向这个提交，子模块 URL 是 `https://dawn.googlesource.com/dawn.git`（`.gitmodules`），不是分叉。
> - **[P]** 仓库里装的 `node_modules/.pnpm/webgpu@0.6.2/node_modules/webgpu/`（`index.js`、`types.d.ts`、`README.md`、`build/*.js`、`dist/`）。
> - **[W]** wgpu-native `v29.0.1.1`（`~/.cache/icicle-wgpu/src/rel/linux-x86_64-release`，`src/lib.rs`、`src/unimplemented.rs` 取自同一标签）。
> - **[H]** webgpu-headers：wgpu-native 钉在 `673658bc`（2026-05-07），Dawn 钉在 `a1dc7740`（2026-09-29，Dawn `DEPS:570`）。
> - **[IDL]** gpuweb `22507c95`（Dawn `DEPS:499`）的 `webgpu.idl`。
>
> 实测产物（不入库）：`~/.cache/icicle-wgpu/src/dawn`（稀疏克隆）、`~/.cache/icicle-wgpu/src/gen/`（idlgen 与 Dawn 生成器的输出）、`~/.cache/icicle-wgpu/dawn-node/cpptest/`（C++ 头 + wgpu-native 冒烟程序）、`~/.cache/icicle-wgpu/dawn-node/port-probe/`（把 dawn.node 全部源码对着 wgpu-native 头做 `-fsyntax-only` 的日志，`uniq-errors.txt` 是去重后的错误表）。
> 标 **（推断）** 的是我的工程判断，不是来源里写的。

## TL;DR

1. **能改接，而且比预想的便宜。** dawn.node 写的是 Dawn 的 C++ 包装 `wgpu::*`（`<webgpu/webgpu_cpp.h>`），这个头由 Dawn 的生成器从 `dawn.json` 产出。Dawn 的生成器本身就有一个只含标准 API 的目标（`webgpu_headers`，只启用 `native` 标签、排除 `dawn` 标签，产出 `include/webgpu_upstream/webgpu/webgpu_cpp.h`，[D] `generator/dawn_json_generator.py:1815-1846`）。我生成了它（5934 行），**删掉 8 行枚举值后就能对着 wgpu-native v29 的 `webgpu.h` 编译**，并在 lavapipe 上跑通了 `RequestAdapter → RequestDevice → CreateBuffer → MapAsync`（`cpptest/t.cpp`）。这 8 行正好是两个 webgpu-headers 版本之间 9 个提交新增的枚举。
2. **生成的 N-API 胶水层与 Dawn 无关。** idlgen 只读 IDL 和模板，产出 `WebGPU.h`（3308 行）+ `WebGPU.cpp`（11409 行），共 120 个接口类、117 个字典/结构、37 个枚举。连同 `interop/Core.*` 一起对着上面的头编译，**0 个错误**。
3. **要改的只有 `binding/`。** 对 wgpu-native 头做语法检查，22 个文件里共 **203 处不同的错误位置**，113 处在 `Converter.cpp`，绝大多数是 Dawn 专有的 `FeatureName` / `TextureFormat` / `WGSLLanguageFeatureName` 枚举 `case`，删掉即可。真正要重写的是：`dawn::native::Instance`（实例、枚举适配器、`AsyncRunner`）、toggles、`ComboLimits`、日志回调、`ForceLoss`、`CreateErrorShaderModule`、ResourceTable、subgroup matrix、`DawnCompilationMessageUtf16`、multi-draw（改走 `wgpu.h`）。
4. **难点不在编译，在运行时。** wgpu-native 有 35 个入口是 `unimplemented!()`（[W] `src/unimplemented.rs`），从 `extern "C"` 里 panic 会直接终止进程。dawn.node 会调到其中几个：所有对象的 `SetLabel`（20 个 binding 文件），`CreateComputePipelineAsync` / `CreateRenderPipelineAsync`（[D] `binding/GPUDevice.cpp:522,555`），`GetCompilationInfo`（`binding/GPUShaderModule.cpp:122`），`GetWGSLLanguageFeatures`（`binding/GPU.cpp:315`），`Device::GetAdapterInfo`（`binding/GPUDevice.cpp:294`）。引擎用了 `createComputePipelineAsync`（7 个文件）、`createRenderPipelineAsync`（2）、`getCompilationInfo`（4），所以这些要在 binding 里用同步调用 + error scope 模拟。
5. **工作量（推断）**：(a) 移植 dawn.node：编译链接通过约 2–3 天，跑通引擎测试约 1–2 周（大头是 wgpu 与 Dawn 的行为差异，那是其他票的范围）；(b) 自己写 IDL 生成器：1–2 周，只换来已经能用的东西，不建议；(c) 只手写引擎用到的部分（约 48 个方法，加上所有描述符和枚举）：2–3 周，丢掉 WebIDL 级别的参数校验，不建议。**推荐 (a)。**
6. **异步**：没有 libuv 钩子，没有线程安全函数。`AsyncRunner` 在有未完成任务时用 `setImmediate` 反复调 `wgpuInstanceProcessEvents`（[D] `binding/AsyncRunner.cpp:56-85`），等待期间 JS 线程空转。wgpu-native 的 `wgpuInstanceProcessEvents` 是“非阻塞地 poll 所有设备”（[W] `lib.rs:2836-2846`），实测只靠它就能完成 `mapAsync`，这套机制可以原样保留。
7. **许可证**：dawn.node 源码、生成器模板和生成的 `webgpu_cpp.h` 都是 BSD-3（“The Dawn & Tint Authors”）；保留每个文件头，再在分发包里附上 Dawn 的 `LICENSE`。另外还有 node-addon-api（MIT）、webgpu-headers（BSD-3）、gpuweb IDL（W3C Software and Document License）、wgpu-native（MIT/Apache-2.0）。

---

## 1. dawn.node 的结构

### 1.1 npm 包怎么装载 `.node`

- `index.js` 用 `createRequire` 加载 `dist/<platform>-<arch>/dawn.node`（macOS 是 `darwin-universal`），导出 `{ create, globals }`（[P] `index.js:5-11`）。
- 0.6.2 在 JS 层打了一个补丁：`GPUDevice.prototype.createBuffer/destroy` 被包了一层，用 `WeakRef` + `FinalizationRegistry` 记录每个设备的 buffer，`device.destroy()` 时把还处于 mapped 的 buffer 先 `unmap()`，因为“dawn.node leaves them mapped”（[P] `index.js:13-77`）。
- `types.d.ts` 只有 `create(options: string[]): GPU` 和 `globals: Object`，类型全部来自 `@webgpu/types`。
- `dist/linux-x64/dawn.node` 21.5 MB，静态链接了整个 Dawn + Tint，`NEEDED` 只有 libstdc++/libm/libgcc_s/libc。Windows 目录里另带 `dxcompiler.dll`、`d3dcompiler_47.dll` 和 DXC 的许可证文件（[P] `build/build.js` 的 `copyResult`）。
- 构建：`gclient sync` + CMake `-DDAWN_BUILD_NODE_BINDINGS=1 -DDAWN_USE_X11=OFF -DDAWN_USE_WAYLAND=OFF`，目标 `dawn.node`（[P] `build/build.js`）。

### 1.2 源码分层（[D]，行数为本次快照）

| 层 | 文件 | 行数 | 依赖 Dawn 吗 |
|---|---|---|---|
| 入口 | `Module.cpp`、`ManualConstructors.*`、`NapiSymbols.cpp`、`utils/Debug.h` | 474 | `Module.cpp:107` 调 `dawnProcSetProcs(&dawn::native::GetProcs())`；`utils/Debug.h:39` 引 `dawn/webgpu_cpp_print.h` |
| interop（手写核心） | `interop/Core.h`、`interop/Core.cpp`、`interop/NodeAPI.h` | ~1100 | 否（只用到 `src/utils/compiler.h`、`numeric.h` 的宏） |
| interop（生成） | `interop/WebGPU.h.tmpl`、`WebGPU.cpp.tmpl`、`WebGPUCommon.tmpl` + `Browser.idl`、`DawnExtensions.idl` + gpuweb `webgpu.idl` → idlgen | 模板+IDL ~1240；生成 14717 | 否 |
| 生成器 | Dawn `tools/src/cmd/idlgen/main.go` | 854 | 不依赖 `dawn.json`；需要 Go（`go.mod` 写 `go 1.26`）和 `github.com/ben-clayton/webidlparser` |
| binding | `binding/*.cpp/*.h`（GPU、GPUAdapter、GPUDevice…、`Converter`、`AsyncRunner`、`Flags`、`TogglesLoader`、`Errors`、`EventTarget`、`Split`、`IteratorHelper`） | 9948 | 是：`wgpu::*` C++ 包装 + `dawn::native` + Dawn 扩展 |
| 不属于 npm 包 | `standalone/`、`napi_v8/`、`test/` | — | GN 专用的独立 CTS runner（直接跑在 V8 上，`BUILD.gn:348-367`），可忽略 |

CMake：`interop/CMakeLists.txt:33-59` 用 `idlgen()` 从三份 IDL 生成 `WebGPU.h/.cpp`；`CMakeLists.txt:103-116` 把 `dawn_node` 链到 `dawncpp dawn_native dawn_proc libtint`；N-API 不链 libnode，而是从 `node-api-headers/symbols.js` 生成弱符号桩（Unix，`NapiSymbols.cpp`）或 `.lib`（Windows），`CMakeLists.txt:118-186`。`NAPI_DISABLE_CPP_EXCEPTIONS`（`interop/NodeAPI.h:34`），C++20。

### 1.3 binding 层调的是 C++ 接口

每个 binding 头都 `#include <webgpu/webgpu_cpp.h>`（28 个头），成员是 `wgpu::Buffer`、`wgpu::Device` 这类引用计数句柄，调用写成 `buffer_.MapAsync(..., wgpu::CallbackMode::AllowProcessEvents, lambda)`（`binding/GPUBuffer.cpp:77-106`）。只有一处直接调 C 函数：`wgpuInstanceProcessEvents`（`binding/AsyncRunner.cpp:81`）。

## 2. 生成的 interop 怎么处理各类 IDL 构造

| IDL 构造 | 生成/手写的处理 | 来源 |
|---|---|---|
| interface | 每个接口一个纯虚 C++ 类（`virtual ... method(Napi::Env, args...) = 0`）+ 一个 `Napi::ObjectWrap<W...>` 包装类，包装类持有 `std::unique_ptr<impl>`。属性生成 `InstanceAccessor`，常量生成 `StaticValue`，`[SameObject]` 属性在 `Bind()` 时一次性 `DefineProperty`。不可构造的接口用一个 `Napi::External` 标记挡住 JS 侧 `new` | `interop/WebGPU.cpp.tmpl:165-323,422-457` |
| 方法重载 | 按顺序逐个尝试把 `info` 转成参数 tuple，第一个成功的调用，全失败抛 `TypeError("no overload matched…")` | `WebGPU.cpp.tmpl:268-295` |
| 返回 Promise 的方法 | 外面包 `CatchExceptionIntoPromise`，同步异常变成 rejected promise | `WebGPU.cpp.tmpl:264-268` |
| dictionary | 生成一个 C++ struct；`FromJS` 每次对每个成员 `object.Get("name")` 再递归转换，有默认值的用 `FromJSOptional`；继承的字典先转父类成员 | `WebGPU.cpp.tmpl:350-405` |
| enum | 生成 `enum class`；`FromJS` 先 `ToString()`，再用一串 `if (str == "...")` 线性比较 | `WebGPU.cpp.tmpl:466-512` |
| sequence | `std::vector<T>`，只接受真正的 JS 数组（`IsArray()`），**不接受任意 iterable** | `interop/Core.h:639-664` |
| record | `std::unordered_map<K,V>` | `Core.h:666-700` |
| union | `std::variant<...>`，按声明顺序尝试 | `Core.h:701-734` |
| optional / nullable | `std::optional<T>`；未传的可选参数用 `DefaultedParameter` | `Core.h:615-637,771-797` |
| Promise | `interop::Promise<T>` 包 `Napi::Promise::Deferred`，自带状态（Pending/Resolved/Rejected/Discarded）。被 GC 时还是 Pending 会 `Fatal("Promise not resolved or rejected")` 直接终止进程，除非先 `Discard()` | `Core.h:198-320` |
| 整数 | `[Clamp]`/`[EnforceRange]` 有专门包装 `ClampedInteger`、`EnforceRangeInteger` | `Core.h:90-118,513-587` |
| ArrayBuffer / typed array | `Converter<ArrayBuffer>` 要求 `IsArrayBuffer()`；`TypedArrayOf<T>` 还检查元素类型 | `Core.h:340-398` |
| BufferSource | `Browser.idl` 里把 `AllowSharedBufferSource` 定义成 `ArrayBuffer or ArrayBufferView`，注释写着“NAPI doesn't have SharedArrayBuffer so comment out” | `interop/Browser.idl:64-72` |

**SharedArrayBuffer 实测**（当前 dawn.node 0.6.2，lavapipe，`~/.cache/icicle-wgpu/dawn-node/sab.mjs`）：`queue.writeBuffer(b, 0, new Float32Array(sab))` 成功；`writeBuffer(b, 0, sab)` 与 `writeBuffer(b, 0, new DataView(sab))` 都抛 “no overload matched”。也就是 SAB 上的 typed array 能用（N-API 的 `napi_get_typedarray_info` 照样给出数据指针，`binding/Converter.cpp:177-199` 直接取 `ArrayBuffer().Data() + ByteOffset()`），裸 SAB 和 SAB 上的 DataView 不行。移植后行为不变（同一份 interop 代码）。

**`getMappedRange`**：用 `Napi::ArrayBuffer::New(env, ptr, size)` 把映射内存直接包成外部 ArrayBuffer，`unmap()`/`destroy()` 时 `Detach()`（`binding/GPUBuffer.cpp:112-142,182-195`）。这依赖“允许外部 ArrayBuffer”，Node 允许；开启 V8 sandbox 的宿主（如 Electron）不允许（node-addon-api `napi.h:1126` 的 `NODE_API_NO_EXTERNAL_BUFFERS_ALLOWED`）。本引擎在 Node 里跑，不受影响（推断）。

## 3. 对象生命周期与 GC

- JS 对象 ↔ `ObjectWrap` ↔ `unique_ptr<binding impl>` ↔ `wgpu::X` 句柄（AddRef/Release）。JS 对象被 GC 回收时，包装类析构，句柄 Release。**GPU 资源何时释放取决于 GC**，除非调用显式 `destroy()`（`WebGPU.cpp.tmpl:155-172`）。
- 子对象持有父对象：例如 `GPUBuffer` 持有 `wgpu::Device` 和 `shared_ptr<AsyncRunner>`（`binding/GPUBuffer.h:94-101`），所以只要有一个 buffer 活着，设备就不会被释放。
- `~GPUDevice` 在没被显式销毁时先 `lost_promise_.Discard()` 再 `device_.Destroy()`（`binding/GPUDevice.cpp:217-231`）。设备通过一个带锁的全局 `wgpu::Device → GPUDevice*` 表找回 JS 对象，用于派发 `uncapturederror` 事件（`GPUDevice.cpp:211-214,262-267`）。
- `GPU` 对象持有 `dawn::native::Instance`（`binding/GPU.h:56`）。npm README 说只要 `create()` 的返回值还被引用，进程就不退出（[P] `README.md` “Lifetime”）。我们的 `packages/host-node/src/node-gpu.ts` 因为 “dawn.node crashes or deadlocks when the GC collects a Dawn instance while another one works” 而让每个实例活到进程结束。

## 4. 异步怎么驱动

- `AsyncRunner`（`binding/AsyncRunner.h:42-77`、`.cpp`）：每个异步操作建一个 `AsyncContext<T>`（RAII），构造时 `Begin()`、析构时 `End()`。计数从 0 变 1 时，用 `globalThis.setImmediate(fn)` 排一次任务，`fn` 里调 `wgpuInstanceProcessEvents`，只要计数还大于 0 就再排一次（`AsyncRunner.cpp:56-85`）。源码里的 TODO（crbug.com/dawn/1127）自己也承认频率太高。
- 回调模式：`MapAsync`、`OnSubmittedWorkDone`、`PopErrorScope`、`GetCompilationInfo`、`Create*PipelineAsync` 用 `AllowProcessEvents`（只在 `ProcessEvents` 里触发，所以一定在 JS 线程）；`RequestDevice` 和 device-lost 用 `AllowSpontaneous`（`binding/GPUAdapter.cpp:193-247`）。device-lost 的 context 标成 `AsyncPolling::kNotRequired`，不让一个永远 pending 的 promise 让 pump 一直转。`RequestDevice` 的回调按引用捕获了栈上的 `gpu_device`，即**依赖 Dawn 在调用内同步回调**。
- 适配器选择不是异步的：`requestAdapter` 用 `dawn::native::Instance::EnumerateAdapters` 同步列出后立即 resolve（`binding/GPU.cpp:203-215`）。
- 没有 `uv_*`、没有 `Napi::ThreadSafeFunction`（在 `binding/` 里 grep 不到）。
- 在 JS 层，部分拒绝通过 `AsyncRunner::Reject` 再推迟一个 `setImmediate`，以符合 WebGPU 对事件循环顺序的要求（`AsyncRunner.cpp:87-93`）。

**对 wgpu-native 的意义**：wgpu-native 不看 `CallbackMode`。`wgpuInstanceRequestAdapter` 在调用内同步回调（[W] `lib.rs:2848-2900`），`wgpuInstanceProcessEvents` = `poll_all_devices(false)`（`lib.rs:2836-2846`）。实测 `MapAsync` 只靠循环调 `ProcessEvents` 就能完成（`cpptest/t2.cpp`）。所以 `AsyncRunner` 的形状可以不变，只把 `dawn::native::Instance*` 换成 `wgpu::Instance`。`RequestDevice` 对同步回调的依赖在 wgpu-native 上也成立。风险：wgpu-native 的 device-lost 回调在设备被释放时触发，那可能发生在 GC 析构里，此时不能碰 JS（推断，要在实现票里验证）。

## 5. Dawn 专有依赖清单（file:line，均为 [D] `src/dawn/node/`）

对 wgpu-native 头做 `-fsyntax-only` 得到的完整表在 `~/.cache/icicle-wgpu/dawn-node/port-probe/uniq-errors.txt`（203 处不同位置）。按性质归类：

| 依赖 | 位置 | wgpu-native 上的替代 |
|---|---|---|
| `dawnProcSetProcs(&dawn::native::GetProcs())`（DawnProcTable） | `Module.cpp:34,107` | 删掉，直接链接 `wgpu_native` |
| `dawn::native::Instance`、`DawnInstanceDescriptor`、`BackendValidationLevel` | `binding/GPU.h:35,56`；`binding/GPU.cpp:113-125` | `wgpu::CreateInstance` + `wgpu.h` 的 `WGPUInstanceExtras`（backends、flags，[W] `wgpu.h:1124`） |
| `EnumerateAdapters` | `binding/GPU.cpp:206` | `wgpuInstanceEnumerateAdapters`（`wgpu.h:1483`）或同步的 `RequestAdapter` |
| `AsyncRunner` 持有 `dawn::native::Instance*` | `binding/AsyncRunner.h:37,48,68,74`；`.cpp:36,42,83` | 改持 `wgpu::Instance` |
| Toggles：`DawnTogglesDescriptor`、`TogglesLoader` | `binding/TogglesLoader.h:48`、`.cpp:49-50`；`binding/GPU.cpp:119,203`；`binding/GPUAdapter.cpp:225` | 删除（`enable/disable-dawn-features` 选项一并删除） |
| `dawn::utils::ComboLimits`（生成的、把 Dawn 的 limits 扩展结构串起来） | `binding/GPUAdapter.cpp:37,103,151-166`；`binding/GPUDevice.cpp:284`；`binding/GPUSupportedLimits.h:33-34,43,84`；`.cpp:38` | `wgpu::Limits`（需要时链上 `WGPUNativeLimits`） |
| `Device::SetLoggingCallback`、`wgpu::LoggingType` | `binding/GPUDevice.cpp:66-74,206` | 进程级 `wgpuSetLogCallback`（`wgpu.h:1492`） |
| `Device::ForceLoss` | `binding/GPUDevice.cpp:274` | 删除（只用于“stale adapter”路径），JS 侧自己 resolve lost |
| `Device::CreateErrorShaderModule` | `binding/GPUDevice.cpp:471` | 代码里含 `\0` 时改为在 binding 里报验证错误 |
| `DawnCompilationMessageUtf16` 链 | `binding/GPUShaderModule.cpp:62-69` | 删除（wgpu-native 根本没实现 `GetCompilationInfo`，见 §6） |
| ResourceTable（`chromium-experimental-sampling-resource-table`） | `binding/GPUResourceTable.*`；`binding/GPUDevice.cpp:429-433,601-605,617,630`；`binding/GPUCommandEncoder.cpp:59,77`；`binding/GPUComputePassEncoder.cpp:127-132`；`binding/Converter.cpp:1497-1523` | 无对应物，删除；T2 需要改用 wgpu 的 binding array（另一张票） |
| Subgroup matrix | `binding/GPUAdapterInfo.cpp:48-79,127-129`；`.h:68`；`binding/GPUAdapter.cpp:114-115` | 删除 |
| `MultiDrawIndirect`/`MultiDrawIndexedIndirect` | `binding/GPURenderPassEncoder.cpp:283,307` | `wgpuRenderPassEncoderMultiDrawIndirect(Count)`（`wgpu.h:1525-1528`），参数形状不同（drawCountBuffer 走 `...Count` 变体） |
| Dawn/Chromium 专有枚举值（FeatureName 75 处、WGSLLanguageFeatureName 21 处、TextureFormat 8 处、VertexFormat 1 处） | `binding/Converter.cpp:1700-1975` 一带（TextureFormat 在 `209`、`591` 两个方向的转换里） | 删 `case`；wgpu 原生特性（`WGPUNativeFeature_*`）按需加映射 |
| `dawn/webgpu_cpp_print.h` | `utils/Debug.h:39`；`binding/GPU.cpp:38` | 用 Dawn 生成器的 upstream 版 `webgpu_cpp_print.h`（同样要删那 8 个枚举） |
| `src/utils/compiler.h`、`numeric.h`（`DAWN_UNSAFE_BUFFERS`、`checked_cast` 等宏，14 处） | 多处 | 抄这两个头（432 行，BSD-3）或换成简单宏 |
| 构建：`common_compile_options`、`dawn_warnings_config`、`dawncpp`、`dawn_native`、`dawn_proc`、`libtint` | `CMakeLists.txt:97-116`；`binding/CMakeLists.txt:91-115`；`interop/CMakeLists.txt:61-83` | 自己写一个 CMake 目标，链 `wgpu_native`、node-addon-api（头文件）、node-api-headers |
| 生成器的 `dawn.json` 依赖 | idlgen **不**依赖；只有 `webgpu_cpp.h` 由 `generator/dawn_json_generator.py` + `src/dawn/dawn.json` + jinja2 生成 | 生成一次后入库（§7） |
| 头版本差异 | Dawn 的 upstream 子集 = webgpu-headers `a1dc7740`（`third_party/webgpu-headers/webgpu.h.diff` 为空）；wgpu-native v29.0.1.1 的 `webgpu.h` 与 `673658bc` 逐字节一致 | 两者差 9 个提交、8 行枚举：`FeatureName_{SubgroupSizeControl,TextureCompressionUnaligned,AtomicVec2uMinMax}`、`VertexFormat_Snorm10_10_10_2`、`WGSLLanguageFeatureName_{ImmediateAddressSpace,BufferView,SwizzleAssignment,FragmentDepth}`，从生成的 C++ 头里删掉即可 |

额外两处编译错误（`interop/WebGPU.h:246,2965`，`unique_ptr` 转换）是因为 `binding/GPU.h`、`GPUAdapterInfo.h` 解析失败引起的连锁错误，不是独立问题。

## 6. wgpu-native 上会让进程直接终止的调用

wgpu-native 的 `src/unimplemented.rs` 有 35 个函数体是 `unimplemented!()`，`lib.rs` 里还有 5 个 `unimplemented!`（`lib.rs:689-723`）。它们是 `extern "C"`，Rust 在这种函数里 panic 会终止进程（推断：Rust ≥1.81 的 `extern "C"` panic 行为）。dawn.node 当前会调到的：

| wgpu-native 未实现 | dawn.node 调用位置 | 引擎是否用到 | 移植时的处理 |
|---|---|---|---|
| `wgpu*SetLabel`（20 种对象） | 20 个 binding 文件里的 `setLabel` | 引擎没有 `.label =` 赋值（grep 为 0） | 只存在 binding 里，不往下传 |
| `wgpuDeviceCreateComputePipelineAsync` / `...RenderPipelineAsync` | `binding/GPUDevice.cpp:522,555` | 是（7 + 2 个文件） | 同步创建 + `PushErrorScope(Validation)`/`PopErrorScope` 拿错误，再 resolve/reject |
| `wgpuShaderModuleGetCompilationInfo` | `binding/GPUShaderModule.cpp:122` | 是（4 个文件） | 创建模块时用 error scope 捕获验证错误，存起来作为 messages（推断：消息里没有行列号，需要从 naga 的文本里解析） |
| `wgpuInstanceGetWGSLLanguageFeatures` | `binding/GPU.cpp:315` | 否 | 返回空集合 |
| `wgpuDeviceGetAdapterInfo` | `binding/GPUDevice.cpp:294` | 否（grep 为 0） | 设备创建时从适配器缓存一份 |
| `wgpuBufferGetMapState` | 未调用（binding 自己记状态） | — | 无需处理 |
| `wgpuInstanceWaitAny` | 未调用 | — | 无需处理 |

## 7. 三种做法的工作量（推断）

**(a) 移植 dawn.node 到 wgpu-native（推荐）**

照搬：`interop/`（Core + 3 个模板 + `Browser.idl`，`DawnExtensions.idl` 删掉不支持的部分）、`binding/` 全部、`Module.cpp`、`ManualConstructors.*`、`NapiSymbols.cpp`、`utils/Debug.h`；外加 Dawn 生成的 upstream `webgpu_cpp.h`、`webgpu_cpp_chained_struct.h`、`webgpu_cpp_print.h` 和 `include/webgpu/webgpu_enum_class_bitmasks.h`。

- 编译 + 链接：§5 表里的改动，约 2–3 天。`Converter.cpp` 占一半错误，但都是删 `case`。
- 运行时补齐：§6 的模拟、device-lost 的线程/GC 时机、wgpu 原生特性映射，约 3–5 天。
- 跑通引擎测试：约 1–2 周，主要是 wgpu 与 Dawn 的行为差异（naga 着色器、限制值、错误文本），属于地图里其他票。
- 生成物：建议把 `WebGPU.h/.cpp`（14.7k 行）和 `webgpu_cpp.h` 生成后入库，构建时不需要 Go 和 Python/jinja2；只有升级 IDL 或 webgpu-headers 时才重新生成。idlgen 实测用 Go 1.27.4 只需额外取 `tools/src/oswrapper`、`tools/src/fileutils` 两个本地模块就能跑。

**(b) 自己写 IDL 驱动的生成器**

已经能用的生成层与 Dawn 无关、对着 wgpu-native 0 错误，重写它只换来同样的东西。要覆盖的面：120 个接口、117 个字典、37 个枚举、重载、union、默认值、`[SameObject]`、setlike、`[Clamp]`/`[EnforceRange]`。用 TS 写（比如基于 webidl2 解析器）约 1–2 周。唯一好处是去掉 Go 依赖，但生成物入库后这个依赖本来就只在升级时出现。不建议。

**(c) 只手写引擎用到的 N-API 绑定**

引擎调用了 IDL 里 65 个方法中的约 48 个（`~/.cache/icicle-wgpu/dawn-node/used-methods.txt`，按 `.method(` grep 的粗略数）。没用到的主要是 occlusion query、render bundle、debug group、external texture。方法砍掉了，描述符字典和枚举砍不掉多少，而 `Converter` + 字典转换本来就是 binding 的大头（`Converter.cpp` 2171 行）。手写约 2–3 周，还丢掉 WebIDL 级别的参数校验和错误信息，测试里的错误路径可能需要重写。不建议。

## 8. 有没有官方的 `webgpu_cpp.h` 等价物

- **webgpu-headers 没有**：仓库只有 `webgpu.h`、`webgpu.yml`/`webgpu.json` 和生成 C 头的 Go 生成器（`gen/cheader.tmpl`），没有 C++ 模板。相关讨论还开着，例如 #579 “Init macros for designated initializers in C++”、#202 “Making language bindings portable over different versions of webgpu.h”。
- **eliemichel/WebGPU-Cpp（`webgpu.hpp`）**：MIT，单头文件，有 wgpu-native 版本，但它的 `wgpu-native-git-tag.txt` 是 **v24.0.3.1**，最后推送 2025-09-03，比我们要用的 v29 落后很多；而且 API 风格（小写方法名、自有 RAII 包装）和 Dawn 的 `wgpu::` 不同，用它意味着 binding 层要整体改写。WebGPU-distribution 只是取预编译库的 CMake 脚本。
- **Dawn 自己的 upstream `webgpu_cpp.h`** 就是事实上的等价物：Dawn CMake 把它作为 `dawn::webgpu_upstream_cpp_headers` 目标导出（[D] `src/dawn/CMakeLists.txt:235-279`），只含标准 API，且已证明能对着 wgpu-native v29 编译和运行（§TL;DR 第 1 条）。它与 dawn.node 用的 Dawn 版 `webgpu_cpp.h` 出自同一模板（`generator/templates/api_cpp.h`），binding 代码改动最小。**选它。**

## 9. 许可证与入库要求

- Dawn：`LICENSE` 第一节 `Files: *` 为 BSD-3-Clause，“Copyright 2017-2026 The Dawn & Tint Authors”；只有 `generator/templates/art/*`、`tools/android/webgpu/*` 是 Apache-2.0（`LICENSE:32-35`），我们不用。dawn.node 每个源文件都带 BSD-3 头；生成的 `webgpu_cpp.h` 也带（模板 `generator/templates/BSD_LICENSE`）。
- BSD-3 的义务：源码保留版权声明和条款（不要删文件头）；**二进制分发**（便携包、npm 包）要在文档或附带材料里复制声明和条款，所以 `package-desktop` 产物里要放 Dawn 的 `LICENSE`；不得用 Dawn/Google 的名义为我们的产品背书。修改后的文件可以加我们自己的版权行，但原声明要留着。
- npm `webgpu` 包 `package.json` 写的是 MIT，那是 node-webgpu 构建脚本的许可；dawn.node 本身仍是 Dawn 的 BSD-3（[P] `README.md` “License” 一节也只是链到 Dawn 的 LICENSE）。
- 其余要随包附带声明的：node-addon-api（MIT，头文件）、node-api-headers（MIT）、webgpu-headers（BSD-3，wgpu-native 的头里已有）、wgpu-native（MIT OR Apache-2.0，其依赖树的声明也要带，另一张票）、gpuweb `webgpu.idl`（W3C Software and Document License，文件头要求保留版权声明；只在生成时用，若入库则保留文件头）。idlgen 的 Go 依赖只在构建时使用，不随产物分发。

## 10. 给实现票的建议（推断）

1. 新包（例如 `packages/webgpu-native`）放 `vendor/dawn-node/`（保留原目录结构与文件头，加一个 `README` 写明来源提交 `77f9a9aa`）和 `vendor/webgpu_cpp/`（生成好的头，注明从 `dawn.json` 哪个提交生成、删了哪 8 行）。
2. 第一步先让 interop 层原样编译（已验证可行），再逐个文件改 binding；用 lavapipe 跑现有 gpu-node 测试作为回归网。
3. `AsyncRunner` 保留 `setImmediate` 轮询；以后如果 JS 线程空转的开销成了问题，再改成“工作线程 `wgpuDevicePoll(wait=true)` + `ThreadSafeFunction` 唤醒”。
4. 所有 wgpu-native 未实现的入口在 binding 里拦住，写一个测试遍历 `GPU*` 原型上的每个方法，保证不会走到 `unimplemented!()`。
5. 现有 `index.js` 里“destroy 时 unmap”的补丁，移植后在 C++ 的 `GPUDevice::destroy` 里直接做。
