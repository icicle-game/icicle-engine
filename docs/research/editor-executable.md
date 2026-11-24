# 编辑器作为独立可执行程序的技术路径

研究票 #418（地图 #415「编辑器 v0.5」）。问题：把 Electron 编辑器做成 Linux、Windows 上双击即可运行的可执行程序，并且能在编辑器内新建项目，需要摸清哪些事实。

## 结论

- **Project dev server 可以直接跑在 Electron 里，不必随包带 Node。** 在 Electron 45.4.1 的主进程、`utilityProcess`、`ELECTRON_RUN_AS_NODE=1` 子进程里实测，`serveProject` 都能启动；rolldown、lightningcss、`@solidjs/compiler` 三个原生绑定都加载并正常工作。整个编辑器（Edit App、Parallel Executor 的 Task Pool Worker、截图非空）也能在单个 Electron 进程树里跑通。V8 memory cage 只拦 dawn.node：它拦的是外部 ArrayBuffer，在 `ELECTRON_RUN_AS_NODE` 下同样会拦。
- **dev server 推荐放在 `utilityProcess`。** 它和主进程一样可用，又不阻塞窗口所在的主进程，换项目时可以整体重启。代价有三条，都已实测：只能在 `app` ready 之后创建；ready 要等主模块求值结束，所以不能在顶层 `await app.whenReady()`；`utilityProcess` 会忽略 `execArgv` 里的 `--import` 和 `--require`。
- **引擎 `.ts` 源码不能放在任何 `node_modules` 路径下**，asar 内外都不行，Node 会报 `ERR_UNSUPPORTED_NODE_MODULES_TYPE_STRIPPING`。可以放在 asar 里，也可以放在 resources 下的普通目录，只要路径不含 `node_modules` 即可。另有一条：rolldown 是原生代码，读不了 asar 里的文件，所以 Vite 的依赖预构建要读的东西必须在真实磁盘上。**结论：不用 asar，整个 app 以普通目录 `resources/app/` 发布。**
- **没有 `node_modules` 的项目也能解析 `@icicle-engine/*`，靠两处解析器，引擎目录里也不需要任何链接。** 一处是 Vite 插件（`resolveId`）。另一处是 Node 的 `module.registerHooks`，用 `--import` 预加载后，`worker_threads` 会继承。两处都按引擎包自己的 `exports` 映射到 `resources/app/packages/<name>/`。实测编辑器和 Headless run 都通过。实测用的布局是 Windows ZIP 那种：hoisted、无符号链接、无联接；Headless run 的 `worldHash` 与在仓库里跑时一致。这样上一版 `start.mjs` 首次启动时建目录联接的步骤也可以去掉。
- **打包推荐仓库内脚本手工组装**，不用 electron-builder、Forge 或 packager。具体做法：
  - 下载 Electron 官方的 linux-x64 / win32-x64 prebuilt；
  - 改可执行文件名；Windows 用纯 JS 的 `resedit` 改图标和版本信息，Linux 主机不需要 wine；
  - 放入 `resources/app/`；
  - Linux 出 `tar.xz`，Windows 出 `zip`。

  三个工具都会把 workspace 包拷进 `node_modules/<name>`，这正好触发上面那条 type stripping 限制。它们对 pnpm workspace 的支持也都有未修的 issue。

## 实验环境

| 项 | 版本 |
|---|---|
| Electron | 45.4.1（内置 Node 24.22.3、V8 15.6.75.57） |
| 宿主 Node | 24.20.0 |
| Vite / rolldown / lightningcss / @solidjs/compiler | 8.3.8 / 1.2.19 / 1.33.0 / 2.0.2 |
| 仓库 | `09437e0`（origin/main） |
| 运行方式 | Linux x86_64，`--no-sandbox --ozone-platform=headless`。整编辑器实验用 SwiftShader：`--use-angle=swiftshader --use-vulkan=swiftshader --enable-unsafe-webgpu`，没有用真实 GPU |

实验脚本在会话 scratchpad 的 `m5/exp418/` 下，不在仓库里。下文贴出关键片段。

## 1. Project dev server 在哪里跑（实验 1）

### 1.1 原生绑定与 dev server

探针（`probe.ts`）调用仓库的 `packages/editor-electron/src/server.ts` 里的 `serveProject(test/editor-project)`，然后依次检查：

- 取回编辑器页面、`main.ts`（Oxc TS 变换）、Game 模块、编辑器 `.tsx`（Solid 编译器）、编辑器 `.css`、`virtual:dockview.css`，以及 rolldown 预构建产物 `/node_modules/.vite/deps/@solidjs_web.js`；
- 直接调用 `lightningcss.transform` 和 `rolldown()` 打包 `packages/core/src/index.ts`；
- 读 `/proc/self/maps`，确认三个 `.node` 确实已加载。

| 运行位置 | 结果 | 已加载的 `.node` | listen 耗时 |
|---|---|---|---|
| 宿主 Node 24.20 | 全部 200，lightningcss / rolldown 正常 | rolldown、lightningcss、solid compiler | 180 ms |
| Electron 主进程（`process.type === "browser"`） | 全部 200，正常 | 同上 | 176 ms |
| `utilityProcess.fork` | 全部 200，正常 | 同上 | 157 ms |
| `ELECTRON_RUN_AS_NODE=1` 子进程 | 全部 200，正常 | 同上 | 159 ms |

先删掉 Vite 缓存（`node_modules/.vite`）再跑，冷启动预构建在三种 Electron 环境下也都成功。

### 1.2 整个编辑器跑在 Electron 进程树里

`main-all.ts` 的做法：

- 在主进程里启动 dev server（或在 `utilityProcess` 里启动，再把地址传回主进程）；
- 窗口用仓库的 `electron-main.ts`；
- 通过 Relay 调 `host.apps` 和 `render.screenshot`。

| dev server 位置 | `host.apps` | 截图 |
|---|---|---|
| 主进程 | `edit` running，`executor: "parallel"` | `likelyBlank: false`，左半品红（meanColor 128,0,128） |
| `utilityProcess` | 同上 | 同上 |

`executor: "parallel"` 说明 Task Pool Worker 已经按 URL 重新 import 了 Game 并重建了 App。

### 1.3 V8 memory cage

`dawn-probe.ts` 经 `createNodeGpu` 加载 dawn.node，然后对一个 `MAP_READ` buffer 调 `mapAsync` + `getMappedRange`：

| 运行位置 | 结果 |
|---|---|
| 宿主 Node 24.20 | OK，mapped 16 bytes |
| `ELECTRON_RUN_AS_NODE=1` | **FAIL：`External buffers are not allowed`** |

结论：

- memory cage 是 Electron 二进制的编译期属性，`ELECTRON_RUN_AS_NODE` 也躲不开。官方说明见 [v8-memory-cage](https://www.electronjs.org/blog/v8-memory-cage)：`napi_create_external_buffer` 等"指向 V8 堆外内存的 ArrayBuffer"不再允许。Electron 45 的 utilityProcess spec 也覆盖了这一点（[api-utility-process.spec.ts](https://github.com/electron/electron/blob/v45.4.1/spec/api-utility-process.spec.ts)，外部 ArrayBuffer addon 触发 fatal）。
- 被拦的是 dawn.node 这类把 GPU 映射内存直接交给 JS 的模块。Vite 的三个原生绑定没有走这条路，所以不受影响。ADR-0026 当初拒绝"Vite 跑在 Electron 里"时说"Vite 的原生绑定是否受影响没验证"，现在已经验证：不受影响。
- 推论：要用 GPU 的 Node 端功能，只能跑在真正的 Node 里。包括 `icicle run --gpu`、golden 截图，以及任何 Node Host 上的渲染。只要可执行程序不带 Node，这些功能就只能在装了 Node 的开发环境里用，编辑器本身不受影响。

### 1.4 三种位置的取舍

| | 主进程 | `utilityProcess` | `ELECTRON_RUN_AS_NODE` 子进程 |
|---|---|---|---|
| 原生绑定 | 可用 | 可用 | 可用 |
| 阻塞窗口 | 会：Vite 的变换和预构建在主进程的 JS 线程上跑，而 Electron 建议不要阻塞主进程（[performance](https://www.electronjs.org/docs/latest/tutorial/performance)） | 不会 | 不会 |
| 换项目 | 要在进程内 `close()` 再 `createServer` | 杀掉重开 | 杀掉重开 |
| 通信 | 直接调用 | `process.parentPort` / MessagePort（[utility-process](https://www.electronjs.org/docs/latest/api/utility-process)） | stdio / IPC |
| 依赖 fuse | 无 | 无 | 依赖 `runAsNode` fuse（默认开；Forge 模板默认关，[fuses](https://www.electronjs.org/docs/latest/tutorial/fuses)） |
| 官方定位 | — | Electron 推荐用它替代 `child_process.fork`（[process-model](https://www.electronjs.org/docs/latest/tutorial/process-model)） | 兼容手段 |

`utilityProcess` 的三个坑（均实测）：

1. 在 `app` ready 之前调 `utilityProcess.fork` 会抛 `utilityProcess cannot be created before app is ready.`。
2. ready 要等主模块（ESM）求值结束才会触发，所以在主模块顶层写 `await app.whenReady()` 会永远等下去（实测超时）。正确写法是在 `app.whenReady().then(...)` 里 fork。`electron-main.ts` 里的注释（"Not a top-level await"）说的也是这件事。主模块顶层 `await` 别的东西（例如在主进程里 `await serveProject()`）没问题，只是会推迟 ready。
3. `utilityProcess.fork(..., { execArgv: ["--import", hooks] })` 会把 `--import` 记进 `process.execArgv`，但不会执行；`--require` 也一样。这对子进程本身和它的 `worker_threads` 都成立。所以模块解析 hooks 必须写在 utility 入口模块的第一行 import。宿主 Node 和 `ELECTRON_RUN_AS_NODE` 下 `--import` 都正常，并且会传给 worker。

## 2. `.ts` 源码在 asar、resources 目录、node_modules 里（实验 2）

做法：用 `@electron/asar` 4.3.2 把下列文件打成 `app.asar`：

- `main.ts`，同时作为 `package.json` 的 `main`；
- `lib/mod.ts`；
- `node_modules/eng/src/x.ts`，`eng` 的 `exports` 指向它；
- `worker.ts`；
- `child.ts`。

另在 asar 外放了 `outside/engine/z.ts`，以及 `outside/node_modules/eng2`，后者是指向 `../engine/eng2` 的符号链接。然后用 `electron app.asar` 和 `electron app`（普通目录）各跑一遍。

| 加载方式 | asar 内 | 普通目录 |
|---|---|---|
| Electron 主入口是 `.ts` | OK | OK |
| `fs.readFileSync` | OK | OK |
| `import "./lib/mod.ts"`（路径不含 node_modules） | **OK** | OK |
| `import "eng"` → `node_modules/eng/src/x.ts` | **FAIL `ERR_UNSUPPORTED_NODE_MODULES_TYPE_STRIPPING`** | **同样 FAIL** |
| asar 外 `resources/engine/z.ts` | OK | OK |
| `import "eng2"`，经 `node_modules/eng2` 符号链接，realpath 在 node_modules 外 | OK | OK |
| `worker_threads` 的 `new Worker(".../worker.ts")` | OK | OK |
| `ELECTRON_RUN_AS_NODE` 跑 `child.ts` | OK | OK |
| `utilityProcess.fork("child.ts")` | OK | OK |
| `rolldown({ input: <.ts> })`（Rust 直接读文件） | **FAIL（Build failed）** | OK |
| Vite dev server 经 `/@fs/` 提供该 `.ts` | OK（经 Electron 打过补丁的 `fs`） | OK |

结论：

- type stripping 拒绝与否只看路径。判断依据是 Node 源码里的 `isUnderNodeModules`：`/^(?:.*)[\\/]node_modules[\\/]/` 匹配的是解析后的真实路径（[typescript.md](https://nodejs.org/api/typescript.html)、[lib/internal/util.js](https://github.com/nodejs/node/blob/main/lib/internal/util.js)），跟在不在 asar 里无关。符号链接的 realpath 只要落在 node_modules 外就放行，所以 pnpm workspace 和上一版的目录联接都能工作。
- 放行 private 包的 `--experimental-strip-private-modules` 只在 Node 27 alpha 里有，Electron 45（Node 24.22）没有（[cli.md](https://github.com/nodejs/node/blob/main/doc/api/cli.md)）。
- asar 对纯 JS 的 `fs` 透明，但原生代码看不到 asar 的内容。rolldown 自己读文件，而 Vite 的依赖预构建就是 rolldown 在做。所以引擎的第三方依赖（solid-js、dockview-core、jolt-physics…）必须在真实目录里，否则只能整包 `asarUnpack`，那 asar 也就没意义了。Electron 45 的 asar 还有一条变化：`fs.open` 返回虚拟 fd，交给原生 addon 会报 `EBADF`（[v45.0.0 release notes](https://github.com/electron/electron/releases/tag/v45.0.0)）。
- 绕开的办法（三条都实测可行）：
  1. 引擎源码放在不含 `node_modules` 的路径下（`resources/app/packages/*`）；
  2. 不用 asar；
  3. 预编译成 JS。第 3 条违背 ADR-0009 的"源码直出"，没必要。

## 3. 没有 `node_modules` 的项目怎样解析 `@icicle-engine/*`（实验 3）

### 3.1 现状

`test/editor-project` 本身没有 `package.json`。它能解析 `@icicle-engine/*`，是因为往上找到了仓库根目录的 `node_modules/@icicle-engine/*`（pnpm workspace 的符号链接）。把它原样拷到仓库外（`noproj/`，只有 `icicle.json`、`src/`、`assets/`）以后：

- Vite 报 `Failed to resolve import "@icicle-engine/importers" from "noproj/src/game-project.ts"`，依赖扫描失败；
- `icicle run noproj` 报 `Cannot load the Game`。

两条路径都需要一个解析器。

### 3.2 Vite 一侧（页面、App Worker、Task Pool Worker 共用）

浏览器里的所有线程都从 dev server 取模块：

- App Worker 按绝对 URL import Game；
- Task Pool Worker 由 `new URL("./task-worker.ts", import.meta.url)` 启动，再按 Plugin 地址 import。

它们的裸 import 都已经被 Vite 改写成同一组 URL。所以在 Vite 里加一个解析插件，三类线程就都覆盖了，模块身份也一致。实验用的插件：

```ts
function engineSelfReference(): Plugin {
  return {
    name: "icicle-engine-self-reference",
    enforce: "pre",
    async resolveId(source, _importer, options) {
      const name = /^@icicle-engine\/([^/]+)/.exec(source)?.[1];
      if (!name) return;
      // 以引擎包自己的 package.json 为 importer：包的自引用，按它的 exports 解析。
      const anchor = join(engine, "packages", name, "package.json");
      return this.resolve(source, anchor, { ...options, skipSelf: true });
    },
  };
}
```

### 3.3 Node 一侧（Headless run、`icicle serve`、Node Host 的 Task Pool Worker）

Node 24 的同步 hooks 用 `module.registerHooks` 注册（[module.md](https://nodejs.org/docs/latest-v24.x/api/module.html)）。实验用的 hooks 文件：

```js
registerHooks({
  resolve(specifier, context, nextResolve) {
    const m = /^@icicle-engine\/([^/]+)(\/.*)?$/.exec(specifier);
    if (!m) return nextResolve(specifier, context);
    const dir = join(engine, "packages", m[1]);
    const { exports } = JSON.parse(readFileSync(join(dir, "package.json"), "utf8"));
    const target = exports[`.${m[2] ?? ""}`];
    return { url: pathToFileURL(join(dir, target)).href, shortCircuit: true };
  },
});
```

| 情形 | 结果 |
|---|---|
| 不加 hooks | `Cannot load the Game` |
| 在入口模块里调 `registerHooks`（不用 `--import`），`--threads 4 --executor parallel` | 主线程 OK；**Task Pool Worker 报 `Cannot find package '@icicle-engine/core'`**。同步 hooks 不会传给 worker（官方文档："not inherited into child worker threads by default"） |
| `node --import ./hooks.mjs … run noproj --threads 4 --executor parallel` | **OK**，`executor: "parallel"`。仅在 worker 里，hook 就处理了 180 次 `@icicle-engine/*` 解析：worker 继承了 `process.execArgv`，`--import` 在每个 worker 里也执行（[worker_threads execArgv](https://nodejs.org/docs/latest-v24.x/api/worker_threads.html)） |
| 同上，引擎换成 hoisted、无链接的 Windows 式布局 | **OK**，`worldHash` 938beb8f5a308fcb，与仓库内运行一致 |

hooks 的一个坑：只要 importer 走的是 CommonJS 解析，`nextResolve(specifier, { ...context, parentURL: <包的 package.json> })` 这种"换个 importer 再解析"的写法就不生效。CommonJS 解析器会忽略 `context.parentURL`。实测 `server.ts` 里的 `createRequire(import.meta.url).resolve("@icicle-engine/core")` 因此报 `Cannot find module`。所以 hooks 改为直接读包的 `exports` 映射，见上面的代码。目前引擎包的 `exports` 都是不带条件的字符串，直接映射就够了。`import.meta.resolve("@icicle-engine/editor")` 也会经过 hooks，实测正常。

### 3.4 合在一起：Windows ZIP 式布局 + 无 node_modules 项目

用的引擎目录是上一版 Windows 包在 Linux 上的模拟布局，具体做法：

- `pnpm install --prod --node-linker=hoisted` 产出第三方 `node_modules/`；
- 引擎包在 `packages/*`；
- 跑上一版的 `strip-links.mjs`，删掉全部 34 个目录链接；
- 再加入 `webgpu`，供 Headless run 用。

| 场景 | 结果 |
|---|---|
| Electron 主进程：hooks + Vite 插件，dev server 在主进程 | `edit` running，`parallel`，截图非空 |
| Electron：dev server 在 `utilityProcess`，hooks 写在 utility 入口第一行 | 同上 |
| 宿主 Node：`--import` hooks，Headless run | 同 3.3 表最后一行 |

`cacheDir` 设为 `<project>/.icicle/vite` 后，项目目录里不再出现 `node_modules/`。现在 `vite` 插件默认用 `<root>/node_modules/.vite`，会给没有依赖的项目凭空建出一个 `node_modules/`。

### 3.5 其他要点

- **`fs.allow`**：`editorPage()` 现在放行的是 `searchForWorkspaceRoot(server.ts 所在目录)`。发布布局里不一定有 `pnpm-workspace.yaml`，应显式放行 `resources/app`。
- **第三方 npm 依赖**：Game 裸 import 的非引擎包照常从项目自己的 `node_modules` 解析，Vite 和 Node 都一样。需要第三方依赖的项目，由用户在项目里放 `package.json` 并安装。实测 `ELECTRON_RUN_AS_NODE=1 electron npm-cli.js install simplex-noise` 能装上纯 JS 包，所以编辑器以后可以用自身的二进制跑随包的 npm 或 pnpm。不过需要 install 脚本的包，会在 `PATH` 里找 `node`，这一点未实测。v0.5 建议先不做依赖管理：新建的项目只包含 `icicle.json`、`src/`、`assets/`。
- **项目里装了自己的 `@icicle-engine/*` 时**：解析器总是优先用编辑器自带的引擎，保证页面、App Worker 和 Task Pool Worker 用同一套 Registry kind 和 Component。这也是 `editorPage()` 现在给 `@icicle-engine/core` 设 alias 的原因。
- **IDE 类型提示**：没有 `node_modules`，编辑器外的 TS 语言服务找不到 `@icicle-engine/*` 的类型。可以在新建项目时写一个 `tsconfig.json`，用 `paths` 指向编辑器的安装目录。这只影响 IDE，不是运行时解析规则，和 ADR-0009 拒绝的"tsconfig paths 作为第三套解析"不是一回事。但路径会随安装位置变化，留给实现票决定。

## 4. 打包工具

本节来自一手资料，没有逐个实测。版本以 2026-11 为准。

| | electron-builder 26.18.1 | Electron Forge 8.0.1 | @electron/packager 20.3.0 | 手工组装 |
|---|---|---|---|---|
| Linux 产物 | AppImage、tar.*、zip、dir 等（[linuxOptions.ts](https://github.com/electron-userland/electron-builder/blob/electron-builder%4026.18.1/packages/app-builder-lib/src/options/linuxOptions.ts)） | zip、deb、rpm；没有一方 AppImage maker | 只出目录 | 目录 → tar.xz |
| Windows 产物 | nsis、portable、zip、dir、msi、squirrel（[winOptions.ts](https://github.com/electron-userland/electron-builder/blob/electron-builder%4026.18.1/packages/app-builder-lib/src/options/winOptions.ts)） | zip、squirrel | 只出目录 | 目录 → zip |
| 在 Linux 上出 Windows 包，不用 wine | 文档笼统要求装 wine（[multi-platform-build](https://github.com/electron-userland/electron-builder/blob/electron-builder%4026.18.1/website/docs/features/multi-platform-build.md)）。读源码：改资源用纯 JS 的 `resedit`；只有 NSIS 安装包（生成卸载程序）、MSI、Squirrel 走 wine；zip、dir、portable 不走（未实测） | zip 不需要；squirrel 需要 mono + wine | 18.2.0 起用 `resedit` 取代 rcedit，不需要 wine（[v18.2.0](https://github.com/electron/packager/releases/tag/v18.2.0)） | 用 `resedit` 改图标和版本信息即可（[resedit-js](https://github.com/jet2jet/resedit-js)） |
| pnpm workspace | 有 `PnpmNodeModulesCollector`，但 workspace 依赖会被**拷成** `node_modules/<name>`（[appFileCopier.ts](https://github.com/electron-userland/electron-builder/blob/electron-builder%4026.18.1/packages/app-builder-lib/src/util/appFileCopier.ts)）；有未修 issue [#10000](https://github.com/electron-userland/electron-builder/issues/10000)、[#10064](https://github.com/electron-userland/electron-builder/issues/10064)；pnpm 12 未验证 | 要求 `node-linker=hoisted`；[#4188](https://github.com/electron/forge/issues/4188) 未关 | 不支持符号链接布局（[#1213](https://github.com/electron/packager/issues/1213)） | 沿用上一版：`pnpm install --prod --node-linker=hoisted --os=… --cpu=…` |
| 原生模块 | `@electron/rebuild` + smartUnpack（模块里有 `.node` 就整个解包） | rebuild + auto-unpack-natives | 自行处理 | 用 pnpm 的 `--os/--cpu` 装目标平台的预编译包，再核对 PE32+/ELF |
| 本项目的硬伤 | workspace 包被拷进 `node_modules/` → type stripping 拒绝（见第 2 节） | 同左 | 同左 | 无 |

补充事实：

- 官方的 [Application Packaging](https://www.electronjs.org/docs/latest/tutorial/application-distribution) 写的就是手工组装：下载 prebuilt，把 app 放进 `resources/app/` 或 `resources/app.asar`，可执行文件可以改名。Electron 45.4.1 的 release 资产里有 `electron-v45.4.1-{linux-x64,win32-x64}.zip`。
- `ELECTRON_RUN_AS_NODE` 受 `runAsNode` fuse 控制，默认开启。如果关掉，就不能再用自身二进制跑 npm 或 CLI，`child_process.fork` 也会失败（[fuses](https://www.electronjs.org/docs/latest/tutorial/fuses)）。dev server 放 `utilityProcess` 的话，可以不依赖这个 fuse。
- Linux 的 `chrome-sandbox` 需要 root 拥有、mode 4755，否则 Electron 直接 FATAL（本机实测 `electron --version` 就触发）。部分 Ubuntu 用 AppArmor 限制非特权 user namespace，这是上一版 README 记下的经验。tar 包需要说明这一点，AppImage 也是同样的问题。

## 5. 上一版便携包（v0.3.0 / v0.4.1）的做法与教训

做法（`pack.sh`、`start.mjs`、`strip-links.mjs`）：

- 用 `git archive` 取出 `packages/` 和 `examples/showcase`，再 `pnpm install --prod`。过滤范围是 `editor-electron...` 和 `example-showcase...`。
- Linux 包：保留 pnpm 的 isolated 布局（带符号链接）。另外手工补一条 `packages/vite/node_modules/vite` 链接，因为 prod 安装不会链接 peer 依赖 `vite`。最后打成 tar.xz。
- Windows 包：用 `--node-linker=hoisted --os=win32 --cpu=x64` 装 Windows 原生包。删掉全部目录链接，记进 `portable-links.json`。`start.mjs` 每次启动时把链接重建成目录联接（junction）。逐个核对 `.node` 是否为 PE32+ x86-64。
- 两个包都内置 Node 24.20.0（`runtime/node`，Linux 解压后 121 MB）和 Electron（`runtime/electron`，274 MB），并通过 `ELECTRON_OVERRIDE_DIST_PATH` 指向随包的 Electron。启动方式是 `icicle-editor`（sh）或 `icicle-editor.cmd` → 随包 Node 跑 `launch.ts` → dev server 在 Node 里 → spawn Electron。
- 体积：v0.4.1 的 Linux tar.xz 为 152 MB，Windows zip 为 257 MB。

教训：

1. **"Node + Electron"两个运行时**，正是 ADR-0026 选择"dev server 跑在真正的 Node 里"的结果。实验 1 证明这个前提已经不必要：去掉 Node，解压后约少 121 MB，也不再需要 sh 或 cmd 启动器。
2. **链接是 Windows 的主要麻烦**：ZIP 存不了符号链接，于是有了联接、首次启动写解压目录、移动后重建这一整套。实验 3 的解析器根本不需要链接。
3. **prod 安装不链接 peer 依赖**（`vite` 是 `@icicle-engine/vite` 的 peer）。hoisted 布局下 peer 依赖自然能被找到。
4. **Windows 路径**：#414 修复的是 `editorPageUrl` 把 `C:\…` 转成 `/@fs/C:/…`。只要页面仍从 `/@fs/` 提供，这条修复就还需要。"Linux 上的同布局模拟"测不出这类 Windows 路径问题。
5. **打开自己的项目必须先装依赖**（README 原话："项目需要先按自己的清单装好依赖"）。这就是"新建项目"的阻塞点，实验 3 解决了它。
6. **CLI 用不了**：prod 安装的过滤范围不含 `cli` 和 `host-node` 的 `webgpu`。要做 Headless run，需要额外带上 dawn.node 和真正的 Node（见 1.3）。

## 6. 推荐路径

发布布局（Linux 与 Windows 相同，只差 Electron 二进制和原生包）：

```
icicle-editor/                     Electron prebuilt，可执行文件改名为 icicle-editor(.exe)
  resources/
    app/                           不用 asar
      package.json                 { "type": "module", "main": "packages/editor-electron/src/electron-main.ts" }
      packages/<name>/…            引擎与编辑器源码（.ts），路径不含 node_modules
      node_modules/…               第三方 prod 依赖，hoisted，目标平台原生包，无任何链接
```

1. **入口**：主进程的入口模块第一行就 import 解析 hooks，再加载其余模块，与 `main-linkless.ts` 相同。这样主进程里对 `@icicle-engine/*` 的 import 都不依赖链接。
2. **dev server** 放在 `utilityProcess`，在 `app.whenReady().then` 里 fork。utility 入口的第一行同样 import hooks，因为 `--import` 无效。utility 经 `parentPort` 把地址交给主进程，主进程再开窗口。新建或打开项目时，杀掉旧 utility、起新的。
3. **Vite 配置**新增三处：`@icicle-engine/*` 解析插件（3.2）；`fs.allow` 显式放行 `resources/app`；`cacheDir` 移到 `<project>/.icicle/vite`。
4. **新建项目**只写 `icicle.json`、`src/game.ts`、`assets/`，不需要 `package.json` 和 `node_modules`。
5. **Headless run 和 CLI** 仍用真正的 Node，加 `--import <hooks>` 让 Task Pool Worker 继承。可执行程序 v0.5 不带 Node，也不提供 GPU Headless run；需要时再随包带 Node，因为 dawn.node 在 Electron 里不可用。
6. **打包脚本**放在仓库内，例如 `scripts/package-editor.ts`：
   - 下载并校验 Electron 官方 zip（checksums）；
   - `git archive` 后 `pnpm install --prod --node-linker=hoisted`，Windows 加 `--os=win32 --cpu=x64`；
   - 删掉 `node_modules/@icicle-engine` 下的链接，由解析器代替；
   - 改可执行文件名；Windows 用 `resedit` 改图标和版本信息；
   - 核对 `.node` 的架构；
   - 打成 tar.xz / zip。

   保留上一版的"Linux 上用 Linux 原生包模拟 Windows 布局"冒烟测试。这次的布局没有链接，模拟与真实 Windows 包只差二进制和原生包，比上一版更接近。

这条路径会改写的 ADR：

- **ADR-0026**：dev server 不再跑在"启动 Electron 的那个 Node 进程"里。Considered Options 里"Vite 跑在 Electron 主进程里：拒绝"的理由已被实验推翻。
- **ADR-0009**：Consequences 里加一条，"外部项目"可以经编辑器自带引擎和解析 hooks 使用源码直出的包；"外部使用必须等发布构建"只剩 npm 消费这一种情形。

## 7. 未验证与风险

- **Windows 实机**：解析 hooks 和 Vite 插件在 Windows 路径（盘符、反斜杠、`/@fs/C:/…`）下的行为、`resedit` 修改后的 exe 能否启动、Windows 原生包，都没有在 Windows 上实测（Windows 实机测试不在本地图范围内）。
- **electron-builder 不用 wine 出 Windows zip/portable**：读源码得出，未实测。
- **真实 GPU**：整编辑器实验只用了 SwiftShader。dev server 的位置和 GPU 无关，但发布前的冒烟测试应按惯例在真实 GPU 上再跑一遍。
- **Vite 的 `optimizeDeps.include` 警告**：项目根目录解析不到 `solid-js` 等包，会打印 `Failed to resolve dependency: solid-js…`。这条警告在仓库内也会出现，不影响运行，但可能导致会话中途重新预构建。实现时，应让 Solid 插件的 include 从编辑器目录解析。
- **随包 npm/pnpm**：只验证了纯 JS 包的安装，带 install 脚本的包未验证。
