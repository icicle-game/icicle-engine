# 桌面原生宿主（`@icicle-engine/host-desktop`）：Node 24 + C++ N-API + SDL3 与多厂商原生超分桥接

为在桌面端绕开浏览器安全沙箱与 Chromium 多进程隔离、原生调用显卡厂商超分 SDK 并支持无 Electron/CEF 的原生游戏发行，新增严格隔离的桌面宿主包 `@icicle-engine/host-desktop`（包图依赖边 `["core", "host-node", "node-io"]`，并在 `test/package-graph.test.ts` 中禁止示例与浏览器端直接引用）。

运行时统一沿用仓库既有的 **Node.js 24（V8）**，不引入 Bun/Deno 双 JS 引擎分叉：多线程 Task Pool 直接复用 `node:worker_threads` 与 `SharedArrayBuffer`，避免 Electron V8 memory cage 对 Dawn 外部内存的限制，全链路（开发、测试、CI、Agent、桌面发行）共享同一 V8/WASM 行为。桌面宿主通过 CMake + Ninja 构建的跨平台 C++ N-API 插件（`icicle-desktop.node`）提供两项原生能力：
1. **窗口、呈现与输入（SDL3）**：通过零 `-dev` 头文件动态加载（Linux `dlopen("libSDL3.so.0")`、Windows `LoadLibrary("SDL3.dll")`、macOS `dlopen("libSDL3.0.dylib")`）创建原生窗口、派发键鼠/手柄/高 DPI/中文 IME 事件（支持 `SDL_VIDEODRIVER=dummy` 无头自动化测试），并向 `PresentationTarget` 提供显式 `present()` 与 `scaleFactor`。
2. **多厂商原生超分注册表与动态探测回退**：插件内统一封装四厂商原生超分后端实现与动态库探测（全部通过 `dlopen`/`LoadLibrary` 或 macOS 框架探测，缺失 SDK 或硬件不匹配时零崩溃回退至引擎内置纯 WGSL FSR 2/3）：
   - **Intel XeSS-SR**：Windows `libxess.dll`（Vulkan/DX12，支持 XMX 与 DP4a）；Linux 下官方尚无 `.so`，探测并报告本机 Intel Arc（如 Battlemage B580）Vulkan `VK_KHR_cooperative_matrix` / DP4a 与 WebGPU `subgroup_matrix` 硬件能力并平滑回退至 WGSL/FSR 路径；
   - **NVIDIA DLSS-SR**：Windows `sl.interposer.dll` / `nvngx_dlss.dll` 与 Linux `libnvidia-ngx-dlss.so`（NGX Vulkan）；
   - **AMD FSR 4.1.2 / 3.1.6**：Windows `amd_fidelityfx_loader_dx12.dll` / `_vk.dll`（支持驱动自动升级 FSR 4，非 AMD 自动回退 FSR 3.1.6）；
   - **Apple MetalFX**：macOS Objective-C++ `MetalFX.framework`（`MTLFXTemporalScaler` / `MTLFXSpatialScaler`）。

桌面游戏发行采用便携目录，完全不打包 Electron/Chromium：`node packages/host-desktop/scripts/package-desktop.ts <projectDir>` 为运行它的系统产出一个目录，内含 Project（不含 `.icicle`、`dist` 等残留）与它自己的第三方依赖、自带引擎源码（ADR-0045 的做法：`.ts` 源码放在路径不含 `node_modules` 的 `engine/packages/`，`@icicle-engine/*` 由解析 hooks 指向它，第三方依赖是没有链接的 `node_modules/`）、`icicle-desktop.node`、打包时所用的 Node，以及一个相当于 `icicle desktop project` 的启动脚本，接受同样的标志。目录可以移到任何位置，不依赖仓库和已安装的 Node，由冒烟测试在仓库外启动验证。Node、Dawn 与原生插件都取自本机，所以每个平台在该平台上打包，不做交叉打包。厂商超分库不随包附带，由玩家的系统或驱动提供，缺失时按上文回退。开发期现有 `editor-electron` 通过既有 `Inspection Protocol` 与 `icicle` CLI 拉起的独立 `host-desktop` 预览进程联调，无需把原生视口硬嵌入 Chromium DOM。

## Considered Options

- **使用 Bun 作为桌面发行运行时**：拒绝。虽然 `bun:ffi` 与 `bun build --compile` 便利，但会造成开发/CI（Node V8）与桌面发行（Bun JSC）的双引擎分裂，打破同引擎确定性基线，且在多线程 `SharedArrayBuffer` 与复杂 N-API 外部内存生命周期上风险高于 Node 本尊。
- **替换 Electron 为 Tauri 或 CEF OSR**：拒绝。Tauri 的 Linux WebKitGTK 缺乏可靠 WebGPU 且三端内核割裂；CEF OSR 在游戏 UI 已切换为自绘 GPU UI（ADR-0056）后不再需要，徒增 ~150 MB 浏览器壳与输入法/合成维护负担。
- **使用 GLFW 替代 SDL3**：拒绝。GLFW 缺乏原生中文 IME 输入法合成事件与成熟手柄/音频支持，无法完整服务自绘 GPU UI 文本输入与桌面游戏发行。

- **Node 24 SEA（Single Executable Application）**：拒绝。Task Pool Worker、Project 的 Game 模块和引擎的 `.ts` 源码都按文件 URL 加载，原生插件和 Dawn 也必须是磁盘上的文件，单文件里装不下，最后还是要一个目录。

## Consequences

- 本 ADR 修订 ADR-0002 中“不做原生发行构建”的边界：`Browser Host` 仍是 Web 发行一等目标，`Node Host` 用于无头与 CI，`Desktop Host` 成为桌面原生发行与真机超分的一等宿主。
- `PresentationTarget` 新增可选 `present?()` 与 `scaleFactor?`，`Host` 新增可选 `upscaler?` 与 `input?`，对浏览器发行体积与运行逻辑零影响。
- Linux + Intel Arc B580 环境下可完整构建并实测原生插件编译、SDL3 窗口/事件/IME、Vulkan 硬件能力探测与桌面打包结构；Windows/NVIDIA/AMD/macOS 后端以完整条件编译源码与契约单元测试纳入仓库维护。
