# 桌面发布的宿主与目标 RID

2026-12-12 · [仓库基线 c21fd62d](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/global.json) · [P0 研究 · 桌面发布可以支持哪些宿主与目标 RID 组合](https://github.com/icicle-game/icicle-engine/issues/1162)

**已有目标机启动证据的组合是 Linux x64 发布 linux-x64、Windows x64 发布 win-x64，两端均覆盖 aot 和 split。** 建议 P0 以此为验收基线。凡无法提供并核验目标 RID 原生库的组合，发布前明确报错，保留原有输出。跨系统 AOT 直接拒绝，跨系统 split 单独判断。[发布流程](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/.github/workflows/release.yml#L32-L91) · [错误处理约定](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/docs/conventions.md#L3-L6)

## 组合与证据

宿主指执行发布的 SDK 环境。两种配置都要有 [目标系统构建的 Icicle 原生库](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Scripts/BuildNative.sh#L5-L71)。源码构建使用 CMake、C++ 和 Rust/Cargo，直接使用同平台编辑器包时可取其自带库。[构建依赖](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/AGENTS.md#L14-L18) · [编辑器打包](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Scripts/PackRelease.sh#L19-L64)

| SDK 宿主 → 目标 | Native AOT（aot） | 自包含 ReadyToRun（split） | 游戏包及启动验证 |
| --- | --- | --- | --- |
| Linux x64 → linux-x64 | Ubuntu 用 [Clang 和原生工具链](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/#prerequisites)，按最低系统版本构建 | .NET 11、Linux x64 运行时包、Crossgen2 | [Ubuntu 22.04 任务](https://github.com/icicle-game/icicle-engine/actions/runs/48300252389/job/148290346270#step:10:1) 两种配置均已启动 |
| Windows x64 → win-x64 | [VS 2022 或更新版的 C++ 桌面开发组件](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/#prerequisites) | .NET 11、Windows x64 运行时包、Crossgen2 | [Windows 2025 任务](https://github.com/icicle-game/icicle-engine/actions/runs/48300252389/job/148290346924#step:10:1) 两种配置均已启动 |
| Linux x64 → win-x64 | [.NET 11 拒绝跨系统链接](https://github.com/dotnet/runtime/blob/v11.0.0/src/coreclr/nativeaot/BuildIntegration/Microsoft.NETCore.Native.Publish.targets#L110-L115) | Linux Crossgen2 和 Windows x64 运行时包，本次实测可生成 R2R，未列入[官方支持表](https://learn.microsoft.com/en-us/dotnet/core/deploying/ready-to-run#cross-platformarchitecture-restrictions) | [发布 win-x64 时复制宿主 .so 的复现](https://github.com/icicle-game/icicle-engine/issues/1156)中已生成 PE 和 Content Pack，包不完整，未验证 Windows 启动 |
| Windows x64 → linux-x64 | [同样受限](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/cross-compile) | Windows Crossgen2 和 Linux x64 运行时包，[官方支持表](https://learn.microsoft.com/en-us/dotnet/core/deploying/ready-to-run#cross-platformarchitecture-restrictions)列出此方向 | 须另备目标库并验证传输后 Linux 入口有执行位，当前[复制逻辑](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Src/Icicle.Cli/Publish.cs#L1456-L1460)仅在非 Windows 宿主设执行位，未验证 Linux 启动 |

两份任务日志对应 2026-12-09 的同一基线。它们用解压后的编辑器创建 `3d`，分别发布两种配置并执行产物 `--headless --frames 10`，均报告 `smoke ok`。[冒烟脚本](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Scripts/SmokeRelease.sh#L21-L39) 的结果覆盖该模板在对应 runner 的无窗口启动，窗口、其他模板和干净用户机仍需另测。

## 跨系统探针

在 Ubuntu 26.04 x64、SDK 11.0.100、运行时 11.0.0 上，从基线仓库根运行以下命令，退出码为 0。探针只发布 CLI，隔离了游戏打包步骤。

```sh
dotnet publish IcicleEngine/Src/Icicle.Cli -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true -o dist/RidProbe -m:2
file dist/RidProbe/icicle.exe dist/RidProbe/coreclr.dll dist/RidProbe/Icicle.Core.dll
```

三者均为 x86-64 PE32+。对 `Icicle.Core.dll` 用 `objdump -h -p` 定位 CLR 头，再按节表读取 [ManagedNativeHeaderDirectory](https://github.com/dotnet/runtime/blob/v11.0.0/src/coreclr/tools/aot/ILCompiler.Reflection.ReadyToRun/ReadyToRunReader.cs#L429-L444)。本次 RVA 为 `0x13c8`，读得 [R2R 签名和版本](https://github.com/dotnet/runtime/blob/v11.0.0/src/coreclr/inc/readytorun.h#L13-L22) `0x00525452`、26.1。[SDK 11 的 Crossgen2 选择逻辑](https://github.com/dotnet/sdk/blob/v11.0.100/src/Tasks/Microsoft.NET.Build.Tasks/ResolveReadyToRunCompilers.cs#L145-L208)分别处理宿主工具与目标系统和架构。此结果证明能生成预编译程序集，不能证明 Windows 上已启动。

## 完整包的判定

1. **区分配置。** [生成项目](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Src/Icicle.Cli/Publish.cs#L483-L559)为 aot 启用 `PublishAot`。[Split Bundle](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/GLOSSARY.md#L987-L989) 保留自包含运行时，入口程序集排除在 R2R 外，取引擎程序集检查 R2R。客户程序集随资产进 Content Pack。核对 [project.icicle、内容、入口和许可证](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Src/Icicle.Cli/Publish.cs#L1382-L1472)，仅 aot 可用 `--no-bake`。
2. **按目标取库。** [发布器](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Src/Icicle.Cli/Publish.cs#L216-L273)取 `wgpu_native`、`icicle_desktop`、`icicle_text`，启用 Physics 时加 `icicle_jolt`。对应的环境变量依次是 `ICICLE_WGPU_NATIVE_LIB`、`ICICLE_DESKTOP_ADDON`、`ICICLE_TEXT_LIB`、`ICICLE_JOLT_LIB`。显式覆盖优先且无效即失败，其余依次查配置目录、覆盖文件同级目录、`Native/Build`、其 `Release` 子目录、程序目录。[发布文件名](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Src/Icicle.Cli/Publish.cs#L169-L192)和[覆盖目录解析](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Native/NativeLibSearch.cs#L7-L29)均依赖宿主，[传给 SDK 的 RID](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Src/Icicle.Cli/Publish.cs#L1494-L1513)未传入选库。建议跨 RID 只接受显式目标文件或目标专属目录，连同覆盖文件一起校验，禁止混用宿主目录。
3. **查二进制与依赖。** Windows 原生库为 `<名>.dll`，用 `dumpbin /headers /dependents` 核对 [PE32+、AMD64 0x8664 和 DLL 标志](https://learn.microsoft.com/en-us/windows/win32/debug/pe-format)，另查原生导出及 VC++ 运行库。[编辑器自带 CRT](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Scripts/PackRelease.sh#L53-L64)，[游戏复制步骤](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Src/Icicle.Cli/Publish.cs#L1452-L1470)没有同等保证。Linux 库为 `lib<名>.so`，用 `readelf -h -d -V` 核对 [ELF64 小端、ET_DYN](https://gabi.xinuos.com/elf/02-eheader.html)、[EM_X86_64 62](https://gabi.xinuos.com/elf/a-emachine.html)、依赖与 glibc 版本。仅对指定的原生库做此检查，避免拒绝 Linux 包中的托管 DLL。文件头不足以保证 ABI 和所有依赖可加载。
4. **在目标机启动。** 建议脱离源码目录并清除环境覆盖，避免[运行时查找](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Native/NativeLibSearch.cs#L31-L70)掩盖漏包。按上述冒烟脚本在目标机运行最终交付物，再用启用物理的模板验证 Jolt。缺库、伪装扩展名、截断、错误架构和不支持的 RID 均需覆盖失败路径，诊断写出宿主、目标、配置及缺失或不兼容的文件。

## 其他 RID

按[官方 RID 目录](https://learn.microsoft.com/en-us/dotnet/core/rid-catalog#rid-graph)精确匹配已核验的组合。当前[默认值](https://github.com/icicle-game/icicle-engine/blob/c21fd62d57f1f26f02a18acdde940bd09b2852af/IcicleEngine/Src/Icicle.Cli/Publish.cs#L169-L185)拼接系统和进程架构，不能区分 glibc 与 musl。对 `linux-musl-x64`、Arm64、x86、macOS 等须单独确认工具链、目标库和目标机验收，未知组合应明确拒绝。[Native AOT 同系统 x64 与 Arm64 互编](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/cross-compile)要求对应的 MSVC 组件或目标链接器、C 运行时、zlib 与符号处理工具。[R2R 的架构表](https://learn.microsoft.com/en-us/dotnet/core/deploying/ready-to-run#cross-platformarchitecture-restrictions)按 SDK 平台列出可编译目标，不能据此承诺 Icicle 完整包可用。
