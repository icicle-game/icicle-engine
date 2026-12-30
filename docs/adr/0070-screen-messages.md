# 屏幕消息放在 core、由 Renderer 用 Text Engine 画进 App 自己的 Window，文字引擎在第一条消息时才加载

> **Note:** Editor 的帧率已不是 Screen Message，由 Editor 自己画。Screen Message 本身仍以本文为准。

Editor 视口里的帧率显示原是 Editor 界面的一块面板，游戏代码、独立窗口和浏览器都用不上它。现在把"往画面上打一行字"（类似 Unreal 的 Print String / AddOnScreenDebugMessage）做成通用能力，叫 Screen Message；帧率只是它的一个使用者。

**接口在 `core`。** System 参数 `screen()` 给 `print(text, { key, duration, color, window })` 和 `clear(key)`，与 `logger()` 走同一条缓冲：在 Task Pool Worker 上也能打，Schedule Run 结束时按 System、Slice、先后写出，不改变任何 System 的 Access。别的代码用对象 Resource `ScreenMessages`。agent 用 `screen.print`、`screen.clear`（`control`）和 `screen.read`（`read`，只读连接可用），连没有 GPU 的 App 也答。它是机器状态（`state: false`）：不进 Scene、World Hash，也不进 Graph Snapshot 和 `icicle.render.draws`（画它的 pass 在 Render Graph 之外），因为它何时画得出来取决于字体何时载完。

- **顺序**：有 key 的在上，按第一次打印的先后，同 key 原位替换，所以常驻读数不跳；没有 key 的在下，新的在上。
- **上限**：32 条，先丢最旧的无 key 消息，再丢最旧的有 key 消息；一条最多 1000 个字符，画出来最多 8 行、640 逻辑像素宽，折行，超出以省略号收尾；放不下的消息不画。
- **寿命**：默认 2 秒；`null` 一直在，直到替换或清除；`0` 到下一个 Step，适合每个 Step 都打印的读数（暂停时仍留在画面上）。秒数在 Step 运行时按 Step 的 `dt` 计，所以无头运行是确定的；Edit Mode（Step 的 dt 恒为 0）和被 Driver 暂停的 App 按 Host 时钟计，到期时请求一次 Redraw。没有 Driver 的 App 不受真实时间影响。

**画法只有一条：在 App 里画。** Renderer 在一帧的 Render Graph 提交之后、呈现之前，把消息画到每个 Window 的纹理上，所以 Editor 的 Window Texture、独立窗口、浏览器画布显示的是同一份，Game 不用装任何 Plugin。每条消息是半透明黑底上的文字，与主题无关，任何背景上都读得清。整块在 CPU 上用 Text Engine 合成一张纹理，内容、尺寸不变就不重做。`render.set_screen_layout` 按 Window 设内边距与缩放，Editor 用它把消息放到浮动工具组下面、罗盘上面；默认距边 8，缩放取显示器的 `scaleFactor`。`render.screenshot` 默认不含消息（像素哈希和 Golden Image 不受影响），传 `messages: true` 才画，并等文字引擎载完。

**包图加一条边 `render: [core, gpu, text]`。** `text` 只依赖 `core`，没有环。`render` 只用动态 `import("@icicle-engine/text")`：不打印消息的 Game 不加载、不下载它；浏览器产物多出约 6.4 MB 静态文件（wasm 与三个字体）和一个 20 KB 的独立 chunk，第一条消息出现时才请求。

**Editor 的帧率**是一条按 Window 打的常驻消息（`editor.viewport.stats`、`editor.game.stats`），只打在焦点格，`viewport.toggle-stats` 与 `game.toggle-stats` 打印或清除它，App 换掉后随之重打；原来的 `statsPanel` 删除。打印会让暂停的 App 重画一帧，而重画又会改变帧率读数，所以暂停的 App 每秒不超过 10 帧时一律显示 "Idle"，文字不变就不再打印，不会自己驱动自己。

## Considered Options

- **Editor 界面里的叠加层，读 `screen.read` 画**：拒绝。独立窗口、浏览器和 Window 截图里都看不到，还是两套画法。
- **`packages/ui` 里的 Plugin，由模板或 Host 添加**：拒绝。Game 要主动装；`host-node` 与 `host-browser` 都够不到 `ui`，得为它在每个 Host 上开注入口，而且 `UiPlugin` 会取走 Host Input。
- **`render` 里放一份点阵字体**：拒绝。没有额外体积，但画不出中文。
- **放进 Render Graph 的一个 Render Feature**：拒绝。Graph Snapshot 会随字体何时载完而变，Run Script 对它的断言就不再确定。
