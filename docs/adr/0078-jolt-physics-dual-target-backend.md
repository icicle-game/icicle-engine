# ADR-0078: Jolt Physics v5.7.0 双端薄 C ABI 物理后端

> **Note:** 下文的函数、结构体数量与体积是首版的数字；现行的以 `IcicleJolt.h`（`IJ_ABI_VERSION`）和 `IcicleEngine/Native/Wasm` 为准。

- **状态**: 已采纳（Accepted）
- **日期**: 2026-12-05
- **部分替代**: ADR-0076（以纯 C# `BepuPhysics` 作为唯一运行时物理后端及保留唯一运行时第三方 NuGet 的决策）
- **背景**: ADR-0076 在 `.NET 11` 迁移阶段引入 `BepuPhysics 2.5.0-beta.33` 以规避未验证预编译原生二进制（`JoltPhysicsSharp`）的供应链风险。实际演进中，`BepuPhysics` 仍存在三项结构性限制：
  1. 仍为预发布（`beta`）且是引擎核心唯一的第三方运行时 NuGet 依赖；
  2. 缺少官方内建的虚拟角色控制器（`CharacterVirtual` 陡坡/上台阶/贴地逻辑需在 C# 侧手工维护）；
  3. 仅保证单平台确定性，缺乏像 `JoltPhysics` `CROSS_PLATFORM_DETERMINISTIC` 那样经过验证的跨架构（`x86_64` / `aarch64` / `wasm32` SIMD128）逐位一致求解路径。

## 决策

将引擎物理后端从 `BepuPhysics` 切换为**自官方 MIT 源码锁定编译的 `jrouwe/JoltPhysics v5.7.0`**（commit `cf16769bb0ede9c45d57d06068ff0689e9702f5c`），通过与 `icicle_text` 同模式的**双端薄 C ABI** 对接既有 `IPhysicsBackend` / `IPhysicsWorld` 契约：

### 1. 源码锁定与供应链边界
- **官方源码**: `https://github.com/jrouwe/JoltPhysics.git`，tag `v5.7.0`，锁定 commit `cf16769bb0ede9c45d57d06068ff0689e9702f5c`（MIT 许可，原样存档于 `IcicleEngine/Native/Jolt/Licenses/JoltPhysics-MIT.txt`）。
- **零第三方运行时 NuGet**: 移除对 `BepuPhysics` 的运行时依赖后（后续 C# 桥接接入阶段完成），核心引擎运行时达到真正的零第三方 NuGet 依赖，且不引入任何不透明预编译第三方二进制。
- **离线缓存复用**: `IcicleEngine/Native/Jolt/CMakeLists.txt` 与 `IcicleEngine/Scripts/BuildJoltWasm.sh` 复用 `BuildTextWasm.sh` 的 `resolve_src_cache()` 逻辑（支持 `git worktree` 通过 `git rev-parse --git-common-dir` 共享主仓 `.icicle/scratch/build-wasm/jolt` 离线缓存），并在构建前强制校验精确 commit SHA。

### 2. 双端产物与按需加载
- **Native（Desktop）**: 通过 `IcicleEngine/Native/Jolt/CMakeLists.txt` 静态链接 Jolt 产出 `IcicleEngine/Native/Build/libicicle_jolt.{so,dylib,dll}`（Linux `x86_64` 实测 `1,412,784` 字节），支持单线程（`JobSystemSingleThreaded`）与可选多线程（`worker_threads > 0` 时启用 `JobSystemThreadPool`）。关闭异常、RTTI、AVX/AVX2/AVX512/FMADD、ObjectStream、DebugRenderer、Profiler 与 GPU Compute 后端，强制 `-ffp-contract=off` 与 `CROSS_PLATFORM_DETERMINISTIC=ON`。
- **Web（`browser-wasm`）**: 通过 `IcicleEngine/Scripts/BuildJoltWasm.sh` 使用 .NET 11 内置 Emscripten 6.0.2 编译为独立沙箱模块 `IcicleEngine/Native/Wasm/icicle-jolt.wasm`（`-Oz -msimd128 -msse4.2 -ffp-contract=off -DJPH_CROSS_PLATFORM_DETERMINISTIC -sSTANDALONE_WASM=1 --no-entry`，经 `wasm-opt -Oz --enable-simd` 优化，仅编译实际使用的凸包/装饰形状、5 类关节与 `CharacterVirtual` 源码子集）。
  - 实测体积：raw **`549,496` 字节**（`536.6 KiB`），Brotli-11 **`136,078` 字节**（`132.9 KiB`）。
  - 实测导入：仅 2 项（`env.emscripten_notify_memory_growth` 与 `wasi_snapshot_preview1.clock_time_get`），零 pthread / stdio / 文件系统导入，可直接复用 `icicle-browser.js` 既有最小 WASI stub 实例化。
  - **按需打包与加载**: Web 发布仅在项目启用物理特性（`features.Physics == true`）时随 `wwwroot/` 打包并加载 `icicle-jolt.wasm`；未启用物理的 2D/UI/纯渲染 Web 应用零物理体积开销。

### 3. 32/64 位逐字节一致的薄 C ABI（`IcicleJolt.h` / `IcicleJolt.cpp`）
- **跨位宽布局锁定**: 全部 14 个 ABI 结构体仅包含固定宽度标量（`uint32_t`、`int32_t`、`uint64_t`、`float`）与显式填充字段，**严禁在结构体中嵌入指针**，并通过 `static_assert(sizeof(...))` 与 `offsetof(...)` 在 `x86_64` 与 `wasm32` 编译期同时校验。
- **1-based `uint32_t` 句柄**: `world`、`body`、`joint`、`character` 均使用 1-based `uint32_t` 句柄（失败哨兵 `0xFFFFFFFFu`），避免 64 位原生指针跨越 JS/WASM 边界；统一导出 32 个 `ij_*` 符号（版本 `IJ_ABI_VERSION = 1`），其余符号全部 `-fvisibility=hidden` 隐藏。
- **核心契约语义**:
  - **2D/3D 彻底隔离**: 4 个 `ObjectLayer` / `BroadPhaseLayer`（`NON_MOVING_3D`、`MOVING_3D`、`NON_MOVING_2D`、`MOVING_2D`）；2D 动态刚体设 `EAllowedDOFs::Plane2D`，姿态读写强制 `z = 0` 并投影为纯 Z 轴四元数。
  - **32-bit 双向层过滤**: 自定义无锁 `BitmaskGroupFilter` 将 `membership` 存入 `CollisionGroup::GroupID`、`filter` 存入 `SubGroupID`，零表查找支持全部 $2^{32} \times 2^{32}$ 组合。
  - **质心补偿与退化保护**: 刚体姿态始终以 shape 原点读写，约束采用 `LocalToBodyCOM` 自动扣除 `GetCenterOfMass()`；退化 3D 凸包（共面）与 2D 多边形（共线）返回 `0xFFFFFFFFu`；`convexRadius` 按最小半尺寸安全夹紧。
  - **接触/传感器事件**: 规范化 `a_raw < b_raw` 且法线指向 `A -> B`；在 `PhysicsSystem::Update` 后单线程对账 `OnContactAdded`/`Persisted`/`Removed`，刚体休眠时保留活跃接触对不误发 `CollisionEnded`，`ij_body_destroy` 时立即补发去重 `CollisionEnded` 并同步移除关联关节。
  - **确定性查询与 `CharacterVirtual`**: 射线与形状扫掠使用 IEEE-754 total-order 距离排序并保留等距候选（`nextafter(fraction, FLT_MAX)`），确保 `entity_raw` 最小者胜出；角色控制器使用官方 `JPH::CharacterVirtual` + `ExtendedUpdate`，按世界内局部递增 `CharacterID` 与 `entity_raw` 升序步进，忽略 sensor 与自身实体并执行双向层过滤。
  - **双端跨平台确定性实测**: 4 层 10 箱金字塔 + 撞击球（12 刚体、120 步）在 Linux `x86_64` SSE4.2（GCC 15）与 Node 24 `wasm32` SIMD128（Emscripten 6.0.2）间 960 字节状态快照实现 **100% 逐位一致**（SHA-256 `56d43c22f1262cdbbec9a9b22a509170eaa3cbd298596d8e0a06f086ec0be9bc`）。

### 4. 分阶段接入
- **第一阶段（本 ADR 同步落地）**: 新增原生层源码、许可证、CMake 与 WASM 构建脚本及 `icicle-jolt.wasm`，不修改现有 C# 工程与构建脚本。
- **第二阶段（已于 `4c48e2c5` 完成）**: 新增 `Icicle.Physics.Jolt` C# 桥接（Native `[LibraryImport]` + Browser `icicle-jolt.wasm` 沙箱调用）、更新 `BuildNative.sh` / `Publish.cs`（按 `features.Physics` 条件打包）与 `Icicle.Architecture.Tests` 原生边界白名单，并彻底移除 `Icicle.Physics.Bepu` 与 `BepuPhysics` NuGet 依赖。

## 备选方案

- **继续使用 `BepuPhysics 2.5.0-beta.33`**: 放弃。缺少官方 `CharacterVirtual`、仍处于 beta 阶段、保留唯一第三方运行时 NuGet，且缺少跨 `x86_64`/`wasm32` 逐位确定性保证。
- **使用第三方 `JoltPhysicsSharp` NuGet**: 放弃（与 ADR-0076 一致）。存在未验证预编译原生二进制供应链风险且不支持 `browser-wasm`。
- **在 WASM 中使用 `<NativeFileReference>` 静态链接进 `dotnet.native.wasm`**: 放弃。会将 ~133 KiB `.br` 强行打入不使用物理的 Web 应用并拖慢 Web 构建；独立 `icicle-jolt.wasm` 可按需加载且与 `icicle-text.wasm` 架构一致。

## 影响

- **原生边界更新**: 必要原生库由 3 个增至 4 个（`WebGpu`、`Desktop`、`Text`、`Jolt`），全部自官方锁定 commit 源码构建；Web 端新增 1 个按需加载的独立沙箱 WASM（`icicle-jolt.wasm`，`132.9 KiB .br`）。
- **核心依赖精简**: 引擎核心运行时已彻底消除第三方 NuGet 依赖（`NuGetAudit` 0 漏洞）。
- **架构守卫同步**: `Icicle.Architecture.Tests` 原生目录与包依赖白名单及 `AGENTS.md` / `README.md` / `GLOSSARY.md` / `.github/workflows/ci.yml` 已同步更新。
