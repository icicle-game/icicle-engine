# 开发期 Roslyn 编译中的 JSON 源生成

2026-12-12 UTC · [研究问题](https://github.com/icicle-game/icicle-engine/issues/1160) · [仓库基线](https://github.com/icicle-game/icicle-engine/tree/c21fd62d57f1f26f02a18acdde940bd09b2852af)

**结论**　构建 Bundled Engine 时，让 SDK 为 `net11.0` 解析框架分析器，只将其中的 `System.Text.Json.SourceGeneration.dll` 作为开发期宿主依赖随 Editor 交付。宿主用同一个 Roslyn 驱动运行它和 `IcicleComponentGenerator`。不增加运行时 NuGet 包，不在打开 Project 时探测本机 SDK，也不执行 Project 声明的任意分析器。

## 文件从哪里来

仓库的 [目标框架](../../IcicleEngine/Directory.Build.props) 为 `net11.0`，[SDK](../../IcicleEngine/global.json) 允许 `11.0.100` 在 `latestFeature` 范围内前滚。[SDK 的解析任务](https://github.com/dotnet/sdk/blob/v11.0.100/src/Tasks/Microsoft.NET.Build.Tasks/ResolveTargetingPackAssets.cs) 按框架引用、目标包清单和语言选取文件，[构建目标](https://github.com/dotnet/sdk/blob/v11.0.100/src/Tasks/Microsoft.NET.Build.Tasks/targets/Microsoft.NET.Sdk.FrameworkReferenceResolution.targets) 在解析程序集引用之前把 `AnalyzersToAdd` 写入 `@(Analyzer)`。因此应取本次构建的结果，不能按目录名挑最高版本或假设 SDK 版本就是目标包版本。

在 Ubuntu 26.04 linux-x64 上，从 `IcicleEngine/` 可复核以下两项。

```sh
dotnet --info
dotnet msbuild Src/Icicle.Host.Native -nologo -restore -target:ResolveTargetingPackAssets -getProperty:TargetFramework,NETCoreSdkVersion -getItem:Analyzer
```

本机 SDK `11.0.100`，MSBuild `18.12.2-1.26529.118`，运行时 `11.0.0`，SDK 与运行时提交均为 `297acf930f`。在已安装的 `packs/Microsoft.NETCore.App.Ref/11.0.0/data/FrameworkList.xml` 中，第 8 行是 C# 分析器，第 154 行是 `ref/net11.0/System.Text.Json.dll`，后者的程序集版本为 `11.0.0.0`。MSBuild 返回的目标分析器只有一项。

| 属性 | 本机原始值 |
| --- | --- |
| FrameworkReferenceName / NuGetPackageId / NuGetPackageVersion | `Microsoft.NETCore.App` / `Microsoft.NETCore.App.Ref` / `11.0.0` |
| 目标包内路径 | `analyzers/dotnet/cs/System.Text.Json.SourceGeneration.dll` |
| AssemblyVersion / PublicKeyToken / Private | `11.0.15.3018` / `cc7b13ffcd2ddd51` / `false` |
| 文件 SHA-256 | `ff3092e885446dbe6ff92872d60451c06be312a5588cf42186d3a661cb7f1de9` |

以上版本和摘要只标识本次样本。开发机需要 SDK 和已解析的目标包。按 [PackRelease.sh](../../IcicleEngine/Scripts/PackRelease.sh) 的发布参数执行 `dotnet publish Src/Icicle.Cli -c Release -r linux-x64 --self-contained true`，本机产物含 `System.Text.Json.dll`、两份 Roslyn 主程序集和 `Icicle.Generators.dll`，缺少 JSON 生成器。自包含 Editor 要在无 SDK 的电脑上编译 Game，必须自己带上它。[发布游戏](../../IcicleEngine/Scripts/SmokeRelease.sh) 仍依赖外部 SDK 及相应工具链。

## 装载与运行实测

用 `dotnet fsi` 读取该 DLL 的 `GetReferencedAssemblies()`，得到 `netstandard 2.0.0.0`、`System.Memory 4.0.1.2`、`System.Collections.Immutable 6.0.0.0`、`System.Buffers 4.0.2.0` 和 `Microsoft.CodeAnalysis`、`Microsoft.CodeAnalysis.CSharp` 各 `4.4.0.0`。宿主已有[固定版本的 Roslyn 5.12.0](../../IcicleEngine/Directory.Packages.props)。[同一装载上下文](https://learn.microsoft.com/dotnet/core/dependency-loading/understanding-assemblyloadcontext) 可用已加载的同名较高版本满足版本请求，API 兼容性仍需实际执行验证。避免另带第二套 Roslyn 造成类型身份冲突。

[.NET 11 的 JsonSourceGenerator](https://github.com/dotnet/runtime/blob/v11.0.0/src/libraries/System.Text.Json/gen/JsonSourceGenerator.Roslyn4.0.cs) 是公开的 `IIncrementalGenerator`。在内存探针里，显式引用上述目标包 DLL、仓库使用的 Roslyn 和刚发布的 Icicle 生成器。按 [RoslynGameLoader.Load](../../IcicleEngine/Src/Icicle.Host.Native/RoslynGameLoader.cs#L522-L583) 使用同一组 `CSharpParseOptions`，输入 `record Save(int Level)` 及带 `[JsonSerializable(typeof(Save))]` 的 `partial class Ctx : JsonSerializerContext`。调用 [JsonTypeInfo 重载](https://learn.microsoft.com/dotnet/standard/serialization/system-text-json/source-generation) 序列化 `new Save(2)`。

- 只运行 Icicle 生成器时，生成树为 0，Emit 报 `CS0534`、`CS7036`、`CS0117`。
- 加入 `new System.Text.Json.SourceGeneration.JsonSourceGenerator().AsSourceGenerator()` 后生成 5 棵树，PE/PDB 写出成功，零诊断，实际输出 `{"Level":2}`。另两次独立编译、装载和调用后各执行 `Unload()`，离开不可内联方法并完成 10 轮 GC 与终结器等待，两份上下文弱引用均已失效。树数只描述样本。

## 实施边界与验收

1. **构建**　沿用 [Host.Native 的 Roslyn 条件](../../IcicleEngine/Src/Icicle.Host.Native/Icicle.Host.Native.csproj)，在 `ResolveTargetingPackAssets` 后按上述框架、包、程序集名筛出唯一可信路径，作为独立 `Reference` 显式设 `Private=true`。保留 SDK 原有 Analyzer 项。缺失、重复、来源异常或不可装载时报告目标框架、路径和具体原因。验证宿主、CLI、测试进程和自包含 Editor 都能解析该依赖，尤其检查传递复制及 `.deps.json`。
2. **执行**　对允许的两个生成器使用 [AsSourceGenerator](https://github.com/dotnet/roslyn/blob/1324e1d34a0490454837a22370e75bbaeecffb87/src/Compilers/Core/Portable/SourceGeneration/GeneratorExtensions.cs#L48)，每次编译创建驱动。保存 [RunGeneratorsAndUpdateCompilation 的返回值](https://github.com/dotnet/roslyn/blob/1324e1d34a0490454837a22370e75bbaeecffb87/src/Compilers/Core/Portable/SourceGeneration/GeneratorDriver.cs#L58)，检查 `GetRunResult().Results[].Exception` 和生成诊断，再 Emit 更新后的编译。生成器异常或错误直接失败，保留原诊断编号、位置及可见警告。未声明 JSON 上下文时允许零输出。禁止反射序列化兜底，遵守[仓库约定](../conventions.md)。
3. **信任与卸载**　任意分析器可扩展项目兼容性，也会在宿主中执行项目选定的代码，并引入版本、依赖和构建选项差异。[微软明确说明进程内无法安全装载不受信代码](https://learn.microsoft.com/dotnet/core/tutorials/creating-app-with-plugin-support)。只支持上面两项，不承诺复现任意 Project 的 MSBuild 行为。生成器留在宿主，像现有 Icicle 生成器一样从 [Game 元数据引用](../../IcicleEngine/Src/Icicle.Host.Native/RoslynGameLoader.cs#L585-L657) 排除。宿主静态缓存不得保存 Game 的类型、上下文、委托和 JSON 元数据，按[协作卸载规则](https://learn.microsoft.com/dotnet/standard/assembly/unloadability)验证多轮真实热重载。
4. **分发**　[目标包声明 MIT](https://www.nuget.org/packages/Microsoft.NETCore.App.Ref/11.0.0)，[对应许可](https://github.com/dotnet/runtime/blob/v11.0.0/LICENSE.TXT) 要求副本保留版权和许可声明。建议将对应发行物的完整 `LICENSE.txt` 与 `ThirdPartyNotices.txt` 放入 Editor 的 `LICENSES/` 并核查归档。当前 [打包脚本](../../IcicleEngine/Scripts/PackRelease.sh) 只显式复制原生组件的声明。只随 Editor 分发工具，保持 [游戏发布](../../IcicleEngine/Src/Icicle.Cli/Publish.cs#L1496-L1550) 的编译工具排除条件，允许 SDK 在构建时正常生成源。分别核查桌面 AOT、split、Web AOT 和内容包中没有该工具及 Roslyn 运行时依赖。

**验证范围**　以上是 Linux 上的 MSBuild 查询、自包含 CLI 目录检查和独立 Roslyn 探针。尚未修改或运行集成后的 Editor，未验证无 SDK 解压启动、Windows、游戏发布、浏览器单线程或 Worker。集成时还需用缺件、重复、错误上下文、有效存档往返和重复换版覆盖失败路径与卸载。
