# Editor 是自带引擎源码的 Electron 可执行程序：dev server 跑在 utilityProcess 里，`@icicle-engine/*` 由两处解析器指向自带引擎

Editor 以 Electron 官方 prebuilt 手工组装成可执行程序：Linux 出 tar.xz，Windows 出 zip，都由仓库内的 `pnpm package:editor` 产出，由 `pnpm test:artifact` 做无头验收。app 以普通目录 `resources/app/` 发布，不用 asar。里面有两部分：引擎包的 `.ts` 源码放在 `packages/<name>/`，路径里不含 `node_modules`，所以 Node 肯做 type stripping；第三方生产依赖是 hoisted 的 `node_modules/`，装的是目标平台的原生包，整个目录里没有一个链接。rolldown 是原生代码，读不了 asar 里的文件，所以不用 asar。Windows 上用户双击的 `icicle-editor.exe` 就是改了名、改了资源的 Electron。Linux 上用户双击的 `icicle-editor` 是一个静态链接的小启动器，它在参数最前面加上 `--no-sandbox`，再 exec 同目录的 Electron。原因是：在 AppArmor 限制非特权 user namespace 的发行版上，Chromium 沙箱会在主进程 JS 运行之前就终止进程，而 tar 解压出来的 `chrome-sandbox` 不可能属于 root。Editor 窗口只加载本机 dev server 的页面。

开发期和制品用同一个主进程入口 `electron-main.ts`。ready 之后，它用 `utilityProcess.fork` 起 Project 的 dev server；utility 经 `parentPort` 报回 origin，主进程再载入 Editor 页面。换 Project 时，主进程先让旧 utility 关掉 dev server（Endpoint File 随之删除），再起新的。命令行没有给 Project 时，dev server 以用户配置目录下的一个空目录为根，页面带 `?start` 打开起始界面；给的目录不是 Project 时，也打开起始界面，并带上错误参数。是不是 Project 只在 dev server 一侧判定一处，utility 不在不是 Project 的目录上起 Vite 和文件监听。主进程仍然只做窗口、菜单、原生对话框和 Shell 通道，不读写 Project 文件，也不自己写文案。Shell 通道新增三个调用：`pickProject`（在按 `.iproject` 过滤的对话框里选 Project Manifest，返回它所在的目录）、`pickFolder`（选择目录）和 `openProject`（换 Project；不给目录时回到起始界面）。

Editor 打开的 Project 中，`@icicle-engine/*` 总是解析到 Editor 自带的引擎（Bundled Engine），与 Project 有没有 `package.json`、`node_modules` 无关。负责这件事的是两处解析器，它们共用同一个按引擎包 `exports` 的映射。一处是 Vite 插件，dev server 提供的页面、App Worker、Task Pool Worker 都经过它。另一处是 Node 的 `module.registerHooks`，dev server 自己用它，在宿主 Node 上跑 Headless run 时也可以经 `--import` 用它。hooks 必须是 utility 入口的第一条 import，其余依赖引擎的模块都用动态 import：utilityProcess 会忽略 `--import`，而一个模块里的静态 import 在任何模块体执行之前就已经解析完了。

## Considered Options

- **electron-builder、Electron Forge、@electron/packager**：拒绝。三者都会把 workspace 包拷进 `node_modules/<name>`，而 Node 对 `node_modules` 下的 `.ts` 一律拒绝 type stripping；它们对 pnpm workspace 的支持也都有未修的问题。
- **随包带 Node 跑 dev server，用 sh / cmd 启动（上一版便携包）**：拒绝。多 121 MB，要靠脚本启动；实测 Vite 的原生绑定（rolldown、lightningcss、Solid 编译器）在 Electron 里能用，V8 memory cage 只拦 dawn.node。
- **dev server 放在 Electron 主进程**：拒绝。Vite 的变换和预构建会占用窗口所在的线程，换 Project 时还得在进程内重建。**`ELECTRON_RUN_AS_NODE` 子进程**：拒绝。它依赖 `runAsNode` fuse，Electron 推荐用 utilityProcess 代替。
- **引擎预编译成 JS**：拒绝。违背源码直出，而且只要路径不含 `node_modules` 就没有必要。
- **用目录联接或符号链接接入 `node_modules`**：拒绝。ZIP 存不了链接，首次启动还得写安装目录；解析器根本不需要链接。
- **Linux 上用 AppImage，或者要求用户把 `chrome-sandbox` 设成 setuid root / 安装 AppArmor profile**：拒绝。AppImage 需要新版发行版默认没有的 FUSE2，沙箱问题也照旧；另外两种都需要 root，做不到解压即用。

## Consequences

- ADR-0026 中"dev server 跑在启动 Electron 的那个真正的 Node 进程里"，以及 Considered Options 里"Vite 跑在 Electron 主进程里：拒绝"的理由，由本 ADR 取代。页面、App Worker、Relay、Host Method、Shell 通道的其余部分不变。ADR-0026 里 `editor-electron` 的包行改为：主进程、preload、dev server 的 utility 入口、引擎解析器、页面启动代码、打包脚本、Electron E2E 与制品验收；`electron` 改为 devDependency，由 Electron 运行时提供。
- ADR-0009 的"外部使用必须等发布构建"只剩从 npm 消费这一种情形。Editor 打开的外部 Project 经自带引擎和解析器使用源码直出的包。
- dev server 只放行 Project 根目录和自带引擎（`server.fs.allow`）。Project 经 `package.json` 引用的、位于 Project 根目录以外的依赖（例如本地路径或 workspace 上一级的包）会被 dev server 以 403 拒绝；这类依赖要放进 Project 目录里。
- 判定不是 Project 时，目录里有旧的 `icicle.json` 就带 `error=old-project` 而不是 `not-a-project` 打开起始界面，起始界面提示用 `icicle migrate` 转换。这是实现时加上的，作为帮用户迁移的补充接受下来。
- 制品里没有 Node 和 dawn.node。需要 Node 端 GPU 的功能（GPU Headless run、Golden Image、`icicle serve`）仍在装有 Node 的开发环境里跑。
- Vite 的缓存目录改为 `<root>/.icicle/vite`，这样没有依赖的 Project 里不会凭空出现 `node_modules/`。
- Windows 制品没有在实机上测过。它的 `resources/app/` 与 Linux 制品只差原生包，验收测试会核对这一点；Linux 上的运行验收因此也覆盖了 Windows 的布局。Windows 路径（盘符、`/@fs/C:/…`）只由单元测试覆盖。
- 不做代码签名和自动更新。Electron 的 fuse 保持默认。
