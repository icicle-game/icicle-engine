<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/logo-dark.svg">
    <img src="docs/images/logo-light.svg" alt="Icicle Engine" height="96">
  </picture>
</h1>

[English](README.md) | **简体中文**

**基于 .NET 11（C#）构建的确定性、WebGPU 原生、支持 AI 检视的 3D 与 2D 游戏引擎，面向原生桌面端（Vulkan / `wgpu-native`、NativeAOT）、Web 端（`.NET 11 browser-wasm` + `navigator.gpu`）与移动端工程导出（Android Vulkan / iOS Metal）。**

Icicle Engine 融合了纯托管面向数据（SoA）的 ECS 核心、GPU 驱动的 WebGPU Forward+ 与延迟渲染（Visibility Buffer）管线、跨平台逐位确定性的 `JoltPhysics v5.7.0`（原生 + SIMD128 WASM）与纯 C# 2.5D NavMesh、纯 C# glTF/GLB/VRM 及图像/SDF/ClusterDAG 导入器、跨平台空间音频、自托管 GPU 编辑器（`12` 个可停靠面板、`258` 条命令、`2,311` 条 `en-US` / `zh-CN` 本地化词条），以及一等公民的 JSON-RPC 2.0 检视协议与零依赖 MCP 服务。

![Icicle Engine 编辑器 — Tidal Station（Glacier 暗色主题）](docs/images/editor-glacier-zh.webp)

---

## 自托管 GPU 编辑器

编辑器（`Icicle.Editor`）基于引擎自研保留式 GPU UI（`Icicle.UI`）构建，仅通过 JSON-RPC 2.0 与运行中的引擎通信，**对 `Icicle.Render` 零直接依赖**。内置 4 套通过 WCAG 对比度校验的 Oklch 主题（`Glacier`、`Glacier Light`、`Basalt`、`Glacier Contrast`）、实时主题编辑器、可视化 **VFX 节点图** 与 **动画状态图** 编辑器、完整的 `en-US` / `zh-CN` 双语本地化，以及可复现的无头截图工具（`icicle editor-shot`）。

| 浅色主题 `Glacier Light`（`Tidal Station`） | 实时 Oklch 主题编辑器与 WCAG 对比度检测（`Basalt`） |
| :---: | :---: |
| ![Glacier Light 浅色主题](docs/images/editor-glacier-light-zh.webp) | ![Basalt 主题与实时 Oklch 主题编辑器](docs/images/editor-theme-editor-zh.webp) |
| **VFX 节点图编辑器（`Particles`）** | **动画状态图编辑器（`CharacterRig`）** |
| ![VFX 节点图编辑器](docs/images/editor-vfx-graph-zh.webp) | ![动画状态图与混合树编辑器](docs/images/editor-anim-graph-zh.webp) |

---

## 极简原生边界

所有其他 CPU 算法均采用内存安全、纯托管 `.NET 11` C# 实现，引擎核心库**零第三方运行时 NuGet 依赖**。仅在 `IcicleEngine/Native/` 下保留 **4 个** 严格受控的原生子系统：

| 子系统 | 桌面端（`IcicleEngine/Native/Build/`） | Web 端（`browser-wasm`） |
| --- | --- | --- |
| **WebGPU** | `libwgpu_native`（通过 `[LibraryImport]` 直连 `wgpu-native` C ABI） | 浏览器 `navigator.gpu`，经由 `icicle-browser.js`（`[JSImport]`）桥接 |
| **窗口 / 音频 / 超分 SDK** | `libicicle_desktop`（GLFW 3.4 + miniaudio 0.11.26 及内置 stb_vorbis 1.22 Ogg Vorbis 解码器 + Vulkan 超分探测） | DOM / Web Audio API / WGSL TSR & FSR |
| **文本塑形与光栅化** | `libicicle_text`（FreeType 2.15.0 + HarfBuzz 15.1.0，`itx_*` 导出） | 按需加载 `IcicleEngine/Native/Wasm/icicle-text.wasm`（`14` 个 `itx_*` 导出） |
| **刚体与角色物理** | 按需加载 `libicicle_jolt`（`JoltPhysics v5.7.0`，MIT，`CROSS_PLATFORM_DETERMINISTIC`，`35` 个 `ij_*` 导出） | 按需加载 `IcicleEngine/Native/Wasm/icicle-jolt.wasm`（SIMD128，`~140 KiB` `.br`，与原生逐位一致） |

其余全部模块——ECS、TOML 1.0、WESL 着色器链接器、Forward+/VisBuffer/VFX/DDGI/Lightmap/TSR/FSR、2.5D NavMesh + SSFA、PNG/JPEG/Mipmap/Mesh SDF/MikkTSpace/Meshoptimizer/glTF/VRM 导入器、GPU UI、编辑器、IO、CLI 与 MCP——均为 **100% 纯 C#** 实现。

---

## 快速开始

### 环境要求

- **.NET 11 SDK**（`11.0.100`，固定在 `IcicleEngine/global.json`）
- WebAssembly 工作负载（用于 `--target web` / `Icicle.WebRunner`）：`dotnet workload install wasm-tools wasm-experimental`
- 在 Linux / macOS / Windows 上构建原生库需准备：CMake、C++20 编译器、git、Rust 工具链（`cargo`）及 Vulkan 驱动（无头软件渲染 `llvmpipe` 需要 `mesa-vulkan-drivers`）。

### 构建原生库并验证解决方案

```bash
./IcicleEngine/Scripts/BuildNative.sh
dotnet build IcicleEngine/IcicleEngine.slnx -c Release
ICICLE_CHECK_BOUNDARIES=1 dotnet test IcicleEngine/IcicleEngine.slnx -v minimal
```

### 示例

示例是做好的完整项目，用来展示引擎能做什么。用 `new <目录> --example <名字>` 复制一份就能改。每个示例讲什么，见[示例](docs/examples.md)。每个示例都附带确定性验证脚本 `checks.run`。

```bash
# Tidal Station：第一人称海岸水电站，含烘焙 GI 与时间抗锯齿（按 T 启动 96 秒导览）
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- new Station --example tidal-station
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- desktop Station --adapter hardware

# Lantern Trail（灯塔小径）：两关收集游戏，支持输入录制与多线程确定性回放
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new Trail --example lantern-trail
dotnet run --project IcicleEngine/Src/Icicle.Cli -- desktop Trail --record attempt.run
dotnet run --project IcicleEngine/Src/Icicle.Cli -- run Trail --script attempt.run --executor parallel --threads 2

# Cliff Gate（山门）：用笔刷画的山谷、双踏板机关与强类型逻辑图规则
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new Pass --example cliff-gate
dotnet run --project IcicleEngine/Src/Icicle.Cli -- run Pass --script Pass/checks.run --shot 11:Open --shot 15:Raised --shot 19:Undo

# Lake Lights（湖上灯火）：两个人牵着一串灯在湖上滑冰，可以联机
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new Lake --example lake-lights
dotnet run --project IcicleEngine/Src/Icicle.Cli -- relay                    # 两名玩家都连 ws://127.0.0.1:7777
dotnet run --project IcicleEngine/Src/Icicle.Cli -- desktop Lake --adapter hardware

# Night Watch（守夜人）：守卫的巡逻、追赶与搜索由状态树决定
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new Watch --example night-watch
dotnet run --project IcicleEngine/Src/Icicle.Cli -- desktop Watch

# Dawn Cloister（晨雾回廊）：体积雾、页式阴影、屏幕空间光照、贴花与分层材质同在一个场景
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- new Cloister --example dawn-cloister
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- desktop Cloister --adapter hardware
```

- **[Tidal Station](IcicleEngine/Examples/TidalStation/README.md)**：以第一人称游览引道、透平大厅、溢洪道与控制室（`WASD` 移动，`T` 触发 96 秒自动导览，`Esc`/`F1` 打开实时画质设置）。
- **接星星**（`star-catch`）：[入门教程](docs/tutorial/star-catch.zh-CN.md)做的就是它。用篮子接住落下的星星。
- **灯塔小径（Lantern Trail）**：使用方向键或手柄点亮灯塔沿途的灯并抵达终点。
- **湖上灯火（`lake-lights`）**：用灯串扫过湖面的火花，在时间用完前点亮整棵树（`WASD` 移动，空格收短灯串）。两个人凭一个词进同一个房间；一个人玩时，灯笼牵着另一头。
- **山门（Cliff Gate）**：两次踩踏不同压力板开启山门（左右键移动，空格键让一座小山隆起）。
- **守夜人（Night Watch）**：偷走宝物并带回绿色垫子，别被守卫抓住（`WASD`、方向键或手柄摇杆）。在编辑器里播放时选中守卫，可以看到激活的状态和换状态的原因。
- **晨雾回廊（Dawn Cloister）**：六个视点，各讲一组画面效果（左右键或 `1`–`6` 切换）。空格关掉全部效果做对比，`` ` `` 唤出 Dev Console 逐项调整。
- **功能陈列馆（`feature-gallery`）**：十一个展厅，每个讲一类功能：实时全局光照、虚拟几何、粒子、反射、卡通渲染、动画、流式加载、世界中的 UI、布娃娃、水，以及风里的草地。
- **性能测试（`benchmark`）**：六种负载、四个档位。左右键换负载，上下键换档位。
- **人群、物理积木、天体仪、群游**（`crowd`、`physics-pile`、`orrery`、`swarm`）：成千上万的动画角色、刚体、层级实体和精灵。

### 选择项目的插件

`project.icicle` 列出项目启用的可选插件：动画、音频、过场动画、脚部 IK、逻辑图、导航、粒子、物理、植物、布娃娃、根运动、多人游戏、声音遮挡、状态树、地形、UI、VRM 材质和水。有这张表就启用，表里的键是选项。编辑器、命令行和发布的游戏都按这份清单，发布版只带清单要用的模块。

```toml
[plugins."icicle.animation"]

[plugins."icicle.physics.jolt"]
workerThreads = 2
```

在编辑器里用「文件 → 项目设置…」修改。细节见[可选插件](docs/concepts/plugins.md)。

### 创建、运行、编辑、压测与发布项目

```bash
# 从模板新建项目：empty、3d、2d、first-person、third-person 或 platformer
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new my-game --template 3d

# 打开自托管 GPU 编辑器（省略项目目录时进入启动页）
dotnet run --project IcicleEngine/Src/Icicle.Cli -- editor my-game

# 以无头 HTTP JSON-RPC 模式启动编辑器（/__icicle/rpc/editor）
dotnet run --project IcicleEngine/Src/Icicle.Cli -- editor my-game --serve --http 127.0.0.1:0

# 批量生成不同主题、语言与界面状态的无头编辑器截图
dotnet run --project IcicleEngine/Src/Icicle.Cli -- editor-shot my-game --out shots --theme glacier,glacier-light --locale en-US,zh-CN

# 在原生桌面窗口中直接运行项目
dotnet run --project IcicleEngine/Src/Icicle.Cli -- desktop my-game

# 运行无头确定性脚本并输出 GPU 截图
dotnet run --project IcicleEngine/Src/Icicle.Cli -- run IcicleEngine/Examples/FeatureGallery --script IcicleEngine/Examples/FeatureGallery/checks.run

# 运行零依赖微基准测试（22 项）或性能测试示例的负载（smoke|heavy|extreme）
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- bench --suite all --tier extreme --markdown bench-micro.md
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- bench --stress all --tier extreme --adapter hardware --pass-timing --markdown bench-gpu.md

# 发布独立桌面包（NativeAOT 或分包 Split）、全 AOT 静态 Web 包，或导出原生 Android / iOS 工程
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target desktop --profile aot
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target desktop --profile split
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target web
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target android
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target ios

# 让发布出去的游戏也能用 ` 唤出 Dev Console（默认不带）
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --dev-console

# 发布的游戏启动时不显示引擎的标志和名称
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --no-splash

# 生成增量差异或选择性 .icpak 补丁包（默认 64 位 UTC Unix 毫秒构建时间戳；代码严格按 .dll 程序集打包；NativeAOT 和 Web 版只接受 --assets-only）
dotnet run --project IcicleEngine/Src/Icicle.Cli -- patch my-game --base my-game/release/my-game-linux-x64 --out patches
dotnet run --project IcicleEngine/Src/Icicle.Cli -- patch my-game --out patches --asset Assets/UI/ --assembly my-game.Game.dll

# 本地预览已发布的 Web 包（带 COOP/COEP 响应头、Range 206 按需读取与 Brotli/Gzip 协商）
dotnet run --project IcicleEngine/Src/Icicle.Cli -- preview my-game/release/my-game-web
```

### 通过 MCP 连接 AI Agent

```bash
# 直接在 MCP 下启动项目（stdio，挂载于单一 `icicle` 可执行程序）
dotnet run --project IcicleEngine/Src/Icicle.Cli -- mcp my-game

# 或附着到正在运行的编辑器，或以 --http 启动的桌面应用
dotnet run --project IcicleEngine/Src/Icicle.Cli -- mcp --url auto my-game
```

---

## 解决方案工程结构（`IcicleEngine/IcicleEngine.slnx`）

| 工程 | 职责 |
| --- | --- |
| `Icicle.Core` | 16B 对齐 SoA ECS（`World`/`Archetype`/`Chunk`）、调度器、SIMD `Transform`、TOML 1.0、PNG 编解码、资产、场景、骨骼、Volume、玩法模块（`SceneTransition`、`SaveStore`、`LogicGraph`、`StateTree`、`TileMap`、`Terrain`、`GameLocale`）、WL `WorldHash`、JSON-RPC 2.0 检视协议 |
| `Icicle.Generators` | 兼容 AOT 的 Roslyn 增量源生成器（`[IcicleComponent]`、强类型编辑器 i18n） |
| `Icicle.Gpu` | 平台无关 WebGPU 抽象、`PipelineCache`、`RenderGraph` |
| `Icicle.WebGpu.Native` | 基于 `[LibraryImport]` 的零开销直连 `libwgpu_native`（`wgpu-native`）后端 |
| `Icicle.Text` | `SfntInspector`、断行、排布、FreeType/HarfBuzz 文本塑形 |
| `Icicle.Text.Fonts` | 可选内置字体（`Inter`、`JetBrainsMono`、`NotoSansSC`、`icicle-icons`） |
| `Icicle.Animation` | 动画播放器、动画图、IK、精灵逐帧动画、`.cutscene` 文件；骨骼本身在 `Icicle.Core` |
| `Icicle.Cutscenes` | 播放 `.cutscene`：镜头、人物动作、声音、字幕、事件、关键帧、淡入淡出；`cutscene.*` RPC |
| `Icicle.Audio` | 纯 C# WAV/OGG/MP3 文件头解析器、混音总线、每个声音在双耳中的效果（左右、远近、墙、房间回声、耳机）、`AudioVolume`、`audio.*` RPC |
| `Icicle.Physics` | 2D/3D 刚体、形状、关节、角色控制器、确定性物理查询、Volume、纯 C# 2.5D NavMesh、`physics.*` 与 `nav.*` RPC |
| `Icicle.Physics.Jolt` | 双目标 `JoltPhysics v5.7.0`（MIT）后端，共用同一精简 C ABI（`libicicle_jolt` 经 `[LibraryImport]` + `icicle-jolt.wasm` 经 `[JSImport]` / `JSType.MemoryView`） |
| `Icicle.Render` | 纯 C# WESL 着色器链接器、Forward+、延迟渲染与 `GeometryStreamer`、按页缓存的纹理流送、2D 路径、Deformer、Toon、Global SDF + DDGI、Lightmap GI、太阳级联阴影 + 虚拟阴影、软阴影、贴花、PBR 分层与透射、高度雾/体积雾、GTAO + SSIL、SSR、调色/LUT、景深、动态模糊、Motion Vectors + TSR/WGSL-FSR/FSR1、31+ 项 RPC |
| `Icicle.Particles` | GPU 粒子、`.vfx` 资产、`particles.*` RPC |
| `Icicle.Net` | 几个人一起玩：每个 World 收到同样的输入，不等别人先走、猜错再改正，房间、中继、晚加入和断线重连 |
| `Icicle.Nature` | 有山有谷的地形，风里的草和树，还有物体会浮起来、角色能游泳的水 |
| `Icicle.Vrm` | VRM 角色：表情、注视、弹簧骨，以及由表情驱动的材质 |
| `Icicle.Importers` | 100% 纯 C# JPEG 编解码器、Mipmap、Mesh SDF 烘焙器、MikkTSpace、Meshoptimizer、ClusterDAG、glTF 2.0/GLB 与 VRM 0.x/1.0 导入器 |
| `Icicle.UI` | 保留式 GPU UI：Oklch 设计令牌、4 套 WCAG 校验主题、135×5 图标、Flexbox 布局、`UiTree`、`BuildBoundary`、`UiPortal`、`VirtualList`、Kawase 背景模糊、2D HUD 与 3D 世界面板 |
| `Icicle.Editor` | 纯协议自托管 GPU 编辑器（`12` 个面板、`258` 条命令、`2,311` 条 `en-US`/`zh-CN` 本地化词条、`en-XA` 伪本地化，零依赖 `Icicle.Render`） |
| `Icicle.Host.Native` | 根目录隔离的 `RootFs`、原子文件写入、偏好存储、模板复制器、无头 `AppHost`、`HeadlessRunner`、HTTP/stdio RPC、离线 `ProjectBaker`（`content/*.icpak`）、`ContentPackStore`（仅挂载头部的 CRC-32 校验、统一 `ContentPackIndex`、按需切片读取）、`SplitGameLoader`、`ProjectIds`、Roslyn `.cs` 热重载（`PublishAot=true` 下自动剔除） |
| `Icicle.Host.Desktop` | GLFW 窗口、`miniaudio` 音频、Vulkan 超分探测与适配、输入焦点路由（`Shift+F1`）、系统字体回退 |
| `Icicle.Host.Browser` | `.NET 11 browser-wasm` 宿主（支持 `publish --wasm-threads` Dedicated Worker + `OffscreenCanvas`）与零依赖 `icicle-browser.js`（WebGPU/Audio/Input/Storage/Text/Jolt WASM 桥接） |
| `Icicle.Cli` | 单一 `WinExe` 桌面可执行程序 `icicle`（无参数启动直接打开编辑器；子命令：`run`、`serve`、`rpc`、`schema`、`diff`、`bake`、`ids`、`new`、`desktop`、`editor`、`editor-shot`、`theme`、`bench`、`publish`、`patch`、`preview`、`relay`，以及零依赖的 Model Context Protocol stdio 服务 `mcp`） |
| `Icicle.WebRunner` | 独立的 `Microsoft.NET.Sdk.WebAssembly` 浏览器冒烟与运行应用（默认 Mono 运行时） |

---

## 文档导航

- [GLOSSARY.md](GLOSSARY.md) — 引擎规范术语表
- [docs/README.zh-CN.md](docs/README.zh-CN.md) — 教程、指南、手册和概念。从[第一个游戏](docs/tutorial/star-catch.zh-CN.md)开始
- [docs/conventions.md](docs/conventions.md) — 编码规范与架构边界
- [docs/no-older-versions.md](docs/no-older-versions.md) — 不为引擎的旧版本保留代码
- [docs/benchmarks/baseline-2026-12-05.md](docs/benchmarks/baseline-2026-12-05.md) 与 [docs/benchmarks/optimization-2026-12-05.md](docs/benchmarks/optimization-2026-12-05.md) — 极压基准测试基线与优化对比
- 核心架构决策记录：[0076 — .NET 11 双目标迁移](docs/adr/0076-dotnet11-dual-target-migration.md)、[0077 — 现代化 .NET 11 架构演进](docs/adr/0077-idiomatic-dotnet11-modernization.md)、[0078 — Jolt 物理双目标后端](docs/adr/0078-jolt-physics-dual-target-backend.md)、[0087 — 游戏可以不带的模块](docs/adr/0087-modules-a-game-can-leave-out.md)
