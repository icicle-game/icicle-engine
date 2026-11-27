# 调研：TS 7 / Node 24 / Vite 8 / Biome / Electron 打包下的 TC39 标准装饰器工具链与加载方案

- 问题来源：issue #524（地图 #523）
- 调研日期：2026-11-27
- 方法：查核一手来源（TC39 官方会议纪要与提案仓库、Oxc/Rolldown/TypeScript 源码与 issue、npm 包元数据），并在本机仓库真实环境执行端到端实测（见 §7 实验记录）。
- 实验环境：Linux x86-64、Node `v24.20.0`（V8 `13.6.233.17-node.53`）、pnpm `12.21.0`、TypeScript `7.0.2`（原生 Go 版）、Vite `8.3.8` / Rolldown `1.2.19`（Oxc `0.156.0`）、Vitest `5.1.1`、Playwright `1.65.1`（HeadlessChrome `159.0.8154.6`）、Electron `45.4.1`（Node `24.22.3` / V8 `15.6.75.57` / Chrome `156.0.8078.100`）、Biome `2.6.8`。
- 标记约定：`[Sn]` = 一手来源（§8），`[En]` = 本机实测（§7）。

---

## TL;DR（核心结论与决策依据）

1. **标准与引擎现实（最关键风险）**：2026-05 TC39 会议已将 **Decorators** 与 **Decorator Metadata** 两个提案从 Stage 3 **降级回 Stage 2.7**，V8、SpiderMonkey、JavaScriptCore 三大 JS 引擎均已暂停原生实现 [S1][S2][S3]。因此：
   - Node `24.20.0`、Chromium `159`、Electron `45.4.1` **均无可用的原生装饰器执行支持**，且 `Symbol.metadata` 均为 `undefined` [E1][E2]；
   - Vite `8.3.8` / Rolldown `1.2.19`（Oxc `0.156.0`）乃至 npm 最新 `oxc-transform@0.160.0` **均不支持转译 TC39 标准装饰器**，会原样透传 `@decorator` 导致运行时直接 `SyntaxError`（`oxc-project/oxc#9170` 仍为 open）[S4][E3]。
   - **架构含义**：采用 `@decorator` **不是**“短期过渡到引擎原生支持”，而是要求在可预见未来持续维护 **Node 侧（`registerHooks`）+ Vite/Vitest 侧** 双端转译层。
2. **技术可行性与最小成本（若采纳 `@decorator`）**：工程上完全可行，最小成本方案为 **`@swc/core`（`1.16.22`，`decoratorVersion: "2023-11"`）统一承担 Node `registerHooks` 与 Vite/Vitest 插件转译** [E5][E6][E7][E8]：
   - **TypeScript `7.0.2`（`tsc -b`）**：与 `isolatedDeclarations: true`、`erasableSyntaxOnly: true`、`exactOptionalPropertyTypes: true` 均兼容，只需在 `tsconfig.base.json` 的 `lib` 中加入 `"esnext.decorators"` [S5][E4]。
   - **Biome `2.6.8`**：解析、格式化与全部 lint 规则（含 `noUnusedImports`、`noUnusedPrivateClassMembers`）开箱通过，零配置改动 [E9]。
   - **Node `24.20` + `worker_threads`**：基于 `node:module` 的同步 `registerHooks` + 懒加载 `@swc/core` + 精准预过滤（全仓 300 个非测试源文件 **0% 误报**）：冷启动仅增 **+4.2 ~ +5.4 ms**，单文件转译 **0.68 ms**（比 Babel 快 **15×**），4 个并行 Task Pool Worker 冷启动 **107.3 ms**，`process.setSourceMapsEnabled(true)` + 内联 Source Map 在主线程与两跳 Worker 中报错行号 **100% 精确还原** [E5][E6]。
   - **Vite `8.3.8` / Vitest `5.1.1`**：在 `@icicle-engine/vite` 与 `vitest.config.ts` 中加入约 20 行 SWC Vite 插件（`enforce: "pre"`、仅匹配 `.ts` 避开 Solid `.tsx`），实测 Vite dev + Chromium、Rolldown 生产构建（与 `icicle()` 的 `oneModuleGraph` 兼容）以及 Vitest `unit` / `gpu-node` / `editor` / `browser` 全部通过 [E7][E8]。
   - **Electron 打包产物（`package-editor.ts`）**：增加 **+10.5 MiB（Linux x64）** / **+9.5 MiB（Windows x64）** 未压缩体积（4 个包，`.node` 原生绑定通过 `isX64Module` 校验，无需放开 `allowBuilds`）[S7][E5]。
   - **ADR-0009 影响**：裸 `node -e "await import('@icicle-engine/core')"` 将无法加载含 `@` 语法的源码，必须带 `--import <hook>`（影响 `test/plain-node-load.test.ts` 与外部裸 Node 调用）；而 CLI、MCP、Node Host、Task Pool Worker 与 Electron dev server 可通过入口自举 + `Worker` `execArgv` 做到用户侧零感知。
3. **两条路线对照（供地图 #523 裁决）**：
   - **路线 A（修订 ADR-0009，采纳 TC39 标准 `@decorator` + `@swc/core`）**：保留无构建、源码直出、低延迟（+5 ms / 0.68 ms/file）与精确堆栈；代价是新增 10 MiB 跨平台原生依赖、需在 Node + Vite 两端维护转译钩子、丧失裸 `node` 零参数直接 `import` 引擎源码的能力，并承担 TC39 Stage 2.7 规范演进风险。
   - **路线 B（严守 ADR-0009，回退无 `@` 声明式写法）**：裸 Node 24、Vite 8/Oxc、Vitest 5、Chromium 159、Electron 45 零额外依赖、零转译层、零规范降级风险；代价是放弃 `@decorator` 语法糖。

---

## 1. TC39 标准与 JS 运行时原生现状

2026-05-19 TC39 会议正式达成共识，将 **Decorators**（`tc39/proposal-decorators`）与 **Decorator Metadata**（`tc39/proposal-decorator-metadata`）从 Stage 3 **降级至 Stage 2.7** [S1][S2][S3]。三大引擎在会议纪要中的明确表态 [S1]：

| 引擎 | 2026-05 纪要表态 | 当前仓库实测表现 [E1][E2] |
|---|---|---|
| **V8**（Node / Chrome / Electron） | 发现若干规范 bug 且 Test262 覆盖不足、性能尚不及 Babel 转译，**已暂停实现（halted）** | Node `24.20.0`（V8 `13.6`）、HeadlessChrome `159`、Electron `45.4.1`（Node `24.22.3` / V8 `15.6` / Chrome `156`）均对 `@cls` 报 `SyntaxError: Invalid or unexpected token`；`Symbol.metadata === undefined` |
| **SpiderMonkey**（Firefox） | 部分实现存在计算属性名 bug，**在其它引擎率先发布前无重启计划** | — |
| **JavaScriptCore**（Safari） | 无显著在研实现，**在其它引擎率先发布前无重启计划** | — |

Node `24.20.0` 全部相关内置开关实测结果 [E1]：

| 调用方式 | 含 `@cls class` 的 `.js` / `.ts` 结果 | 说明 |
|---|---|---|
| `node file.js` / `node file.ts`（默认 type stripping） | `SyntaxError: Invalid or unexpected token` | Node 24 的 Amaro（SWC-WASM）只擦除类型，不降级装饰器 |
| `node --experimental-transform-types file.ts` | `SyntaxError: Invalid or unexpected token` | 仅转换 TS 专属语法（enum/namespace/参数属性），不转译标准装饰器 |
| `node --js-decorators file.mjs` / `.ts` | `SyntaxError: Invalid or unexpected token` | V8 `--v8-options` 中虽列出 `--js-decorators (in progress / experimental)`，在 Node 24.20 的 V8 13.6 中无法解析类装饰器 |

---

## 2. TypeScript 7.0.2（`tsc -b`）兼容性与边界

针对仓库 `tsconfig.base.json`（`target: "es2024"`、`lib: ["es2024", "dom", "dom.iterable"]`、`strict: true`、`exactOptionalPropertyTypes: true`、`verbatimModuleSyntax: true`、`erasableSyntaxOnly: true`、`isolatedDeclarations: true`）实测结果 [E4][S5]：

### 2.1 与各编译选项的精确交互

| 检查项 | 实测结果 | 精确行为与约束 |
|---|---|---|
| `erasableSyntaxOnly: true` | **通过** | Stage 3 装饰器（类、方法、字段、getter/setter、`accessor`）被视为 ECMAScript 语法而非 TS 专属语法，不触发 `TS1294`。 |
| `isolatedDeclarations: true` | **通过（同普通成员规则）** | 装饰器本身不影响 `.d.ts` 输出（`.d.ts` 中装饰器会被剥离，保留 `accessor`）。无注解的字面量初始化字段/accessor（如 `@field inferred = 1;`、`@acc accessor a = "hi";`）及明确标注返回类型的装饰器工厂均可通过；非字面量表达式字段（`@field x = 1 + 2;` → `TS9012`）和无返回类型方法（`@method m(v: number) { return v + 1; }` → `TS9013`）需显式注解，与普通类一致。 |
| `exactOptionalPropertyTypes: true` | **通过（严格区分 `T` 与 `T \| undefined`）** | `@dec opt?: number;` 的上下文类型为 `ClassFieldDecoratorContext<This, number \| undefined>`。若字段装饰器约束为 `ClassFieldDecoratorContext<This, number>`，会准确报 `TS1240`（`number \| undefined` 不可赋给 `number`）；可空/可选字段装饰器需显式接受 `Value \| undefined` 或使用泛型 `Value`。 |
| 导出语法与装饰器位置 | **均通过** | `@cls export class A {}`、`export @cls class B {}`、`@cls export default class C {}`、堆叠装饰器、静态成员、私有 `#field` 全部合法通过。 |
| `ctx.metadata` 与 `Symbol.metadata` | **默认配置报错，需补 `lib`** | 当前 `tsconfig.base.json` 未包含 `"esnext.decorators"`：读 `ctx.metadata.x` 触发 `TS18048: 'ctx.metadata' is possibly 'undefined'`，读 `Cls[Symbol.metadata]` 触发 `TS2550`（`SymbolConstructor` 上无 `metadata`）。原因见 TS `7.0.2` 内置 `lib.decorators.d.ts` [S5]：`type DecoratorMetadata = typeof globalThis extends { Symbol: { readonly metadata: symbol } } ? DecoratorMetadataObject : DecoratorMetadataObject \| undefined`。**在 `lib` 加入 `"esnext.decorators"` 后两项错误全部消除**。 |
| 装饰器修改类的静态类型 | **不支持（语言硬限制）** | 即使类装饰器返回 `T & { readonly id: string }`，TS 7.0.2 仍按原类定义检查静态类型（访问 `Edge.id` 报 `TS2339`）。若原型设计需要装饰器向外部暴露强类型元数据/句柄，不能指望装饰器改写类自身类型，必须借助显式类型或辅助提取函数（如 `componentOf(MyComp)`）。 |

### 2.2 对比参考：TS 7.0.2 的 Legacy `experimentalDecorators` 与 JS API

- **Legacy 装饰器现状**：TS `7.0.2` 仍完整支持 `experimentalDecorators: true` 与 `emitDecoratorMetadata: true`，在实测中能正常产出 `__decorate` / `__metadata("design:type", ...)` [E4]。令人意外的是，实测 `experimentalDecorators: true` + `erasableSyntaxOnly: true` 在**不使用参数属性**（`constructor(@param public x: number)` 会触发 `TS1294`）时不会报错；但 Legacy 装饰器属于非标准旧语义、依赖 `Reflect.metadata` 运行时元数据且不具备 `accessor` / `ClassFieldDecoratorContext` 的类型安全上下文，**不建议选用**。
- **TS 7 无编程转译 API**：实测 `import("typescript")` 在 TS `7.0.2`（原生 Go 二进制）中仅导出 `['version', 'versionMajorMinor']`，**不存在 `ts.transpileModule`** [E4]——与 ADR-0009 的既有判断一致，无法借 TypeScript 本身做 Node 运行时转译。

---

## 3. Node 24.20、转译器选型与 `worker_threads` 实测（ADR-0009 核心瓶颈）

### 3.1 候选转译器对比（全部本机实测 [E3][E5][E6]）

在独立 scratch 目录安装各候选转译器，以覆盖 `class` / `field` / `accessor` / `method` / `getter` / `addInitializer` / `Symbol.metadata`（含子类原型继承）/ `export @cls class` 的完整 TC39 Stage 3 测试用例实测：

| 候选方案 | 版本 | Stage 3 / 2023-11 完整度 | `transformSync` 单文件耗时（100 次均值） | 冷启动 `node --import`（plain / decorated，中位数） | 4 并行 Worker 启动耗时 | 依赖体积（Linux x64 / Win x64，含传递依赖） | 原生二进制 / `package-editor.ts` 兼容 |
|---|---|---|---|---|---|---|---|
| 裸 Node `24.20`（参照） | `24.20.0` | **不支持** | — | `44.6 ms` / 报错 | — | `0` | — |
| `rolldown` / `oxc-transform` | `1.2.19`（Oxc `0.156`）/ `0.160.0` | **不支持**（原样透传 `@`） | — | — | — | 已内置 / `9.40 MiB` | — |
| **`@swc/core`**（`decoratorVersion: "2023-11"`） | `1.16.22` | **全部通过** | **`0.682 ms`** | 懒加载：**`50.0 ms` / `48.8 ms`**（+4.2~5.4 ms） | **`107.3 ms`** | **`10.48 MiB`（4 包）** / **`~9.5 MiB`** | `.node`（ELF x64 / PE32+ AMD64），**通过 `isX64Module`**；无需 `allowBuilds` |
| `esbuild` | `0.28.2` | **全部通过** | `2.377 ms` | `58.4 ms` / `72.8 ms`（+13.8~28.2 ms） | `115.2 ms`（每 Worker 另起 Go 子进程） | `11.04 MiB`（2 包） / `~11.3 MiB` | 独立可执行文件（非 `.node`）；`transformSync` 依赖长驻子进程 IPC，Task Pool Worker 终止时存在子进程开销与生命周期风险 |
| `@babel/core` + `proposal-decorators` + `transform-typescript` | `7.29.13` / `7.29.7` / `7.29.15` | **全部通过** | `10.187 ms`（慢 15×） | `154.2 ms` / `198.6 ms`（+110~154 ms） | `247.9 ms` | `10.36 MiB`（50 包） / 同左（纯 JS） | 纯 JS 零原生绑定，但冷启动与每文件耗时均显著偏高 |

> 注：npm 上 `@babel/core` 已发布 `8.1.3`、`@babel/plugin-proposal-decorators` `8.0.2`，同为纯 JS 架构，仍存在数十个 AST/helper 包加载与解析开销；`@swc/core` 不仅单文件转译快 15 倍、包数仅 4 个，且在懒加载模式下未命中 `@` 时冷启动增量仅 `+5 ms`（命中 `@` 时 `48.8 ms` 甚至略快于触发 Node 内置 Amaro WASM 剥离的 `50.0 ms`）。

### 3.2 关键技术细节与实测踩坑

1. **`Symbol.metadata` 符号一致性陷阱（必防）** [E5]：
   - SWC（`2023-11`）、esbuild（`0.28.2`）和 Babel（`7.29`）在降级代码里**一致**使用 `Symbol.metadata || Symbol.for("Symbol.metadata")` 作为元数据键。
   - 若运行时先用 `Symbol.for("Symbol.metadata")` 完成了某个模块的类求值，之后再把 `Symbol.metadata` 赋值为非全局 `Symbol("Symbol.metadata")`，会导致读取 `Cls[Symbol.metadata]` 返回 `undefined` / `null`！
   - **唯一安全做法**：统一约定读取键为 `Symbol.metadata ?? Symbol.for("Symbol.metadata")`；若要 polyfill `Symbol.metadata`，**必须**使用 `Symbol.for("Symbol.metadata")`。
2. **精准预过滤消除误报** [E6]：
   - 通用文档常建议用 `code.includes("@")` 过滤文件，但在本仓（所有包均在 `@icicle-engine/*` scope 下且含 JSDoc `@param`、WGSL `@group/@binding`），实测全仓 300 个非测试 `.ts`/`.tsx` 源文件中 **`221 / 300`（73.7%）** 含 `@` 字符！
   - 改用 `source.includes("class") && /(?:^|[\r\n;{])\s*(?:export\s+(?:default\s+)?)?@[A-Za-z_$]/.test(source)` 后，全仓 300 个现有非测试文件误报率降至 **`0 / 300`（0.0%）**；即便未来某文件同时含 `class` 和行首 `@vertex` WGSL 模板字符串，交给 SWC 也会被原样按合法 TS 字符串解析，安全无副作用。
3. **Source Map 与报错堆栈行号保真** [E6]：
   - 在 `registerHooks` 的 `load()` 钩子中通过 `sourceMaps: "inline"` 内联 Source Map，并在钩子初始化时调用 `process.setSourceMapsEnabled(true)`（无需用户在命令行追加 `--enable-source-maps`）。
   - 实测 SWC / esbuild / Babel 在主线程与两跳 `worker_threads`（`main` → `parent-worker.js` → `child-worker.ts`）中抛出的异常堆栈**全部精确指向原始 `.ts` 第 18 行第 11 列**（`decorated.ts:18:11`）。
4. **`@swc/core` 边缘 TS 语法兼容** [E6]：
   - 实测 SWC `1.16.22`（`target: "es2024"`, `decoratorVersion: "2023-11"`, `useDefineForClassFields: true`）正确处理：`import type` 擦除、`declare` 字段不生成实例属性、`#private` 私有字段装饰器、静态方法装饰器、`static {}` 静态块、`satisfies` 运算符，且完整保留 `import.meta.url`（确保 `packages/vite` 的 `oneModuleGraph` 与 Plugin 模块地址机制不受破坏）。
5. **无需放开 pnpm `allowBuilds`** [E6]：
   - 核查 `@swc/core/postinstall.js` 源码确认：其 `postinstall` 仅在平台对应的 `optionalDependencies` 原生包未安装时才尝试回退安装 `@swc/wasm`。在仓库 `pnpm-workspace.yaml` 仅允许 `webgpu: true`、`@swc/core` 构建脚本被忽略的条件下，实测 Linux x64 正常运行。

### 3.3 `registerHooks` 与 `worker_threads` 传播机制及全仓入口影响

实测 Node `24.20.0` 下 `node:module` `registerHooks` 的线程传播行为 [E6]：

- **仅在主线程 `import "./hook.mjs"`（编程式调用 `registerHooks`）**：**不会**传播给之后创建的 `new Worker(...)`（子线程直接报 `SyntaxError: Invalid or unexpected token`）。
- **通过 `node --import ./hook.mjs` 或 `new Worker(url, { execArgv: [...process.execArgv, "--import", hookUrl] })`**：**自动沿整条 Worker 链传播**，实测 `main` → `task-parent.js` → `task-worker.ts` 两跳链全部自动生效且堆栈行号准确。

逐一核查仓库所有 Node 运行入口与打包链路 [S6][S7]：

| 模块 / 入口 | 当前加载方式 | 采用 `@decorator` 后的影响与改造点 |
|---|---|---|
| `packages/cli/src/bin.ts` | 静态 `import { main } from "./cli.ts"` | 改为首行 `import` 注册钩子后动态 `await import("./cli.ts")`（与 `server-process.ts` 同模式）；用户执行 `node packages/cli/src/bin.ts` **无需任何额外参数**。 |
| `packages/mcp/src/bin.ts` | 静态 import `@icicle-engine/cli` 与 `./mcp.ts` | 同上，首行注册钩子后动态 import；`icicle-mcp` 命令零改动。 |
| `packages/host-node/src/node-host.ts` & `task-parent.js` | `startParent()` 创建 `new Worker("./task-parent.js")`，后者再创建 `new Worker("./task-worker.ts")`（继承 `process.execArgv`） | `startParent()` 给 `execArgv` 追加 `--import <hookUrl>`（若尚未存在）；这样即便从 Vitest 单测（如 `parallel.test.ts`）或未传 `--import` 的 Node 脚本启动 Node Host，所有 Task Pool Worker（`packages/core/src/task-worker.ts`）也能无感加载带装饰器的引擎包与 Game 模块。 |
| `packages/core/src/task-worker.ts` | 宿主无关纯逻辑，通过 `importPlugin()` 加载 Plugin 模块 | **零改动**（继续保持 `core` 只依赖 `smol-toml` 的包依赖约束，`test/package-graph.test.ts` 不破）。 |
| `packages/editor-electron/src/electron-main.ts` & `server-process.ts` & `engine-hooks.ts` | `electron-main.ts` 仅 `import type` 引用 `@icicle-engine/core`；`utilityProcess.fork(serverProcess)` 启动 dev server（注意 **Electron `utilityProcess` 忽略 `--import`**），`server-process.ts` 首行 `import "./engine-hooks.ts"` 后动态 `await import("./server.ts")` | 在 `engine-hooks.ts` 现有的 `resolve` 钩子旁增加同一个 `load` 钩子即可，保证 Electron `utilityProcess` 正常加载 `@icicle-engine/core` 与 `@icicle-engine/vite`。 |
| `packages/editor-electron/scripts/package-editor.ts` | `pnpm install --prod --os=${platform} --cpu=x64`（`linux` 与 `win32` 双平台），`nativeProblems()` 校验全部 `.node` 为目标平台 x86-64 ELF/PE32+ | `@swc/core` 成为生产依赖（经 `@icicle-engine/vite` 或独立薄 loader 包进入 `resources/app/node_modules/`），体积增加 Linux `+10.5 MiB` / Windows `+9.5 MiB`；建议在 `requiredBindings` 中补充 `swc` 绑定校验。 |
| `test/plain-node-load.test.ts` 与 `packages/physics-jolt/src/*.test.ts` | 裸 `node --input-type=module --eval "await import('@icicle-engine/...')"`; `physics-jolt` 两个单测直接 `new Worker(fixture)` | **ADR-0009 修订边界**：若引擎包源码含 `@decorator`，`plain-node-load.test.ts` 必须改为带 `--import <hook>` 验证加载；`physics-jolt` 直接创建的测试 Worker 也需传 `execArgv` 或改用 `nodeHost()`。 |

---

## 4. Vite 8 / Rolldown、Vitest 5 与 Biome 2.6 实测

### 4.1 Vite 8.3.8 & Rolldown 1.2.19（含 `packages/vite`）

- **开箱表现**：实测 `vite.transformWithOxc`、`rolldown/experimental` 的 `transformSync` 以及 Vite `8.3.8` dev server 默认对 Stage 3 装饰器**完全不转译**，输出代码仍含 `export @cls class Foo { @field x = 21; ... }` [E3][E7]。这是 Oxc 尚未实现 `oxc-project/oxc#9170` 的已知限制 [S4]（Oxc 仅实现了 `decorator: { legacy: true }`）。
- **最小插件方案与实测**：编写约 20 行 Vite 插件（`enforce: "pre"`、`transform.filter.id: /\.[cm]?ts$/`、预过滤 `code.includes("class") && decRe.test(code)`、调用 `swc.transformSync` 的 `decoratorVersion: "2023-11"`）[E7][E8]：
  - Vite 8 dev server + Playwright Chromium `159` 实际运行：`@cls` / `@field` / `@acc accessor` 与 `Symbol.metadata` 均返回预期结果 [E7]；
  - Vite 8 生产构建（Rolldown 打包）：无残留 `@` 语法，产物正常 [E7]；
  - 与 `packages/vite` 的 `icicle()` 插件（同样 `enforce: "pre"`，且其 `oneModuleGraph` 重写 `import.meta.url`）联调：实测 `[icicle(), stage3Decorators()]` 与 `[stage3Decorators(), icicle()]` **两种插件顺序**均正确生成多 chunk 且保留 `new URL(...)` 重写，无冲突 [E8]；
  - 将该插件内置进 `packages/vite` 的 `icicle()`（返回 `Plugin[]`）后，所有 `examples/*`、Project Template 以及 Editor dev server（`packages/editor-electron/src/server.ts`）均可自动生效，用户项目零额外配置。

### 4.2 Vitest 5.1.1（全测试层）

- **开箱表现**：`vitest run`（`unit` 项目）直接失败：`SyntaxError: Invalid or unexpected token` [E3]。
- **加上上述 SWC Vite 插件后实测** [E8]：
  - `unit`（Node）：通过；
  - `gpu-node`（Node forks）：通过；
  - `editor`（`happy-dom` + `@solidjs/vite-plugin`）：通过（因插件仅匹配 `/\.[cm]?ts$/`，完全不干扰 SolidJS 的 `.tsx` 编译）；
  - `browser`（Playwright Chromium `159`）：通过；
  - `electron` / `artifact`：测试驱动进程运行在 Vitest `node` 环境下走同一插件，而被测 Electron 主进程/dev server 走 `engine-hooks.ts` + `icicle()` 插件，链路闭合。

### 4.3 Biome 2.6.8

在仓库 `biome.json` 全部规则下实测 [E9]：

- **语法解析与格式化**：完整支持 `@cls export class`、`export @cls class`、堆叠装饰器（`@cls("a")\n@cls("b")`）、`@field`、`@field #priv`、`@acc accessor`、`@method`。注意格式化风格差异：`@cls\nexport class A` 保持紧凑两行，而 `export @cls class B` 会被格式化为三行 `export\n@cls\nclass B`——团队编码规范应统一推荐 **`@dec` 写在 `export` 之前**。
- **Lint 规则兼容性**：`noUnusedImports` 正确识别装饰器引用为已使用；`noUnusedPrivateClassMembers` 正确识别被装饰的私有成员；`useImportType`、`noExplicitAny` 等均无误报。**Biome 侧零配置改动**。

---

## 5. 发布构建前瞻：Oxc `isolatedDeclarations` 生成 `.d.ts`

ADR-0009 规划在发布 npm 包时使用 `tsdown` + Oxc 生成 `.d.ts`。针对含类/字段/方法/getter/setter/accessor 装饰器的同一份源码，对比 `tsc 7.0.2`、`rolldown@1.2.19`（Oxc `0.156.0`）与 `oxc-transform@0.160.0` 的 `isolatedDeclarationSync` 输出 [E4][E5]：

| 源码写法 | `tsc 7.0.2` 输出 | `rolldown@1.2.19`（Oxc `0.156`）输出 | `oxc-transform@0.160.0` 输出 |
|---|---|---|---|
| `@field x: number = 1;` | `x: number;` | `x: number;` | `x: number;` |
| `@field inferred = 1;` | `inferred: number;` | `inferred: number;` | `inferred: number;` |
| `@acc accessor label: string = "hi";` | `accessor label: string;` | `accessor label: string;` | `accessor label: string;` |
| `@acc accessor labelInferred = "hi";`（**无显式类型**） | `accessor labelInferred: string;` | **`accessor labelInferred;`（静默丢失类型且无报错！）** | `accessor labelInferred: string;`（已修复） |
| 各类装饰器剥离 & `export @cls class` | 正常剥离，输出 `export declare class` | 正常剥离，输出 `export declare class` | 正常剥离，输出 `export declare class` |

**结论**：Oxc `.d.ts` 生成与 Stage 3 装饰器整体兼容，仅需注意：**在 Oxc `0.156` 中无显式类型的 `accessor` 存在静默丢类型 bug**（Oxc `0.160` 已修复）。约定所有 `accessor` 显式写类型注解（或发布时使用 Oxc ≥ `0.160` 的 `tsdown`）即可彻底规避。

---

## 6. 两种架构方案的成本与风险对照（供地图 #523 决策）

| 维度 | 方案 A：修订 ADR-0009，采纳 TC39 `@decorator` + `@swc/core` | 方案 B：严守 ADR-0009，采用无 `@` 声明式写法 |
|---|---|---|
| **开发期零构建（源码直出）** | 保持（无 watch build / dist） | 保持 |
| **裸 `node` 零参数加载引擎包** | **打破**（需 `--import <hook>`；CLI/MCP/Node Host/Editor 可自举隐藏） | **完全保持** |
| **新增生产依赖与 Editor 体积** | `@swc/core`（4 包，Linux `+10.5 MiB` / Win `+9.5 MiB`） | **0** |
| **运行性能影响** | 冷启动 `+4~5 ms`，单文件转译 `0.68 ms`，热路径（ECS Step）`0` 影响 | **0** |
| **堆栈/调试保真度** | 内联 Source Map + `setSourceMapsEnabled(true)`，行号 100% 精确 | 原生精确 |
| **类型表达能力（TS 7）** | 装饰器**无法**改变类静态类型；字段类型靠类体手写；需加 `lib: ["esnext.decorators"]` | 纯 TS 表达式/类可自由推导和携带静态泛型类型 |
| **标准长期风险** | **中高**：TC39 已降级至 Stage 2.7，三大引擎停工、Oxc 未定排期，转译层将长期常驻 | **无** |

---

## 7. 本机实验记录

所有实验均在独立 scratch 目录执行，未污染仓库依赖与锁文件。

- **[E1] Node `24.20.0` 原生与开关探测**：分别对含 `@cls class` 的 `.js`/`.ts` 运行 `node`、`node --experimental-transform-types`、`node --js-decorators`，三者均报 `SyntaxError: Invalid or unexpected token`；`typeof Symbol.metadata === "undefined"`。
- **[E2] Chromium `159` 与 Electron `45.4.1` 探测**：通过 Playwright 启动 HeadlessChrome `159.0.8154.6`，`new Function("@cls class A {}")` 报 `SyntaxError`，`typeof Symbol.metadata === "undefined"`；通过 `ELECTRON_RUN_AS_NODE=1` 探测 `electron@45.4.1`（Node `24.22.3` / V8 `15.6.75.57` / Chrome `156.0.8078.100`），确认支持 `node:module` `registerHooks`，`typeof Symbol.metadata === "undefined"`。
- **[E3] Vite `8.3.8` / Rolldown `1.2.19` / `oxc-transform@0.160.0` / Vitest `5.1.1` 开箱实测**：`vite.transformWithOxc`（默认、`target: "es2024"`、`target: "es2022"`、`decorator: { legacy: false }`）、`rolldown/experimental.transformSync` 及 `oxc-transform@0.160.0` 均原样透传 `@cls` / `@field`；仅 `decorator: { legacy: true }` 会转译为旧版 `_decorate`。Vitest `5.1.1` `unit` 项目直接运行含 `@cls` 的测试文件报 `SyntaxError: Invalid or unexpected token`。
- **[E4] TypeScript `7.0.2` 完整矩阵实测**：基于仓库 `tsconfig.base.json` 实测所有装饰器种类、`isolatedDeclarations`、`erasableSyntaxOnly`、`exactOptionalPropertyTypes`、`export @cls class`、`lib: ["esnext.decorators"]`、静态类型不可变、`experimentalDecorators` + `emitDecoratorMetadata`，并核实 `import("typescript")` 仅导出 `version` / `versionMajorMinor`；同时对比 `tsc 7.0.2` 与 `rolldown@1.2.19` 的 `.d.ts` 输出，发现 Oxc `0.156` 在无注解 `accessor` 上的静默丢类型问题。
- **[E5] 四款转译器一致性与性能基准**：在独立 scratch 目录安装 `@swc/core@1.16.22`、`esbuild@0.28.2`、`@babel/core@7.29.13`（含 `proposal-decorators@7.29.7`、`transform-typescript@7.29.15`）、`oxc-transform@0.160.0`，实测 100 次 `transformSync` 均值、完整 Stage 3 + `Symbol.metadata` 继承语义、闭包体积与 `oxc-transform@0.160.0` 的 `isolatedDeclarationSync`。
- **[E6] `registerHooks` + `worker_threads` + Source Map + 预过滤实测**：验证编程式 `registerHooks` 不传播至子 Worker，验证 `--import` 与 `new Worker(..., { execArgv })` 沿两跳 Worker 链完整传播且 `process.setSourceMapsEnabled(true)` 精确还原 `decorated.ts:18:11`；6 次取中位数测得冷启动延迟；4 并行 Worker 实测启动耗时；扫描仓库全部 300 个非测试 `.ts`/`.tsx` 源文件对比预过滤误报率。
- **[E7] Vite `8.3.8` + SWC 插件 + Chromium + Rolldown Build 实测**：在 Vite 8 dev server 中挂载 ~20 行 SWC 插件，Playwright Chromium 实际执行 `@cls`/`@field`/`@acc accessor` 返回 `{ hp: 100, mp: 11, meta: { field: "hp", tag: "player" } }`；`vite.build` 产物 4628 B 无残留 `@`。
- **[E8] Vitest `5.1.1` 四项目联调 & `icicle()` `oneModuleGraph` 交互实测**：临时配置运行 `unit` / `gpu-node` / `editor` / `browser` 四个项目（4/4 通过，总计 533 ms）；分别以 `[icicle(), stage3Decorators()]` 与 `[stage3Decorators(), icicle()]` 构建含 `@cls` 与 `import.meta.url` 的模块，均正确生成多 chunk 且保留 `new URL(...)`。
- **[E9] Biome `2.6.8` 实测**：在仓库内以 `./biome.json` 检查含堆叠装饰器、外部导入装饰器、`@field #priv`、`@acc accessor`、`@cls export class` 与 `export @cls class` 的临时文件，除 import 排序与 `export @cls` 换行外零报错，测试完毕即刻清理临时文件。

---

## 8. 一手来源列表

- **[S1]** TC39 2026-05-19 会议官方纪要（Decorators 与 Decorator Metadata 降级为 Stage 2.7，V8 / SpiderMonkey / JavaScriptCore 引擎状态）：`https://github.com/tc39/notes/blob/HEAD/meetings/2026-05/may-19.md#decorators-for-stage-27`
- **[S2]** TC39 官方提案表（`Decorators` 与 `Decorator Metadata` 均列于 Stage 2.7）：`https://github.com/tc39/proposals/blob/main/README.md`
- **[S3]** `tc39/proposal-decorators` PR #578（`doc: Update readme to set stage to 2.7`，2026-07 合并）：`https://github.com/tc39/proposal-decorators/pull/578`
- **[S4]** Oxc 官方追踪 issue #9170（`transformer: ecma decorators`，截至 2026-11 仍为 open）：`https://github.com/oxc-project/oxc/issues/9170`
- **[S5]** TypeScript `7.0.2` 内置类型库：`@typescript/typescript-linux-x64@7.0.2/lib/lib.decorators.d.ts` 与 `lib.esnext.decorators.d.ts`
- **[S6]** 仓库现有 ADR 与加载/Worker 实现：`docs/adr/0009-source-first-plain-node-loadable.md`、`packages/host-node/src/node-host.ts`、`packages/host-node/src/task-parent.js`、`packages/core/src/task-worker.ts`、`packages/editor-electron/src/engine-hooks.ts`、`packages/editor-electron/src/server-process.ts`、`packages/vite/src/index.ts`、`test/plain-node-load.test.ts`
- **[S7]** 仓库 Electron 双平台打包与依赖约束：`packages/editor-electron/scripts/package-editor.ts`、`test/package-graph.test.ts`、`pnpm-workspace.yaml`；以及 npm registry 元数据（`@swc/core@1.16.22`、`@swc/core-linux-x64-gnu`、`@swc/core-win32-x64-msvc`、`esbuild@0.28.2`、`@babel/core@7.29.13`/`8.1.3`、`oxc-transform@0.160.0`）
