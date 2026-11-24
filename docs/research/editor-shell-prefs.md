# 面板弹出窗口、主题、键位与中文界面的技术路径

调研日期：2026-11-24。版本：Electron 45.4.1（Chromium 156.0.8078.100）、dockview-core 8.9.1、solid-js / @solidjs/web 2.0.3、Vite 8.3.8，均为仓库 catalog 钉的版本。弹出窗口的结论来自源码加实测（实验代码与原始结果在 [`editor-shell-prefs-experiment/`](editor-shell-prefs-experiment/)）；主题、键位、中文界面的结论来自仓库现状、官方文档和上游源码。

## 结论

1. **弹出窗口能做，Solid 2 组件在弹窗里照常渲染、照常响应 signal，关窗后原样回到主窗口，不销毁、不重建。** 但现有代码直接开弹窗会坏四处，都已实测：
   - Solid 委托的事件（`onClick`、`onInput`、`onKeyDown` 等）在弹窗里**全部不触发**，原生 `addEventListener` 照常。修法是对弹窗的 `body` 调一次 `registerDelegatedRoot`（`@solidjs/web` 的公开导出），实测修好后点击、输入、按键全部恢复。
   - `attachKeymap` 只挂在主文档上，弹窗里的按键它收不到；要对每个弹窗文档各挂一次，关窗时摘掉。
   - 样式是 dockview 在弹窗 `load` 时**复制一次**的快照（每条规则一个 `<style>`，实测 606 个），之后主窗口的样式变化不会同步过去。所以主题切换不能靠改 `<style>` 文本，要靠 `nativeTheme` / `prefers-color-scheme` 或根元素上的属性。
   - 弹窗里的面板打开 `<Portal>`（默认挂在 `document.body`），内容会出现在**主窗口**。
   - 另外 Electron 现在的 `setWindowOpenHandler` 一律 `deny`，dockview 会报 `blocked` 并把组留在网格里。要只放行同源、固定路径的 `popout.html`。
2. **主题**：`tokens.ts` 已经把所有颜色收拢在 `color` / `effect` 两张表里，并有测试保证别处不写颜色字面量。所以做亮色主题就是加一张 `Record<keyof typeof color, string>` 的亮色表，对比度测试对两张表各跑一遍。`dock.css` 已经全部映射到 token，dockview 不用换主题类；`createDockview` 的 `theme.colorScheme` 在 8.9.1 core 里没被读取。推荐 Editor 里通过 `nativeTheme.themeSource` 切换主题。实测它同时改变主窗口和弹窗的 `prefers-color-scheme`，并触发 `change` 事件。token 用 `@media (prefers-color-scheme: light)` 或 `light-dark()` 两套输出；普通浏览器里退化为跟随系统，另加一个根元素属性做手动覆盖。
3. **自定义键位**：现有结构已经具备大部分基础：`EditorCommand.keys/mac/scope` 是默认值，`chordOf` 能录制（它对非拉丁布局按物理位置取键），`conflicts()` 能查重叠作用域里的冲突，`attachKeymap` 遇到 `defaultPrevented` 会放行。只差一层"用户覆盖"（按命令整条替换 `keys`）和录制界面。三家的做法：VS Code 的规则列表加 `-command` 移除规则、"N existing commands have this keybinding"；Godot 的每个动作多个事件，只拒绝同一动作内重复，跨动作重复被视为按上下文合法；Blender 没有冲突检测，只能按键位过滤。推荐按命令替换，录制时就地提示冲突，并提供"仍然绑定 / 改绑并移除对方"两个选项。
4. **zh-CN**：按 ADR-0035，加一个 `zh-CN` 目录文件，并在 `catalogs` 里加一行，调用方不用改。要额外做三件事：
   - `matchLocale` 现在只按语言匹配，会把 `zh-TW` / `zh-HK` 匹配成简体，要按 `Intl.Locale#maximize().script` 区分 Hans 和 Hant。
   - 字体推荐**系统回退为主**。`font.ui` 已经列了 PingFang SC / Microsoft YaHei UI / Noto Sans CJK SC。Microsoft YaHei UI 在 Windows 11 核心字体里，不是按需安装的 FOD。系统回退之外，再随包带 `@fontsource-variable/noto-sans-sc` 兜底：OFL-1.1，101 个 `unicode-range` 切片，woff2 共 4.5 MB，按需加载，放在系统字体之后。
   - 伪本地化不必新开 locale：在 `en-XA` 的填充里混入 CJK 字符，每个布局就会顺带验证 CJK 回退、行高和截断。

## 1. 弹出窗口（dockview popout group in Electron 45）

### 1.1 dockview-core 8.9.1 做了什么（源码，`dist/package/main.esm.mjs`）

- `addPopoutGroup(panel|group, options)` 会 `window.open(popoutUrl, "<dockId>-<groupId>", "top=…,left=…,width=…,height=…")`。`popoutUrl` 默认 `/popout.html`，可在选项或单次调用里改。`getPopoutUrlError` 拒绝非同源的 URL，以及 `javascript:` `data:` `blob:` `vbscript:` `file:`，所以 `about:blank` 不行，必须是同源的真实页面。
- 弹窗 `load` 后：`document.title` 抄主窗口的；把主文档的全部 `styleSheets` 和 `adoptedStyleSheets` 复制过去，带 `href` 的转成 `<link>`，其余按 `cssRules` **逐条**生成 `<style>`；容器加上主窗口找到的 `dockview-theme-*` 类；在弹窗上挂 `beforeunload` → 关闭。复制只发生这一次。
- 面板内容和组容器都由主文档 `createElement`，再 `appendChild` 进弹窗文档（隐式 adopt）。弹窗有自己的 overlay 容器、drop target 和 `PopupService`（右键菜单在弹窗里弹出），还在弹窗的 realm 里建 `ResizeObserver`。源码注释原话："A parent-realm observer fires unreliably across the window boundary; a same-realm one fires reliably"。
- 关闭：主窗口 `beforeunload` 时关闭所有弹窗；另外每隔一段时间轮询 `window.closed` 作后备。用户关窗时，组回到 `referenceGroup` 原来的位置。
- 失败原因：`url-refused` / `blocked`（`window.open` 返回 null）/ `unscriptable` / `closed`，经 `onDidOpenPopoutWindowFail` 发出，组退回网格（`handleBlockedPopout`）。
- 序列化：`toJSON().popoutGroups = [{ data, gridReferenceGroup, position: {top,left,width,height}, url }]`，`position` 是屏幕坐标。`fromJSON` 用 `scheduleRestoration(index × 100 ms)` **异步**重开窗口，`api.popoutRestorationPromise` 等到全部重开完成。弹窗的移动和缩放会触发 `onDidLayoutChange("geometry")`，所以现有的 500 ms 保存触发器能覆盖。移动检测用的是**主窗口**的 `requestAnimationFrame` 轮询 `screenX/Y`。
- `createDockview` 的 `theme.colorScheme` 只出现在内置主题的定义里，core 没有读取它。

### 1.2 实验

设置：用 Vite dev server（`@solidjs/vite-plugin` 3.0.1，与 `editorPage()` 相同，`virtual:dockview.css` 从 UMD 抽取）伺服一个页面。页面用 Solid 2 `render` 一个根，`createDockview` 的 `createComponent` 用 `runWithOwner(owner, () => createRoot(… insert …))` 挂 Solid 组件，与 `dock.tsx` 的 `mount` 一致。主文档的 `keydown` 监听模拟 `attachKeymap`。Electron 45.4.1 启动参数为 `--no-sandbox --ozone-platform=headless --ozone-override-screen-size=1280,800 --use-angle=swiftshader --use-vulkan=swiftshader`。不加 `--ozone-override-screen-size` 时，无头窗口是 1×1，输入事件全部落空。这与 `electron-test-args.ts` 的注释一致。输入用 DevTools 协议的 `Input.dispatchMouseEvent/dispatchKeyEvent`（受信任事件，Playwright 也用这条路）发到子窗口的 `webContents`。

复现方法：让 experiment 目录能解析 `vite`、`@solidjs/vite-plugin`、`solid-js`、`@solidjs/web`、`dockview-core`、`electron`（实验时符号链接到仓库的 `node_modules/.pnpm`），然后执行 `node run.mjs --ozone-override-screen-size=1280,800 --use-angle=swiftshader --use-vulkan=swiftshader`。

| 检查 | 结果 |
| --- | --- |
| `setWindowOpenHandler` 返回 `deny`（现状） | `addPopoutGroup` resolve `false`，`onDidOpenPopoutWindowFail` 的 reason 为 `blocked`，组仍在 `grid`，控制台出现 dockview 的 "failed to create popout" |
| 只放行同源 `/popout.html` | resolve `true`，面板 location 为 `popout`，内容的 `ownerDocument` 是弹窗 |
| 子窗口进程 | 与主窗口**同一个渲染进程**（`getOSProcessId` 相同），opener 可直接操作其 DOM |
| 子窗口 webPreferences | `contextIsolation/sandbox: true`、`nodeIntegration: false`，从父窗口继承；**preload 不继承**（弹窗里没有 `icicleShell`）。弹窗页面本身不需要 preload |
| Solid 组件渲染 | 弹出后文本、状态都在；主窗口改 signal，弹窗里的 DOM 立即更新 |
| Solid 委托事件（未修） | 点击按钮：原生 `click` 监听 +1，Solid `onClick` **0**；输入 "ab"：`input.value` 变成 "ab"，Solid `onInput` / `onKeyDown` **0** |
| 主文档 `keydown`（模拟 keymap） | 弹窗里按键**收不到** |
| 修：`registerDelegatedRoot(popout.document.body)` + 在弹窗文档上挂 keydown | Solid `onClick` / `onInput` / `onKeyDown` 全部恢复，弹窗文档的 keydown 收到 |
| 事件的 realm | 弹窗里的事件对象 `instanceof MouseEvent/KeyboardEvent`（主 realm）为 **false**；`e.target instanceof HTMLElement` 为 true（元素由主文档创建） |
| 焦点 | 点击输入框后弹窗的 `activeElement` 是它，`BrowserWindow.getFocusedWindow()` 是子窗口。无头模式下两个文档的 `hasFocus()` 都是 true，这个值在这里没有参考意义 |
| 样式 | 弹窗里有 606 个 `<style>`（逐条复制）。主文档 `<style>` 的变量、Vite 注入的 `.css`、dockview 的样式和主题类都生效 |
| 弹出后切换主文档 `<style>` 里的主题 | 主窗口变亮，弹窗**仍是暗色**；关窗回到主窗口后变亮；`fromJSON` 重开弹窗时会重新复制，所以也是亮色 |
| `nativeTheme.themeSource = 'dark' / 'light'` | 主窗口和弹窗的 `matchMedia('(prefers-color-scheme: dark)')` 同步变化，主窗口收到 2 次 `change` |
| 弹窗里打开 `<Portal>` | 内容出现在**主窗口**的 `body` |
| `ResizeObserver` | 弹出**后**再分别用主 realm 和弹窗 realm 创建 observer，缩放弹窗时两者都回调了。但上一份调研（research/dock-library）实测过：弹出**前**创建的主 realm observer 在元素进弹窗后不再回调 |
| 用户关闭弹窗（`BrowserWindow.close()`） | 依次触发 `onWillClosePopoutWindow`、`onDidRemovePopoutGroup`；面板回到 `grid`，内容回到主文档，Solid 状态（计数、输入）保留，**没有任何 `onCleanup`**；主窗口里点击照常 |
| 弹出时的 `toJSON()` | `popoutGroups: [{ gridReferenceGroup: "1", position: {top:50,left:140,width:700,height:500}, url: "/popout.html", data: {views:["a"], …} }]` |
| `fromJSON(含 popout)`，没有用户手势 | 窗口照常重开（Electron 没有弹窗拦截），面板内容在弹窗里。`fromJSON` 会先 dispose 所有面板（三个 `onCleanup`），这与现在的加载流程一致 |
| 关闭主窗口 | 弹窗随之关闭（窗口数 2 → 0） |
| `popout.html` 经 Vite dev server | Vite 往里注入了 `<script type="module" src="/@vite/client">`，弹窗会跑一个 HMR 客户端 |
| Worker 驱动的 OffscreenCanvas 移进弹窗 | **本实验没得出结论**：无头模式下这个 2D canvas 连在主窗口都截不到画面（同页面主线程画的 canvas 能截到）。上一份调研（research/dock-library）在同样版本下用 WebGPU 实测过：视口 canvas 移进弹窗后继续刷新，移回也正常 |

### 1.3 落到 Editor 要改的地方

- **Electron 主进程**：`setWindowOpenHandler` 只放行 `origin === url.origin && pathname === <popout 路径>`，返回 `{ action: "allow", overrideBrowserWindowOptions: { backgroundColor, minWidth/minHeight, title } }`，其余 `deny`。在 `did-create-window` 里给子窗口补上主窗口已有的保护：`will-navigate` 只允许同源、子窗口的 `setWindowOpenHandler` 一律 `deny`。`Menu.setApplicationMenu(null)` 对子窗口同样生效。子窗口与主窗口共用渲染进程，`render-process-gone` 会让二者一起失效，所以只需在主窗口处理。
- **`popout.html`**：由 `editorPage()` 提供，路径固定（如 `/__icicle/editor/popout.html`），而且**不经 Vite 的 HTML 转换**，直接在中间件里回固定字符串，避免弹窗里跑 HMR 客户端：Vite 的 full reload 会重载弹窗文档，而面板 DOM 就在里面。这个风险是按推理得出的，没有实测。`popoutUrl` 写成绝对路径，因为它会原样存进 Layout。
- **`dock.tsx`**：在 `onDidAddPopoutGroup` 里对弹窗 `body` 调 `registerDelegatedRoot`，调 `attachKeymap(popout.document, …)`，并同步根元素的 `lang` 和主题属性；在 `onWillClosePopoutWindow` 里 `unregisterDelegatedRoot` 并摘掉 keymap。`scopeMatches` 用 `closest("[data-panel]")`，弹窗里照样能用。
- **代码里的跨窗口假设**：多数已经写成 `ownerDocument` / `defaultView`（`menu.tsx`、`command-palette.tsx`、`number-field.tsx`、`tree-panel.tsx`、`viewport.ts`），但还有两类要改：
  - `asset-panel.tsx` 用全局 `new ResizeObserver`，应改为 `el.ownerDocument.defaultView.ResizeObserver`，并在位置变化（`onDidLocationChange`）时重建。
  - 组件里用 `<Portal>` 或默认挂到 `document.body` 的浮层（菜单、tooltip、对话框）要传 `mount={el.ownerDocument.body}`。
  - 以后写 `instanceof KeyboardEvent` 一类判断的代码要注意 realm（现在没有）。
- **命令落到哪个窗口**：弹窗里按 `Mod+Shift+P` 时，命令面板目前开在主窗口，焦点会跳过去。这是一个交互决定，留给 grilling 票。
- **持久化**：现在的 `serializeLayout` 去掉了 `popoutGroups`。要保存弹出状态，就保留它，`LAYOUT_VERSION + 1`（ADR-0036 已经预留了这一步）。加载时 `await api.popoutRestorationPromise` 之后，再做"退出最大化、补 defaultOpen 面板"。`position` 是屏幕坐标，换显示器后可能落在屏外。弹窗位置是否越界没测，建议恢复前用 `screen.getAllDisplays()` 校正，或者干脆不恢复弹窗、只恢复到网格。普通浏览器里恢复时没有用户手势，会被拦截成 `blocked`，组按源码会回到网格。
- **视口面板**：现有 ADR 让视口可以浮动和最大化。是否允许弹出取决于两点：上一份调研证明 canvas 能跨窗口；`viewport.ts` 已经按 canvas 所在窗口取 `ResizeObserver` 和 DPR，但只在创建时取一次，弹出后需要随 `onDidLocationChange` 重建。最省事的做法是第一版不允许弹出视口：`getTabContextMenuItems` 里不给它 Pop out 项。

## 2. 主题

### 2.1 现状

- `theme/tokens.ts`：`color`（49 个不透明色）、`effect`（scrim、阴影、drop 背景）、`scale`。`themeCss()` 把它们输出成 `:root` 变量，加上 `color-scheme: dark`。它是 `editor.tsx` 根组件里的一个 `<style>`，在 DOM 里，所以会被 dockview 复制进弹窗。
- `tokens.test.ts`：89 对前景/背景的 WCAG 对比度检查；要求每个 text/axis/play/focus token 都作为前景被检查过；颜色必须是 6 位 hex；**全包源码除 `tokens.ts` 外不得出现颜色字面量**。实际 grep 也确认没有。
- `dock.css`：dockview 的 `--dv-*` 全部映射到 token，只有 `.dockview-theme-icicle { color-scheme: dark }` 写死了暗色。`dock.tsx` 的 `colorScheme: "dark"` 不起作用（见 1.1）。
- `electron-main.ts`：`nativeTheme.themeSource = "dark"`，让原生标题栏也是暗色。
- 主题之外直接读 token 的地方：`gizmo.ts` 读 `color["axis.*"]` 传给 GPU，画在 3D 场景上，与界面主题无关。视口格子标签（`.cell-label`，`--text-muted`）、Play 徽标、视口统计浮层画在 3D 画面之上，背景是相机的 clear color，不是面板色。

### 2.2 做亮色主题要改的

1. `tokens.ts` 加 `lightColor: Record<keyof typeof color, string>` 和 `lightEffect`（亮色下阴影更淡、scrim 更浅），用类型保证键齐全。
2. `themeCss()` 输出两套值。二选一：
   - `:root { …暗色… } @media (prefers-color-scheme: light) { :root:not([data-theme=dark]) { …亮色… } } :root[data-theme=light] { …亮色… }`，`color-scheme` 跟着切换；
   - 每个变量写成 `light-dark(亮, 暗)`（Chromium 123+ 支持，Electron 45 远高于此），`:root { color-scheme: light dark }`，手动覆盖时设置 `color-scheme: light` 或 `dark`。

   两种都只靠媒体查询或根元素属性生效，弹窗里那份静态拷贝自己就能跟着变，不需要重新复制样式。
3. `tokens.test.ts` 的对比度表改成对两张色表各跑一遍（`describe.each`），断言 `themeCss()` 两套值都在。
4. `dock.css` 的 `color-scheme: dark` 改成跟随根元素（或删掉，从 `:root` 继承）。`dock.tsx` 的 `colorScheme` 删掉或保持，都没有影响。
5. 画在 3D 画面上的文字（`.cell-label`、统计浮层、Play 徽标）用一组不随主题变的"视口叠加"token，否则亮色主题下会是浅灰字压在深色场景上。gizmo 的轴色保持不变。
6. 原生部分：主窗口和弹窗的 `BrowserWindow.backgroundColor` 跟随主题，避免首帧闪白或闪黑。

### 2.3 跟随系统与切换

- Electron 文档：`nativeTheme.themeSource` 取 `'system' | 'light' | 'dark'`。设为 dark/light 时，`shouldUseDarkColors` 跟着变，Electron 在 Linux/Windows 上自绘的 UI（右键菜单、DevTools）和 macOS 的系统 UI 跟着变，**`prefers-color-scheme` 跟着变**，并发出 `updated` 事件。文档建议把"跟随系统 / 暗 / 亮"三选一直接映射到 `themeSource`。
- 实测：`themeSource` 的变化同时到达主窗口和弹窗（见 1.2）。无头 Linux 下 `'system'` 得到的是亮色（`shouldUseDarkColors: false`）。真实桌面上 Linux 跟随什么（GTK 主题或 portal 的 color-scheme）这里没有测。
- 推荐：偏好存"跟随系统 / 暗 / 亮"；Electron 里页面通过 preload 的 Shell 通道让主进程设置 `themeSource`，CSS 只认 `prefers-color-scheme`；普通浏览器里没有这条通道，就在每个文档的根元素上设 `data-theme`。默认值从现在的固定暗色改为"跟随系统"还是"暗"，是产品决定。游戏编辑器（Godot、Unity、Unreal、Blender）默认都是暗色，建议默认仍为暗。

## 3. 自定义键位

### 3.1 现状（`keymap.ts` / `editor-commands.ts`）

- 命令即数据：`EditorCommand { id, title, keys?, mac?, scope?, enabled?, visible?, … }`。`keys` 是 `"Mod+Shift+Z"` 形式的数组，第一个用于显示；`mac` 在 macOS 上整体替换 `keys`；`scope` 是 `"global"`（任何地方，在文本框里会先提交再执行）、`"editor"`（默认，焦点不在文本输入或菜单/对话框里）或 `PanelId[]`（焦点在这些面板里；Play 时视口的键留给游戏）。
- `normalize` 规范化修饰键顺序；非 mac 平台上 `Ctrl` 等同于 `Mod`。
- `chordOf(KeyboardEvent)`：字母和数字取 `e.key`，其他布局或其他字母表取 `e.code` 的美式位置，再加上修饰键。这已经是一个录制器的核心。
- `conflicts(list, mac)`：列出在重叠作用域里绑了同一个键的命令对（`global` / `editor` 与任何作用域都重叠，面板列表有交集即重叠）。现在只在测试里用来保证默认键位无冲突。
- `attachKeymap(doc, …)`：`keydown` 时按**列表顺序**取第一个可见、键匹配、作用域匹配的命令；跳过 `defaultPrevented`、`isComposing`（输入法）和 `repeat`。所以重叠的冲突不会报错，只会让后面的命令**静默失效**。
- 键名显示走 `m().keys.*`，`aria-keyshortcuts` 由 `ariaChord` 生成，菜单、按钮、命令面板都从命令上取键。

### 3.2 三家的做法（一手来源）

| | 存储与覆盖 | 录制 | 冲突 |
| --- | --- | --- | --- |
| VS Code | `keybindings.json` 是规则数组 `{ key, command, when?, args? }`；规则**从下往上**匹配，第一条 key 和 `when` 都满足的规则生效，用户规则追加在默认规则之后，所以能覆盖默认规则；`"-command"` 是移除规则；和弦写成 `ctrl+k ctrl+c`；也支持按扫描码写（`[Slash]`），这样不随布局变化 | 快捷键编辑器里按 Enter 打开 "Press desired key combination and then press ENTER."；搜索框有 "Record Keys" 开关，可以按键位反查 | 录制时提示 "{0} existing commands have this keybinding"，点击后列出它们；右键菜单 "Show Same Keybindings"。只计数，不看 `when`，也不阻止绑定 |
| Godot 4 | 编辑器设置的 Shortcuts 页，跨项目共享，不进项目文件；每个快捷键可以有多个事件，第一个标为 "Primary" | 事件配置对话框里监听输入，可选按 keycode（拉丁等价）、physical keycode（美式 QWERTY 位置）或 key label 匹配；有 "Command / Control (auto)" 开关 | 只拒绝**同一动作内**的重复（"Error: This action already contains this input event."）；官方文档说同一组合可以分给多个功能，"The correct action will be performed depending on the context" |
| Blender | 偏好设置的 Keymap；可导出，导出时可以只导出改动（"keymap delta"）；每个 keymap 有 Restore | 点击事件字段后按键 | **没有冲突检测**；过滤器可以按 Name 或 Key-Binding 查找。手册承认自定义越多，升级时越容易冲突 |

### 3.3 推荐

- **覆盖层按命令整条替换**：`{ [CommandId]: string[] }`，空数组表示解绑；没写的命令用默认值。它和现有的 `keys` 数组同构，比 VS Code 的规则表加移除规则简单得多，也和 Godot、Blender 按动作编辑的心智一致。`chordsOf` 读"覆盖 ?? 平台默认"。命令 id 是 ADR-0035 约定的稳定 id，命令删除或改名后，覆盖里的旧 id 直接忽略。
- **录制**：在录制控件上用 `keydown` 调 `chordOf`，再 `preventDefault()`。`attachKeymap` 本来就跳过 `defaultPrevented`，所以录制期间不会误触命令，`global` 命令也不会。单独按修饰键不记录，`chordOf` 返回 `undefined`。Escape 取消，Enter 确认，或者按下即确认、另给一个"清除"按钮，这一点由交互票决定。第一版不做和弦（多步按键）：现有模型没有，三家里只有 VS Code 有。
- **冲突**：录制时就用 `conflicts()` 的同一套重叠规则，对"覆盖后的列表"查重，列出冲突命令的标题和作用域，给出"仍然绑定"（后者会被遮住，要说明）和"绑定并移除对方的这个键"两个选项。作用域不重叠的不算冲突，这和 Godot 的看法一致。还应该保留一个反查：按键位过滤命令列表，Blender 和 VS Code 都有这个功能。
- **弹窗**：`attachKeymap` 本来就以 `doc` 为参数，每个弹窗挂一次即可（见 1.3）。
- **存哪里**：键位、主题、语言都是"用户级偏好"，不属于 Project。ADR-0036 把 Layout 放在 Project 里，理由是主进程不读写文件。偏好要不要因此改走 Electron `userData`，还是放在用户目录下的固定文件，是另一项决定，这里不展开。

## 4. zh-CN 界面

### 4.1 加第二门语言要做的（ADR-0035 的路径）

- 新建 `i18n/zh-CN.ts`（或像 en-US 那样拆成分节目录）：`export const zhCN: Messages = {…}`，`tsc` 保证缺键、多键、参数签名都对；在 `catalogs` 里加 `"zh-CN": async () => (await import("./zh-CN/index.ts")).zhCN`。目录里的 `formatters` 绑定 `zh-CN`。实测 `Intl.PluralRules("zh-CN")` 只有 `other`；`Intl.ListFormat` 输出 "a、b和c"；单位输出 "3.5毫秒"。所以复数消息在中文里只需写 `other`。en-US 目录分节文件共约 300 行，翻译量不大。
- **`matchLocale` 要改**：现在先精确匹配，再按语言子标签匹配，`zh-TW` / `zh-HK` / `zh-Hant` 都会落到 `zh-CN`。实测 `new Intl.Locale(tag).maximize()`：`zh` → `zh-Hans-CN`，`zh-SG` → `zh-Hans-SG`，`zh-TW` → `zh-Hant-TW`，`zh-HK` / `zh-MO` → `zh-Hant-*`。语言相同时应再比较 script，Hant 用户继续看下一个偏好标签，最后回落 en-US。
- Electron 页面已经按 `?locale=`、`navigator.languages`、`en-US` 的顺序解析。用户手动选语言需要一个偏好（见 3.3 的存储问题），`setLocale` 已经支持运行中切换，不必重载页面。
- 弹窗的 `<html lang>` 也要同步，因为它决定 CJK 回退字体的选择和 `:lang()`。dockview 把主窗口的 `document.title` 复制给弹窗。
- 输入法：`attachKeymap` 已经跳过 `isComposing`；单字母快捷键只在非文本控件上生效，那里输入法通常不会激活。

### 4.2 CJK 字体

- 现状：`font.ui = "Inter Variable", system-ui, "PingFang SC", "Microsoft YaHei UI", "Noto Sans CJK SC", sans-serif`，Inter 随包（`@fontsource-variable/inter`，woff2 约 1.9 MB）。Inter 不含汉字，汉字按这个列表逐个回退。
- 各平台系统字体：
  - Windows 11 官方字体表把 Microsoft YaHei / YaHei UI 列在**随系统发布**的核心字体里。DengXian、SimHei 等才在 "Chinese (Simplified) Supplemental Fonts" 按需功能包里。
  - macOS 是 PingFang SC。
  - Linux 取决于发行版。本机装了 Noto Sans CJK 和 AR PL 系列；精简发行版或容器里可能一个 CJK 字体都没有，结果是豆腐块。
- 随包选项：`@fontsource-variable/noto-sans-sc` 5.3.1，OFL-1.1（可以随软件再分发，不能单独售卖字体）。实测 npm 包有 101 个 woff2 切片，共 4.50 MB（包总计 4.87 MB），每个切片都带 `unicode-range`，浏览器只下载用到的切片。非可变版 `@fontsource/noto-sans-sc` 有 74.6 MB、1905 个文件，不必考虑。
- 推荐：顺序写成 `"Inter Variable", "PingFang SC", "Microsoft YaHei UI", "Noto Sans CJK SC", "Noto Sans SC Variable", system-ui, sans-serif`，也就是系统 CJK 字体优先，随包的 Noto Sans SC 兜底，`system-ui` 放到 CJK 之后，免得 Linux 的 system-ui 选中一个无 CJK 字形的字体，再交给 fontconfig 去随机回退。随包的 4.5 MB 相对 Electron 本体可以忽略，而且按需加载，没有中文的界面一个切片都不下载。12px（`font.sm`）的汉字偏小，接入 zh-CN 后应该目测一遍，必要时只在 `:lang(zh)` 下加大一档。

### 4.3 伪本地化的扩展

- 现状：`en-XA` 把字母换成带重音的字母，加约 40% 的 `~` 填充和方括号；`untranslated(root)` 找出没加方括号的文本；组件测试和一个 Electron 冒烟 E2E 用它。
- 中文界面带来的新风险不是文本变长（中文通常更短），而是**字形回退、行高、基线和截断**。最小的扩展是把 `padding` 里的 `~` 换成 CJK 字符（如 `一二三…`），`[Ŝàṽé 一二三]` 仍然有方括号，`untranslated` 不用改。这样现有的 en-XA 用例就会顺带覆盖 CJK 回退和行高。可以再加一个断言：在 en-XA 下，带 CJK 的文本元素的 `scrollHeight` 不超过 `clientHeight`，以免在固定行高的地方被裁掉。
- 不建议另开 `zh-XA` 一类的私有标签：多一个 locale 就多一组 E2E，而上面的改法已经覆盖了这类风险。

## 来源

- dockview-core 8.9.1 npm 包 `dist/package/main.esm.mjs`：`PopoutWindow`、`getPopoutUrlError`、`addStyles`、`_doAddPopoutGroup`、`handleBlockedPopout`、`deserializePopoutWindows`、`onDidWindowMoveEnd`、`getDockviewTheme`；类型声明 `dist/cjs/popoutWindow.d.ts`、`dist/cjs/dockview/popoutWindowService.d.ts`。
- @solidjs/web 2.0.3 `dist/web.js`：`render`、`registerDelegatedRoot` / `registerDelegatedContainer`、`eventHandler`、`findOwner`、`Portal`、`DelegatedEvents`。
- Electron 文档（context7 `/electron/electron`）：[window-open.md](https://github.com/electron/electron/blob/main/docs/api/window-open.md)、[web-contents.md `did-create-window`](https://github.com/electron/electron/blob/main/docs/api/web-contents.md)、[native-theme.md](https://github.com/electron/electron/blob/main/docs/api/native-theme.md)、[breaking-changes.md（Electron 14 起 window.open 不再继承构造选项）](https://github.com/electron/electron/blob/main/docs/breaking-changes.md)。
- VS Code：[Keyboard shortcuts 文档](https://code.visualstudio.com/docs/configure/keybindings)；源码 [`keybindingWidgets.ts`](https://github.com/microsoft/vscode/blob/main/src/vs/workbench/contrib/preferences/browser/keybindingWidgets.ts)（"Press desired key combination…"、"{0} existing commands have this keybinding"）、[`keybindingsEditor.ts`](https://github.com/microsoft/vscode/blob/main/src/vs/workbench/contrib/preferences/browser/keybindingsEditor.ts)（"Record Keys"、"Show Same Keybindings"）。
- Godot：源码 [`editor/settings/input_event_configuration_dialog.cpp`](https://github.com/godotengine/godot/blob/master/editor/settings/input_event_configuration_dialog.cpp)、[`editor_settings_dialog.cpp`](https://github.com/godotengine/godot/blob/master/editor/settings/editor_settings_dialog.cpp)（master，最后提交 2026-08-13）；[Default editor shortcuts](https://docs.godotengine.org/en/stable/tutorials/editor/default_key_mapping.html)；[Customizing the interface](https://docs.godotengine.org/en/stable/tutorials/editor/customizing_editor.html)（"shared across all projects and are not saved in the project files"）。
- Blender 手册源码：[`editors/preferences/keymap.rst`](https://projects.blender.org/blender/blender-manual/src/branch/main/manual/editors/preferences/keymap.rst)、[`advanced/keymap_editing.rst`](https://projects.blender.org/blender/blender-manual/src/branch/main/manual/advanced/keymap_editing.rst)。
- [Windows 11 font list](https://learn.microsoft.com/en-us/typography/fonts/windows_11_font_list)。
- npm registry：`@fontsource-variable/noto-sans-sc@5.3.1`、`@fontsource/noto-sans-sc@5.3.1`、`@fontsource-variable/inter@5.3.0`（`npm view` 与 `npm pack` 实测）。
- 仓库：ADR-0034/0035/0036；`packages/editor/src/{theme/tokens.ts,theme/tokens.test.ts,theme/theme.css,keymap.ts,editor-commands.ts,i18n/*,dock.tsx,dock.css,layout.ts,editor.tsx,asset-panel.tsx,viewport.ts}`；`packages/editor-electron/src/{electron-main.ts,server.ts,electron-test-args.ts,page/main.ts}`；research/dock-library 分支的 `docs/research/dock-library.md`（视口 canvas 跨窗口实测）。
