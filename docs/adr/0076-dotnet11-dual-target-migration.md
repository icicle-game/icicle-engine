# 引擎全面迁移至 .NET 11（Native + WebAssembly 双端架构）与最小 Native 边界

> **Note:** 下文有几处已改。依赖图：`Icicle.Types` 由 [ADR-0077](0077-idiomatic-dotnet11-modernization.md) 删除，`Icicle.Physics.Bepu` 与 BepuPhysics 由 [ADR-0078](0078-jolt-physics-dual-target-backend.md) 换成自己编译的 Jolt，`Icicle.IO` 与 `Icicle.Mcp` 由 [ADR-0087](0087-modules-a-game-can-leave-out.md) 并入 `Icicle.Host.Native` 与 `Icicle.Cli`；现行的边以 `PackageGraphTests.cs` 的 `AllowedEdges` 为准。原生库：`libicicle_webgpu` 由 [ADR-0077](0077-idiomatic-dotnet11-modernization.md) 删除，C# 直接绑定 `libwgpu_native`；[ADR-0078](0078-jolt-physics-dual-target-backend.md) 增加了 `libicicle_jolt` 与 `icicle-jolt.wasm`。Project 自带 `.csproj`，Transform 用 `float` SIMD 计算（[ADR-0077](0077-idiomatic-dotnet11-modernization.md)）。把 NuGetAudit 警告当作错误的设置后来移除了。

将 `icicle-engine` 的核心实现语言与运行时从 TypeScript / Bun 全面迁移至 **.NET 11**（`net11.0` / C# 15），保留既有全部核心架构概念（`App`/`Plugin`/`Registry`、SoA `Page`/`Archetype`/`Chunk` ECS、`Commands`/`Sync Point`、`Schedule`/`Executor`、规范化 `World Hash`、`Render Graph`、GPU-driven `Forward+` / `Visibility Buffer` / `Virtual Geometry`、GPU 粒子/VFX、`Global SDF` + `DDGI` 实时 GI、`Lightmap GI`、可组合 `Volume`、默认 `TSR` 超分、2D `Render Path`、自绘 `GPU UI` 与 `Build Boundary`、独立纯协议 `Editor App`、`Inspection Protocol` JSON-RPC 2.0、10 位 `Asset Id` 与 TOML Authoring 资产格式、`Bake`、`CLI` 与 `MCP`），并同时保持 **Native 端**（无头 Host + 桌面 `Desktop Host`，支持 `PublishAot` 独立原生可执行发行）与 **Web 端**（`Browser Host`，基于 `.NET 11` `browser-wasm` + 浏览器 `navigator.gpu`）的完整运行与发布能力。

## 核心原则：非必要不使用 Native + 严格第三方供应链审计

此前仓库把部分 CPU 热点放进 C++/Rust WASM，主要是为绕过 JavaScript/TypeScript 的解释与 GC 瓶颈。在 **.NET 11**（RyuJIT / NativeAOT / `Span<T>` / `NativeMemory` / `Vector128`–`Vector256` / Wasm SIMD / BCL `ZLibStream`）下，**所有纯 CPU 算法与内存数据处理均迁移为内存安全的纯 .NET 11 C#**，Native 边界严格收紧至 **仅 3 处不可替代的 OS/硬件驱动或超大型复杂规范**：

### 1. 严格必要的 Native / WASM 边界（仅 3 项，均自官方锁定 commit 源码构建）

| 序号 | 子系统 | Native 端（`.NET 11` `[LibraryImport]`） | Web 端（`.NET 11 browser-wasm`） | 上游来源 / 锁定版本 / 许可证 | 为何不可纯 C# 替代 |
| ---: | --- | --- | --- | --- | --- |
| 1 | **WebGPU 图形驱动** | `libicicle_webgpu` + 已打补丁 `libwgpu_native`（Vulkan） | `[JSImport]` 桥接浏览器 `navigator.gpu` | `gfx-rs/wgpu-native` `v29.0.1.1` (`6aed50955d934ac36049ba8d002034841633ae02`), Apache-2.0 / MIT | OS Vulkan 驱动与 WGSL→SPIR-V（Naga）编译属图形驱动边界；浏览器端直连 `navigator.gpu`。 |
| 2 | **桌面窗口、输入法、音频设备、硬件超分** | `libicicle_desktop`（36 导出，统一修复 Windows `ICICLE_FSR_DLL` 同步） | `[JSImport]` 桥接 Canvas/DOM/IME/Gamepad、Web Audio API、WGSL | `glfw/glfw` `3.4` (`7b6aead9fb88b3623e3b3725ebb42670cbe4c579`), Zlib；`mackron/miniaudio` `0.11.26` (`877ea4a7c2601c7b0f2a44e83dfac42e6470fea6`), MIT-0，含其 `extras/stb_vorbis.c` `1.22`（Ogg Vorbis 解码）, MIT | OS 窗口句柄、X11 XIM / Win32 IMM32 输入法、声卡驱动与 GPU 厂商超分 SDK 属系统 ABI 边界。 |
| 3 | **OpenType 塑形与可变字体微调光栅化** | 同源 `native/text/icicle_text.c`（231 行）编为 `libicicle_text`（移除 `setjmp.h` `__builtin_trap()` 遮蔽，改用宿主真实 `setjmp`/`longjmp`） | `[JSImport]` 复用同源 `native/wasm/icicle-text.wasm`（1.18 MB，保留独立实例沙箱 `probe()` 与 trap 自愈） | `freetype` `2.15.0` (`37515cf56ba3349656049edbed89ffc6f6466f2d`), FTL；`harfbuzz` `15.1.0` (`3df40d9b98d6b32f0e4288d4ecfbb158ddb3a372`), MIT | OpenType GSUB/GPOS、`fvar`/`gvar` 可变字体与 FreeType light auto-hinter 合计 ~30 万行，且需保证 Native/Web 字形度量与黄金图逐像素一致；上层 `layoutText`/UAX #14/`sfntCovers` 仍为纯 C#。 |

### 2. 全部收归纯 .NET 11 C# 的子系统（双端 100% 同源，零 Native / 零额外 WASM）

| 子系统 | 原实现 | .NET 11 纯 C# 实现 | 收益 |
| --- | --- | --- | --- |
| **ECS 存储、Commands 回放、Transform 传播** | `ecs.cpp`（738 行 C++ WASM） | `NativeMemory.AlignedAlloc` 非托管 `Page`/`Chunk` + `Vector128`/`Vector256` `f64` 精度 | 解除单 World 全局指针与 32 位 4 GiB 限制，支持多 World 与共享地址空间多线程。 |
| **2.5D NavMesh** | `nav/src/lib.rs`（778 行 Rust WASM） | 纯 C#（`PriorityQueue` + `Span<float>`，确定性 A* + SSFA） | 消除独立 Rust/WASM 产物与原 `alloc` 1 字节对齐 UB。 |
| **物理引擎后端** | `jolt-physics` WASM | **`Icicle.Physics.Bepu`**（纯 C# SIMD `BepuPhysics`，实现可替换 `icicle.physics.backend` 契约） | 零不透明第三方预编译原生二进制，NativeAOT 与 `browser-wasm` 完全同源，无需 JS 物理桥与 `data:` URI hack。 |
| **图像解码/编码 & Mipmap** | `png.cpp` + `libdeflate` + `jpeg.cpp` + `mips.cpp` + `fast-png` | 纯 C#（PNG 复用 BCL `System.IO.Compression.ZLibStream` 支持 1/2/4/8/16-bit、Adam7、PLTE/tRNS；整数 IDCT Baseline/Extended/Progressive JPEG；线性光 mip 链 + sRGB LUT） | 内存安全（托管边界检查）、零 `__builtin_trap()`、零 `icicle-import.wasm`、双端逐像素一致。 |
| **Mesh SDF 烘焙** | `sdf.cpp`（933 行 C++ WASM） | 纯 C#（`double` BVH + 细长三角形切段 + winding number） | 零 C++ 内存泄漏风险、支持并行导入、双端逐位一致。 |
| **MikkTSpace 切线与 Meshoptimizer（5 API）** | npm `mikktspace` + `meshoptimizer` WASM | 纯 C#（MikkTSpace + 退化网格 $O(n)$ 保护；position remap、flex meshlet 切分、bounds/cone、sphere bounds、锁边界 QEM 简化） | 消除 2 个 WASM 依赖，离线 `Bake` 与在线导入纯托管完成。 |
| **WESL 着色器链接器** | npm `wesl` | 纯 C#（扁平 `import`/`as`/`package::`、`@if`/`@elif`/`@else`、`enable` 合并、`constants::` 替换、reachability 裁剪、作用域 mangling、source map） | 全仓 88 块生产着色器仅用极窄子集，零原生依赖、AOT 安全。 |
| **TOML / glTF 2.0 & GLB / VRM / MCP** | `smol-toml` / `@gltf-transform` / `@modelcontextprotocol/server` | 纯 C# 零反射实现（`System.Text.Json` + 规范化 TOML emitter + 6-tool stdio JSON-RPC MCP） | 零第三方依赖、零 `PublishAot` / trimming 反射警告。 |
| **Render / UI / Editor / Audio 混音 / CLI** | TypeScript | 纯 C# | 单一语言栈，保持 `Icicle.UI` 不含 Editor、`Icicle.Editor` 为纯协议客户端。 |
| **`Game` / `Script` 加载与发布** | Bun 模块 hook / `bun build --compile` / Vite | 开发期 Roslyn 编译至可卸载 `AssemblyLoadContext`；发行期 `icicle publish --target desktop`（`PublishAot=true`）与 `--target web`（`browser-wasm`） | 保持独立 Project 目录零 `.csproj`，桌面/Web 均输出零外部依赖发行包。 |

### 3. 第三方 NuGet 包来源与安全性审计记录（2026-12-04 核验）

仓库在 `Directory.Build.props` 全局启用 `NuGetAudit=true`、`NuGetAuditLevel=low`、`NuGetAuditMode=all`，并将 `NU1901`–`NU1904` 视为编译错误。

**已批准入库**：

| 包名 | 版本 | 作用域 | 作者 / Verified Owner | 源码仓库与溯源 | 许可证 | 签名 / 原生二进制 | 已知 CVE |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `BepuPhysics`（+ `BepuUtilities`） | `2.5.0-beta.33` | 唯一游戏运行时依赖 | Ross Nordby (`bepuentertainment`, 826k+ 下载, 2,990 stars) | `https://github.com/bepu/bepuphysics2` @ `29ed466870534c413aba9eeccd813cf15d135d0b`（SHA-256 `9c1db047...3f1d03`） | Apache-2.0 | NuGet `.signature.p7s` 已签 / **0 个原生二进制** | 0 |
| `Microsoft.CodeAnalysis.CSharp` | `5.12.0` | 仅开发期（`PublishAot=true` 排除） | Microsoft / `RoslynTeam` (**Verified**, 2.07B 下载) | `https://github.com/dotnet/roslyn` | MIT | 官方签名 / 纯托管 | 0 |
| `Microsoft.NET.Test.Sdk` | `18.12.0` | 仅测试 | Microsoft / `vstest` (**Verified**, 2.09B 下载) | `https://github.com/microsoft/vstest` | MIT | 官方签名 | 0 |
| `xunit` / `xunit.runner.visualstudio` | `2.9.3` / `4.0.1` | 仅测试 | `xunit` (**Verified**, 1.18B+ 下载) | xUnit.net | Apache-2.0 | 官方签名 | 0 |
| `Microsoft.Playwright` | `1.65.2` | 仅浏览器测试 | Microsoft / `playwright` (**Verified**, 82M 下载) | `https://github.com/microsoft/playwright-dotnet` | MIT | 官方签名 | 0 |

**已审计并拒绝**：
- `JoltPhysicsSharp` `2.30.0`：个人未验证 Owner（`amerkoleci`），且传递拉取不透明预编译原生二进制包 `JoltPhysics.Native`；同时不支持 `browser-wasm`，违背「非必要不用 Native」与供应链最小信任原则。
- `SixLabors.Fonts` `3.2.1`：采用 Split 商业许可（非纯 MIT/Apache-2.0），且可变字体 `gvar`/HarfBuzz GPOS/light auto-hinting 与既有字形黄金图存在差异。
- `Tomlyn` / `SharpGLTF` / `ModelContextProtocol`：自研纯 C# 实现体量小、零反射、`PublishAot` 零警告且无外部传递依赖，拒绝引入。

## 解决方案与项目依赖图

采用 `IcicleEngine.slnx`、`global.json`（SDK `11.0.100`）、`Directory.Build.props` 与 `Directory.Packages.props` 中央版本管理。项目依赖边由 `tests/Icicle.Architecture.Tests` 强制守护：

- `Icicle.Types` → `[]`
- `Icicle.Core` → `["Icicle.Types"]`（零第三方依赖）
- `Icicle.Audio` → `["Icicle.Core"]`
- `Icicle.Gpu` → `["Icicle.Types"]`
- `Icicle.Text` → `["Icicle.Core"]`
- `Icicle.Render` → `["Icicle.Core", "Icicle.Gpu", "Icicle.Text"]`
- `Icicle.UI` → `["Icicle.Core", "Icicle.Gpu", "Icicle.Render", "Icicle.Text"]`（禁止包含或依赖 `Icicle.Editor`）
- `Icicle.Editor` → `["Icicle.Core", "Icicle.UI"]`（禁止依赖 `Icicle.Render`）
- `Icicle.Physics` → `["Icicle.Core"]`
- `Icicle.Physics.Bepu` → `["Icicle.Core", "Icicle.Physics"]`（唯一运行时 NuGet：`BepuPhysics`）
- `Icicle.Importers` → `["Icicle.Core", "Icicle.Render"]`（零第三方依赖、零 Native/WASM）
- `Icicle.WebGpu.Native` → `["Icicle.Gpu"]`
- `Icicle.IO` → `["Icicle.Core"]`（零第三方依赖）
- `Icicle.Host.Native` → `["Icicle.Core", "Icicle.IO", "Icicle.Gpu", "Icicle.WebGpu.Native"]`（仅非 AOT 构建引用 Roslyn）
- `Icicle.Host.Desktop` → `["Icicle.Core", "Icicle.Gpu", "Icicle.Host.Native", "Icicle.Text", "Icicle.WebGpu.Native"]`
- `Icicle.Host.Browser` → `["Icicle.Core", "Icicle.Gpu", "Icicle.Text"]`
- `Icicle.Mcp` → `["Icicle.Core", "Icicle.Host.Native"]`
- `Icicle.Cli` → 上述全套运行与编辑器包（发布 Web 时生成引用 `Icicle.Host.Browser` 的 `Microsoft.NET.Sdk.WebAssembly` 工程）

## Considered Options

- **将 `importers/native` + `libdeflate` + `meshoptimizer` + `mikktspace` 编为 `libicicle_import`**：拒绝。纯 CPU 图像/SDF/网格算法在 .NET 11 下可完全由内存安全的托管 C# + SIMD + `ZLibStream` 实现，双端共享且消除 `__builtin_trap()` 与跨平台 C++ 构建成本。
- **使用 `JoltPhysicsSharp` 作为物理后端**：拒绝。存在未验证 Owner 的预编译原生二进制供应链风险且无法原生运行于 `browser-wasm`；改用 `BepuPhysics`（纯 C# SIMD、Apache-2.0、SourceLink commit 锁定），同时保留可替换 `IPhysicsBackend` 契约（未来若需 Jolt 可从官方 `jrouwe/JoltPhysics` 源码自行编译接入）。
- **使用 `HarfBuzzSharp` + `SkiaSharp` 替代 `icicle_text`**：拒绝。体积膨胀约 25 倍且破坏与 `icicle-text.wasm` 的逐像素一致；保留本仓已锁定官方 commit 的 231 行 `icicle_text.c` + FreeType 2.15 + HarfBuzz 15.1。
- **用 `wesl-rs` 编译原生库链接着色器**：拒绝。全仓仅用极窄 WESL 子集，纯 C# 链接器零原生依赖。

## Consequences

- **仅剩 3 个必要原生库**（`webgpu`、`desktop`、`text`），全部自官方锁定 commit 源码构建，**0 个不透明第三方预编译原生二进制**；Web 端**仅剩 1 个同源沙箱 WASM**（`icicle-text.wasm`）。
- **修订既有 ADR**：将 ADR-0002、ADR-0004、ADR-0007、ADR-0008、ADR-0009、ADR-0023、ADR-0045、ADR-0050、ADR-0071、ADR-0072、ADR-0073 修订为 `.NET 11`（C# 15 + `BepuPhysics` 纯 C# 物理 + 纯 C# 导入器 + `browser-wasm` + NativeAOT）。
- **物理细微差异**：`BepuPhysics` 与 `Jolt` 均为确定性单平台刚体求解器，但堆叠碰撞的微观浮点轨迹可能与旧 Jolt 黄金图有轻微差异，M15 验收时将对照语义断言（`checks.run`）与视觉截图核验。
