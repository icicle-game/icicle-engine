# 发布

```bash
icicle publish Trail --target desktop --profile split   # 桌面：引擎和游戏代码分开，构建快，可以打补丁
icicle publish Trail --target desktop --profile aot     # 桌面：单个原生程序，启动快
icicle publish Trail --target web                       # 网页：静态文件，放到任何能传文件的服务器上
icicle publish Trail --target web --wasm-threads        # 网页：游戏在后台线程运行，画面更顺
icicle preview Trail/release/Trail-web                  # 在本机看网页版
```

编辑器里选**文件 ▸ 发布项目…**，在一个窗口里选好平台、打包方式、名称和位置。发布时窗口显示做到哪一步、完成了多少。选“在后台继续”就能接着编辑，状态栏上的进度条可以点回来。在终端里运行 `icicle publish` 时，同样的进度显示在一行里。

都需要 .NET 11 SDK。`aot` 还需要目标平台的 C++ 工具链，网页版需要 `dotnet workload install wasm-tools wasm-experimental`。成品默认放在项目的 `release/` 里，`--out` 换位置。中途失败或被打断时，原来的成品保持不变，命令的退出码不是 0（被打断是 130），所以写在 `icicle publish … &&` 后面的上传命令不会执行。手机版见[移动工程](mobile.md)。

发布的游戏只带 `project.icicle` 里启用的[可选插件](../concepts/plugins.md)。成品里的 `LICENSES/` 是它带着的 .NET、第三方代码和字体的许可证，要和游戏一起交给玩家。

| 选项 | 作用 |
| --- | --- |
| `--rid <rid>` | 目标系统，例如 `win-x64`。`aot` 只能在同一种系统上构建 |
| `--name <name>` | 换一个程序名 |
| `--no-splash` | 游戏启动时不显示引擎的标志和名称 |
| `--dev-console` | 玩家可以打开[命令行](dev-console.md) |
| `--include-fonts` | 带上全部内置字体 |
| `--no-crash-recordings` | 桌面游戏出错时不在玩家的电脑上留下[录制](record-and-check.md#玩家那里出错了)，与窗口里的**出错录制**开关相同 |
| `--timestamp <int64>` | 指定构建时间，补丁按它比较新旧 |

全部选项见 `icicle publish --help`。编辑器的 `project.publish` 命令接受同样的选项，只是目标限于桌面和网页；窗口里有其中常用的几个。

## 启动画面

发布的游戏启动时先显示引擎的标志和名称，盖住加载素材和编译着色器的时间。第一幅画面完整以后它才淡出，游戏的时间也从这时开始走，所以开头的动画不会被盖住，这期间的按键和点击也不会传给游戏。

桌面和手机上它至少显示 2 秒。网页上它从页面一打开就在，没有最短时间。用 `--headless`、`--frames`、`--fixed-dt` 运行或者回放录制时没有它。

不要它，就在发布窗口里关掉**启动画面**，或者加上 `--no-splash`。用自己的 `index.html` 时页面完全由你决定，引擎不加任何东西。第一幅画面完整时页面会收到 `icicle:started` 事件，可以用来移除自己的加载画面：

```js
window.addEventListener('icicle:started', () => document.querySelector('#loading').remove());
```

## 网页版有什么不同

- **声音从第一次点击或按键开始。** 浏览器不允许更早出声。游戏在这之前开始的声音会等着，到时候从该在的位置接上，已经放完的短声音不再补放。通常的做法是标题画面写一句“按任意键开始”。
- **嵌在别的网页里时，点一下之前没有焦点。** 键盘这时还到不了游戏。失去焦点就暂停的游戏会从暂停开始，玩家点一下就继续。
- **窗口可以是任何形状。** 刚好铺满 16:9 的背景在更宽的窗口里两侧会露空。把背景做宽一些，或者像 `platformer` 模板那样两侧各放一份镜像。
- **第一次打开比较慢。** 浏览器要下载游戏，还要编译着色器。材质用到的效果种类越少（清漆、玻璃、绒面），要编译的着色器越少。
- **`--wasm-threads` 要服务器多发两个响应头。** `Cross-Origin-Opener-Policy: same-origin` 和 `Cross-Origin-Embedder-Policy: require-corp`，少了它们浏览器不让网页用线程，页面会显示启动失败。`icicle preview` 会发，放到自己的服务器上要自己加。
- **联机要用 `wss://`。** 用 `https` 打开的网页不能连没有加密的[中继](several-players.md#中继)。

页面一直空白时打开浏览器的控制台（F12），没能加载的素材会在那里写明名字和原因。

## 补丁

改了游戏以后，可以只发变了的部分：

```bash
icicle patch Trail --base Trail/release/Trail-linux-x64 --out Patches         # split：代码和素材
icicle patch Trail --base Trail/release/Trail-web --out Patches --assets-only # aot 和网页版：只有素材
```

桌面版把得到的 `patch-<时间>.icpak` 放进玩家的 `content/`，时间最新的生效。

网页版得到两个文件，`patch-<时间>.icpak` 和新的 `packs.json`，都放到服务器的 `content/` 里，先传补丁，再传 `packs.json`。网页只加载 `packs.json` 里列出的包。

每发一个补丁，把同样的文件也放进自己留着的那份发布的 `content/`，下一个补丁再和它对比。漏了这一步，网页版新的 `packs.json` 就不列前一个补丁；桌面版里上次改过、这次改回去的素材，玩家那里会停在上次的样子。

只装点名的几样东西时可以不写 `--base`。这时没有东西可以对比，命令不知道那份发布能不能用这个补丁，也不写 `packs.json`。

`split` 的代码和素材一起放在 `content/base-<时间>.icpak` 里，所以补丁能换代码。`aot` 和网页版的代码编译在程序里，改了代码要重新发布。下面几种情况也要重新发布，`icicle patch --base` 会拒绝并说明原因：

- 改了 `project.icicle` 里的插件。
- 换了引擎版本，又改了代码。只改素材时加上 `--assets-only`，仍然可以打补丁。
- 代码开始在屏幕上显示文字，而发布时没有带字体。以后可能用到文字的游戏，发布时加上 `--include-fonts`。
- 手机版。它只打开自己带的内容包。

[几个人一起玩](several-players.md)的游戏，所有人要用同样的补丁。这种游戏的代码要换就整个换，不能用 `--assembly` 只带其中一个程序集。

## 玩家的线程设置

桌面和 Android 上，玩家可以调整 ECS 用几个线程。默认 `auto` 在宿主支持并行时使用 `max(1, 可用逻辑处理器数 - 2)` 个工作线程。线程数只控制 ECS 工作线程，系统之间的数据依赖仍决定哪些任务可以并行。

每次启动从上到下选用第一个可用来源，整组选项一起生效，来源之间不合并。

1. 桌面游戏的启动参数。运行 `./Trail --executor parallel --threads 4` 使用四个工作线程，`./Trail --executor single` 使用单线程。单次覆盖不会修改存档。`--threads` 取 1 到 256 的整数。桌面游戏与 `icicle desktop` 共用启动参数，`./Trail --help` 会列出全部参数。遇到未知参数、非法取值或 `--executor single` 加 `--threads` 时，游戏不会启动，而是在 stderr 输出原因和帮助，退出码为 2。
2. `runtime.toml`。桌面放在游戏可执行文件旁，Android 放在应用的外部文件目录（通常为 `Android/data/<包名>/files/`）。删除文件即可恢复玩家设置。
3. 游戏保存的玩家偏好。水电站的画面设置里可点击「ECS 线程」切换自动、单线程或 2、4、6、8 个工作线程。保存后完全退出游戏并重新启动。

以下配置指定四个工作线程。可将 `executor` 改为 `"auto"`、`"single"` 或 `"parallel"`。`workers` 可省略或填 0 以使用默认数量。单线程模式请省略它或填 0。错误的配置会阻止启动，可修改或移除文件后重试。

```toml
[ecs]
executor = "parallel"
workers = 4
```

其他游戏也可从设置菜单直接保存偏好。把 `new EcsSettings(ExecutorMode.Parallel, 4)` 换成 `new EcsSettings()` 可清除偏好。浏览器和 iOS 上的发布版不读取这个偏好。游戏可读取每个 App 都有的 `LaunchPolicy` 资源：`EcsPreference` 表示这次启动是否采用偏好，只有桌面和 Android 上的发布版为 true，浏览器和 iOS 上的发布版以及 `icicle run`、`icicle desktop`、编辑器里的启动都为 false；`Executor`（`Single` 或 `Parallel`）和 `Workers` 是这个 App 实际使用的 Executor 与工作线程数。

```csharp
if (world.Resource<LaunchPolicy>().EcsPreference)
    await new EcsSettings(ExecutorMode.Parallel, 4).SaveAsync(world.Resource<HostStorage>());
```

## 在真窗口里检查

在独立的 960×540 X11 测试显示器，按生成结果的 `entry` 启动 Linux 程序，带上 `--software --width 960 --height 540 --title TestTrail`。另一终端执行下列对应检查。桌面脚本需要 Pillow、xwd 和 xdotool，浏览器脚本需要 Playwright 及 Chromium，浏览器检查按画面、Web Audio 状态、存储和 HTTP 206 确认。脚本把截图留在输出目录。

```bash
python3 IcicleEngine/Scripts/SmokeLanternDesktop.py --out DesktopShots
ICICLE_HEADED=1 ICICLE_RESIZE_CYCLES=16 node IcicleEngine/Scripts/SmokeLanternTrail.cjs http://127.0.0.1:8080 WebShots
```
