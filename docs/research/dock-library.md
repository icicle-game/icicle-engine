# SolidJS 下的 Dock 库选型

调研日期：2026-11-23。版本、发版日期、下载量取自 npm registry 与 GitHub API 当天的数据；库的行为取自各库当天 `HEAD` 的源码与随源码发布的文档；视口相关结论另有实测（见“视口实验”）。

## 结论

**用 `dockview`（vanilla 包，MIT，8.9.x）做 Dock 内核，自己写一层约一两百行的 Solid 适配；不用任何现成的 Solid 包装，也不自研内核。**

- 它是候选里唯一同时满足以下几点的：框架无关的 vanilla 核心、免费版就有浮动面板 / 弹出窗口 / 最大化 / 序列化、完整的编程式 API、CSS 变量主题、2026 年仍在密集发版。
- 视口约束已实测通过：一个已 `transferControlToOffscreen` 给 Worker、由 Worker 用 WebGPU 渲染的 `<canvas>`，放在 dockview 面板里经历切标签、移到别的组、拆分、浮动、最大化、弹出到独立窗口再收回，**画面始终在刷新，面板内容从未被销毁重建**。Electron 45 里弹出窗口同样可行。
- 视口面板用 `renderer: 'always'`（切标签时 DOM 不离开文档、尺寸不变），其他面板用默认的 `'onlyWhenVisible'`。
- 需要知道的代价：键盘停靠和可重绑的整套快捷键在 2026 年变成了付费的 `dockview-enterprise`；免费版有 ARIA、标签条的 roving tabindex 和编程式焦点 API，我们用自己的命令系统把快捷键接到这些 API 上即可。体积约 80 KB gzip，对 Electron Editor 无关紧要。维护者事实上只有一人（公司化运作）。

## 视口约束：canvas 被移动时会发生什么

### 浏览器层面的事实（实测）

在无头 Chromium（Playwright 1.65，`--enable-unsafe-webgpu`，SwiftShader）与 Electron 45.4.1 中，页面带 COOP/COEP（`crossOriginIsolated === true`，与 Editor 相同）。canvas 交给 Worker 后，Worker 每个 `requestAnimationFrame` 用不同颜色清屏（2D 与 WebGPU 两种上下文各测一遍），主线程截屏取像素、并向 Worker 询问帧数。

| 操作 | 结果 |
| --- | --- |
| `appendChild` 到同文档的另一个父节点 | 画面继续刷新，颜色在变 |
| `remove()` 离开文档 500 ms 再插回 | 离开期间 Worker 照常出帧（约 60 帧/秒）；插回后立即显示最新帧 |
| `display: none` 再恢复 | 同上 |
| 对同一个 canvas 再次 `transferControlToOffscreen()` | 抛 `InvalidStateError: Cannot transfer control from a canvas for more than one time.` |
| `window.open('', …)` 打开同源弹窗，把 canvas `append` 进弹窗的文档（隐式 `adoptNode`） | `ownerDocument` 变成弹窗文档，**弹窗里画面继续刷新**；移回主窗口后也继续刷新 |
| canvas 留在弹窗里时关闭弹窗，再把它移回主窗口 | 画面继续刷新（Chromium） |
| 主窗口创建的 `ResizeObserver` 观察已移进弹窗的 canvas | 只收到一次 `0×0`，之后弹窗里尺寸怎么变都不再回调 |
| 用弹窗自己的 `ResizeObserver`（`pop.ResizeObserver`）观察 | 正常回调实际尺寸 |
| Electron：`setWindowOpenHandler` 返回 `allow` 后 `window.open` | 子 `BrowserWindow` 与主窗口是**同一个渲染进程**（OS pid 相同），opener 可直接操作其 DOM；canvas 移进去后 WebGPU 画面正常刷新、移回也正常 |

结论：OffscreenCanvas 的占位 canvas 与它的 Worker 之间的连接绑在元素本身，不绑在它在哪个父节点、哪个文档里。**移动、摘下再挂回、跨同源窗口移动都不会断**；唯一不可行的是“重新 transfer”，所以任何会*重建* canvas 元素的方案（重新渲染组件生成新 canvas、在新窗口重新加载页面）都不行。

注意：实验跑在无头模式下。有窗口的真实环境里，被遮挡 / 最小化的窗口会节流 `requestAnimationFrame`，这一点没有测。另外 Playwright 默认的 `chromium-headless-shell` 对“导航到 URL 的弹窗”截屏会卡住，弹出窗口那一步需用 `channel: 'chromium'`（新无头模式）才能截屏；这是测试工具的限制，不影响产品。

### dockview 对面板内容做了什么（源码 + 实测）

- 面板内容由我们提供的 `createComponent({ id, name })` 返回 `{ element, init, dispose }`；**组件实例只在面板被移除时 `dispose`**，切标签、换组、浮动、弹出都只是移动 `element`。文档原话：“The panel instance is only ever destroyed when it is removed from Dockview … The renderer only affects what happens to the DOM element.”（[rendering.mdx](https://github.com/dockview/dockview/blob/v8.9.1/packages/docs/docs/core/panels/rendering.mdx)）
- `renderer: 'onlyWhenVisible'`（默认）：非活动标签的元素被 `remove()` 出文档，`ResizeObserver` 会看到 0×0；`'always'`：元素一直挂在一个绝对定位的 overlay 容器里，只按位置与可见性摆放（[content.ts `renderPanel`](https://github.com/dockview/dockview/blob/v8.9.1/packages/dockview-core/src/dockview/components/panel/content.ts)、[overlayRenderContainer.ts](https://github.com/dockview/dockview/blob/v8.9.1/packages/dockview-core/src/overlay/overlayRenderContainer.ts)）。网格与浮动组共用主窗口的 overlay 容器，弹出窗口有自己的 overlay 容器（[dockviewComponent.ts `setGroupLocationForRoot`](https://github.com/dockview/dockview/blob/v8.9.1/packages/dockview-core/src/dockview/dockviewComponent.ts)）。
- 弹出窗口：`window.open(popoutUrl)` 打开一个**同源**空白页（默认 `/popout.html`，可配置；`javascript:`、`data:`、`blob:`、`file:` 和跨源 URL 会被拒），把主页面的样式表复制过去，再把组的 DOM 移进新窗口；用户关窗时组会被放回原位置；主页面 `beforeunload` 时关闭所有弹窗（[popoutWindow.ts](https://github.com/dockview/dockview/blob/v8.9.1/packages/dockview-core/src/popoutWindow.ts)、[popoutGroups.mdx](https://github.com/dockview/dockview/blob/v8.9.1/packages/docs/docs/core/groups/popoutGroups.mdx)）。这正是上面实测证明可行的那条路。

实测（dockview-core 8.9.1 的 UMD 包，Worker 里 WebGPU 渲染）：

| 步骤 | `'always'` | `'onlyWhenVisible'` |
| --- | --- | --- |
| 同组另一个标签激活 | canvas 仍在文档中、尺寸不变，被遮住 | canvas 离开文档，尺寸 0×0 |
| 切回视口标签 | 刷新 | 刷新 |
| `moveTo` 到另一组（中心 / 拆分到下方） | 刷新，尺寸跟随 | 刷新，尺寸跟随 |
| `addFloatingGroup` 浮动 | 刷新 | 刷新 |
| 停靠回网格、`group.api.maximize()` | 刷新 | 刷新 |
| `addPopoutGroup` 弹出到独立窗口 | **弹窗里刷新**，`ownerDocument` 为弹窗 | 同左 |
| 从弹窗 `moveTo` 回主网格 | 刷新 | 刷新 |
| 全程 `createComponent` / `dispose` 调用 | 每个面板各创建一次，零次 dispose | 同左 |

Worker 全程每 300 ms 出 18～19 帧，没有中断。

### 落到 Editor 上需要改的地方

1. **视口面板用 `renderer: 'always'`**：切标签时 canvas 不离开文档、不触发 0×0 → 原尺寸的来回 `render.set_window_size`。（`'onlyWhenVisible'` 也能用，`packages/editor/src/viewport.ts` 已经忽略 `< 1` 的尺寸，只是多一次无谓的尺寸抖动。）
2. **canvas 不能由 Solid 渲染**：`HostOptions.canvas(appId)` 现在用 `createElement` 造 canvas、`append` 进 `.frames`，App 重建时换成新 canvas——这些都必须继续在 JSX 之外做（如今 Preact 也是“leaves alone”）。Dock 面板里只放一个稳定的 `.frames` 容器，canvas 在容器里增删。
3. **跨窗口时要按 canvas 所在的窗口取 API**：`ResizeObserver` 要用 `canvas.ownerDocument.defaultView.ResizeObserver` 新建（实测主窗口的观察者在弹窗里失效），每次 canvas 换窗口时重建；`devicePixelRatio` 也要取 `canvas.ownerDocument.defaultView.devicePixelRatio`（弹窗可能在另一块缩放比不同的屏幕上）。键盘快捷键若挂在主窗口的 `window` 上，弹窗里不会收到，命令系统要给每个窗口挂监听（这条是推论，未测）。
4. **Electron**：`electron-main.ts` 目前 `setWindowOpenHandler(() => ({ action: "deny" }))`。要支持弹出，需对同源的弹窗 URL 返回 `allow`（其余仍 `deny`），dev server 要提供这个空白页（带同样的 COOP/COEP 头），并在 `did-create-window` 里处理子窗口的菜单 / 标题等。子窗口与主窗口同进程，渲染进程崩溃时一起没；Worker 与 App 都仍属于主窗口，弹窗只是借地方显示。
5. 弹出窗口可以放到实现切片的后期：内核选 dockview 不需要先做弹出，但已证明以后能做。

## 候选对比

| | dockview（`dockview`/`dockview-core`） | Golden Layout 2 | FlexLayout（`flexlayout-react`） | Lumino（`@lumino/widgets`） | rc-dock | Solid 原生包装 | 自研内核 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| 最新版 / 日期 | 8.9.1 / 2026-11-17 | 2.6.0 / 2022-09-26 | 0.11.2 / 2026-11-16 | 2.10.0 / 2026-10-08 | 4.1.0 / 2026-09-30（5.0 alpha 进行中） | 见下 | — |
| 许可证 | MIT（`dockview-enterprise` 另为商业许可） | MIT | MIT | BSD-3-Clause | Apache-2.0 | MIT | — |
| Solid 中怎么用 | vanilla 核心，`createComponent` 返回元素，我们往里 `render` Solid | vanilla，组件工厂或 virtual 模式 | **必须带 React**，Solid 只能挂在 React 组件内部 | vanilla，Widget 体系（自带消息/生命周期，概念较重） | **必须带 React** | 包装 dockview，但都过时 | 原生 |
| 标签 / 分割 / 拖拽停靠 + 落点提示 | ✓ | ✓ | ✓ | ✓ | ✓ | | 要写 |
| 浮动面板 | ✓ | ✗ | ✓（`FloatWindow`） | ✗ | ✓ | | 要写 |
| 弹出为独立窗口 | ✓，移动 DOM（canvas 可用，已实测） | ✓，但**在新窗口重新加载整个页面**、按 localStorage 里的配置重建 | ✓，移动“moveable element” | ✗ | ✓（`rc-new-window`；仅 `cached` 标签移动 DOM，否则重挂载） | | 要写 |
| 最大化 | ✓ | ✓ | ✓ | ✗（只有 single-document 模式） | ✓ | | 要写 |
| 序列化 | `toJSON`/`fromJSON` | ✓ | JSON 模型 | `saveLayout`/`restoreLayout`（含 Widget 引用，需自行映射） | ✓ | | 要写 |
| 编程式 API | 很完整（面板/组 API、事件、布局事务） | 中 | 中（Model actions） | 中 | 中 | | 自定 |
| 主题 | CSS 变量 + 主题类，可自定义标签/头部组件 | CSS/LESS | CSS 变量/类 | CSS | CSS | | 完全自由 |
| 键盘 / a11y | 免费：ARIA tabs、roving tabindex、live region 播报、焦点导航 API；**快捷键表与键盘停靠为付费** | 基本没有（源码无 aria/role） | 有 ARIA 与标签键盘处理 | TabBar 有 ARIA；无键盘停靠 | 很少（源码 5 处 aria/role） | | 自写 |
| 体积（min / gzip，仅库本身） | 344 / 80 KB | 122 / 28 KB | 191 / 47 KB + React 215 / 66 KB | 184 / 45 KB | 220 / 65 KB + React | 小 | 视范围 |
| 近一月 npm 下载 | `dockview-core` 4.10M | 0.20M | 0.79M | 1.01M | 0.11M | 39～235 | — |
| 维护 | 2026 年密集发版（v5→v8 在 2026 年内），作者 mathuo 一人主导 | 3 年无发版 | 活跃 | 活跃（JupyterLab 在用） | 活跃 | 停滞 | 自己 |

来源：npm registry（`registry.npmjs.org/<包名>`、`api.npmjs.org/downloads/point/last-month/<包名>`）；体积是用 rolldown 把各库主入口打成压缩 ESM、gzip -9 后的字节数，React 按 `react` + `react-dom/client` 19 另计；功能与 a11y 取自各库源码。

### 各候选要点

**dockview。** 免费版与付费版的划分见其 [licence.mdx](https://github.com/dockview/dockview/blob/v8.9.1/packages/docs/docs/overview/licence.mdx)：浮动组、弹出窗口、最大化、保存/恢复布局、锁定、边缘组、CSS 变量主题、ARIA、播报、焦点指示、编程式焦点导航（`activateNext`/`activatePrevious`/`adjacentGroupInDirection`，见 [focus-navigation.mdx](https://github.com/dockview/dockview/blob/v8.9.1/packages/docs/docs/advanced/focus-navigation.mdx)）都在 MIT 部分；付费的是“Spatial keyboard navigation”“Keyboard docking”“Layout history”、多行/固定标签、自动隐藏边缘组等（[keyboard.mdx](https://github.com/dockview/dockview/blob/v8.9.1/packages/docs/docs/advanced/keyboard.mdx) 标注 `enterprise: true`）。仓库根 [LICENCE.md](https://github.com/dockview/dockview/blob/v8.9.1/LICENCE.md) 写明 `dockview-core`/`dockview` 为 MIT，`dockview-enterprise` 为专有许可。官方框架绑定只有 React、Vue、Angular（[README](https://github.com/dockview/dockview/blob/v8.9.1/README.md)），没有 Solid。内置模块（浮动、弹出、水印、边缘组等）在构造时全部注册、不可摇树（[allModules.ts](https://github.com/dockview/dockview/blob/v8.9.1/packages/dockview-core/src/dockview/allModules.ts)），所以 80 KB gzip 是下限。风险：开源核心 + 商业版的模式在 2026 年才开始，以后哪些功能留在 MIT 由作者决定；但已发布的 MIT 版本不受影响，最坏情况是锁版本或换内核。

**Golden Layout 2。** 有 virtual 组件模式（应用自己持有组件 DOM、按布局给的矩形绝对定位，从不重挂载），对 canvas 很友好；但弹出窗口是用当前页面 URL 加 `gl-window=<localStorage key>` 打开新窗口、在新窗口里**重新启动整个应用**（[browser-popout.ts `createUrl`](https://github.com/golden-layout/golden-layout/blob/v2.6.0/src/ts/controls/browser-popout.ts)），对 Editor 来说等于开第二个 Editor 实例，视口 canvas 不可能过去。没有浮动面板、没有可访问性，最后一次发版在 2022 年。排除。

**FlexLayout。** 设计上与 dockview 很像：标签内容渲染进一个可移动的元素，换 tabset 或弹出时移动该元素，关掉的弹窗里的元素会被 `adoptNode` 回来（[Tab.tsx](https://github.com/caplin/FlexLayout/blob/v0.11.2/src/view/Tab.tsx)、[PopoutWindow.tsx](https://github.com/caplin/FlexLayout/blob/v0.11.2/src/view/PopoutWindow.tsx)），canvas 也能活下来。但它是 React 组件，peer 依赖 `react`/`react-dom`；在 Solid 应用里用它意味着同时跑两个 UI 运行时、Dock 的外框（标签、头部按钮）只能用 React 写。排除。

**Lumino。** JupyterLab 的底座，`DockPanel` 成熟、可访问性有基础（TabBar 有 `role="tablist"`/`tab`），隐藏方式可选 `display:none` / `scale(0)` / `content-visibility`（[widget.ts `HiddenMode`](https://github.com/jupyterlab/lumino/blob/main/packages/widgets/src/widget.ts)）。但没有浮动面板、没有弹出窗口、没有最大化；`saveLayout` 返回的是 Widget 对象引用而不是纯 JSON；Widget/Message 生命周期是一整套自己的组件模型，和 Solid 叠在一起偏重。排除。

**rc-dock。** React，依赖 lodash 与几个 `@rc-component/*`；默认情况下标签换到别的面板会重挂载内容，只有 `cached: true` 的标签把 DOM 放在布局级缓存里搬来搬去（[DockTabPane.tsx](https://github.com/ticlo/rc-dock/blob/master/src/DockTabPane.tsx)）；可访问性几乎没有。排除。

**Solid 原生包装。** npm 上能找到的都是 dockview 的包装，且都不可用：`solid-dockview` 1.0.1（2023-12，peer `dockview-core ^1.8.5`、`solid-js ^1.8.7`）、`dockview-solid` 4.2.7（2025-05，2 星）、`@arminmajerie/dockview-solid` 5.0.6（2026-08，基于 dockview 5 的移植分叉，peer `solid-js ^1.8.0`，近一月 235 次下载）。它们锁在 dockview 旧大版本和 Solid 1.x，而 `solid-js` 2.0.0 已于 2026-11-17 发布（`latest` 为 2.0.3）。没有找到独立实现的 Solid Dock 库。自己写适配层比追这些分叉便宜。

**自研最小 Dock 内核（基线估算）。** 按 Editor 的需要（约十个面板）拆分，估算是 agent 按 TDD 实现、含测试的量级：

| 部分 | 估算 |
| --- | --- |
| 布局树模型（split / tabset / panel）、增删移、序列化 / 反序列化、约束 | 500～800 行，2～3 天 |
| 分割条拖拽、尺寸分配、最小尺寸 | 300 行，1～2 天 |
| 标签条（排序拖拽、溢出、关闭）、ARIA tabs + roving tabindex | 400 行，2 天 |
| 拖拽停靠：五区落点检测、落点提示、跨组拖动 | 400～600 行，2～3 天 |
| 浮动窗口（拖动、缩放、层级、停靠回去）、最大化 | 400 行，2 天 |
| 弹出窗口（同源空白页、样式复制、DOM 迁移、关窗归位、跨窗口拖拽） | 400～700 行，3～5 天，边界情况最多 |
| 键盘停靠、焦点在组间循环 | 300 行，2 天 |

合计约 3000 行、3～4 周，之后长期维护拖拽与多窗口的边界情况。好处是视觉与行为完全自由、零依赖、canvas 面板可以从一开始就按“不重挂载、按矩形定位”设计；但 dockview 免费版已经覆盖除键盘停靠外的全部需求，且视口约束已验证，自研的收益不抵成本。保留为退路：如果 dockview 的 MIT 部分将来缩水，或主题定制碰到无法覆盖的结构性限制，再按上表自研。

## Solid 适配层的形状

dockview 只要求每个面板给它一个 `HTMLElement`。适配层要做的事：

- 在 Editor 根组件里用 `getOwner()` 记下 owner，在 `createComponent` 里用 `runWithOwner(owner, () => createRoot(dispose => …))` 把面板组件 `insert`/`render` 进 `element`，这样面板拿得到 Editor 的 context，且 Editor 卸载时一并清理；`dispose()` 里调用 root 的 `dispose`。Solid 2.0 中在有 owner 的作用域里建的 root 默认归属父 owner，DOM 渲染入口改在 `@solidjs/web`（`render`、`Portal`）（Solid 仓库 `documentation/solid-2.0/02-signals-derived-ownership.md` 与 `packages/solid/CHEATSHEET.md`，经 Context7 读取）。
- 面板参数与标题用 `panel.api.updateParameters` / `setTitle` 同步到 Solid signal；`onDidActiveChange`、`onDidVisibilityChange`、`onDidDimensionsChange` 转成 signal 供面板使用。
- 标签与头部按钮可通过 `createTabComponent` / `createRightHeaderActionComponent` 同样交给 Solid 渲染，实现完全自定的视觉；配色走主题类上的 `--dv-*` CSS 变量。
- 布局持久化用 `toJSON()`/`fromJSON()`，存到哪里是另一个问题。

这层估计 100～200 行，不依赖任何第三方 Solid 包装。上面的写法没有实际跑过（实验只用了 vanilla dockview），实现切片时以测试为准。

## 视口实验的复现

实验文件在本分支的 [`docs/research/dock-library-experiment/`](dock-library-experiment/)：

- `page.html` + `worker.js` + `run.mjs`：裸 DOM 移动、摘下、隐藏、二次 transfer、同源弹窗。`node run.mjs 2d` 或 `node run.mjs webgpu`（在仓库内运行，`playwright` 从根目录 `node_modules` 解析）。
- `dv.html` + `dv-run.mjs`：dockview 中的同样场景。先把 `dockview-core@8.9.1` 包里的 `dist/dockview-core.min.js` 复制为同目录下的 `dv.js`；`CH=chromium node dv-run.mjs webgpu always`（或 `onlyWhenVisible`）。
- `electron-main.cjs`：Electron 中的弹窗。`MODE=webgpu <electron> --no-sandbox --use-angle=swiftshader --use-vulkan=swiftshader --enable-unsafe-webgpu --enable-features=Vulkan --ozone-platform=headless --ozone-override-screen-size=1280,800 electron-main.cjs`。不加 `--enable-features=Vulkan` 时 Electron 截到的 WebGPU canvas 是空白的（2D 正常），与 `editor-electron` 合并 `--enable-features` 开 Vulkan 的现状一致。
