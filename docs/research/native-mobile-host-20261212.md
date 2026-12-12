# Android 和 iOS 原生宿主的最小验证路径

2026-12-12 UTC，基于 [Icicle 源码快照](https://github.com/icicle-game/icicle-engine/tree/c21fd62d57f1f26f02a18acdde940bd09b2852af) 研究[原生宿主的平台能力](https://github.com/icicle-game/icicle-engine/issues/1179)。**建议先验证 Android Vulkan，再用同一 Project 验证 iOS Metal。两端都未构建或启动应用。** 先后顺序取决于本机工具条件，两端设计可以并行。

## 宿主边界

保留一个 App、一个 App Thread 和一个主窗口。建议分别生成引用游戏代码的 .NET Android Activity 与 iOS UIKit 入口，在平台层实现 [IHost](../../IcicleEngine/Src/Icicle.Core/Host.cs) 和 [IRenderHost](../../IcicleEngine/Src/Icicle.Render/IRenderHost.cs)，向 `PresentationTargets` 提供主窗口。复用 [AppDriver](../../IcicleEngine/Src/Icicle.Core/AppDriver.cs)、渲染管线和游戏插件。平台事件排队，只有 App Thread 推进 Step 和操作 GPU。[桌面窗口](../../IcicleEngine/Src/Icicle.Host.Desktop/DesktopWindow.cs)提供呈现目标的范例，[浏览器宿主](../../IcicleEngine/Src/Icicle.Host.Browser/BrowserAppHost.cs)提供逐帧回调的范例。GLFW、桌面超分、DOM、JS 桥和 Web Audio 留在原宿主。

当前 [发布目标](../../IcicleEngine/Src/Icicle.Cli/Publish.cs)只有桌面与 Web。移动验证建议直接编入 `Game.CreatePlugin()`，只挂载资源包，不接入桌面 Split 的动态 DLL 或开发期编译。如引用 [Host.Native](../../IcicleEngine/Src/Icicle.Host.Native/Icicle.Host.Native.csproj)，构建时显式传 `IcicleExcludeRoslyn=true`。保留 [Native Host](../../GLOSSARY.md) 的无头含义。

## 两端平台契约

| 环节 | Android | iOS |
| --- | --- | --- |
| 生命周期与帧 | [Activity](https://developer.android.com/guide/components/activities/activity-lifecycle) 的 resumed 状态与 [SurfaceHolder](https://developer.android.com/reference/android/view/SurfaceHolder.Callback) 的有效期分开跟踪。两者均满足才由 [Choreographer](https://developer.android.com/reference/android/view/Choreographer) 给帧。暂停可能仍可见。 | 按 [UIKit 窗口场景](https://developer.apple.com/documentation/uikit/managing-your-app-s-life-cycle)的激活状态控制 [CADisplayLink](https://developer.apple.com/documentation/quartzcore/cadisplaylink)。失活即停发新 GPU 工作，入后台前确认已提交的工作完成调度，见 [Metal 后台约束](https://developer.apple.com/documentation/metal/preparing-your-metal-app-to-run-in-the-background)。 |
| 表面 | `SurfaceView` 创建后经 [ANativeWindow_fromSurface](https://developer.android.com/ndk/reference/group/native-activity) 取有引用的原生窗口，传给 Vulkan。尺寸变化时重新配置。销毁回调返回前停止访问，释放呈现目标，再配对调用 `ANativeWindow_release`。 | 用 UIView 的 [CAMetalLayer](https://developer.apple.com/documentation/quartzcore/cametallayer) 创建 Metal 表面，按实际像素更新 drawable 大小。保持图层存活到解绑完成，重新激活后核实尺寸和设备。 |
| 触控 | [MotionEvent](https://developer.android.com/develop/ui/views/touch-and-input/gestures/multi) 使用稳定的 pointer ID，数组下标会变。处理额外手指、移动、抬起和整组取消。 | 开启多点触控，给每个活跃 [UITouch](https://developer.apple.com/documentation/uikit/handling-touches-in-your-view) 分配稳定编号，结束或取消时回收。 |
| 输入法 | 用 [InputConnection](https://developer.android.com/reference/android/view/inputmethod/InputConnection) 或原生编辑控件同步预编辑、提交、删除及选区。 | 用实现 [UITextInput](https://developer.apple.com/documentation/uikit/uitextinput) 的控件同步 marked text、选区和上屏文本。 |
| 音频 | 播放前取得[音频焦点](https://developer.android.com/media/optimize/audio-focus)，丢失时按通知减弱或暂停，停用时释放焦点。 | 管理 [AVAudioSession 中断](https://developer.apple.com/documentation/avfaudio/handling-audio-interruptions)，结合会话通知和游戏暂停状态决定是否恢复。 |
| 存储 | 存档显式传入[应用内部 filesDir](https://developer.android.com/training/data-storage/app-specific)。APK 资产经 [AssetManager](https://developer.android.com/reference/android/content/res/AssetManager) 读取，`openFd` 仅适用于未压缩资产。 | 内容从应用包读取，存档显式传入沙盒的 [Application Support](https://developer.apple.com/documentation/foundation/url/applicationsupportdirectory)。 |

**建议的共享行为**

- 把帧时间转成单调毫秒，保留 Frame Pacing。暂停时撤销旧回调，恢复重置计时，首个实时 Step 的 `dt=0`。失去表面时只解绑表面，设备确实丢失才走[渲染侧重建](../adr/0029-device-loss-rebuilds-the-render-side.md)。系统恢复不得解除玩家主动暂停。
- 将触点换算成窗口物理像素，核对旋转、安全区域和键盘遮挡。按 [Host Input](../../IcicleEngine/Src/Icicle.Core/Input.cs) 每 Step 排空一次。全部触点送 [TouchInputEvent](../../IcicleEngine/Src/Icicle.Core/InputActions.cs)，主触点只生成一组供 [UI](../../IcicleEngine/Src/Icicle.UI/UiSurface.cs) 使用的指针事件。失焦补齐触控、指针和组合取消。用 `HostImeState` 回传光标矩形、文本和选区，预编辑提交只记一次。现有事件没有通用替换区间，任意范围替换须单独验证。
- [ContentPackStore](../../IcicleEngine/Src/Icicle.Host.Native/ContentPackStore.cs) 按文件路径随机读取，首轮可将 APK 内的 `.icpak` 解到版本隔离目录，核验 CRC 后挂载。复用 [NativeStorage](../../IcicleEngine/Src/Icicle.Host.Native/NativeStorage.cs) 原子写入，在关卡检查点确认落盘，避免仅依靠短暂的暂停或退出回调。损坏、缺包和写入失败应明确报错。

## 编译与装载

两端采用 .NET 11 默认 CoreCLR，保留 AOT 和裁剪分析。WebRunner 的 `UseMonoRuntime=true` 会触发 [NETSDK1242](https://learn.microsoft.com/en-us/dotnet/core/tools/sdk-errors/netsdk1242)。[目标框架的 API 版本](https://learn.microsoft.com/en-us/dotnet/standard/frameworks)用于编译，最低设备版本另行实测。

- **Android**　用 `net11.0-android`、[android 工作负载](https://github.com/dotnet/android/releases/tag/37.2.31)、SDK Platform 37、匹配的 Build Tools 及[微软建议的 JDK 21](https://learn.microsoft.com/en-us/dotnet/android/getting-started/installation/dependencies)。[Release 采用 ReadyToRun 加 JIT，Native AOT 仍属实验性](https://learn.microsoft.com/en-us/dotnet/core/compatibility/maui/11/mobile-code-generation)。按 [NDK ABI](https://developer.android.com/ndk/guides/cmake) 分别生成 `arm64-v8a` 与 `x86_64` 的共享库，Rust 目标分别用 `aarch64-linux-android`、`x86_64-linux-android`。通过 [AndroidNativeLibrary](https://learn.microsoft.com/en-us/dotnet/android/building-apps/build-items) 入 APK，检查每个 ABI 的依赖、导出、ELF 和 APK [16 KB 对齐](https://developer.android.com/guide/practices/page-sizes)。r27 需显式设置链接选项，Rust 产物也须检查。
- **iOS**　用 `net11.0-ios`。与仓库 SDK 11.0.100 匹配的一组工具是 [workload set 11.0.100.1、ios、Xcode 27.2](https://github.com/dotnet/macios/releases/tag/dotnet-11.0.1xx-xcode27.2.11039) 和 [macOS Tahoe 26.6 或更新版本](https://developer.apple.com/xcode/system-requirements)。真机 Release 使用 [ReadyToRun 和解释器](https://github.com/dotnet/macios/wiki/.NET-11-release-notes)，无 JIT 依赖。建议分别编译设备与模拟器静态库，以 [NativeReference](https://learn.microsoft.com/en-us/dotnet/ios/building-apps/build-items) 链入对应切片，检查 `__Internal` 符号及裁剪保留。如另验 [Native AOT](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/ios-like-platforms/)，需单独验证[直接调用与静态链接](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop)。

**现有 Native 边界的取舍**

1. 沿用仓库[锁定版本及补丁](../../IcicleEngine/Native/WebGpu/CMakeLists.txt)。上游支持[静态库和动态库](https://github.com/gfx-rs/wgpu-native/blob/6aed50955d934ac36049ba8d002034841633ae02/Cargo.toml)及 [Android 与 Metal 表面](https://github.com/gfx-rs/wgpu-native/blob/6aed50955d934ac36049ba8d002034841633ae02/src/conv.rs)。当前 [NativeGpu](../../IcicleEngine/Src/Icicle.WebGpu.Native/NativeWebGpu.cs) 创建实例和枚举适配器均限定 Vulkan，Metal 句柄仅走 macOS 分支。补 Android 原生窗口结构与分支，iOS 两处都选 [Metal 后端](https://github.com/gfx-rs/wgpu-native/blob/6aed50955d934ac36049ba8d002034841633ae02/ffi/wgpu.h)。按实际表面能力选格式，设备或功能不足时报告原因。
2. [Text](../../IcicleEngine/Native/Text/CMakeLists.txt) 与按需 [Jolt](../../IcicleEngine/Native/Jolt/CMakeLists.txt) 保留锁定源码和 C ABI，调整交叉编译与库类型。保留 `[LibraryImport]`，按平台处理应用包内解析或静态符号。检查 [WebGPU](../../IcicleEngine/Src/Icicle.WebGpu.Native/NativeBindings.cs)、[文本](../../IcicleEngine/Src/Icicle.Text/NativeTextBackend.cs)、[物理](../../IcicleEngine/Src/Icicle.Physics.Jolt/NativeJoltBridge.cs) 三处解析器，避免依赖[桌面文件查找](../../IcicleEngine/Native/NativeLibSearch.cs)。用真实字形与物理场景分别验收。
3. 首轮保留 `IHostAudio`，优先比较系统音频绑定与抽出已有 [miniaudio](https://github.com/mackron/miniaudio/blob/877ea4a7c2601c7b0f2a44e83dfac42e6470fea6/miniaudio.h) 的成本。前者需补齐解码、循环和空间声，后者需分离[桌面构建](../../IcicleEngine/Native/Desktop/CMakeLists.txt)及音频导出，避免带入 GLFW。现有[无声后备设备](../../IcicleEngine/Native/Desktop/Src/audio_miniaudio.cpp)不能证明发声成功。宿主须显式控制挂起和恢复。
4. 优先用官方工作负载绑定平台 API，不增加第三方运行时 NuGet。若拆出独立原生音频目录、增加移动桥或新增常驻入口项目，需先复核[原生边界](../adr/0078-jolt-physics-dual-target-backend.md)与[项目依赖、可执行入口、原生目录守卫](../../IcicleEngine/Tests/Icicle.Architecture.Tests/PackageGraphTests.cs)。仅补 WebGpu 平台分支和交叉编译无需增加原生子系统。

## 本机证据与启动验收

本次只读探测使用 `dotnet --info`、`dotnet workload search`、`rustup target list --installed`、工具版本与 SDK 目录。Ubuntu 26.04 x64 有 .NET 11.0.100，已安装工作负载仅 `wasm-tools`、`wasm-experimental`。搜索可见 android，未列出 ios。找到 JDK 17、SDK Platform 35/36、Build Tools 35/36、adb、API 35 x86_64 模拟器镜像、NDK r27c 和上述两个 Rust 目标。没有安装新工具、启动设备或申请签名。

NDK 27.2.12479018 下用 `aarch64-linux-android35-clang++` 和 `x86_64-linux-android35-clang++` 分别执行以下参数，均返回 0。此检查仅覆盖头文件语法，未链接、载入库或创建表面。

```text
-std=c++20 -fsyntax-only -include android/native_window_jni.h -include vulkan/vulkan.h -x c++ IcicleEngine/Native/Jolt/IcicleJolt.h
```

| 下一步 | 通过条件 |
| --- | --- |
| Android 补齐工作负载与 SDK 后构建本地签名 APK | 在启用 Vulkan 的 x86_64 模拟器上安装并冷启动，再在 arm64 实机上重复。记录 ABI、GPU、表面格式及 [Hello](../../IcicleEngine/Templates/Hello/Src/Game.cs) 天蓝色清屏首帧。旋转、锁屏与重建后能继续呈现，无旧窗口访问。 |
| iOS 在匹配的 Mac 上构建 | 先用 `iossimulator-arm64` 验证启动、表面尺寸及静态符号，再用[具备开发签名和描述文件的设备](https://developer.apple.com/documentation/xcode/running-your-app-on-simulated-or-physical-devices)验证 `ios-arm64` Release 的 Metal 首帧、失活停帧和恢复。 |
| 两端真实设备扩展验收 | 增加带 UI、声音和存档的场景。核对双指与系统取消、按钮单次触发、中文组合输入、音频中断后正确恢复、强制结束后可读回已确认的存档。记录系统版本、日志、首帧截图和恢复前后 Step Number。模拟器结果单列。 |
