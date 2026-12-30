# 引擎模块怎么切：成熟引擎与 .NET 的做法

调研日期：2026-12-29。问题：成熟引擎和 .NET 如何把引擎分成模块与运行时插件，后来何时拆、何时并、为什么；据此判断一个 20 个项目的 C#/.NET 11 引擎该怎么重切。

标记约定：
- 没有标记的陈述都有一手来源链接（官方仓库、官方文档、维护者的 PR/issue、原作者论文）。
- **【依赖表】** = 我从官方仓库 main/master 的 `Cargo.toml`、`config.py`、文件树直接统计得到，时间点是 2026-12-29。
- **【经工具转述】** = 页面由抓取工具转成摘录，我没有逐字核对原页面。
- **【二手】** = 论坛或课程笔记。
- **【凭记忆】** = 没有来源支撑，不能当事实用。
- **【本地】** = 我只读查看本仓库得到的数字。

---

## 一、结论

1. **最稳定的切法不是"按功能切"，而是"数据/接口"与"渲染实现"分开。** Bevy 0.17 把相机、光、着色器、图像、网格、精灵、文字、UI、拾取、动画、场景都做到了不依赖 `bevy_render`，理由是可替换渲染器、减少编译时间、允许"只有着色器库"的 crate。<https://bevy.org/news/bevy-0-17/>

2. **最贴近我们的先例是 Stride（C#、有 NativeAOT）。** 2026-10 它用 12 个连续 PR 把 Audio、Video、物理、导航、SpriteStudio、Voxels、Particles、UI 做成可选插件，2026-12 又搬走了 VR。<https://github.com/stride3d/stride/pull/3535> <https://github.com/stride3d/stride/pull/4273>

3. **Stride 的插件形状是"运行时 + Assets + Editor"三件套**：游戏只引用运行时；`.Assets` 由资源编译器和编辑器加载；`.Editor` 只由编辑器加载。没有资源类型的插件（Particles）就没有 `.Assets`。<https://github.com/stride3d/stride/blob/master/docs/build/plugins.md> <https://github.com/stride3d/stride/pull/3546>

4. **可选功能应该依赖引擎，引擎不能依赖可选功能。** Stride 拆 Audio 的核心就是把箭头反过来："`Stride.Engine` no longer depends on `Stride.Audio`. The dependency goes the other way"。<https://github.com/stride3d/stride/pull/3543>

5. **"utils/core 大杂烩"是被明确后悔过的模块。** Bevy 2024-12 删除了 `bevy_core`，内容分给 `bevy_app`、`bevy_diagnostic`、`bevy_ecs`；发起 issue 说它"basically a utilities crate, which we would like to avoid"。<https://github.com/bevyengine/bevy/issues/16892> <https://github.com/bevyengine/bevy/pull/16897>

6. **Godot 把功能移进 module 的标准有两条：体量大、不是每个项目都用。** TileMap 的理由是它的文件差不多和其余全部 2D 场景代码一样大，而纯 3D 项目用不到；可视化着色器的理由是"够大"且关掉后发布包约小 3%。<https://github.com/godotengine/godot/pull/121548> <https://github.com/godotengine/godot/pull/64596>

7. **换实现的地方留接口，并给一个空实现。** Godot 把自带 2D/3D 物理移进模块时加了 dummy server：没有任何物理实现注册时，引擎照常运行并给出警告。<https://github.com/godotengine/godot/pull/95252> <https://github.com/godotengine/godot/pull/95261>

8. **只有编辑器/烘焙才用的代码，不进游戏构建。** Godot 的 `lightmapper_rd` 模块只在 `editor_build` 时才能编译。<https://github.com/godotengine/godot/blob/master/modules/lightmapper_rd/config.py>

9. **引擎值得多模块，玩法代码未必。** Epic 说多模块带来更好的链接时间和迭代速度，代价是更多 DLL 导出和接口类；这个取舍"is the correct one for engine and editor code, but it is questionable for gameplay"【经工具转述】。<https://dev.epicgames.com/documentation/en-us/unreal-engine/gameplay-modules-in-unreal-engine>

10. **在 NativeAOT 下，程序集边界不是体积或性能手段。** ILC 从根出发只编译静态可达的方法和类型，并可把所有输入程序集合成一个目标文件，"allows maximum optimization"【经工具转述】。真正能去掉代码的是"没有被引用/注册"。<https://github.com/dotnet/runtime/blob/main/docs/design/coreclr/botr/ilc-architecture.md>

11. **在 ReadyToRun（我们的 `--profile split`）下，边界有成本。** 默认禁止跨版本气泡内联；用到"定义在别的程序集里的泛型类型"时仍可能要 JIT。Composite 可以缓解，但要求一起分发、体积更大、编译更慢。<https://github.com/dotnet/runtime/blob/main/docs/design/coreclr/botr/readytorun-overview.md> <https://learn.microsoft.com/en-us/dotnet/core/deploying/ready-to-run>

12. **JIT 启动时，程序集数量有代价，但官方没给数字。** 微软说加载一个大程序集通常比加载两个小的快，同时说只有在不明显影响开发效率和复用时才合并。<https://learn.microsoft.com/en-us/windows/apps/develop/performance/app-startup-performance>

13. **拆分之后要给用户一个"整包"入口。** Bevy 用 `bevy` 门面加 `2d`/`3d`/`ui` 特性集合；作者本人说过去手工挑特性是"an exercise in frustration"。<https://github.com/bevyengine/bevy/pull/21472>

14. **拆分的顺序：先改依赖方向，再搬文件，最后才断旧名字。** Bevy 先用 re-export 拆出 `bevy_camera`、`bevy_light`，十几个 PR 之后才用一个 PR 删掉 re-export。<https://github.com/bevyengine/bevy/pull/19949> <https://github.com/bevyengine/bevy/pull/19991> <https://github.com/bevyengine/bevy/pull/20485>

15. **模块多本身有固定开销，要算上工具链。** Stride 在"什么都没改"的一次构建里，30 次资源打包就花了 20.9 秒，后来专门做成增量。<https://github.com/stride3d/stride/pull/4233>

---

## 二、逐个引擎

### 2.1 Bevy

**现状【依赖表】**：`crates/` 下有 67 个带 `Cargo.toml` 的 crate，版本 0.20.0-dev。<https://github.com/bevyengine/bevy/tree/main/crates>

各功能住在哪、依赖什么（省略 `utils`/`platform`/`derive`/`reflect`；`?` 是可选依赖）：

| 功能 | crate | 关键依赖 | 依赖渲染器吗 |
|---|---|---|---|
| ECS | [bevy_ecs](https://github.com/bevyengine/bevy/blob/main/crates/bevy_ecs/Cargo.toml) | ptr、tasks、reflect? | 否 |
| App/Plugin | [bevy_app](https://github.com/bevyengine/bevy/blob/main/crates/bevy_app/Cargo.toml) | ecs、tasks | 否 |
| 资源 | [bevy_asset](https://github.com/bevyengine/bevy/blob/main/crates/bevy_asset/Cargo.toml) | app、ecs、tasks、diagnostic | 否 |
| 动画 | [bevy_animation](https://github.com/bevyengine/bevy/blob/main/crates/bevy_animation/Cargo.toml) | app、asset、curve、ecs、time、transform、mesh? | 否 |
| 状态机 | [bevy_state](https://github.com/bevyengine/bevy/blob/main/crates/bevy_state/Cargo.toml) | ecs、app? | 否 |
| 输入 | [bevy_input](https://github.com/bevyengine/bevy/blob/main/crates/bevy_input/Cargo.toml) | app、ecs、math、time | 否 |
| 焦点 | [bevy_input_focus](https://github.com/bevyengine/bevy/blob/main/crates/bevy_input_focus/Cargo.toml) | app、ecs、input、window、camera、picking? | 否 |
| 场景（新，BSN） | [bevy_scene](https://github.com/bevyengine/bevy/blob/main/crates/bevy_scene/Cargo.toml) | app、asset、ecs | 否 |
| 场景（World 序列化） | [bevy_world_serialization](https://github.com/bevyengine/bevy/blob/main/crates/bevy_world_serialization/Cargo.toml) | app、asset、ecs、transform、camera | 否 |
| 诊断 | [bevy_diagnostic](https://github.com/bevyengine/bevy/blob/main/crates/bevy_diagnostic/Cargo.toml) | app、ecs、time、tasks | 否 |
| 远程协议 BRP | [bevy_remote](https://github.com/bevyengine/bevy/blob/main/crates/bevy_remote/Cargo.toml) | app、ecs、dev_tools、diagnostic、input、window、asset?、render? | 仅可选 |
| 开发工具 | [bevy_dev_tools](https://github.com/bevyengine/bevy/blob/main/crates/bevy_dev_tools/Cargo.toml) | 很多：ui、text、picking、state、render? 等 | 仅可选 |
| glTF | [bevy_gltf](https://github.com/bevyengine/bevy/blob/main/crates/bevy_gltf/Cargo.toml) | mesh、light、camera、image、material、world_serialization、animation? | **否** |
| 图像 | [bevy_image](https://github.com/bevyengine/bevy/blob/main/crates/bevy_image/Cargo.toml) | app、asset、color、ecs | 否 |
| 文字 | [bevy_text](https://github.com/bevyengine/bevy/blob/main/crates/bevy_text/Cargo.toml) | asset、image、color、clipboard | 否 |
| UI | [bevy_ui](https://github.com/bevyengine/bevy/blob/main/crates/bevy_ui/Cargo.toml) | text、image、input_focus、camera、sprite | 否 |
| UI 渲染 | [bevy_ui_render](https://github.com/bevyengine/bevy/blob/main/crates/bevy_ui_render/Cargo.toml) | render、core_pipeline、ui、sprite_render | 是 |
| 着色器 | [bevy_shader](https://github.com/bevyengine/bevy/blob/main/crates/bevy_shader/Cargo.toml) | asset、ecs、reflect | 否 |

**规则（从 PR 归纳）**：一个类型如果"没有渲染器也有意义"，就不能住在渲染器里；对应的渲染实现叫 `X_render`。

- `bevy_camera`：目标是"get closer to being able to load gltfs without using bevy_render"。<https://github.com/bevyengine/bevy/pull/19949>
- `bevy_light`："make lights usable without bevy_render"。<https://github.com/bevyengine/bevy/pull/19991>
- `bevy_shader`：为了"defining shader libraries and materials for scenes without depending on a renderer"。<https://github.com/bevyengine/bevy/pull/20330>
- `bevy_ui_render`：让 UI 渲染器能用在别的 UI 框架上，让 `bevy_ui` 能换渲染器（如 Vello），并让渲染贡献者不必深懂 UI 实现。<https://github.com/bevyengine/bevy/pull/18703>
- `bevy_extract`（2026-08）：让"主世界 → 渲染世界"的提取机制可供非渲染 crate 使用。<https://github.com/bevyengine/bevy/pull/22852>

**讨论过程**：总 issue 2025-03 提出，2026-12-27 以"largely been done"关闭。一位只依赖子 crate 的用户在里面说，为了引用 `Camera` 却要 `use bevy_core_pipeline`，名字完全说明不了自己依赖什么。<https://github.com/bevyengine/bevy/issues/18423>

**拆得值的例子**：渲染 crate 重组。官方归纳的收益是第三方渲染器可以直接替换、第三方 crate 不必等渲染器编译。没有给出编译时间数字。<https://bevy.org/news/bevy-0-17/>

**并回去/删掉的例子**：
- `bevy_core` 被删（见结论 5）。同一 issue 里维护者还希望把 `bevy_log` 并入 `bevy_diagnostic`、逐步拆空 `bevy_utils`；今天 `bevy_log`、`bevy_utils` 仍在【依赖表】。<https://github.com/bevyengine/bevy/issues/16892>
- 父子层级：Relationships PR 把专用的 Parent/Children 系统改写为 ECS 的通用关系，理由之一是"The fewer specialized APIs we need to build, maintain, and teach, the better"。今天已没有 `bevy_hierarchy` 目录【依赖表】。<https://github.com/bevyengine/bevy/pull/17398>

**门面**：`bevy_internal` 的文档写明它单独成 crate 是"to enable simple dynamic linking for Bevy, and should not be used directly"；它统一 re-export 所有子 crate。<https://github.com/bevyengine/bevy/blob/main/crates/bevy_internal/src/lib.rs>
`bevy` 的默认特性是 `["2d", "3d", "ui", "audio"]`；`default_app` 被注明可作为无渲染的命令行工具和服务器的基线；`2d_api`/`3d_api`/`ui_api` 是"不含渲染后端"的层。<https://github.com/bevyengine/bevy/blob/main/Cargo.toml>

### 2.2 Godot

**结构**：仓库分 `core`、`scene`、`servers`、`modules`、`editor`、`drivers`、`platform`。<https://github.com/godotengine/godot> `modules/` 默认启用几十个，连 GDScript 都"is not part of the base engine"。<https://github.com/godotengine/godot-docs/blob/master/engine_details/engine_api/custom_modules_in_cpp.rst>

**两套关闭机制**：
- `module_<名字>_enabled`：每个 module 自动得到一个构建开关。<https://github.com/godotengine/godot/blob/master/SConstruct>
- `disable_2d`、`disable_3d`、`disable_physics_2d/3d`、`disable_navigation_2d/3d`、`disable_xr`、`disable_advanced_gui`：横切开关，用于仍留在 `scene/` 里的代码。来源同上。

**谁是 module【依赖表】**：gdscript、mono、jolt_physics、godot_physics_2d、godot_physics_3d、navigation_2d、navigation_3d、tilemap、visual_shader、gridmap、csg、gltf、fbx、lightmapper_rd、texture_streaming、text_server_adv、text_server_fb，以及 jpg/ktx/webp/hdr 等编解码器。<https://github.com/godotengine/godot/tree/master/modules>

module 之间的依赖要显式声明，例如 gdscript 声明对 jsonrpc、websocket 的可选依赖。<https://github.com/godotengine/godot/blob/master/modules/gdscript/config.py>

**从核心搬进 module 的时间线**：

| 时间 | 搬什么 | 理由 |
|---|---|---|
| 2023-02 | 允许不编译 navigation 模块 | 原先关掉就编译不过。<https://github.com/godotengine/godot/pull/73031> |
| 2024-09 | Godot Physics 2D/3D | 让自带物理可去掉，并加空实现。<https://github.com/godotengine/godot/pull/95252> |
| 2025-05 | 导航的编辑器插件与 gizmo 移进 navigation_2d/3d | 编辑器部分跟着功能走。<https://github.com/godotengine/godot/pull/106188> <https://github.com/godotengine/godot/pull/105594> |
| 2026-04 | 可视化着色器 | 够大；可关；约 3% 体积。<https://github.com/godotengine/godot/pull/64596> |
| 2026-07 | TileMap | 很大；不是每个项目都用。<https://github.com/godotengine/godot/pull/121548> |

**官方数字**：关 3D 约小 15%，关 2D 约小 10%（都只适用于导出模板）；剥离符号能缩小 5–10 倍【经工具转述】。<https://docs.godotengine.org/en/latest/engine_details/development/compiling/optimizing_for_size.html> 也就是说，**模块化带来的体积收益远小于工具链选项**。

**拆得值的例子**：物理。接口留在 `servers/`，实现成为可替换的 module，Jolt 与自带实现并列，两者共用 `disable_physics_3d` 开关。<https://github.com/godotengine/godot/blob/master/modules/jolt_physics/config.py>

**拆得不干净的例子**：TileMap 移出的第二天就要修"关掉 Navigation2D 时"的编译问题（标题：creating a river on Navigation2D disabled）。可选功能两两组合会产生没人测过的构建。<https://github.com/godotengine/godot/pull/121636>

### 2.3 Unreal

（Unreal 源码仓库不公开，本节只用 Epic 公开文档。）

**模块**：每个模块一个 `[ModuleName].Build.cs`，分 `Public`/`Private` 目录；能用私有依赖就用私有依赖，因为可减少编译时间【经工具转述】。<https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-engine-modules>

**模块类型**（`EHostType`）【经工具转述】：<https://dev.epicgames.com/documentation/en-us/unreal-engine/API/Runtime/Projects/EHostType__Type>
- `Runtime`：除独立程序外都加载。
- `CookedOnly` / `UncookedOnly`：只在烘焙后 / 未烘焙的游戏里加载。
- `DeveloperTool`：只在启用开发工具的目标里加载。
- `Editor`：只在编辑器启动时加载。
- `Developer`：**已弃用，原因是含义模糊**。这是一次没划清楚的分类：名字没有回答"发布版里有没有它"。

**运行时与编辑器分开**：Niagara 插件包含 `NiagaraCore`、`Niagara`、`NiagaraShader`、`NiagaraVertexFactories`、`NiagaraAnimNotifies`、`NiagaraEditor`、`NiagaraEditorWidgets`【经工具转述】。<https://dev.epicgames.com/documentation/en-us/unreal-engine/API/PluginIndex/Niagara>
即：共享基类一个、运行时一个、着色器一个、编辑器两个。

**StateTree 是插件，不在引擎核心**：`StateTreeModule` 位于 `Engine/Plugins/Runtime/StateTree`，类型为 Runtime，绑定查找的实现在编辑器插件里【经工具转述】。<https://dev.epicgames.com/documentation/en-us/unreal-engine/API/Plugins/StateTreeModule>

**官方对"要不要拆"的态度**：见结论 9。Epic 明说"Splitting a game up into a lot of DLL files may be more trouble than it is worth"，由团队自己定【经工具转述】。<https://dev.epicgames.com/documentation/en-us/unreal-engine/gameplay-modules-in-unreal-engine>

### 2.4 Unity

**为什么用程序集定义**：帮助理清架构和依赖，并"reduce unnecessary recompilation time"。官方页没有推荐数量，也没有给数字。<https://docs.unity.com/en-us/engine/6000.0/manual/programming-environment/script-compilation/assembly-definition-files>

**过多/过密引用的代价**：默认情况下每个 asmdef 自动引用所有预编译程序集，因此更新任何一个预编译程序集都会重编全部；官方建议关掉自动引用【经工具转述】。<https://docs.unity3d.com/2022.3/Documentation/Manual/ScriptCompilationAssemblyDefinitionFiles.html>
这说明**拆分本身不省编译时间，收窄引用才省**。

**论坛反例【二手】**：有用户拆太多后域重载时间盖过了编译收益，最后把 asmdef 减到原来的约 10%。这是个人报告，不是 Unity 的结论。<https://forum.unity.com/threads/unity-assembly-definition-files-slower-not-faster-how-to-compile-faster.511199/> <https://discussions.unity.com/t/is-there-a-side-effect-of-using-a-lot-of-assembly-definitons/937444>

**可关闭的内置包**：在 Package Manager 里禁用内置包，相关代码和资源就不进最终产品；代价是用到它的脚本编译报错，已有组件变灰【经工具转述】。<https://docs.unity3d.com/Manual/upm-ui-disable.html> <https://docs.unity3d.com/6000.4/Documentation/Manual/pack-build.html>

### 2.5 Stride（最值得抄）

**项目按目录分组【依赖表】**：<https://github.com/stride3d/stride/tree/master/sources>

| 目录 | 内容 |
|---|---|
| `core` | Core、Mathematics、IO、Serialization、Reflection、MicroThreading、Yaml、Tasks、Design、AssemblyProcessor、CompilerServices |
| `engine` | Engine、Foundation、Games、Graphics、Rendering、Input、Native、Assets、Assets.Models、Debugger |
| `shaders` | Shaders、Parsers、Compilers、Effects、Spirv |
| `plugins` | Audio、Particles、UI、Video、VirtualReality、Voxels、SpriteStudio、Physics（Bullet）、BepuPhysics、Navigation、Heightfield，各带 `.Assets`/`.Editor` |
| `assets`、`buildengine` | Core.Assets、AssetCompiler |
| `editor`、`presentation` | GameStudio 及 Wpf/Avalonia 视图 |

**每个游戏都有**：`core` + `engine` + 着色器运行时。**可选**：`plugins/` 下的全部。

**规则**：
- 插件的所有项目（运行时、Assets、Editor、测试）放在同一个 `plugins/<名字>/` 目录。<https://github.com/stride3d/stride/blob/master/docs/build/plugins.md>
- 编辑器通过声明发现插件能力，不再用手写清单；编辑器和资源编译器不再引用可选功能。<https://github.com/stride3d/stride/pull/3535>
- 游戏直接引用伴随包会得到警告。<https://github.com/stride3d/stride/blob/master/docs/build/plugins.md>
- 资源类型没有任何包提供时，构建**失败**，不再静默跳过。<https://github.com/stride3d/stride/pull/3535>

**拆得值的例子：VR。** 拆之前"every game ships `Stride.VirtualReality` and its native loaders"。拆之后引擎留一个 `VirtualRealityProvider` 接入点，插件实现它。<https://github.com/stride3d/stride/pull/4273>

**代价最大的例子：Audio。** 公开属性 `Game.Audio` 要变成扩展属性，升级工具要改写用户代码、给老项目自动补引用。PR 说这是整个系列里用户感受最明显的改动。命名空间保持不变。<https://github.com/stride3d/stride/pull/3543>

**拆 Particles/UI 时的隐藏耦合**：引擎的默认渲染合成器里写死了粒子和 UI 的渲染特性，必须搬到游戏自己的合成器并写升级规则。<https://github.com/stride3d/stride/pull/3546> <https://github.com/stride3d/stride/pull/3547>

**NativeAOT 做法**：运行时程序集做到 AOT 干净，编辑器不要求；可选子系统用 `[FeatureSwitchDefinition]` 开关，而且**开关要罩住"注册"那一步**，裁剪器才能证明分支不可达。CI 用"裁剪后某个 dll 必须消失"来验证。<https://github.com/stride3d/stride/blob/master/docs/build/aot.md>

**解决方案文件**：一个 `Stride.slnx`，外加很多 `.slnf` 过滤文件（Runtime、Android、iOS、Tests.*）【依赖表】。<https://github.com/stride3d/stride/tree/master/sources>

### 2.6 Flax

`Source/Engine` 下有 50 个 `*.Build.cs`，与子目录基本一一对应：Animations、Audio、CSG、Content、Foliage、Navigation、Networking、Particles、Physics、Render2D、Renderer、Terrain、UI、Video、Visject 等。<https://github.com/FlaxEngine/FlaxEngine/tree/master/Source/Engine>
工具类单独成模块：AudioTool、ModelTool、TextureTool、MaterialGenerator、ShadersCompilation、ContentImporters、ShadowsOfMordor。来源同上。
编辑器只有一个模块 `Editor`。<https://github.com/FlaxEngine/FlaxEngine/tree/master/Source/Editor>
图形后端各一个模块（DX11、DX12、Vulkan、WebGPU、Null）。来源同上。

以上只来自文件树；哪些能关、理由是什么，我没有查。

### 2.7 O3DE 与 MonoGame

没有查（见第六节）。

### 2.8 横向对比

| 引擎 | "单独成模块"的判据 | 验证过的收益 | 付出的代价 |
|---|---|---|---|
| Bevy | 不要渲染器也有意义 | 可换渲染器；依赖更窄 | 特性组合难管，要做集合 |
| Godot | 够大，且不是人人都用 | 约 3%–15% 体积 | 开关组合会坏 |
| Unreal | 引擎/编辑器值得，玩法存疑 | 链接和迭代更快 | DLL 导出与接口类 |
| Unity | 收窄引用 | 少重编 | 拆多了域重载变慢【二手】 |
| Stride | 可选功能；工具不进游戏 | 游戏不再带 VR 原生库 | 用户代码迁移；打包固定开销 |

---

## 三、.NET 的约束

### 3.1 NativeAOT
- ILC 从根（通常是 `Main`）做依赖分析，静态可达的才进产物【经工具转述】。<https://github.com/dotnet/runtime/blob/main/docs/design/coreclr/botr/ilc-architecture.md>
- 单文件输出模式把所有输入程序集合成一个目标文件，允许最大程度优化【经工具转述】。来源同上。
- **推论（我的）**：拆项目不会让 AOT 产物变小或变快；"默认就注册"的功能，无论在哪个程序集里都会被带上。

### 3.2 ReadyToRun
- 版本气泡："a set of DLLs that we are willing to update as a set"；气泡内没有额外性能代价，默认不跨气泡内联【经工具转述】。<https://github.com/dotnet/runtime/blob/main/docs/design/coreclr/botr/readytorun-overview.md>
- 同一文档说，模块越大，版本化的性能影响越小【经工具转述】。来源同上。
- 体积通常变为 2–3 倍；使用其他程序集中定义的泛型类型，是运行时仍需 JIT 的原因之一。<https://learn.microsoft.com/en-us/dotnet/core/deploying/ready-to-run>
- Composite 只支持自包含部署，且编译的程序集必须一起分发；.NET 7 起自包含单文件 R2R 默认启用。来源同上。
- **对我们的含义（推论）**：ECS 的 `Query<T>` 这类泛型热路径跨程序集时最敏感，所以 ECS 与它的执行器不要拆到两个程序集。拆分前后要实测 split 配置。

### 3.3 JIT 启动
- CLR 在第一次用到时才加载程序集；减少启动路径上的程序集可能改善启动时间和内存。<https://learn.microsoft.com/en-us/windows/apps/develop/performance/app-startup-performance>
- 没有找到官方的"每个程序集多少毫秒"。该页是 WinUI 指南，不是引擎或服务器场景。

### 3.4 命名空间与程序集
- 命名空间按"相关技术的分组"组织，不按组织架构；模板是 `<Company>.(<Product>|<Technology>)[.<Feature>][.<Subnamespace>]`。<https://learn.microsoft.com/en-us/dotnet/standard/design-guidelines/names-of-namespaces>
- 同一技术的命名空间之间不要出现重名类型；不要引入 `Element`、`Node`、`Log`、`Message` 这样的泛名类型。来源同上（页面注明内容出自 2008 年第二版，可能过时）。
- 命名空间可以跨程序集：Stride 把音频类型移到新程序集时保留了原命名空间。<https://github.com/stride3d/stride/pull/3543>

### 3.5 项目拆分的官方说法
- 单项目靠文件夹分离关注点；变大后的问题是"no clear indication of which classes in which folders should depend on which others"，于是演化成多项目。<https://learn.microsoft.com/en-us/dotnet/architecture/modern-web-apps-azure/common-web-application-architectures>
- 分层的价值是能**强制**哪层可以调用哪层。来源同上（针对 Web 应用）。
- **含义**：项目边界是编译器强制的依赖规则。如果架构测试已经能强制命名空间之间的方向，就不必为此付出一个项目。

### 3.6 类型转发
- `TypeForwardedTo` 用于把类型移到另一个程序集而**不重新编译**旧的使用方；原程序集必须引用新程序集。<https://learn.microsoft.com/en-us/dotnet/standard/assembly/type-forwarding>
- **含义**：我们处在不保证兼容的开发阶段，游戏随引擎一起编译，不需要转发。而且转发要求"旧 → 新"的引用，正好与"可选功能依赖引擎"的方向相反。

### 3.7 没有一手来源的部分【凭记忆】
- `ProjectReference` 默认会传递，除非设置 `DisableTransitiveProjectReferences`。
- `InternalsVisibleTo` 只影响编译期可见性，对 AOT 和裁剪没有影响。
- browser-wasm 的 AOT 按程序集分别编译，再由链接器合并；跨程序集内联的细节我没有核实。

---

## 四、判断"该不该单独成模块"的规则清单

### 4.1 原则出处（短）
- **共同封闭 CCP**："Classes that change together, belong together."
- **共同复用 CRP**："Classes that aren't reused together should not be grouped together."
- **无环 ADP**：包之间的依赖不能成环。
- **稳定依赖 SDP**："Depend in the direction of stability"；不稳定度 I = Ce / (Ca + Ce)。
- **张力**：Martin 说这几条内聚原则"mutually exclusive"：CCP 倾向大包（利于维护者），CRP 倾向小包（利于复用者）；项目早期让 CCP 主导，架构稳定后再偏向复用。

以上五条都出自 Robert C. Martin 2000 年论文，我读的是课程站点托管的原文副本：<https://eli.sdsu.edu/courses/fall19/cs635/Principles_and_Patterns.pdf>

- **深模块**：接口小、功能多；"classitis"指把小类推到极端；看到信息泄漏，就把相关信息收拢到一处【经工具转述】。<https://web.stanford.edu/~ouster/cgi-bin/cs190-winter18/lecture.php?topic=modularDesign>

**真实引擎与原则冲突的地方**：
- Bevy 的 `bevy_dev_tools` 直接依赖 33 个 Bevy crate（含可选），`bevy_internal` 依赖几乎全部【依赖表】。它们处在依赖图的最末端，所以没有伤害。SDP 只惩罚"被很多人依赖的不稳定包"。<https://github.com/bevyengine/bevy/blob/main/crates/bevy_dev_tools/Cargo.toml>
- Bevy 的 `bevy_input_focus` 依赖 `bevy_camera`【依赖表】，从名字看不出原因。细拆之后仍会出现意外依赖。<https://github.com/bevyengine/bevy/blob/main/crates/bevy_input_focus/Cargo.toml>
- Bevy 有很多很小的 crate（如 `bevy_fuzzy`、`bevy_annotations`），按"深模块"看偏浅；在 Rust 里 crate 是编译单位，在 C# 里这个理由弱得多（推论）。

### 4.2 可以直接套用的问题

**A. 支持拆出（满足任意一条就值得认真考虑）**
1. 有没有真实存在的宿主或使用者**只要它、不要其余部分**？（无头服务器、导入器、编辑器、命令行。先例：Bevy `default_app`。）
2. 它是不是**带来额外负担**：原生库、字体、大数据文件、第三方协议？（先例：Stride VR。）
3. 它是不是**只在工具里用**：烘焙、导入、编辑、检查？（先例：Godot `lightmapper_rd`、Stride `.Assets`。）
4. 它有没有**两个以上的实现**，或确定会换？（先例：Godot 物理。）
5. 它是不是**既大又不是每个游戏都用**？（先例：Godot TileMap。两个条件要同时满足。）
6. 有没有一条**必须由编译器强制**的依赖方向，光靠测试拦不住？

**B. 反对拆出（满足任意一条就先别拆）**
1. 所有使用者都会一起引用它们？→ 用命名空间。
2. 它只有几百行、没有额外负担？→ 用文件夹。
3. 拆开后要新增大量 `public` 或 `InternalsVisibleTo`？→ 边界划错了。
4. 拆开后泛型热路径要跨程序集？→ 先测 ReadyToRun。
5. 拆出的名字会是 `Utils`、`Common`、`Shared`？→ 把内容还给各自的主人（`bevy_core` 的教训）。
6. 唯一理由是"文件太多"？→ 命名空间和文件夹已经够用。

**C. 动手前的检查**
1. 箭头方向对吗？核心里有没有写死可选功能的类型、资源种类、渲染特性？
2. 核心里是不是在**默认注册**它？先把注册移到它自己的 Plugin。
3. 缺了它会怎样？应当明确报错，并说出缺的是哪个模块。
4. 名字能不能回答"发布的游戏里有没有它"？（Unreal `Developer` 的教训。）
5. 每个支持的组合在 CI 里构建过吗？（Godot TileMap/Navigation 的教训。）
6. 普通用户还能不能一行拿到全套？

---

## 五、对这份工程清单的初步建议

**以下全部是建议，不是事实。** 行数和引用关系是【本地】只读统计，没有编译或运行验证。

### 5.1 本地观察
- `Icicle.Core` 约 4.8 万行：84 个文件在 `Icicle.Core`，10 个在 `Icicle.Core.Protocol`，没有其他命名空间。
- `App.cs` 默认就注册 `TerrainField.Kind` 和 `TileMap.Kind`，所以每个游戏都带着它们。
- 动画一组（Animation、AnimationGraph、AnimationSlots、Ik、JointPose、Vrm）共 7879 行。在 Core 内部，`AnimationGraph` 只被 `Animation.cs` 引用，`Vrm*` 只被自己引用；Core 之外 `Render/Extract` 有 4 个文件用到 `Vrm*`。
- `StateTree*` 与 `LogicGraph*` 共 944 行，在 Core 内部除了 `AssetId.cs` 的后缀常量外没人引用。
- `Core/Protocol` 6231 行。
- `Icicle.UI` 的 27 个文件里只有 `UiPlugin.cs`、`UiRenderer.cs` 两个引用 `Icicle.Render`。
- `Icicle.Editor` 直接引用里没有 Render，但 `Editor → UI → Render` 这条传递路径存在。
- `Icicle.Importers` 引用整个 `Icicle.Render`，出现最多的是 `GpuTextureFormat`（53 处）。
- 烘焙代码在运行时项目里：`LightmapBaker` 1576 行、`LightmapUv` 245 行、`ReflectionProbeBaker` 852 行。
- `Icicle.IO` 只有 `Host.Native` 和 `Cli` 使用。

### 5.2 建议做（按性价比排序）

1. **拆 `Icicle.UI` → `Icicle.UI` + `Icicle.UI.Render`。** 只涉及两个文件，直接对应 `bevy_ui_render`。做完后"Editor 不依赖 Render"才在传递意义上成立。规则 A6、A1。
2. **把检查协议移出 Core，成为 `Icicle.Remote`**（Protocol、DevConsole；ConsoleVariables 是否跟随要看运行时是否也用）。对应 `bevy_remote`，也对应 Unreal 的 `DeveloperTool`。发布版本来就把开发者控制台当可选项。规则 A1、A3。风险：编辑器是纯 JSON-RPC 客户端，要确认它只需要客户端和结构定义。
3. **把动画移出 Core，成为 `Icicle.Animation`**（含 IK、VRM、动画图）。对应 `bevy_animation`。规则 A5。先决条件：渲染只读"关节姿态"这样的纯数据，这份数据留在 Core，避免 `Render → Animation`。
4. **把烘焙移到只给工具用的项目**，例如 `Icicle.Baking`（光照贴图、反射探针、Mesh SDF）。对应 `lightmapper_rd` 与 Stride `.Assets`。规则 A3。要先确认没有游戏在运行时调用烘焙。
5. **让 Importers 不再依赖整个 Render。** 对应 `bevy_gltf` 不依赖 `bevy_render`。做法是把网格、材质、纹理格式等数据定义下移。先列出它真正用到的类型，再决定下移到 `Core` 还是 `Gpu`。
6. **`StateTree` + `LogicGraph` 合成一个 `Icicle.Logic` 插件项目。** 对应 Unreal 的 StateTree 插件。它们只有 944 行，单看体量不够（规则 B2），理由是可选和零反向依赖；不要拆成两个。优先级低。

### 5.3 建议只改注册或命名空间，不新建项目

- **ECS、调度、执行器、资源、场景、TOML、内容包、输入**：每个 App 都用（B1），泛型热路径多（B4）。留在 Core，改用 `Icicle.Core.Ecs`、`.Assets`、`.Scenes`、`.Input` 等命名空间。这与 Bevy 不同：Bevy 拆开它们，但 crate 是 Rust 的编译单位，还要支持 `no_std`。
- **瓦片、地形、本地化**：各 208–376 行（B2）。先把 `TerrainField.Kind`、`TileMap.Kind` 的注册移到各自的 Plugin。Godot 搬走 TileMap 是因为它很大，我们没有这个理由。
- **`RollbackSession`、`PngCodec`**：单文件；后者被 ContentPack、渲染、导入器和编辑器共用。不动。
- **`Icicle.Render` 内部**：已有清晰的子命名空间。GI、粒子、虚拟几何等特性共用渲染图、池和提取阶段，拆开大概率要暴露大量内部类型（B3）。先用架构测试约束子命名空间的方向。唯一像独立模块的是 WESL 链接器（`Shaders/` 3012 行，对应 `bevy_shader`），等出现第二个使用者（例如离线着色器检查）再拆。
- **`Icicle.Editor`**：从不进游戏包，拆分没有体积收益；Flax 也只有一个编辑器模块。当第三方插件需要自带面板时，再考虑 Stride 式的 `X.Editor`。

### 5.4 建议考虑合并

- **`Icicle.IO`（2180 行）并入 `Icicle.Host.Native`**：使用者几乎重合。Cli 也用它，合并前确认 Cli 是否总是引用 Host.Native（目前是）。
- **`Icicle.Mcp`（1097 行）**：如果做了 `Icicle.Remote`，它是并入 Cli 的候选；若仍想单独测试 MCP 协议，就保留。

### 5.5 建议保持不动

- `Icicle.Physics` + `Icicle.Physics.Jolt`：接口与实现分离，与 Godot 做法一致。
- `Icicle.Text.Fonts`（22 行加字体）：行数少，但它代表一份可选的大文件（A2）。
- `Host.*`、`Gpu`/`WebGpu.Native`：按平台和后端分，与 Flax 的图形后端分法一致。

### 5.6 配套动作

1. **加一个门面**：一个默认引用全套的 `Icicle` 项目加 `DefaultPlugins`，模板只引用它。否则 Core 变小的同时，每个游戏的 `.csproj` 会变长。
2. **每次搬迁分三个提交**：① 改依赖方向和注册；② 移动文件，命名空间不变；③ 改命名空间。每步都能编译和测试。
3. **架构测试同时检查传递依赖**，否则 `Editor → UI → Render` 这类路径看不见。
4. **量三个数再决定继续拆**：split 配置启动时间、AOT 产物大小、增量编译时间，拆前拆后各量一次。公开资料没有能替代实测的数字。
5. **缺模块时明确失败**：场景引用了没装插件的组件或资源种类，要报出缺的插件名。

---

## 六、没查到或不确定的

1. **没有任何引擎公布"拆分前后编译时间"的对比数字。** Bevy 只有定性说法。
2. **.NET 没有官方的"每个程序集加载耗时"数字**，也没有找到针对多程序集应用的 R2R 对比数据。
3. **browser-wasm 全 AOT 对程序集边界的敏感度没有查证**；3.7 节是凭记忆写的。
4. **`.slnx`、解决方案文件夹、`InternalsVisibleTo`、MSBuild 图构建**没有查官方文档；只观察到 Stride 用 `.slnx` 加 `.slnf`。
5. **Framework Design Guidelines 里专门讲"程序集划分"的内容没有找到**；这里引用的是命名空间命名页。
6. **Unreal 的内容全部来自抓取工具的摘录**，源码仓库不公开，我没有看到 `Niagara.uplugin` 原文。各模块职责是根据名称和 API 页归纳的。
7. **Unity 关于"程序集太多"的说法只有论坛帖**，官方页没有数量建议。
8. **O3DE 的 Gems、MonoGame 没有查**；Flax 只看了文件树。
9. **`bevy_material`、`bevy_anti_alias`、`bevy_post_process`、`bevy_sprite_render`、`bevy_gizmos_render` 各自的 PR 没有逐个读**，只确认了它们今天存在以及总 issue 的提案。
10. **`bevy_hierarchy` 具体在哪个 PR 被删没有确认**；依据是 Relationships PR 加今天的目录清单。
11. **Godot 把导航拆成 2D/3D 两个模块的那个 PR 没有找到**，只找到之后搬编辑器插件的 PR。
12. **第五节的风险点没有验证**：Protocol 与 Core 内部类型的耦合、是否有游戏在运行时烘焙、Importers 的完整类型清单，都要在动手前用工具列出来。
13. **抓取预算超了。** 任务给的上限约 40 次；按工具调用算约 40 次，但其中的 shell 调用一次发多个请求，实际 HTTP 请求和搜索合计约 75 次，主要是 GitHub API 上的 PR 正文和搜索。
