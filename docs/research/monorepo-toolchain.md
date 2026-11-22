# 研究：pnpm + Biome + TypeScript 引擎单仓工具链（2026-11）

- 问题来源：issue #8（地图 #1）
- 调研日期：2026-11-22
- 方法：查一手来源（官方 changelog、文档、npm registry 元数据、包 tarball 内容、GitHub API），并在本机 scratch 目录**把推荐脚手架实际装起来跑了一遍**（见 §9 实验记录）。
- 实验环境：Linux、Node v24.20.0、Intel Arc B580（Mesa 26.0.8 Vulkan，`xe-2hpg`）、Mesa lavapipe 已装。
- 标记约定：`[Sn]` = 来源（文末列表），`[En]` = 本机实验（§9），**[未验证]** = 没有一手证据或没实测。

---

## TL;DR：推荐脚手架

### 版本（2026-11-22 的 npm `latest`，[S7]）

| 工具 | 版本 | 备注 |
|---|---|---|
| Node.js | 24.x（本机 24.20.0） | 24 已于 2026-10-20 进入 Maintenance LTS，26 已于 2026-10-28 成为 Active LTS [S35]。先用 24，换 26 只需改 `devEngines.runtime` |
| pnpm | **12.21.0** | 12.0.0 发布于 2026-08-26；`next-12` 是 12.22.0 [S7]。本机 10.33.2 太旧，要升级 |
| Biome | **2.6.8** | lint + format + import 排序，用一个工具搞定 |
| TypeScript | **7.0.2**（原生 Go 版） | 7.1 还在 beta（`7.1.0-beta`）[S7][S15] |
| Vitest | **5.1.1** + `@vitest/browser-playwright` 5.1.1 | 要求 Node ≥22.12、Vite ≥6.4 [S18] |
| Playwright | **1.65.1**（chrome-headless-shell 159.0.8154.6） | [E2] |
| Vite | **8.3.8**（基于 Rolldown） | 用作 examples/demo 的 dev server [S26] |
| tsdown | **0.23.7**（rolldown 1.3.3） | 只在发包时用 |
| webgpu（Dawn for Node） | **0.6.2**，`@webgpu/types` 0.1.74 | 用于 Node 里的 GPU 测试 [E1] |
| wesl / wesl-plugin | 0.7.31 / 0.6.81 | 用于 WGSL 模块化 [E4] |

### 目录结构

```
pnpm-workspace.yaml   package.json   biome.json   tsconfig.base.json   tsconfig.json   vitest.config.ts
packages/<pkg>/{package.json, tsconfig.json, tsdown.config.ts?, src/**/*.ts, src/**/*.{test,gpu.test,browser.test}.ts}
examples/<demo>/{package.json, vite.config.ts, index.html, src/, shaders/*.wesl}
```

不上 Turborepo/Nx：用 `pnpm -r`（按拓扑序执行）+ `tsc -b`（增量）+ 根目录**一个** Vitest 配置（`projects`）就够了。仓库规模变大以后再说。

### 配置草图（已在 [E3] 中实际安装并跑通，下面是修正后的版本）

`pnpm-workspace.yaml`
```yaml
packages: [packages/*, examples/*]
catalog:                      # 所有外部版本只在这里写一次
  typescript: ^7.0.2
  "@biomejs/biome": 2.6.8     # 精确锁版本：formatter 输出随版本变化
  vitest: ^5.1.1
  "@vitest/browser-playwright": ^5.1.1
  playwright: ^1.65.0
  vite: ^8.3.8
  tsdown: ^0.23.7
  webgpu: ^0.6.2
  "@webgpu/types": ^0.1.74
  "@types/node": ^24.0.0
  wesl: ^0.7.31
  wesl-plugin: ^0.6.81
catalogMode: strict           # pnpm add 只接受 catalog 内的版本
saveWorkspaceProtocol: rolling
allowBuilds: { webgpu: true } # 未列出的包，其 install 脚本一律被拦截
# minimumReleaseAge 默认已是 1440（1 天），不用写
```

根 `package.json`
```jsonc
{
  "private": true, "type": "module",
  "devEngines": {
    // corepack 只接受精确版本，^12.21.0 会报错 [E6]
    "packageManager": { "name": "pnpm", "version": "12.21.0", "onFail": "download" },
    "runtime": { "name": "node", "version": "^24.11.0", "onFail": "error" }
  },
  "scripts": {
    "check": "biome check", "fix": "biome check --write",
    "typecheck": "tsc -b",
    "test": "vitest run --project unit --project gpu-node",
    "test:browser": "vitest run --project browser",
    "test:all": "vitest run",
    "build": "pnpm -r --filter ./packages/* build"
  },
  "devDependencies": { "@biomejs/biome": "catalog:", "typescript": "catalog:", "vitest": "catalog:",
    "@vitest/browser-playwright": "catalog:", "playwright": "catalog:", "webgpu": "catalog:",
    "@webgpu/types": "catalog:", "@types/node": "catalog:" }
}
```

`biome.json`（根目录；子包需要差异化时写 `{"extends": "//"}` [S8]）
```json
{
  "$schema": "./node_modules/@biomejs/biome/configuration_schema.json",
  "root": true,
  "vcs": { "enabled": true, "clientKind": "git", "useIgnoreFile": true },
  "files": { "includes": ["**", "!**/dist", "!**/__screenshots__"] },
  "formatter": { "indentStyle": "space", "lineWidth": 100 },
  "assist": { "actions": { "source": { "organizeImports": "on" } } },
  "linter": { "rules": {
    "preset": "recommended",
    "correctness": { "noUnusedImports": "error" },
    "suspicious": { "noImportCycles": "error", "noExplicitAny": "error" },
    "style": { "useImportType": "error", "noDefaultExport": "error" },
    "performance": { "noReExportAll": "error" },
    "nursery": { "noFloatingPromises": "error", "noMisusedPromises": "error" }
  } },
  "overrides": [{ "includes": ["**/*.config.ts"],
    "linter": { "rules": { "style": { "noDefaultExport": "off" } } } }]
}
```

`tsconfig.base.json`（TS 7.0.2 下 `tsc -b` 跑两个包用了 0.14s [E3]）
```json
{ "compilerOptions": {
  "target": "es2024", "lib": ["es2024", "dom", "dom.iterable"],
  "module": "preserve", "moduleResolution": "bundler",
  "types": ["@webgpu/types"],
  "strict": true, "noUncheckedIndexedAccess": true, "exactOptionalPropertyTypes": true,
  "verbatimModuleSyntax": true, "erasableSyntaxOnly": true,
  "isolatedDeclarations": true,
  "composite": true, "emitDeclarationOnly": true, "allowImportingTsExtensions": true,
  "skipLibCheck": true } }
```
子包 `tsconfig.json`：`extends` 指向 base，再写 `"compilerOptions": {"rootDir": "src", "outDir": ".tsbuild"}` 和 `"references"`。**每个包的 `outDir` 必须各自独立**，放到同一个共享目录会撞 `.tsbuildinfo`（TS6377）[E3]。

子包 `package.json`（不构建，直接导出源码；发布时再切到 dist）
```json
{ "name": "@icicle/core", "type": "module",
  "exports": { ".": "./src/index.ts" },
  "files": ["dist"],
  "publishConfig": { "exports": { ".": { "types": "./dist/index.d.ts", "default": "./dist/index.js" } } },
  "scripts": { "build": "tsdown" },
  "dependencies": { "@icicle/other": "workspace:^" } }
```
`pnpm pack` 会用 `publishConfig.exports` 覆盖 `exports`，并把 `catalog:` 和 `workspace:^` 改写成具体的版本范围 [E3][S5]。

`tsdown.config.ts`：`defineConfig({ entry: ["src/index.ts"], format: "esm", platform: "neutral", dts: true })`。因为开了 `isolatedDeclarations`，d.ts 由 Oxc 生成，**不依赖 TS 的 JS API**，所以和 TS 7 兼容 [S16][S17][E3]。

`vitest.config.ts`（根目录，三个 project）
```ts
import { playwright } from "@vitest/browser-playwright";
import { defineConfig } from "vitest/config";

const webgpuArgs = process.env.WEBGPU_ADAPTER === "swiftshader"
  ? ["--enable-unsafe-webgpu", "--enable-features=Vulkan"]                          // SwiftShader（CPU）
  : ["--enable-unsafe-webgpu", "--use-angle=vulkan", "--enable-features=Vulkan"];  // 真 GPU（Linux）

export default defineConfig({ test: { projects: [
  { test: { name: "unit", environment: "node", include: ["packages/*/src/**/*.test.ts"],
            exclude: ["**/*.gpu.test.ts", "**/*.browser.test.ts"] } },
  { test: { name: "gpu-node", environment: "node", pool: "forks",
            include: ["packages/*/src/**/*.gpu.test.ts"] } },
  { test: { name: "browser", include: ["packages/*/src/**/*.browser.test.ts"],
            browser: { enabled: true, headless: true,
              provider: playwright({ launchOptions: { args: webgpuArgs } }),
              instances: [{ browser: "chromium" }] } } },
] } });
```

Dawn 测试样板（`*.gpu.test.ts`，[E3] 中通过）
```ts
import { create, globals } from "webgpu";
let gpu: GPU | undefined; let device: GPUDevice;
beforeAll(async () => {
  Object.assign(globalThis, globals);          // 注入 GPUBufferUsage 等全局常量
  gpu = create([]);
  const adapter = await gpu.requestAdapter();
  if (!adapter) throw new Error("no WebGPU adapter");
  device = await adapter.requestDevice();
});
afterAll(() => { device.destroy(); gpu = undefined; }); // 不释放引用，Node 进程不会退出 [S23]
```

### 测试分层

| 层 | 文件后缀 | 运行环境 | 测什么 | 速度（[E3]） |
|---|---|---|---|---|
| unit | `*.test.ts` | Node | ECS、数学、render graph 的编译和调度逻辑、资源生命周期（纯逻辑，GPU 用 fake 替身） | 毫秒级 |
| gpu-node | `*.gpu.test.ts` | Node + Dawn（`webgpu`） | WGSL 编译（Tint 诊断）、compute 结果回读、渲染到纹理后回读像素、render graph 真实执行 | 31ms/文件 |
| browser | `*.browser.test.ts` | Vitest browser mode + Playwright Chromium | canvas/`OffscreenCanvas` 上下文、Worker + WebGPU、浏览器专属 API、与 Vite 构建的集成 | 470ms 冷启动 |
| visual（以后加） | browser 层里用 `toMatchScreenshot`，或 gpu-node 层回读像素后自己 diff | 固定的 Docker 镜像 + 软件渲染 | 3A 与 NPR 效果的 golden image 回归 | — |

TDD 的日常循环只跑 `pnpm test`（unit + gpu-node，不启动浏览器）。浏览器层放到提交前和 CI 里跑。

### GPU 测试在本地和 CI 怎么跑

- **本地 Linux（有 GPU）**：`pnpm test` 时 Dawn 会自动选中真 GPU（Vulkan）。`pnpm test:browser` 用 `--use-angle=vulkan --enable-features=Vulkan` 也能拿到真 GPU [E1][E2]。
- **本地强制软件渲染**：Dawn 侧设 `VK_DRIVER_FILES=/usr/share/vulkan/icd.d/lvp_icd.json`（走 lavapipe）；浏览器侧设 `WEBGPU_ADAPTER=swiftshader` [E1][E2]。
- **CI（GitHub 托管的 ubuntu runner，没有 GPU）**：Dawn **至少需要一个 Vulkan ICD**，否则拿不到 adapter [E1]。所以要先 `apt-get install mesa-vulkan-drivers` 装 lavapipe。Chromium 自带 SwiftShader，加 `WEBGPU_ADAPTER=swiftshader` 即可 [E2]。GitHub 的 GPU larger runner（T4）只对 Team/Enterprise Cloud 开放 [S33]，后面需要做性能基准时再考虑。

```yaml
# .github/workflows/ci.yml（草图；runner 上的实际行为 [未验证]）
jobs:
  ci:
    runs-on: ubuntu-24.04
    steps:
      - uses: actions/checkout@v6
      - uses: pnpm/setup@v3            # 从 devEngines 读 pnpm/node 版本，默认会执行 pnpm install [S34]
        with: { cache: true }
      - run: sudo apt-get update && sudo apt-get install -y mesa-vulkan-drivers
      - run: pnpm exec playwright install --with-deps --only-shell chromium
      - run: pnpm check && pnpm typecheck
      - run: pnpm test
      - run: pnpm test:browser
        env: { WEBGPU_ADAPTER: swiftshader }
```

---

## 1. pnpm（12.x）

**结论：用 pnpm 12，所有外部依赖走 `catalog:`，内部依赖走 `workspace:^`，配置全部写在 `pnpm-workspace.yaml`。**

- **pnpm 11（2026-04-28）的破坏性变化**，pnpm 12 全部继承 [S1]：
  - 要求 Node ≥22（11.x 的 `engines` 是 `>=22.13` [S7]）。
  - **`.npmrc` 只读 auth 和 registry**，其他设置一律写进 `pnpm-workspace.yaml` 或全局 `config.yaml`；环境变量前缀改成 `pnpm_config_*`。
  - `minimumReleaseAge` 默认 1440 分钟，`blockExoticSubdeps` 和 `strictDepBuilds` 默认开启。
  - `onlyBuiltDependencies` 等旧设置**已删除**，改用 `allowBuilds: {pkg: true|false}`。未批准的包如果有 postinstall，会直接报错。
- **pnpm 12（2026-08-26）** [S2]：
  - `pnpm-workspace.yaml` 里出现不认识的键会报 `ERR_PNPM_UNRECOGNIZED_WORKSPACE_SETTINGS`（项目锁了 pnpm 版本时是错误，否则是警告），拼错的设置不会再被静默忽略。
  - 依赖环的 peer 解析改为规范化处理，lockfile 是依赖图的纯函数，不随安装顺序变化。
  - `--frozen-lockfile false` 写法已移除。
  - CLI 以原生可执行文件形式分发（`@pnpm/exe.*` 作为 optionalDependencies）[S7]。
  - 在 agent 沙箱里找不到可写的上级目录时，store 会放到 `<project>/node_modules/.pnpm-store`。
- **Catalog** [S5]：顶层 `catalog`（默认 catalog）加可选的 `catalogs.<name>`。`catalogMode: strict` 只允许 catalog 里的版本；`catalogPrune` 会删掉没人用的条目（`cleanupUnusedCatalogs` 是它的旧名，已弃用）。从 v12.2 起 catalog 条目可以写 `workspace:` 范围。`pnpm publish`/`pnpm pack` 会把 `catalog:` 和 `workspace:` 改写成具体范围，[E3] 实测确认。
- **和 AI agent 直接相关的新特性** [S3][S4]：
  - 12.11 起，`pnpm install` 会把依赖包里 `skills/<name>/SKILL.md` 形式的 **agent skills 链接进 `.claude/skills` 等目录**，前提是用 `pnpm approve` 批准过。
  - 12.11.1 起通过 `AI_AGENT`、`CLAUDE_CODE` 等环境变量识别当前的 agent。
  - 新增 `permissions` 设置，其中的 `build` 能力优先级高于 `allowBuilds`。
  - 12.22（目前是 `next` tag）把 skill 发现扩展到 `workspace:*` 依赖。这意味着**引擎自己的包将来可以随包附带 agent skill**。
  - [E3] 实测装 tsdown 时提示 `Agent skills awaiting approval: tsdown`。
- **锁定 pnpm 版本**：`pnpm/setup` 这个 action 能从 `devEngines.packageManager` 读版本 [S34]。corepack 0.35 要求精确版本，非交互环境下需要设 `COREPACK_ENABLE_DOWNLOAD_PROMPT=0`，否则会卡住 [E6]。另外，项目声明了 `devEngines.packageManager=pnpm` 时，在项目目录里跑 `npx <pkg>` 会被 npm 11 以 `EBADDEVENGINES` 拒绝 [E6]，项目内应改用 `pnpm exec` 或 `pnpm dlx`。

## 2. Biome（2.6.x）

**结论：Biome 一个工具负责 lint、format 和 import 排序。根目录放一份 `biome.json`，子包只在确有差异时写 `extends: "//"`。type-aware 规则可以开，但不能当作类型安全的唯一保障。**

- **Monorepo 配置** [S8]：嵌套的 `biome.json` 写 `"root": false`，或者写 `"extends": "//"`（继承根配置，同时隐含非 root）。从任何目录运行都会用离它最近的配置。2.6 支持最多 10 层 `extends` 链，`biome inspect config --path <file>` 能打印某个文件实际生效的配置 [S10]。
- **2.5（2026-06）** [S9]：
  - `linter.rules.preset`（`"recommended"`、`"all"`）取代布尔值 `recommended`，可用 `biome migrate --write` 迁移。
  - GritQL 插件可以带 code fix。
  - `--watch` 模式下 type-aware 和项目级规则能实时出诊断。
  - **`--reporter=concise`，官方说明是为 coding agent 节省 token 而设计。**
- **2.6（2026-10）** [S10]：
  - **JS/TS 插件**（`@biomejs/runtime/plugin` 的 `defineRule`，运行在 Boa 上）处于 *developer preview*。
  - 可以通过 `biome-manifest.json` 打包分发配置、GritQL 插件和 JS 插件。
  - 新增 `biome inspect`。
  - 类型推断引擎重写为按需计算加 memoize。
- **规则现状**（以 2.6.8 包内的 `configuration_schema.json` 为准，[S11]）：
  - 已稳定：`suspicious/noImportCycles`、`correctness/noUnusedImports`、`correctness/noUnresolvedImports`、`correctness/noPrivateImports`、`style/useImportType`、`performance/noBarrelFile|noReExportAll`。
  - 仍在 nursery：`noFloatingPromises`、`noMisusedPromises`、`useExhaustiveSwitchCases`、`useExplicitType`。
  - reporter 可选：`default|concise|summary|json|json-pretty|github|gitlab|junit|checkstyle|rdjson|sarif`。
- **实测局限 [E5]**：`noFloatingPromises` 能抓到对本仓库 async 函数的悬空调用，但**抓不到来自 ambient `@webgpu/types` 的 `device.queue.onSubmittedWorkDone()`**。Biome 的类型推断不是 tsc，WebGPU 这类大量 Promise API 仍要靠 code review 和测试兜底。
- **引擎相关的建议**：插件机制可以把引擎约定（比如 ECS 系统里禁止 `await`、禁止在热路径分配内存）写成 GritQL 规则，规则带 fix 后就是 agent 可执行的约束。JS 插件还在预览阶段，暂缓使用。
- 注意：开了 `vcs.useIgnoreFile` 时，目录下必须有 `.gitignore`，否则 Biome 报错 [E3]。

## 3. TypeScript（7.0 原生版）

**结论：直接用 `typescript@^7.0.2` 做类型检查（`tsc -b`）。工具链要选不依赖 TS JS API 的：Biome、Vite/Oxc、tsdown 的 Oxc dts、Vitest 都满足。**

- **时间线**：
  - 6.0 是最后一个 JS 实现的版本（2026-03）[S14]。
  - 7.0 是 Go 原生移植，官方称约快 10 倍 [S12]。npm 上 `7.0.2` 发布于 2026-07-08 [S7]，GitHub release 标注 2026-08-20 [S15]。
  - `microsoft/typescript-go` 仓库已归档 [S15]，`@typescript/native-preview` 不再更新，nightly 改用 `typescript@next` [S12]。
  - 7.1 beta 的 GitHub release 时间是 2026-10-20 [S15]。
- **7.0 的 API 状态** [S12]：官方说明 7.0 **不提供（稳定的）programmatic API**，依赖 `typescript` JS API 的工具需要并装 TS 6，用别名 `"typescript": "npm:@typescript/typescript6@^6.0.2"`，再把 7 装成 `"@typescript/native": "npm:typescript@^7.0.2"`。不过 7.0.2 的 tarball 里其实已经有 `./unstable/sync|async|ast` 导出 [S7]。7.1 会提供 `typescript/sync` 和 `typescript/async` 客户端，以及 content mapper [S13]。
- **7.0 的默认值和移除项** [S12]：
  - 新默认值：`strict: true`、`module: esnext`、`types: []`（需要显式写 `["@webgpu/types"]`）、`noUncheckedSideEffectImports: true`、`rootDir: ./`。
  - 变成硬错误：`baseUrl`、`moduleResolution: node10|classic`、`target: es5`、`esModuleInterop: false`、import `asserts`。
  - `--build` 支持 `--builders`（并行构建）和 `--checkers`（默认 4）。
  - 官方特别提到，`isolatedDeclarations` 项目的检查并行度更好。
- **对本项目的影响**：
  - 不用 typescript-eslint，所以没有阻塞。
  - **TypeDoc 0.28.20 的 peer 只到 TS 6.0.x** [S7]。以后要生成 API 文档，就得用 TS 6 别名或换工具 [未验证替代方案]。
  - 编辑器方面，VS Code 需要原生 TS 扩展；`microsoft/TypeScript` 仓库已在发布 `vscode-typescript/v1.0.x` [S15]，具体用法 [未验证]。
- **推荐的 tsconfig 取向**：
  - `isolatedDeclarations: true`：导出必须写显式类型。对 agent 来说 API 边界一目了然，同时让 dts 生成和并行检查都更快。
  - `erasableSyntaxOnly: true`：禁止 enum、namespace 等，保证源码能被 Node 24 的 type stripping 和 Oxc 直接剥掉类型。
  - `module: preserve` + `moduleResolution: bundler` + `allowImportingTsExtensions`：相对导入写 `.ts` 后缀，这样同一份源码在 Vite、Vitest 和 Node 里都能直接跑。

## 4. 库打包：tsdown、tsup、Vite library mode、源码直出

**结论：开发期 workspace 内部直接导出 `src/*.ts`，不需要构建步骤。只有发布到 npm 时才用 tsdown 出 ESM 和 d.ts。**

- **源码直出**（`exports: "./src/index.ts"`）：Vite、Vitest 和 `tsc -b` 都能直接消费 [E3]。这样 TDD 循环里没有 watch build，agent 改完源码立刻就能测。发布时用 `publishConfig.exports` 切换到 dist。pnpm 支持这种覆盖，npm 不支持 [S16][E3]。tsdown 的 `exports: { devExports: true }` 能自动生成这对字段 [S16]。
- **tsdown 0.23.7** [S16][S17]：
  - 基于 Rolldown 和 Oxc；支持 `workspace: 'packages/*'` 或 `tsdown -W` 一次构建多个包，`exports: true` 自动生成 `package.json` 的 exports。
  - **d.ts 生成器**：开了 `isolatedDeclarations` 时自动用 `oxc`，与 TS 版本无关；`tsgo` 需要 TS 7.1+（在 7.0 上会退回到调用 CLI，且已弃用）；`tsrs` 处于高度实验阶段 [S17]。
  - [E3] 实测：44ms 产出 `dist/index.js` 和 `index.d.ts`。
- **tsup 9.0.0** 仍在发布 [S7]，但 tsdown 是 Rolldown 生态的继任者，所以不选 tsup。**Vite library mode** 更适合"带 HTML、CSS、资源"的产物，引擎核心包没有这种需求。
- 小坑：Vite 8.3.8 依赖 rolldown 1.2.19，tsdown 依赖 1.3.3，仓库里会装两份 [E3]。功能上没有影响。

## 5. 测试：Vitest 5 + browser mode + Playwright + Dawn

- **Vitest 5.0（2026-09-03）** [S18]：
  - 要求 Node ≥22.12、Vite ≥6.4；`clearMocks` 默认 `true`；没 `await` 的异步断言直接判失败。
  - inline project 默认继承根配置；`bench` 改为 `test()` 里的 fixture。
  - 新增 `fsModuleCache`、`sharedViteServer`、browser 的 Trace View，以及 `vitest doctor`。
  - project 可以嵌套，`-p` 用来按 project 过滤。
- **Vitest 5.1（2026-11-02）** [S19]：
  - `--since-last-run`（实验）只跑依赖发生变化的测试，官方文档明确建议写进 AGENTS.md。
  - `--last-failed` 重跑上次失败的测试。
  - Trace View 稳定，默认只在失败时记录；browser 默认端口改为 23315。
- **4.1 起有 `agent` reporter**：只输出失败信息，检测到 AI agent 时自动启用，可以用 `AI_AGENT` 环境变量强制开启。配置了自定义 reporter 时自动检测会失效，需要手动加上 `'agent'` [S20]。4.1 还加入了 test tags（`--tags-filter`）[S20]。[E3] 在 Claude Code 里跑时，输出确实是精简格式。
- **Browser mode 配置** [S21]：`provider: playwright({ launchOptions })`，`instances: [{ browser: 'chromium' }]`；`launchOptions.headless` 会被忽略，要用 `test.browser.headless`。
- **WebGPU in headless Chromium [E2]**（Playwright 1.65.1，chrome-headless-shell 159）：
  - **必须是 secure context**。`about:blank` 下 `navigator.gpu` 是 undefined，Vitest 的 localhost 页面没有这个问题。
  - 不加 flag：`navigator.gpu` 存在，但 `requestAdapter()` 返回 `null`。
  - `--enable-unsafe-webgpu --enable-features=Vulkan`：拿到 **SwiftShader**（`isFallbackAdapter: true`）。
  - `--use-angle=vulkan --enable-features=Vulkan`：拿到**真 GPU**（intel `xe-2hpg`）。
  - 同样的 flag 换成 `channel: 'chromium'`（new headless 完整版 Chrome）时，adapter 是 null。**所以要用默认的 headless shell。**
  - Chrome 官方文章推荐的 flag 组合 [S25] 与此一致。
- **视觉回归** [S22]：`toMatchScreenshot` 把基准图存在 `__screenshots__/` 下，文件名带浏览器和平台（`*-chromium-linux.png`）。阈值没有默认值，必须显式设置。官方建议在 Docker 或 CI 这类固定环境里生成基准，因为 GPU、驱动和字体都会影响渲染结果。对引擎来说，**golden image 应该在 SwiftShader 或 lavapipe 的固定镜像里生成**，真 GPU 只用来做冒烟和性能测试。
- **Dawn（npm `webgpu`）[S23][S24][E1]**：
  - 有预编译的 `dawn.node`，覆盖 linux-x64/arm64、darwin-universal、win32-x64/arm64。
  - 用法是 `create([...flags])` + `globals`；可传 `backend=`（`null|vulkan|metal|d3d12|opengl…`）、`adapter=`、`enable-dawn-features=`。
  - 只能做 compute 和渲染到纹理再回读，**没有 canvas 或 surface**。
  - `create()` 返回值的引用一直存在时，Node 不会退出。
  - postinstall 只在 macOS 上去除 quarantine 属性，但 pnpm 仍然要求把它列进 `allowBuilds` [S1]。
- **Pool**：Dawn 在 `worker_threads` 和子进程里都能工作 [E1]，选 `forks` 是为了隔离原生模块崩溃（这一条是经验判断）。

## 6. WGSL 工具链

**结论：用 WESL（`.wesl`）组织 shader 模块和条件编译，通过 `wesl-plugin` 接入 Vite。校验以 Dawn/Tint 为准，在 gpu-node 测试里对每个变体调用 `getCompilationInfo()`。编辑器用 wgsl-analyzer。**

- **WESL** [S27]：WGSL 的严格超集，加了 `import package::x::y`、`@if/@elif/@else` 条件编译和 npm/cargo 包。实现有 JS（`wesl`）和 Rust（`wesl` crate 0.6.0 [S32]）两个。`wesl.toml` 的 `edition = "2026_pre"`，说明规范**仍处于预发布阶段**。
- **wesl-plugin（Vite）** [S28][E4]：
  - 写法：`viteWesl({ extensions: [linkBuildExtension, staticBuildExtension] })`。
  - `?static`：构建期链接成 WGSL 字符串，运行时不依赖 wesl。
  - `?link`：运行时调用 `link({...mod, conditions, constants})`，返回值带 `.dest` 和 `createShaderModule()`（含 source map 错误）。
  - **条件参数的写法以 README 为准**：`./x.wesl?DOUBLE=true&static`。llms.txt 里的 `"./x.wesl DOUBLE=true ?static"` 在 Vite 8.3.8 上解析失败 [E4]。
  - `wesl-plugin/suffixes` 的类型声明只匹配 `*?static`，带参数的导入没有类型 [E4]。
- **wesl-js 本身就是 pnpm + Biome + Vitest 单仓**，`allowBuilds: {webgpu: true}`，并对 `wesl-*`、`webgpu`、`@webgpu/*` 豁免 `minimumReleaseAge` [S30]，可以拿来当同类项目的参考。
- **wgsl-test 0.2.35** [S29]：在 WESL 里写 `@test` 函数，断言在 GPU 上执行，支持 Vitest 集成和视觉快照。但它的 **peer 是 `vitest ^4.1.0`，依赖 `webgpu ^0.3.8`** [S7]，和 Vitest 5、webgpu 0.6 是否兼容 [未验证]。
- **反射**：`wgsl_reflect` 1.6.0（brendan-duncan，2026-11 仍有提交）可以从 WGSL 解析 binding、struct 和 entry point，适合自动生成 bind group layout 和 uniform 布局。`wesl-reflect` 0.0.10 还很早期 [S7]。
- **校验**：
  - Dawn/Tint 是 Chrome 实际使用的编译器，[E1][E3] 已在 Node 里跑通 `getCompilationInfo`。
  - naga 是 Firefox/wgpu 用的编译器。官方渠道是 `cargo install naga-cli`（30.0.2 [S32]）；npm 上的 `naga-wasm` 30.2.0 是第三方发布 [S7]。如果要做跨浏览器的 WGSL 兼容检查，可以在 CI 里加一步 naga 校验 [未验证]。
- **编辑器**：wgsl-analyzer（LSP 加 VS Code 扩展，2026-11-02 发布）[S31]，提供 go-to-definition、类型检查，并集成 naga 诊断。**WESL 支持仍是实验性的**，wesl.toml 里的依赖解析也还没实现 [S27][S31]。
- Biome 不处理 WGSL，shader 的格式化暂时没有成熟工具（wgsl-analyzer README 里 wgslfmt 那段被注释掉了 [S31]）。

## 7. Examples 和 demo 的 dev server：Vite 8

- Vite 8（2026-03-12）用 Rolldown 统一取代了 esbuild + Rollup，要求 Node 20.19+ 或 22.12+ [S26]。新增 `server.forwardConsole`，能把浏览器 console 转发到终端，方便 agent 在终端里看到运行时日志。新增 opt-in 的 `resolve.tsconfigPaths`。Full Bundle Mode 仍是实验性的 [S26]。
- 例子项目只要依赖 `@icicle/xxx: workspace:^`，Vite 就会直接编译包的 `src/*.ts`，改动即时 HMR [E3]。
- Worker 的打包方式（`new Worker(new URL(...), {type:'module'})`）、WASM 以及 Vite 8 下的 `worker.format`：Vite 8 公告没有提到这些 [S26]，实测留给多核 Worker 相关的 ticket [未验证]。

## 8. 评估过但不选的方案

- **Vite+（`vite-plus` 1.7.0）**：VoidZero 的一体化工具链，打包了 Vite、Vitest、oxlint、oxfmt、tsdown，以及 `tsrs` 的 7.1 beta [S7]。这与 issue 已定的 "Biome" 方向冲突，而且锁死了一整套版本，**不选**。
- **oxlint 1.94**：可以和 Biome 互补（比如它有 TS 规则），但两套 linter 会增加 agent 的认知成本，**不选**。
- **Turborepo / Nx**：目前不需要（理由见 TL;DR）。等 CI 时间成为瓶颈再说。
- **TypeDoc**：不支持 TS 7（见 §3）。

## 9. 实验记录（本机，2026-11-22）

- **E1 — Dawn headless 冒烟测试**：在 Node 24.20.0 下运行 `webgpu@0.6.2`，unset `DISPLAY` 和 `WAYLAND_DISPLAY`。
  - 默认：adapter 是 `intel / xe-2hpg / Mesa 26.0.8`，非 fallback，支持 `shader-f16`、`subgroups`、`timestamp-query`、`texture-compression-bc` 等 feature。compute（1024 个 f32 乘 2）回读结果正确；渲染三角形到 4×4 `rgba8unorm` 后回读像素是 `[255,128,0,255]`，正确。
  - `VK_DRIVER_FILES=.../lvp_icd.json`：adapter 是 `mesa / software / llvmpipe (LLVM 21.1.8)`，fallback 为 true，结果同样正确。
  - 让 ICD 路径失效：报 `vkCreateInstance … VK_ERROR_INCOMPATIBLE_DRIVER`，拿不到 adapter；`backend=opengles` 也拿不到。
  - 在 `worker_threads` 中运行：结果正确，退出码 0。
  - 会打印 Dawn 警告 `maxDynamic*BuffersPerPipelineLayout artificially reduced … to 16`，不影响结果。
- **E2 — Playwright headless Chromium 的 WebGPU**：Playwright 1.65.1，测试页由 `page.route` 在 `http://localhost/` 提供。flag 组合与结果见 §5。最小的硬件组合是 `--use-angle=vulkan --enable-features=Vulkan`，不加 `--enable-unsafe-webgpu` 也能拿到真 GPU。
- **E3 — 脚手架全流程**（scratch 目录，TL;DR 中的配置）：
  - `pnpm@12.21.0 install`（84 个包，9.5s）；webgpu 的 postinstall 按 `allowBuilds` 执行。
  - `biome check` 正常，fix 了 7 个文件的格式。
  - `tsc -b`（TS 7.0.2）0.14s 通过。最初遇到两个错误：没开 `allowImportingTsExtensions` 时报 TS5097；共享 outDir 时报 TS6377。都已修正。
  - `vitest run` 的 unit 和 gpu-node 两个 project 共 136ms 通过。browser project 在默认 flag 下拿到 intel adapter，在 `WEBGPU_ADAPTER=swiftshader` 下拿到 google/swiftshader adapter，两次都通过。
  - tsdown 构建 44ms；`vite build` 正常。
  - `pnpm pack` 确认 `publishConfig.exports` 生效，`catalog:` 改写为 `^0.23.7`，`workspace:^` 改写为 `^0.0.0`。
  - 用 corepack 跑 pnpm 12 的 `install --frozen-lockfile` 并输出 `✓ Lockfile passes supply-chain policies`。
- **E4 — wesl-plugin 0.6.81 + Vite 8.3.8**：
  - `?link` 和 `?DOUBLE=true&static` 都能正确构建，跨文件 `import package::util::scale` 和 `@if/@else` 都生效。
  - llms.txt 给出的带空格条件写法解析失败。
- **E5 — Biome `noFloatingPromises`**：见 §2。
- **E6 — corepack 0.35.0**：
  - `devEngines.packageManager.version: "^12.21.0"` 报 "expected a semver version"，改成精确版本就正常。
  - 非 TTY 环境下需要设 `COREPACK_ENABLE_DOWNLOAD_PROMPT=0`，否则卡在下载确认提示。
  - 在项目内运行 `npx pnpm@12 …` 会被 npm 11.19 以 `EBADDEVENGINES` 拒绝。

## Open uncertainties

1. **GitHub 托管 runner 上的 GPU 测试**还没真跑过，lavapipe 的 apt 包和 SwiftShader 的行为都是从本机结果推断的。需要在第一个 CI PR 里验证。
2. **macOS 和 Windows 开发机**：Dawn 有预编译二进制，但没实测；Chromium 在 macOS（Metal）下需要哪些 flag 也没测。
3. **wgsl-test 和 vitest-image-snapshot 与 Vitest 5、webgpu 0.6 的兼容性**：它们的 peer 声明是 Vitest ^4.1。
4. **TS 7.1 稳定版的时间**和新 API 对周边工具（tsdown 的 `tsgo` 生成器、TypeDoc 等）的影响。
5. **Node 26（Active LTS）+ dawn.node 0.6.2 的兼容性**，以及 Node 26 是否还带 corepack（有消息说 25 起不再捆绑，未核实）。
6. **Biome type-aware 规则的覆盖面**：nursery 规则的误报和漏报率，以及对 `@webgpu/types` 这种 ambient 声明的推断能力（[E5] 显示有漏报）。
7. **WESL 规范稳定性**（`edition = "2026_pre"`），以及 wgsl-analyzer 对 WESL 的支持程度；wesl-plugin 带参数导入缺类型的问题需要自己补 `declare module`。
8. Vite 8 下 **Worker 加 WebGPU** 的打包和测试（Vitest browser mode 里起 module worker 并在其中使用 WebGPU）没有实测，留给多核 ticket。
9. SwiftShader 和 lavapipe 生成的 golden image 在不同 Chromium/Mesa 版本之间的**稳定性**，即镜像要锁到什么粒度。

## Sources

- [S1] pnpm v11.0.0 release notes — https://github.com/pnpm/pnpm/releases/tag/v11.0.0
- [S2] pnpm v12.0.0 release notes — https://github.com/pnpm/pnpm/releases/tag/v12.0.0
- [S3] pnpm v12.11.0 / v12.11.1 release notes（agent skills、`permissions`）— https://github.com/pnpm/pnpm/releases/tag/v12.11.0
- [S4] pnpm v12.18.0 / v12.22.0 release notes — https://github.com/pnpm/pnpm/releases
- [S5] pnpm Catalogs — https://pnpm.io/catalogs
- [S6] pnpm Settings — https://pnpm.io/settings
- [S7] npm registry（`npm view <pkg> version|time|dist-tags|peerDependencies`，2026-11-22），以及 `npm pack` 得到的 tarball 内容（typescript@7.0.2 的 package.json、webgpu@0.6.2 的 README/index.js、tsdown@0.23.7 的 package.json）
- [S8] Biome: Big projects guide — https://biomejs.dev/guides/big-projects/
- [S9] Biome v2.5 — https://biomejs.dev/blog/biome-v2-5/
- [S10] Biome v2.6 — https://biomejs.dev/blog/biome-v2-6/
- [S11] `@biomejs/biome@2.6.8` 包内的 `configuration_schema.json`，以及 `biome check --help`
- [S12] Announcing TypeScript 7.0 — https://devblogs.microsoft.com/typescript/announcing-typescript-7-0/
- [S13] Announcing TypeScript 7.1 Beta — https://devblogs.microsoft.com/typescript/announcing-typescript-7-1-beta/
- [S14] Announcing TypeScript 6.0 — https://devblogs.microsoft.com/typescript/announcing-typescript-6-0/
- [S15] microsoft/TypeScript releases（GitHub API）、microsoft/typescript-go（archived=true）
- [S16] tsdown docs v0.23.0：dts — https://github.com/rolldown/tsdown/blob/v0.23.0/docs/options/dts.md ；package exports — https://github.com/rolldown/tsdown/blob/v0.23.0/docs/options/package-exports.md ；skills/tsdown/references/option-package-exports.md
- [S17] rolldown-plugin-dts@0.30.2 README（npm tarball）— https://github.com/sxzz/rolldown-plugin-dts
- [S18] Announcing Vitest 5.0 — https://vitest.dev/blog/vitest-5
- [S19] Announcing Vitest 5.1 — https://vitest.dev/blog/vitest-5-1
- [S20] Announcing Vitest 4.1 — https://vitest.dev/blog/vitest-4-1
- [S21] Vitest v5.0.3 docs：browser guide / playwright config — https://github.com/vitest-dev/vitest/blob/v5.0.3/docs/guide/browser/index.md ，https://github.com/vitest-dev/vitest/blob/v5.0.3/docs/config/browser/playwright.md
- [S22] Vitest Visual Regression Testing — https://vitest.dev/guide/browser/visual-regression-testing
- [S23] npm `webgpu`（dawn-gpu/node-webgpu）README — https://github.com/dawn-gpu/node-webgpu
- [S24] Dawn node README — https://dawn.googlesource.com/dawn/+/refs/heads/main/src/dawn/node/README.md
- [S25] Chrome for Developers：Supercharge Web AI model testing (WebGPU, WebGL, Headless Chrome) — https://developer.chrome.com/blog/supercharge-web-ai-testing
- [S26] Announcing Vite 8 — https://vite.dev/blog/announcing-vite8
- [S27] WESL 官网和 llms.txt — https://wesl-lang.dev/ ，https://wesl-lang.dev/llms.txt
- [S28] wesl-plugin@0.6.81 README 和 `src/defaultSuffixTypes.d.ts`（npm 包内）
- [S29] wgsl-test README — https://github.com/wgsl-tooling-wg/wesl-js/tree/main/packages/wgsl-test
- [S30] wesl-js 仓库的 `pnpm-workspace.yaml` 和 `biome.jsonc` — https://github.com/wgsl-tooling-wg/wesl-js
- [S31] wgsl-analyzer README / releases — https://github.com/wgsl-analyzer/wgsl-analyzer
- [S32] crates.io：naga-cli 30.0.2、wesl 0.6.0 — https://crates.io/crates/naga-cli ，https://crates.io/crates/wesl
- [S33] GitHub Docs：Larger runners（GPU runner）— https://docs.github.com/en/actions/reference/runners/larger-runners
- [S34] pnpm/action-setup README（迁移到 `pnpm/setup`）— https://github.com/pnpm/action-setup ；pnpm/setup v3.2.0 — https://github.com/pnpm/setup
- [S35] Node.js Release schedule — https://github.com/nodejs/Release/blob/main/schedule.json
