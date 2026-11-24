# SolidJS 接入本仓库的构建、类型检查、测试与 lint 链

调研日期：2026-11-23。结论都对照了一手资料（npm registry 元数据、包内源码、Solid 官方仓库文档、Biome 文档）。凡是标了"spike 验证"的，都在本分支 `packages/solid-spike/` 里实际跑过（见文末"Spike"一节）。

## 结论速览

1. **选 Solid 2.0**：`solid-js@2.0.3`、`@solidjs/web@2.0.3`、`@solidjs/vite-plugin@3.0.1`，版本**精确钉死**。2.0.0 在 2026-11-17 发布，`@solidjs/testing-library` 1.0 目前还是 `1.0.0-rc.2`。1.9.x 仍在出补丁，但这是一次从零重写，没有理由先写 1.x、再迁一次 2.0。风险集中在生态上：Kobalte、corvu、`dockview-solid` 等第三方绑定目前只声明了 `solid-js ^1.x` 的 peer。
2. **Solid 插件只挂在 Editor 的 dev server 上，并且限定在 Editor 自己的文件**：在 `packages/editor-electron/src/server.ts` 里让 `editorPage()` 带上 `solid({ include: [<editor 包 src>/**/*.tsx], performanceTracks: false, refresh: false })`。spike 验证：这样挂上之后，Game 模块的 transform 输出逐字节不变。`performanceTracks` 必须关，否则插件会往 dev server 提供的**每一个** HTML 页面（包括 Project 自己的页面）注入脚本。
3. **tsconfig**：`packages/editor` 改为 `"jsx": "preserve"`、`"jsxImportSource": "@solidjs/web"`（2.0 里 `solid-js` 不再提供 JSX 类型）。`packages/editor-electron` 的 `jsx`/`jsxImportSource` 也要跟着改，或者删掉。spike 验证：TS 7 的 `tsc -b` 能正常检查 Solid JSX；`isolatedDeclarations` 要求导出的组件写明返回类型 `JSX.Element`。
4. **Biome 2.6.8** 能解析和格式化 Solid JSX，但 **Solid 规则域不会自动开启**（spike 验证：包里依赖了 `solid-js`，`noReactSpecificProps` 仍然没报），要在 `linter.domains` 里显式写 `"solid": "recommended"`。另外，现有的 `"**/*.test.ts"` glob 匹配不到 `*.test.tsx`。
5. **vitest**：Editor 的测试不能放在现在的 `unit` 项目（`environment: "node"`）里。Node 条件下 `solid-js` 解析到的是 **server 构建**：effect 永远不执行，memo 不会重新计算（spike 验证：带不带插件，8 个用例里都挂了 7 个）。需要新开一个 vitest 项目：`plugins: [solid()]`，`environment: "happy-dom"`（或 jsdom），并把 `@solidjs/testing-library` 设为 inline。
6. **语义差异最大的一点**：Solid 2.0 的写入默认按微任务批处理，**写完立刻读，读到的还是旧值**，要等 `flush()` 或下一个微任务才更新。`@preact/signals` 是同步可见的。Editor 的逻辑模块里有不少"先写、再同步读"的代码，例如 `undo-stack.ts` 的 `resolve()` 先写 `conflict.value = undefined` 和 `from.value = ...slice(0, -1)`，紧接着 `move()` 就读这两个值。直接机械替换会出 bug。

---

## 1. 版本：Solid 1.9.x 还是 2.0

npm registry 在 2026-11-23 的状态（`npm view <pkg> dist-tags time`）：

| 包 | latest | 其他 tag | 备注 |
| --- | --- | --- | --- |
| `solid-js` | **2.0.3**（2026-11-19） | `v1-latest` 1.9.20（2026-11-19）、`next` 2.0.0-rc.23 | 2.0.0 发布于 2026-11-17 |
| `@solidjs/web` | 2.0.3 | | 2.0 的 DOM 运行时，取代 `solid-js/web` |
| `@solidjs/vite-plugin` | **3.0.1**（2026-11-17） | | peer：`vite ^8 \|\| ^9`、`solid-js ^2`、`@solidjs/web ^2`。默认用原生 Oxc 编译器 `@solidjs/compiler`，不需要 Babel |
| `vite-plugin-solid` | 2.11.17 | `next` 3.0.0-next.27 | 1.x 用的插件，peer `solid-js ^1.7.2`，依赖 `@babel/core` 和 `babel-preset-solid` |
| `@solidjs/testing-library` | 0.8.10（给 1.x） | `next` **1.0.0-rc.2**（peer `solid-js >=2.0.0-0`） | 官方测试指南让你装 `@next` |
| `babel-preset-solid` | 1.9.19 | `next` 2.0.0-rc.2 | 2.0 下只在 `compiler: "babel"` 这条退路上才用得到 |

来源：
- Solid 2.0 RFC 目录写明"frozen as the design record at the 2.0.0 release (2026-11-17)"，现行行为以 docs.solidjs.com 和 `MIGRATION.md` 为准（https://github.com/solidjs/solid/blob/main/documentation/solid-2.0/README.md）。
- `@solidjs/vite-plugin` README："`vite-plugin-solid` has moved to `@solidjs/vite-plugin`"，"Supported Vite versions: Vite 8 and 9"，`options.compiler` 默认 `"native"`（https://www.npmjs.com/package/@solidjs/vite-plugin）。
- 官方测试指南：`pnpm add -D vitest jsdom @solidjs/testing-library@next @testing-library/jest-dom`（https://docs.solidjs.com/guides/testing/）。

生态现状（`npm view <pkg> peerDependencies`）：

| 包 | 版本 | `solid-js` peer |
| --- | --- | --- |
| `@solid-primitives/resize-observer` | 4.0.0 | `^2.0.0` |
| `@solid-primitives/keyboard` | 2.0.0 | `^2.0.0` |
| `@kobalte/core` | 0.13.14 | `^1.9.8` |
| `@corvu/resizable` | 0.2.5 | `^1.8` |
| `dockview-solid` | 4.2.7 | `^1.9.3` |
| `dockview-core` | 8.9.1 | 无（与框架无关） |

**建议用 2.0。** 理由如下：

- Editor 是从零重写的。1.x 到 2.0 的破坏性变化很大：效果拆成 compute/apply 两段、批处理语义变了、包路径变了、JSX 类型的归属变了、`Index`/`Suspense`/`batch`/`on` 被移除（`MIGRATION.md`）。先写 1.x 再迁，等于把这些都付两遍。
- 2.0 的工具链跟本仓库的栈一致：Vite 8，Oxc 原生编译器，不需要 Babel。1.x 的插件要额外引入 `@babel/core`。
- 1.9.x 仍在维护（1.9.20），万一要回退，路径是存在的。

代价与对策：

- 2.0 刚发布 6 天，2.0.0 到 2.0.3 只用了两天。catalog 里写**精确版本**（`solid-js: 2.0.3`，不要写 `^`），升级时跑一遍完整的 `pnpm verify` 加 Electron E2E。
- `@solidjs/testing-library` 还是 RC，同样精确钉版本。它只出现在测试里，出问题时可以退回用 `render()` 加原生 DOM 查询，替代成本很低。
- **Dock 库的选型要先查 peer**：只声明了 `solid-js ^1` 的绑定（`dockview-solid`、`solid-dockview`、Kobalte、corvu）会拉进第二份 `solid-js`，或者造成 peer 冲突。可行的方向是与框架无关的核心库（如 `dockview-core`）外面包一层薄的 Solid 2 封装，或者自己写 Dock。
- 插件出现编译问题时，退路是 `solid({ compiler: "babel" })`，再加装 `@babel/core` 和 `@solidjs/babel-plugin`（README "options.compiler"）。

## 2. Editor 页面怎么编译：插件加在哪、怎么限定范围

### 现状

- Editor 页面由 `packages/editor-electron/src/server.ts` 的 `serveProject()` 起的 Vite dev server 提供：`plugins: [icicle(), editorPage()]`，`configFile: false`，所以 Project 自己的 `vite.config` **不会**参与。`editorPage()` 把 `/__icicle/editor/` 重写到 `/@fs<editor-electron>/src/page/`，再经过 `main.ts` import `@icicle-engine/editor`，入口是 `./src/editor.tsx`，源码直出。
- 现在 `.tsx` 由 Vite 8 内置的 Oxc transform 按 tsconfig 的 `jsx: react-jsx` + `jsxImportSource: preact` 编译，没有专门的框架插件。
- Solid 的 JSX **必须**经过 Solid 编译器（它把 JSX 编成 `template()`/`insert()` 和细粒度绑定），通用的 JSX transform 产出的代码不对。`@solidjs/web` 的 `./jsx-runtime` 只提供类型（`"default": "./dist/web.js"`），并没有 React 那样的 `jsx()` 运行时。

### 插件对整个 dev server 的副作用（读 `@solidjs/vite-plugin@3.0.1` 的 `dist/esm/index.mjs` 得出）

- `transform` 的第一步是 `if (!filter(id)) return null`。`filter = createFilter(options.include, options.exclude, { resolve: projectRoot })`，所以 JSX 编译、给 `.ts`/`.js` 里的 primitive 起名的那一遍处理（`sourceNames.primitives`，README 说它会处理"every module it sees, `.ts`/`.js` files included"）、HMR refresh，全部受 `include` 控制。**不设 `include`，Game 的 `.ts` 也会被改写**（给 primitive 加名字），设了就不会。
- 不受 `include` 控制的部分：
  - `configEnvironment`：给**所有**环境的 `resolve.conditions` 前面加上 `"solid"`，dev 下再加 `"development"`。Vite 的默认 client 条件里本来就有 `development|production`，所以对 Game 依赖的实际影响只有多一个 `solid` 条件（spike 验证：client 环境的 conditions 里出现了 `solid`）。
  - `config`：`optimizeDeps.include` 会加上 `solid-js`、`@solidjs/web`、`solid-js/attribution`、`@solidjs/web/performance-tracks`，以及 `solid-js/refresh`（refresh 开着时），并且是**从 Project root 解析**的。外部 Project 不依赖这些包，所以会打印 `Failed to resolve dependency: … present in client 'optimizeDeps.include'`（spike 验证）。`resolve.dedupe` 也是从 Project root 找包，找不到时就是空数组。
  - `optimizeDeps.rolldownOptions.transform.jsx = { runtime: "classic" }`：只影响依赖预构建时扫描 JSX，对 Game 的源码没有影响。
  - **performance tracks**：dev 下默认开启，它的 `transformIndexHtml` 不看 `include`，会往**每个** HTML 页面的 `<head>` 最前面插入 `/@id/virtual:solid-performance-tracks`，并从 `<root>/index.html` 去解析 `@solidjs/web`（spike 验证：Project 的 `host.html` 也被注入了）。**必须 `performanceTracks: false`。**
  - `diagnostics`：只有最近的 `package.json` 声明了 `@solidjs/diagnostics` 时才开，这里不会触发。

### 建议的接法

```ts
// packages/editor-electron/src/server.ts（示意）
import solid from "@solidjs/vite-plugin";

const editorSrc = normalizePath(
  dirname(fileURLToPath(import.meta.resolve("@icicle-engine/editor"))),
);

export function editorPage(): Plugin[] {
  return [
    { name: "icicle-editor", config: /* 原样 */, configureServer: /* 原样 */ },
    // Editor 的 TSX 由 Solid 编译；Game 模块和 Project 的页面不经过它。
    solid({ include: [`${editorSrc}/**/*.tsx`], performanceTracks: false, refresh: false }),
  ];
}
```

要点：

- `include` 用**绝对路径** glob，因为 Editor 包在 Project root 之外。pnpm 的 workspace 符号链接经 Vite 解析后是真实路径（`packages/editor/src/...`），spike 里用的就是这种绝对路径。只匹配 `*.tsx` 就够了：逻辑模块（`.ts`）没有 JSX，交给 Vite 的 Oxc 剥类型即可。
- Vite 接受 `Plugin[]` 这样的嵌套数组，所以 `serveProject` 里的 `plugins: [icicle(), editorPage()]` 不用改。`server.test.ts` 里直接用 `editorPage()` 的地方也不受影响。
- 先设 `refresh: false`，与现在的行为一致：现在没有组件级 HMR，改 Editor 源码就整页重载。要开 Solid 的 HMR，编译产物会 import `solid-js/refresh`，而源码扫描看不到这个 import。必须确认冷启动时它已经被预构建，否则会在会话中途被发现、触发重新预构建和页面重载，`server.ts` 的注释已经说明这会让 import Game 的 App Worker 失败。
- 预构建：`editorPage()` 已经把 `page/index.html` 设为 `optimizeDeps.entries`。扫描会沿 `main.ts → editor.tsx` 找到源码里的 `solid-js` 和 `@solidjs/web`，并从 Editor 包的位置解析它们。spike 验证：Project 在包外时，冷启动预构建里有 `solid-js` 和 `@solidjs/web`，插件的 include 只多打印两条 `attribution`/`performance-tracks` 的解析警告。前提是 Editor 源码里**显式 import 了 `@solidjs/web`**（入口的 `render` 就满足）。`server.test.ts` 里"a cold dev server pre-bundles…"的断言要从 `preact`、`@preact/signals` 改成 `solid-js`、`@solidjs/web`。
- 依赖声明：`solid-js`、`@solidjs/web` 进 `packages/editor` 的 `dependencies`；`@solidjs/vite-plugin` 进 `packages/editor-electron` 的 `dependencies`（它是运行时起 dev server 用的，不是开发依赖）。原生编译器 `@solidjs/compiler` 通过 optionalDependencies 带上各平台的预编译二进制，外加一个 `wasm32-wasi` 兜底，没有 install 脚本，`allowBuilds` 不用改（spike 里 `pnpm install` 装上了 `@solidjs/compiler-linux-x64-gnu` 和 `-wasm32-wasi`）。

### 与 ADR-0009（源码直出、裸 Node 可加载）的关系

- `.tsx` 本来就不能被裸 Node 加载（spike 验证：`ERR_UNKNOWN_FILE_EXTENSION ".tsx"`）。`test/plain-node-load.test.ts` 已经把 `@icicle-engine/editor` 列为 `browserOnly`，换成 Solid 后不变。
- 变化在于：Solid 的 JSX 编译**依赖打包器插件**，ADR-0009 禁止的正是这种依赖。这对 Editor 包是可以接受的，因为没有 Headless run 或 Task Pool Worker 会加载它。但要守住两条：(a) 引擎包和 Game 模块里不能出现 Solid JSX；(b) Editor 的逻辑模块（`.ts`）只 import `solid-js`，不含 JSX，这样它们只需要剥类型，与插件无关。还要注意，在裸 Node 里 `solid-js` 解析到的是 server 构建，没有响应性，所以这些模块即使能被 Node 加载也跑不对，只能在浏览器条件下用。新 ADR 里应该把"Editor 包依赖 Solid 编译器"写成 ADR-0009 的明确例外。

## 3. tsconfig 与 `tsc -b`

```jsonc
// packages/editor/tsconfig.json
{
  "extends": "../../tsconfig.base.json",
  "compilerOptions": {
    "rootDir": "src",
    "outDir": ".tsbuild",
    "jsx": "preserve",
    "jsxImportSource": "@solidjs/web"
  },
  "include": ["src"],
  "references": [{ "path": "../core" }]
}
```

- 2.0 里 `solid-js` 不再导出 JSX 命名空间和 `jsx-runtime` 类型，web 项目要用 `jsxImportSource: "@solidjs/web"`；与渲染器无关的组件类型用 `solid-js` 的 `Element`/`Component`（`MIGRATION.md` "TypeScript JSX"；RFC 09）。
- `jsx: "preserve"` 配合 base 里的 `emitDeclarationOnly` 没有问题，`tsc` 只产出 d.ts。
- spike 验证（TypeScript 7.0.2，`tsc -b` 全仓 1.5 s）：
  - 组件 props 的类型错误能报出来（`Type 'number' is not assignable to type 'CounterState'`）。
  - React 专有属性在类型层就会被拒（`Property 'className' does not exist on type 'HTMLAttributes<HTMLDivElement> …'`），Solid 2.0 写作 `class`。
  - `isolatedDeclarations` 要求导出的组件或变量写明类型（`TS9010`），组件写成 `function X(props: P): JSX.Element`，`JSX` 从 `@solidjs/web` 做 type import。
- `packages/editor-electron/tsconfig.json` 现在也写着 `jsx: react-jsx` + `jsxImportSource: preact`，要改成与 editor 一致；如果 editor-electron 自己没有 `.tsx`，也可以删掉。
- `erasableSyntaxOnly`、`.tsx` 后缀的相对 import（`allowImportingTsExtensions`）与 Solid 不冲突。

## 4. Biome

- Biome 2 的 JSX 解析和格式化与框架无关，Solid 的 JSX 不需要额外配置。`javascript.jsxRuntime` 保持默认的 `"transparent"` 即可（https://biomejs.dev/reference/configuration/#javascriptjsxruntime）。
- Solid 规则域（https://biomejs.dev/linter/domains/#solid）包含：`noReactSpecificProps`（recommended）、`noSolidDestructuredProps`、`useSolidForComponent`、`noDuplicatedSpreadProps`。文档说检测到依赖时会自动启用，但 **spike 实测 Biome 2.6.8 没有自动启用**：包的 `package.json` 依赖 `solid-js@2.0.3`，`className` 也没报。显式配置以后才生效：
  ```json
  { "linter": { "domains": { "solid": "recommended" } } }
  ```
  `"all"` 下 `useSolidForComponent`（列表用 `.map` 渲染）能报出来，但 `noSolidDestructuredProps` 对 `function A({ title })` 和箭头函数的写法都**没有报**。props 解构这类问题主要靠 Solid 2.0 dev 运行时的 `STRICT_READ_UNTRACKED` 警告来抓（RFC 01 "Strict top-level access"）。
- `biome.json` 里要改这些地方（spike 验证了第一条）：
  - `noUndeclaredDependencies.options.devDependencies` 加上 `"**/*.test.tsx"`，否则 `.test.tsx` 里 import `@solidjs/testing-library`/`vitest` 会报"isn't specified"。
  - 两个 override 里的 `"!**/*.test.ts"` 补上 `"!**/*.test.tsx"`：一个是 host 无关代码的 `noRestrictedGlobals`，一个是 Editor 的 `noRestrictedImports`。
  - Editor 包本来就受 `noRestrictedGlobals` 约束（`document`、`window` 等），Solid 的 `render(() => <App/>, root)` 接收传进来的 root，不需要全局变量。Biome 还会检查 HTML 里的内联 `<script>`（spike 验证）。

## 5. vitest

### 为什么不能留在 `unit` 项目

`solid-js@2.0.3` 的 `exports` 里，`node`、`deno`、`worker` 条件都指向 `dist/server.js`，`browser` 和 `default` 才指向 `dist/solid.js`。server 构建里 `createEffect(compute, effect)` 的实现是 `serverEffect(compute, undefined, options)`，apply 那一半根本不会执行。

- `unit` 项目是 `environment: "node"`，vitest 把 `node_modules` 的依赖外置，交给 Node 去 import，用的是 `node` 条件，拿到的就是 server 构建。
- 插件在测试模式下遇到 `environment: "node"` 会进入 `serverTestPosture`：inline `solid-js` 但**不加** `browser` 条件，结果还是 server 构建。
- spike 验证：同一份 signals 测试，在 node 环境下无论加不加插件，8 个里都失败 7 个（effect 不执行，memo 不重新计算）；换到 happy-dom 项目里全部通过。

### 建议配置

```ts
// vitest.config.ts（示意）
import solid from "@solidjs/vite-plugin";
// ...
{
  test: {
    name: "unit",
    environment: "node",
    include: ["packages/*/src/**/*.test.ts", "test/**/*.test.ts"],
    exclude: [/* 原有 */, "packages/editor/**"],
  },
},
{
  plugins: [solid()],
  test: {
    name: "editor",
    environment: "happy-dom",
    include: ["packages/editor/src/**/*.test.{ts,tsx}"],
    // 外置时 Node 会用 `node` 条件加载它和它依赖的 @solidjs/web，拿到 server 构建，render() 直接抛错。
    server: { deps: { inline: ["@solidjs/testing-library"] } },
  },
},
```

- 测试模式下插件做的事（源码）：inline `node_modules/solid-js` 和 `@solidjs/web`，加上 `browser` 条件；如果装了 `@testing-library/jest-dom`，还会自动注入 setupFiles。它会从 Project root 爬一遍依赖了 `solid-js` 的包，一并 inline（`testRuntimeConsumers`）。但 vitest 项目的 root 是仓库根，根 `package.json` 不依赖 `@solidjs/testing-library`，所以**爬不到它**，必须手动 inline（spike 验证：不 inline 时报 `Client-only API called on the server side`）。
- `package.json` 的 `"test"` 脚本要加上 `--project editor`：现在是 `--project unit --project gpu-node`，不加的话 `pnpm test` 和 `pnpm verify` 会漏掉 Editor 的测试。
- 环境选 happy-dom（spike 里用的是 21.0.4）还是 jsdom（官方指南用的）都可以。Editor 的逻辑模块测试不碰 DOM，只是需要 `browser` 条件。
- spike 发现的一个限制：**插件挂在 vitest 的项目级配置里，对其他项目没有影响**。加了 `solid-spike` 项目之后，`pnpm test`（unit + gpu-node，155 个文件）全部通过。

### 测试写法上的变化

- 写入在下一个微任务才生效。断言前要么调 `flush()`，要么 `await` 一下（官方 quick start 的计数器测试就是 `fireEvent.click` 之后 `flush()`）。spike 验证：`async` 函数里 `await` 之后的写入，等测试的 `await` 返回时已经可见。
- 现有测试用 `signal.subscribe(cb)` 收集历史值（`inspector.test.ts`、`pose-preview.test.ts`），要换成 `createRoot` + `createEffect(get, cb)` + `flush()`，或者在每一步之后直接读当前值。
- **effect 里一个未捕获的错误会让整个响应式系统停摆**：`REACTIVITY_HALTED … No further updates will be processed`（spike 里实际遇到过，同一个文件后面的测试全部被拖垮）。effect 用 `{ effect, error }` 的形式，或者用 `<Errored>` 接住错误。

## 6. `@preact/signals` 到 Solid 2.0 的映射

Editor 里的用法（`grep packages/editor/src`，不含测试）：

- `signal`：app-sessions、asset-browser、editor.tsx、entity-tree、inspector、pose-preview、scene-file、undo-stack
- `computed`：app-sessions（4）、pose-preview（9）、scene-file（1）、undo-stack（2）
- `effect`：editor.tsx（3）、viewport.ts（2）
- `batch`：pose-preview（4）
- `untracked`：editor.tsx（1）
- 类型 `ReadonlySignal`/`Signal`：几乎每个逻辑模块都有，另外还有 scene-bar.tsx
- 测试里的 `.subscribe()`：inspector.test、pose-preview.test
- Preact hooks：`useEffect`/`useMemo`（asset-panel）、`useLayoutEffect`/`useRef`（panels），`render`（editor.tsx）

| `@preact/signals` / Preact | Solid 2.0 | 语义差异与坑 |
| --- | --- | --- |
| `signal(v)`，读 `.value`，写 `.value = x` | `const [get, set] = createSignal(v)`，读 `get()`，写 `set(x)` | **写完不会立刻可见**：`set(1); get()` 还是旧值，要等 `flush()` 或下一个微任务（`MIGRATION.md` "Batching & reads"，spike 验证）。signal 要存函数值时，创建和写入都得再包一层：`createSignal(fn)` 是 2.0 的**派生可写 signal**（`MIGRATION.md` "New function forms"），所以初始值要写 `createSignal(() => fn)`；setter 收到函数时会当成 updater 调用，所以写入要写 `set(() => fn)`（spike 验证，类型检查也会报错）。相等判断默认都是 `===`。 |
| `.peek()` | `untrack(get)` | Editor 里没有用到。 |
| `computed(fn)` | `createMemo(fn)` | Preact 的 computed 是惰性的、没有 owner，没人订阅就会被回收。Solid 2.0 的 memo **默认在创建时立刻计算**，有 owner 时跟 owner 同寿；没有 owner 的 memo 在失去订阅者后自动销毁；`{ lazy: true }` 才是惰性的（RFC 01 "Lazy memos"）。**memo 里写 signal 会在 dev 下抛错**。第二个参数现在是 options，不再是初始值。 |
| `effect(fn)`，返回 dispose | `createEffect(compute, apply)`，放在 `createRoot` 或组件里 | Preact 的 effect 创建时**同步**执行一次，之后每次变化同步重跑，`fn` 返回 cleanup。Solid 2.0 拆成两段：compute 只读、负责追踪依赖；apply 在 flush 之后执行，返回 cleanup。**首次执行也要等 flush**（spike 验证：创建后 log 为空，`flush()` 之后才出现 `apply 0`）。compute 每次重跑，apply 都会重跑，不比较返回值；需要去重就在前面放一个 memo。effect 的 dispose 交给 owner 管：`createRoot(dispose => …)`。 |
| 在 effect 里建 effect（`editor.tsx` 每次 Edit App 重建都会调 `controlViewport`，它在里面建了两个 effect） | 在 **memo 的 compute** 里建，或者用 `runWithOwner` 指定父 owner | 在 apply 里创建 memo、effect 或 root 会抛 `PRIMITIVE_IN_EFFECT_CALLBACK`（spike 验证）。在 memo 的 compute 里创建的子 effect，会在 memo 重跑和销毁时一起被清理（spike 验证：`set up 0 → tear down 0 → set up 1 → tear down 1`）。现在的 Preact 写法每次重建都会**泄漏**上一轮 viewport 的 effect（preact 的 effect 没有 owner，也没人调 dispose），迁移时正好修掉。 |
| `batch(fn)` | 删掉，写入默认就是批处理的；需要同步落地时用 `flush(fn)` 或 `flush()` | `flush(fn)` 让 `fn` 里的写入在返回前全部落地；`flush()` 会把所有待执行的 effect 提前跑一遍（RFC 01 "flush"）。 |
| `untracked(fn)` | `untrack(fn)` | 只是不追踪依赖，**不能**绕过"owned scope 里不许写"的检查（RFC 01："`untrack(() => setCount(1))` inside an effect or component body still throws"）。 |
| `ReadonlySignal<T>` | `Accessor<T>`（`() => T`） | 对外暴露 getter 函数。 |
| `Signal<T>`（可写，scene-bar 的 `recovering`） | `Signal<T>` = `[Accessor<T>, Setter<T>]`，或者分别传 getter 和 setter | |
| 组件外的长寿状态（各 `*.ts` 工厂函数） | 工厂函数体包在 `createRoot(dispose => { …; return { …, dispose } })` 里 | 2.0 里在别的 owner 下面创建的 `createRoot` **归那个 owner 所有**，会跟它一起销毁（spike 验证）。要活得比创建者久，就用 `runWithOwner(null, () => createRoot(…))`（RFC 02 "Detaching is explicit"）。**root 的函数体本身也算 owned scope，在里面同步写 signal 会抛 `REACTIVE_WRITE_IN_OWNED_SCOPE`**（spike 验证）。初始值要通过 `createSignal(init)` 给；确实需要在里面写的内部状态用 `createSignal(v, { ownedWrite: true })`，只用于这种场景。事件回调、`await` 之后的写入不受限制（spike 验证：effect 的 apply 里写也可以）。 |
| 组件里 `.value`（Preact 会让读过的组件整体重渲染） | 在 JSX 表达式、memo 或 effect 的 compute 里调用 `get()` | Solid 的组件函数**只执行一次**。像 `Editor` 那样在函数体顶层做 `const shown = apps.apps.value.find(…)` 的写法，之后不会再更新，2.0 dev 下还会警告 `STRICT_READ_UNTRACKED`。要改成 `const shown = createMemo(() => …)`。 |
| `cond && <X/>` / `session.value ? <P/> : <h2/>` | `<Show when={session()} fallback={<h2/>}>{(s) => <P session={s()} />}</Show>` | 2.0 里控制流组件的函数 children 拿到的是 accessor（`MIGRATION.md` "Function children may receive accessors"）。 |
| `useEffect`/`useLayoutEffect` | `createEffect(compute, apply)`；挂载后执行的用 `onSettled` | `onMount` 已经改名为 `onSettled`。 |
| `useMemo(() => new IntersectionObserver(…))` + `useEffect(() => () => o.disconnect())` | 组件体里直接 `const o = new IntersectionObserver(…)`，再 `onCleanup(() => o.disconnect())` | 组件体只执行一次，不需要 memo。 |
| `useRef` + `ref={r}` | `let el!: HTMLInputElement` + `ref={el}`，或者 ref 回调 | 2.0 的 ref 回调**没有 owner**，不能在里面 `onCleanup`（`MIGRATION.md` "Ref callbacks"）。 |
| `render(<Editor/>, root)` | `render(() => <Editor/>, root)`，从 `@solidjs/web` import，返回 dispose | |
| `class`/`style={{ gridArea }}` | 照写 `class` 和对象形式的 `style`，属性名用 CSS 原名（`"grid-area"`） | `@solidjs/web` 的 `JSX.CSSProperties` 继承自 `csstype.PropertiesHyphen`，所以 `style` 对象要用连字符写法的 CSS 属性名（`types/jsx.d.ts`）；`classList` 并进了 `class`（`MIGRATION.md` "DOM"）。 |

### "先写后读"要逐处改

Preact 的写入是同步可见的，所以命令式的状态机代码可以写完就读。Solid 2.0 里这些地方会读到旧值：

- `undo-stack.ts` 的 `resolve()`：先 `conflict.value = undefined`、`from.value = from.value.slice(0, -1)`，再 `await move(done, undone)`，而 `move` 一开始就**同步**读 `from.value.at(-1)` 和 `conflict.value`。照搬到 2.0 会撤销错的 Group，或者直接 return。
- `pose-preview.ts`、`app-sessions.ts` 里同类的写完就读也要逐一检查。

两种改法：

1. 把权威状态放在普通 JS 变量里，signal 只作为对外暴露的投影：写的时候两边一起改，内部读普通变量。
2. 需要同步落地的那组写入用 `flush(() => { … })` 包起来。

`flush()` 会把所有待执行的 effect 提前跑掉，所以只在命令式边界上用。不要试图靠 `ownedWrite` 或 `untrack` 绕过这个问题。

## 7. 落地步骤清单（实现切片用）

1. `pnpm-workspace.yaml` catalog 加入以下条目，全部用精确版本：`solid-js: 2.0.3`、`"@solidjs/web": 2.0.3`、`"@solidjs/vite-plugin": 3.0.1`、`"@solidjs/testing-library": 1.0.0-rc.2`、`happy-dom: 21.0.4`；全部迁完后删掉 `preact` 和 `@preact/signals`。
2. `packages/editor/package.json`：`dependencies` 改成 `solid-js`、`@solidjs/web`；`devDependencies` 加上 `@solidjs/testing-library`。根 `package.json` 的 devDependencies 加上 `@solidjs/vite-plugin` 和 `happy-dom`，因为 `vitest.config.ts` 要 import 前者，而 vitest 要能从仓库根解析到环境包。
3. `packages/editor-electron`：`dependencies` 加上 `@solidjs/vite-plugin`；`editorPage()` 返回 `[pagePlugin, solid({ include: [<editor src>/**/*.tsx], performanceTracks: false, refresh: false })]`；`server.test.ts` 的预构建断言改成 `solid-js`、`@solidjs/web`；再加一条测试，断言 Game 模块的 transform 输出与不挂插件时相同（spike 里的同名测试可以直接搬过去）。
4. tsconfig：editor 和 editor-electron 改成 `jsx: preserve` + `jsxImportSource: @solidjs/web`。
5. `biome.json`：`linter.domains.solid: "recommended"`；在 `devDependencies` glob 和各 override 的排除列表里补上 `*.test.tsx`。
6. `vitest.config.ts`：新增 `editor` 项目（happy-dom、`plugins: [solid()]`、inline `@solidjs/testing-library`），`unit` 排除 `packages/editor/**`；`package.json` 的 `test` 脚本加上 `--project editor`。
7. 先迁逻辑模块：每个工厂函数包进 `createRoot` 并返回 `dispose`，处理好"先写后读"，测试改用 `flush()`。然后再迁组件，按 Dock 和信息架构的新设计重写，不逐行翻译。
8. 新 ADR：记录 Solid 2.0 的选择、Editor 包作为 ADR-0009 的例外（依赖 Solid 编译器）、更新 ADR-0026 里"第三方依赖 Preact 和 `@preact/signals`"这句话。

## 8. 主要的坑（按严重程度排序）

1. **Node 条件下 solid-js 解析到 server 构建，响应性全部失效，而且没有任何报错**，只是 effect 不执行、memo 不更新。在 `unit`（node）项目或裸 Node 里跑 Editor 的逻辑模块，就会这样悄悄出错。
2. **写入延迟可见**：从 Preact signals 机械替换过来的"先写后读"代码会读到旧值（见第 6 节的 `undo-stack.ts` 例子）。
3. **在 owned scope 里写会抛错**，`createRoot` 的函数体也算；**在 effect 的 apply 里创建 primitive 也会抛错**。Editor 现在"在 effect 里建 viewport 控制器"的结构必须改成在 memo 的 compute 里建。
4. **effect 里一个未捕获的错误会让整个页面的响应式系统停摆**（`REACTIVITY_HALTED`），所以 Errored 边界和 effect 的 `error` 处理是必需的。
5. **插件默认的 performance tracks 会注入 dev server 提供的每个 HTML 页面**，`include` 管不到它，必须 `performanceTracks: false`。不设 `include` 时，primitive 命名那一遍也会改写 Game 的 `.ts`。
6. 插件的 `optimizeDeps.include` 从 Project root 解析，外部 Project 下会打印解析失败的警告。要保证 Editor 源码显式 import `@solidjs/web`，冷启动预构建才能覆盖到。开启 refresh 之前，要确认 `solid-js/refresh` 也被预构建了。
7. `@solidjs/testing-library` 必须 inline，否则报 `Client-only API called on the server side`。
8. Biome 的 Solid 规则域不会自动开启；`*.test.tsx` 不在 devDependencies 的 glob 里。
9. 第三方 Solid UI 和 Dock 绑定很多还只支持 1.x，选库前先查 `peerDependencies`。
10. `createSignal(fn)` 是派生 signal，不是"初始值为函数"。存回调、存组件这类函数值时，创建和写入都要多包一层。

## Spike（只在本分支）

`packages/solid-spike/`（研究专用的临时包。为了让 `pnpm test` 保持全绿，`test/package-graph.test.ts` 加了一行，`test/plain-node-load.test.ts` 把它列进了 `browserOnly`）：

- `src/counter-state.ts`：在 `createRoot` 里创建的长寿状态，返回 `dispose`。
- `src/counter.tsx`：Solid 组件，用 `jsxImportSource: @solidjs/web`。
- `src/counter.test.tsx`：`@solidjs/testing-library` 渲染组件，点击后 `flush()`，断言 DOM 更新。
- `src/signals.test.ts`：13 个用例，覆盖 browser 构建确实被加载、写入延迟可见、effect 的 apply 时机和 cleanup、无 owner 的 memo、`untrack`、owned scope 里写入抛错和 `ownedWrite`、嵌套 root 归父 owner、effect 的 apply 里可以写、`await` 之后写入的可见时机、apply 里建 primitive 抛错、memo 的 compute 里建的 effect 随重跑清理、函数值 signal 的创建与写入写法。
- `src/dev-server.node.test.ts`：在 `test/editor-project` 上起 `icicle()` + 限定范围的 Solid 插件，验证 TSX 编译成 Solid DOM 代码、Game 模块的输出不变、performance tracks 默认会注入 Project 页面而关掉后不会、`solid` resolve 条件、包外页面的冷启动预构建包含 `solid-js` 和 `@solidjs/web`。
- 根 `vitest.config.ts` 新增 `solid-spike`（happy-dom + 插件）和 `solid-spike-node` 两个项目。

复现：

```sh
pnpm install
pnpm vitest run --project solid-spike --project solid-spike-node   # 3 个文件、19 个用例全部通过
pnpm typecheck                                                       # tsc -b 通过
pnpm check                                                           # Biome 通过
pnpm test                                                            # unit + gpu-node 155 个文件全部通过
```
