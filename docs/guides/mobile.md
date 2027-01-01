# 导出 Android 和 iOS 工程

从源码检出目录执行。导出会复制游戏代码、清单和内容包，并引用本地引擎项目与原生库。移动端不支持桌面分包、跳过烘焙或 Web 的线程开关。更新应用时保持原有项目标识、应用 ID 和签名。构建产物放在独立目录，避免移动端的 Roslyn 排除设置污染开发用的 obj 目录。

```bash
icicle publish Trail --target android --out Mobile
./IcicleEngine/Scripts/BuildMobileNative.sh android-arm64
dotnet publish Mobile/Trail-android/Trail.csproj -c Release -r android-arm64 \
  -p:IcicleExcludeRoslyn=true --artifacts-path "$PWD/Build/AndroidArm64" -o "$PWD/Packages/AndroidArm64"

icicle publish Trail --target ios --out Mobile
./IcicleEngine/Scripts/BuildMobileNative.sh iossimulator-arm64
dotnet build Mobile/Trail-ios/Trail.csproj -c Release -r iossimulator-arm64 \
  -p:IcicleExcludeRoslyn=true --artifacts-path "$PWD/Build/IosSimulator"
```

项目打开了 `icicle.net` 时，导出的 Android 工程会声明联网权限，没打开就不要这个权限。[多人游戏](several-players.md)在手机上也能开局和重新开局。这两项只有工程文件和不带设备的测试验证过，还没有在真机上试过。

Android 验证环境使用 .NET 11 Android 工作负载、JDK 21、Android SDK、NDK r27、Rust 工具链与 `ANDROID_NDK_ROOT`。模拟器把上方的 `android-arm64` 改为 `android-x64`，使用独立输出目录。安装前核对所选 APK 的签名。示例冒烟脚本针对 API 35、1080×2280、440 dpi 竖屏的独立模拟器，会实际触发 Home、低内存与强制停止。应用 ID 取自导出的 csproj。

```bash
python3 IcicleEngine/Scripts/SmokeLanternAndroid.py --serial emulator-5592 --package "$APPLICATION_ID" --out AndroidShots
```

Android 使用 SurfaceView、Vulkan 和应用专属存储。缓存由导出时的清单及资源包摘要共同标识。校验通过可复用，损坏则重新安装并检查 CRC。iOS 工程使用 UIKit 和 Metal，模拟器原生库需在 macOS 和 Xcode 环境构建。真机的 `ios-arm64` 还需要部署签名。本仓库的 Linux 验证涵盖 Android 模拟器和 iOS 引用程序集编译，iOS 原生链接、设备输入法、音频打断和真机性能仍需目标平台实测。
