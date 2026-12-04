# 引擎全面迁移至 .NET 11（Native + WebAssembly 双端架构）与 Native/.NET 职责边界

将 `icicle-engine` 的核心实现语言与运行时从 TypeScript / Bun 全面迁移至 **.NET 11**（`net11.0` / C# 15），保留既有全部核心架构概念（`App`/`Plugin`/`Registry`、SoA `Page`/`Archetype`/`Chunk` ECS、`Commands`/`Sync Point`、`Schedule`/`Executor`、规范化 `World Hash`、`Render Graph`、GPU-driven `Forward+` / `Visibility Buffer` / `Virtual Geometry`、GPU 粒子/VFX、`Global SDF` + `DDGI` 实时 GI、`Lightmap GI`、可组合 `Volume`、默认 `TSR` 超分、2D `Render Path`、自绘 `GPU UI` 与 `Build Boundary`、独立纯协议 `Editor App`、`Inspection Protocol` JSON-RPC 2.0、10 位 `Asset Id` 与 TOML Authoring 资产格式、`Bake`、`CLI` 与 `MCP`），并同时保持 **Native 端**（无头 Host + 桌面 `Desktop Host`，支持 `PublishAot` 独立原生可执行发行）与 **Web 端**（`Browser Host`，基于 `.NET 11` `browser-wasm` + 浏览器 `navigator.gpu`）的完整运行与发布能力。

## Native/WASM 与 .NET 11 职责边界

| 子系统 | Native 端（`.NET 11` + `PublishAot`） | Web 端（`.NET 11 browser-wasm`） | 选型依据 |
| --- | --- | --- | --- |
| **WebGPU 图形接口** | **Native**：`[LibraryImport]` 复用 `libicicle_webgpu` + 已打补丁的 `libwgpu_native`（v29.0.1.1，仅 Vulkan 后端，含 11 处 panic 降级与 4 个 Vulkan 零拷贝互操作导出）。 | **Web 原生**：`[JSImport]` 薄桥接浏览器 `navigator.gpu`（句柄表 + `Span`/TypedArray 传输）。 | 既有 112 个 C ABI 导出与二进制热路径（`create_bind_group_bin`、`begin_render_pass_bin`、`get_mapped_range`）已验证通过；浏览器无 Vulkan，必须直连 `navigator.gpu`。 |
| **桌面窗口、输入、音频、原生超分** | **Native**：`[LibraryImport]` 复用 `libicicle_desktop`（36 导出：GLFW 3.4 + X11 XIM 补丁、IME、剪贴板、光标、指针锁定、手柄、miniaudio 0.11.26、Vulkan 探针、3 帧 ring-buffer Vulkan compute 超分；统一修正 Windows `ICICLE_FSR_DLL` 环境变量同步）。 | **Web 原生**：`[JSImport]` 桥接 Canvas/`OffscreenCanvas`、DOM 输入/IME/剪贴板/指针锁定/Gamepad、Web Audio API（HRTF `PannerNode`）、`localStorage`（降级内存存储）。 | 窗口系统、音频设备与硬件超分 SDK 属 OS 边界，由 `Host` 契约隔离。 |
| **ECS 存储、Commands 回放、Transform 传播** | **纯 .NET 11 C#**（`NativeMemory.AlignedAlloc` 非托管 `Page`/`Chunk` + `Vector128`/`Vector256` `f64` 精度）。 | **共用同一份纯 .NET 11 C#**（支持 Wasm SIMD）。 | 原 `ecs.cpp`（738 行）为绕过 JS 解释/GC 而设，受限于单 `World` 全局指针与 32 位 4 GiB 偏移；C# 非托管内存与 SIMD 支持多 `World`、64 位寻址与跨端同源。 |
| **文字排版与字形光栅化** | **Native**：同源 `icicle_text.c`（231 行）+ FreeType 2.15.0 + HarfBuzz 15.1.0 编译为 `libicicle_text`（移除 `setjmp.h` 的 `__builtin_trap()` 遮蔽，改用宿主 libc 真实 `setjmp`/`longjmp` 以防畸形字体终止进程）；上层 `layoutText`/UAX #14/`sfntCovers` 为纯 C#。 | **WASM 复用**：`[JSImport]` 加载已提交的 `icicle-text.wasm`（1.18 MB，同源 FT 2.15 + HB 15.1），保留独立实例沙箱 `probe()` 与 trap 自愈；上层排版共用纯 C#。 | 同版本同源码保证双端字形度量与像素一致；C# `string` 原生 UTF-16 可零拷贝传入 `itx_shape`。 |
| **图像解码、Mipmap、Mesh SDF、Meshoptimizer、MikkTSpace** | **Native**：同源 `importers/native/*.cpp` + `libdeflate` 1.25 + 上游 `meshoptimizer`（5 个 C ABI 函数）+ `mikktspace`（1 函数）编入 `libicicle_import`（`fail()` 改 C++ 异常 + `extern "C"` 边界 `try/catch` 保证 `Array<T>` RAII 无泄漏，全局状态改 `thread_local`）；PNG 编码采用纯 C# + `ZLibStream`。 | **WASM 按需复用**：Baked 发行包不携带；`--no-bake` / 浏览器编辑期通过 `[JSImport]` 按需加载 `icicle-import.wasm`（97 KB，零 WASI 导入）与 meshopt/mikktspace WASM。 | 保持 PNG/JPEG 解码与 `f64` BVH Mesh SDF 逐字节对齐，同时不增加 Web 发行包体积。 |
| **2.5D NavMesh** | **纯 .NET 11 C#**（移植原 778 行零依赖 Rust `nav/src/lib.rs` 算法）。 | **共用同一份纯 .NET 11 C#**。 | 消除独立 Rust/WASM 产物及原 `alloc` 1 字节对齐隐患，保持确定性 A* 与 SSFA 路径一致。 |
| **Jolt Physics** | **Native**：基于 `JoltPhysicsSharp`（原生 `joltc` C ABI）或同构 C ABI 原生库实现 `Icicle.Physics.Jolt`，释放真正多线程并移除 `collector.ts` 的 `data:` URI 注入。 | **Web**：`[JSImport]` 批量缓冲桥接 `jolt-physics` WASM（每步扁平 TypedArray 交换位姿/速度/接触事件）。 | 引擎仅消费 5 种凸形状、5 种关节、`CharacterVirtual`、4 种窄相查询与 2 个监听器，统一收敛于 `IPhysicsBackend`。 |
| **WESL 着色器链接器** | **纯 .NET 11 C#**（支持扁平 `import`/`as`/`package::`、`@if`/`@elif`/`@else`、`enable` 合并、`constants::` 替换、reachability 裁剪、作用域感知 mangling 与 source map）。 | **共用同一份纯 .NET 11 C#**。 | 全仓 88 块生产着色器（7,842 行）仅使用极窄 WESL 子集（127 扁平 import、14 一元 `@if`、2 `@else`、1 `package::`、0 嵌套花括号、0 `super::`）；纯 C# 零原生依赖、NativeAOT 友好。 |
| **TOML、glTF/VRM、MCP** | **纯 .NET 11 C#（零反射 / NativeAOT 安全）**：自研 TOML 解析器与规范化 emitter；`System.Text.Json` glTF 2.0/GLB + VRM 0.x/1.0 解析器；纯 C# JSON-RPC 2.0 stdio MCP 服务（6 个 Tool）。 | TOML 与 glTF/VRM 共用同一份纯 C#。 | 彻底规避 `PublishAot` 与 `browser-wasm` trimming 反射警告。 |
| **UI、Editor、Render、Audio、CLI** | **纯 .NET 11 C#**。 | `Icicle.UI`、`Icicle.Render`、`Icicle.Audio` 与 `Icicle.Editor` 核心共用纯 C#。 | 单一语言栈，保持 `Icicle.UI` 不含 Editor、`Icicle.Editor` 为纯协议客户端。 |
| **`Game` / `Script` 加载与发布** | **开发期**：`Microsoft.CodeAnalysis.CSharp`（Roslyn）将 Project `code/` 下 `.cs` 编译进可卸载 `AssemblyLoadContext(isCollectible: true)` 支持 `host.rebuild_app` 热重载。<br>**发行期**：`icicle publish --target desktop` 生成临时 `.csproj` 静态编译 `Game` `.cs` 并通过 `dotnet publish -p:PublishAot=true`（可选 `--no-aot`）输出独立可执行 + 原生库 + `baked/`。 | **发行期**：`icicle publish --target web` 生成临时 `Microsoft.NET.Sdk.WebAssembly` 项目静态输出 `browser-wasm` 静态包 + `icicle-browser.js` + `baked/`；`icicle preview` 以 `COOP: same-origin` / `COEP: require-corp` 提供 HTTP 服务。 | 保持独立 Project 目录无需手写 `.csproj` / `package.json`，同时满足零外部依赖发布。 |
| **多线程 `ParallelExecutor`** | **Native**：共享地址空间工作线程直接并发处理 `World` 非托管 `Page` 的交错 `Slice`，按 `Slice` 序确定性合流（`SingleThreadExecutor` 为参照）。 | **Web**：`auto` 在非多线程 Wasm / 非跨源隔离下自动降级 `SingleThreadExecutor`，多线程 Wasm 下启用 `ParallelExecutor`。 | 消除 JS Worker 跨线程重建 `App` 与 `SharedArrayBuffer` 邮箱复杂度，保持 `World Hash` 确定性。 |

## 解决方案与项目依赖图

采用 `IcicleEngine.slnx`、`global.json`（SDK `11.0.100`）、`Directory.Build.props`（`net11.0`、`LangVersion=latest`、`Nullable=enable`、`AllowUnsafeBlocks=true`、`IsAotCompatible=true`）与 `Directory.Packages.props` 中央版本管理。项目依赖边由 `tests/Icicle.Architecture.Tests` 强制守护：

- `Icicle.Types` → `[]`
- `Icicle.Core` → `["Icicle.Types"]`（零第三方依赖）
- `Icicle.Audio` → `["Icicle.Core"]`
- `Icicle.Gpu` → `["Icicle.Types"]`
- `Icicle.Text` → `["Icicle.Core"]`
- `Icicle.Render` → `["Icicle.Core", "Icicle.Gpu", "Icicle.Text"]`
- `Icicle.UI` → `["Icicle.Core", "Icicle.Gpu", "Icicle.Render", "Icicle.Text"]`（禁止包含或依赖 `Icicle.Editor`）
- `Icicle.Editor` → `["Icicle.Core", "Icicle.UI"]`（禁止依赖 `Icicle.Render`）
- `Icicle.Physics` → `["Icicle.Core"]`
- `Icicle.Physics.Jolt` → `["Icicle.Core", "Icicle.Physics"]`
- `Icicle.Importers` → `["Icicle.Core", "Icicle.Render"]`
- `Icicle.WebGpu.Native` → `["Icicle.Gpu"]`
- `Icicle.IO` → `["Icicle.Core"]`（零第三方依赖）
- `Icicle.Host.Native` → `["Icicle.Core", "Icicle.IO", "Icicle.Gpu", "Icicle.WebGpu.Native"]`
- `Icicle.Host.Desktop` → `["Icicle.Core", "Icicle.Gpu", "Icicle.Host.Native", "Icicle.Text", "Icicle.WebGpu.Native"]`
- `Icicle.Host.Browser` → `["Icicle.Core", "Icicle.Gpu", "Icicle.Text"]`
- `Icicle.Mcp` → `["Icicle.Core", "Icicle.Host.Native"]`
- `Icicle.Cli` → 上述全套运行与编辑器包（不含 `Icicle.Host.Browser` 运行时引用，发布 Web 时按模板项目生成引用）

原 `packages/vite` 由 `Icicle.Host.Browser` 的静态 ES module 桥接与 `Icicle.Cli` 的 `publish --target web` / `preview` 替代。

## 迁移与退场策略

在集成分支 `feat/dotnet11-migration` 上，先保留既有 `packages/` 作为对照基准以逐字迁移着色器、算法、布局、i18n 与测试夹具；按依赖拓扑波次以 TDD 垂直切片完成全部 `.NET 11` 项目、10 个 `examples/` 与 2 个 `templates/` 迁移并通过单元、`llvmpipe` GPU、无头 Chromium `browser-wasm` 及双端 `publish` 验收后，在收尾阶段退场旧 TypeScript/Bun 源码并同步更新 `GLOSSARY.md`、`AGENTS.md` 与 `README.md`。

## Considered Options

- **继续在 Native 端通过 Wasmtime 运行 `ecs.wasm` / `icicle-text.wasm` / `icicle-import.wasm` / `nav.wasm` / `jolt.wasm`**：拒绝。引入 Wasmtime 原生运行时额外体积与跨边界开销，丧失 NativeAOT 64 位寻址与原生多线程优势；仅 Web 端保留现成 `icicle-text.wasm` / `icicle-import.wasm` 沙箱复用。
- **Day-1 弃用 `libicicle_webgpu` 直接手写 `webgpu.h` 全量 P/Invoke**：拒绝（暂缓）。`libicicle_webgpu`（112 导出）已封装好 `wgpu-native` 异步轮询与热路径二进制打包且已编译就绪，直接复用可立即跑通 `llvmpipe` GPU 测试；接口完全藏在 `Icicle.WebGpu.Native` 内部，后续可无痛替换为直连 `libwgpu_native`。
- **使用 `wesl-rs` 编译原生/WASM 共享库链接着色器**：拒绝。全仓仅用极窄 WESL 子集，纯 C# 链接器可在 1,000 行内覆盖全部生产与测试需求且零额外跨平台二进制产物。
- **使用 `Blazor` UI 或浏览器 DOM 重写 Editor**：拒绝。破坏既有自绘 `GPU UI` 与独立纯协议 `Editor App` 架构。
- **要求每个游戏 Project 手写 `.csproj` 与 `NuGet.Config`**：拒绝。违背既有零脚手架 Project 约定（`project.icicle` + `assets/` + `src/*.cs` + `.uid`）；开发期用 Roslyn 动态编译，发行期由 `icicle publish` 自动生成临时构建工程。

## Consequences

- **修订既有 ADR**：将 ADR-0002、ADR-0004、ADR-0007、ADR-0008、ADR-0009、ADR-0045、ADR-0050、ADR-0071、ADR-0072、ADR-0073 的实现宿主与语言从 TypeScript/Node/Bun 修订为 `.NET 11`（C# 15 + `browser-wasm` + NativeAOT），同时保持 ADR-0001/0003/0005/0006/0011–0070/0074/0075 的领域契约、数据格式与 GPU 管线语义不变。
- **构建前提**：需要 `.NET SDK 11.0.100` 及 `wasm-tools`（Web 端构建）；重建原生共享库需要 CMake、C++20 编译器与 Cargo（`wgpu-native`）。
- **风险与约束**：
  - `browser-wasm` 默认启用 Mono 稳态运行时，并提供 `-p:UseMonoRuntime=false` 开关跟踪 `.NET 11` CoreCLR-on-Wasm；两者共享同一套 `[JSImport]` 代码。
  - 原生 `icicle_text` 与 `icicle_import` 必须先解除 `__builtin_trap()` 才能在 .NET 进程内安全调用不可信字体与图像文件。
  - 既有 `.scene`/`.material`/`.anim`/`.vfx`/`project.icicle`/`*.import`/`*.run` 资产格式保持兼容；仅代码 `Script` 从 `.ts` 迁为 `.cs`（`Asset Id` 保持不变）。
