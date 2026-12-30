# Editor 的用户级偏好（主题、键位、命名布局）存在用户配置目录的 TOML 文件，由 `editorPage()` 读写；面板组可以弹出为 OS 窗口，持有 canvas 的除外

> **Note:** 弹出窗口已由 [ADR-0061](0061-editor-shell-layout.md) 取消；`theme` 改为 Theme id，偏好热重载，见 [ADR-0060](0060-design-tokens-and-themes.md)。文件位置仍以本文为准。

本 ADR 部分取代 ADR-0036：它的“持久化”“一个窗口”两条，以及 Considered Options 里“现在就支持弹出窗口”一条，以本文为准。

主题、键位、命名布局跟人走，不跟 Project 走，存在 OS 用户配置目录的 `icicle/editor/` 下：`settings.toml`（`theme = "system" | "dark" | "light"`，默认 dark；以及语言等其他设置；视口默认值在 `[viewport]` 表，见 ADR-0060）、`keymap.toml`（`[bindings]` 里按 Editor Command id 整条替换默认组合键，空数组即解绑）、`layouts.toml`（`[[layouts]]`，每项是一个带 `name` 的 Layout 文件内容）。目录是 `ICICLE_CONFIG_DIR`，否则 Linux 取 `${XDG_CONFIG_HOME:-~/.config}/icicle`，Windows 取 `%APPDATA%\icicle`，macOS 取 `~/Library/Application Support/icicle`。当前 Layout 仍按 Project 存在本机，文件改为 `.icicle/editor/layout.toml`，`LAYOUT_VERSION = 2`，保留 `popoutGroups`。

- **读写**：Editor 的 dev server 插件 `editorPage()` 提供 `GET/PUT /__icicle/editor/user/<name>`，只认上面三个文件名，拒绝别的 origin，写入用临时文件加 rename。页面启动代码把它注入成 `UserFileStore`。Editor 每次写都先重读，只改一项再写回；文件解析失败时只读不写。Electron 主进程仍然不读写文件，只按主题设 `nativeTheme.themeSource`。这些是 Editor 自己的界面偏好，不经 Inspection Protocol；agent 直接编辑这些文件，重启 Editor 后生效。
- **格式**：TOML，用 smol-toml 的 `parse` / `stringify`。这些文件不进版本库，不需要引擎的规范发射器（ADR-0046）；写回不保留注释。
- **主题**：每个文档的根元素用 `data-theme` 表示手选的主题，`system` 时去掉；`themeCss()` 输出暗色、`prefers-color-scheme: light` 下的亮色和 `[data-theme=light]` 的亮色三块。画在 3D 画面上的元素标 `data-on-scene`，始终用暗色变量。
- **键位**：录制时 `preventDefault` 并就地查重叠作用域的冲突，可以“仍然绑定”或“绑定并从对方移除”。`global` 作用域的命令只能绑带 Mod/Ctrl/Alt/Meta 的组合或 F 键，免得在文本框里打字触发命令。不做和弦。
- **命名布局**：内置预设是代码里的 `layoutPresets`（`LayoutPreset`：id、标题、开哪些面板），应用时按各面板的 `home` 排布，`default` 就是默认 Layout，“重置布局”等于应用它。用户的命名布局与内置预设分属两个命名空间，不能覆盖预设。名字 trim 后 1 到 64 个字符，区分大小写，同名保存即替换。应用时用 `parseLayout` 解析；版本不符或解析失败时保持当前 Layout 并提示。应用后的 Layout 照常在 500 ms 后写进当前 Project 的 `layout.toml`。“应用布局”“布局另存为”“删除布局”经 Quick Pick 操作，Command Palette 是 Quick Pick 的一个用法。
- **弹出窗口**：dockview 的 popout group 打开同源的 `/__icicle/editor/popout.html`。这个页面由 `editorPage()` 直接给出，不经 Vite 转换，响应头与 Editor 页面一样带 COOP/COEP；主进程只放行它。弹窗与主窗口同一个渲染进程，Solid 组件原样移过去。每个弹窗文档要 `registerDelegatedRoot`、挂一份 keymap，并同步 `lang` 和 `data-theme`；浮层挂到所在文档。含 `renderer: "always"` 面板的组不能弹出，也不能拖进弹窗。主窗口卸载时先停掉 Layout 保存，再让 dockview 关闭弹窗，所以弹窗状态能留到下次启动。弹窗位置越出所有显示器时，主进程把它居中到主窗口所在的显示器。

## Considered Options

- **偏好存 Electron `userData`，经 Shell 通道由主进程读写**：拒绝。主进程就要读写文件，普通浏览器里的 Editor 也拿不到。
- **偏好存 `localStorage`**：拒绝。dev server 换端口，origin 就变了。
- **偏好放进 Project**：拒绝。键位和主题是个人的，换项目不该丢。命名布局同理；当前 Layout 仍是 Project 级的工作现场。
- **允许用户布局覆盖内置预设**：拒绝。预设随版本演进，被覆盖后用户拿不到新的默认。
- **VS Code 式键位规则表（`when` 条件、`-command` 移除规则、规则顺序）**：拒绝。按命令整条替换与现有 `keys` 同构，覆盖了需要的能力。
- **视口也能弹出**：第一版拒绝。canvas 跨窗口只有部分实测，DPR 和 `ResizeObserver` 也要随位置重建。
- **用 `light-dark()` 写两套颜色**：没采用。两块完整的变量声明更好断言。两种写法都不需要重新复制弹窗里的样式快照。

## Consequences

- `editor` 包的第三方依赖加上 `smol-toml`。
- 旧的 `.icicle/editor/layout.json` 不迁移，升级后第一次启动显示默认 Layout。
- 两个 Editor 同时改同一项偏好时后写者胜。外部手改的偏好要重启 Editor 才生效；命名布局例外，打开“应用布局”“布局另存为”“删除布局”时会重读 `layouts.toml`。
- 亮色用户在 Electron 里启动时，可能先闪一下暗色。
- 弹窗里 Vite full reload 会连带重载面板所在的文档，这一点没有实测。
