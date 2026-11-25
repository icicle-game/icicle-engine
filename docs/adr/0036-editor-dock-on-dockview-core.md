# Editor 的 Dock 用 dockview-core 加自写的 Solid 适配；Layout 存在 Project 的 `.icicle/editor/layout.json`；canvas 不归 Solid 管

> 持久化（`layout.json`、去掉 `popoutGroups`）与“一个窗口”已被 ADR-0048 取代：Layout 文件是 `.icicle/editor/layout.toml`，`LAYOUT_VERSION = 2`，保留 `popoutGroups`，面板组可以弹出为 OS 窗口。其余部分仍然有效。

Editor 中间整块是 Dock：Panel 在标签组里拆分、并入标签、浮动、最大化、关闭再打开，Layout 按 Project 存在本机。顶栏（`data-region="toolbar"`）、提问栏（`prompts`）和状态栏（`status`）是 Dock 外的固定外框。

- **内核**：`dockview-core`（零依赖的 vanilla 包，MIT），catalog 里精确钉 `8.9.1`。不用 `dockview` / `dockview-react`，也不用任何现成的 Solid 包装（都只支持 Solid 1 和旧版 dockview）。不启用 `keyboardNavigation`、`layoutHistory`、tab groups、pinned tabs、edge groups、popout；键盘操作走 Editor 自己的命令。
- **样式**：8.9.1 的 npm 包没有 `.css` 文件，只有 UMD 包把样式表当字符串自己注入。`editorPage()` 提供 Vite 虚拟模块 `virtual:dockview.css`，从 UMD 包里抽出这段字符串；抽不到就报错，升级时能发现。dockview 的 `--dv-*` 变量全部映射到设计 token（`dock.css`），不用它自带的主题类。这是 ADR-0034 里 Editor 包“打包器例外”的第三件事，仍然只限 Editor 包。
- **Solid 适配**（`dock.tsx`）：每个 Panel 的 view 在面板打开时以 `runWithOwner(Editor 的 owner, () => createRoot(…insert…))` 挂一次，只在面板被移除（关闭、`clear`、`fromJSON` 替换）时释放；移动、切标签、浮动、最大化只是移动它的元素。标签、组头按钮也这样交给 Solid 渲染，标题随 locale 更新。右键菜单只用自己的项（Close / Maximize·Restore / Float·Dock），dockview 内置项的文案只有英文。`messages` 传入完整的 `dock.a11y*` 消息。Solid 的事件委托挂在 `render` 的根容器上，所以 Dock 必须在 Editor 的根容器里。
- **Panel 注册表**（`layout.ts`）：`PanelDef`（id、标题选择器、view、`closable`、`renderer`、最小尺寸、`home`、`defaultOpen`）；Panel 单实例，panel id = component 名 = `data-panel`。默认 Layout 和“重新打开到默认位置”是同一套 `home`：按 `near` 找第一个已打开的参照面板，在它旁边分割或并入它的组，都不在时以视口为参照，`near` 为空时在 Dock 边缘。默认 Layout 先 `layout(w, h)`，再由外向内 `setSize`（Inspector 320、tree 240、底部组 `clamp(160, 28% × Dock 高, 220)`）。
- **视口**：canvas 的宿主 `.frames`（含 4 个格子，见 ADR-0039）由 `startEditor` 命令式创建，视口面板的 view 只是把它放进来；重置或加载 Layout 重建视口面板时 canvas 随宿主移过去，不会重建。视口面板 `renderer: "always"`、不可关闭，可以移动、浮动、最大化。被遮住或别的组最大化时 App 照常 Step，但 Editor 用 `render.set_enabled {window}` 禁用它的所有 Window（修订：原为「照常渲染」，见 ADR-0039），所以 `render.view_info` 这时仍列出这些 Window（`enabled: false`），但不列它们的 View；面板是否可见取它是否为本组的活动标签、且本组可见（`group.api.isVisible`；面板自己的 `api.isVisible` 在别的组最大化时不变）。`viewport.ts` 的 `ResizeObserver` 和 DPR 取自 canvas 所在的窗口。启动顺序：`render`，`flush`，建 Dock（读 Layout），再打开 App，第一块 canvas 的尺寸就是视口的。Game 视图 Panel 同样 `renderer: "always"`，canvas 宿主由 `startEditor` 命令式创建；它可以关闭，被遮住或关闭时 Editor 禁用 Play App 的 `main`。默认和视口叠在同一组，运行时激活 Game 视图，停止时若两者同组则切回视口。
- **持久化**（已被 ADR-0048 取代）：Project 的 `.icicle/editor/layout.json`，`{ version, panels, dock, viewport? }`：`version` 是自己的格式版本 `LAYOUT_VERSION = 1`；`panels` 是保存时 Editor 有的全部 Panel id，用来区分“用户关掉的”和“新出现的”；`dock` 是 `api.toJSON()` 原样，去掉 `popoutGroups`；`viewport` 是视口的分屏和焦点格 `{ split: 1|2|4, focused: 0..3 }`，缺失或不合法时取 `{ split: 1, focused: 0 }`，不影响 Dock 的回退，也不改版本号。读写由页面启动代码注入 `LayoutStore`（`fetch` 读，`writeProjectFile` 写），不经 Inspection Protocol：Layout 是 Editor 自己的界面偏好，不是对 App 的操作。Layout 变化后 500 ms 不再变就写一次；写入失败只报一次。版本不符、未知 Panel、`contentComponent` 不符、缺视口或 `fromJSON` 抛错时退回默认 Layout 并提示一次；没有文件不提示。加载后退出最大化，并把文件 `panels` 里没有的 `defaultOpen` Panel 加到 `home`。删除或改名 Panel、或 dockview 改了序列化格式时 `LAYOUT_VERSION + 1`，不写迁移器。
- **一个窗口**（已被 ADR-0048 取代）：本版不支持把组弹出为 OS 窗口，ADR-0026 的“一个窗口”不变。

## Considered Options

- **内核自研**：约 3000 行加长期维护拖拽边界情况，收益只有零依赖和视觉自由。保留为退路：dockview 的 MIT 部分缩水，或主题碰到结构性限制时再做。
- **Golden Layout 2**（弹窗时整页重载、3 年未发版）、**FlexLayout / rc-dock**（要带 React 运行时）、**Lumino**（没有浮动和最大化）：拒绝。
- **现在就支持弹出窗口**（已被 ADR-0048 取代）：拒绝。面板 DOM 进了弹窗文档后，Solid 委托在原文档上的事件收不到；快捷键要每个窗口挂；被遮挡时 rAF 节流没测；还要持久化 OS 窗口位置、处理子窗口的菜单和生命周期、搭多窗口 E2E。要做时：`electron-main.ts` 只放行同源的空白 `popout.html`，`editorPage()` 提供它，视口随 `onDidLocationChange` 重建 `ResizeObserver`，对弹窗文档补事件委托和快捷键，Layout 格式升版本。
- **Layout 存 localStorage**：拒绝，dev server 每次换端口，origin 跟着变。**存 Electron `userData`**：拒绝，主进程不读写文件，普通浏览器里也没有这条通道。**进版本库**：拒绝，Layout 是个人偏好。
- **自定义的树格式**：拒绝。Layout 丢了代价很低，维护一套转换不值得。
- **视口可关闭，或 canvas 由 Solid 渲染**：拒绝。canvas 交给 App Worker 后唯一不能做的就是重建。

## Consequences

- ADR-0026 中 `editor` 包的第三方依赖加上 `dockview-core`。
- 按比例分配窗口缩放：窗口变小时 tree 和 Inspector 也会变窄，而不是只让视口让出空间（dockview 没有对组公开 `LayoutPriority`）。
- 关闭前最后 500 ms 内的 Layout 变化可能丢失；两个 Editor 开同一个 Project 时后写者胜。
- 隐藏的视口不再渲染：不可见的格子和面板禁用各自的 Window（ADR-0039）。
- dockview 的 MIT 部分若缩水，就锁版本或自研。
