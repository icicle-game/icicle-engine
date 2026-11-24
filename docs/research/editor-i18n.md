# 研究：SolidJS 编辑器的国际化方案

> 调研日期 2026-11-23。版本与发布时间取自 npm registry（`npm view` 与 registry JSON 的 `time` 字段，当日查询）；API 行为取自各库的官方文档与发布包里的 `.d.ts`/README；Intl 可用性和类型检查是本机实测，标为「实测」。没有核到一手出处的说法标为「未核实」，由已知事实推出的标为「推断」。
> 相关决定：ADR-0009（源码直出）、ADR-0020（Editor 只是 Inspection 客户端）、ADR-0026（Editor 页面由 Project 的 Vite dev server 提供）。
> 本分支带一个可运行的原型：`packages/editor/src/i18n/`（见 §7）。

## TL;DR

**推荐：不引入 i18n 库，用「TypeScript 消息目录 + `Intl.*` + 一个 Solid signal」，约 100 行自写代码。** 原型已在本分支跑通，7 个 vitest 用例通过，`pnpm typecheck` 用 `@ts-expect-error` 证明缺键、错参、目录缺消息、译文读错参数都会在 `tsc` 阶段报错（实测，§7）。

- **消息目录就是 TS 模块**。`en-US.ts` 是源目录，`type Messages = typeof enUS`。其他语言写成 `export const zhCN: Messages = {…}`。无参文案是字符串；带参文案是带类型注解的函数，复数用 `Intl.PluralRules`，列表和数字用 `Intl.ListFormat`、`Intl.NumberFormat`。加一门语言 = 加一个目录文件 + 在加载表里加一行。
- **响应式**：当前目录放在一个 signal 里，`m()` 读它。JSX 里写 `{m().entityTree.title}`，切换 locale 时只有读过 `m()` 的计算会重跑（实测）。
- **组件外取文案**：逻辑模块直接调 `m()`，取的是调用那一刻的文案。命令注册表存的是选择器 `title: (msg) => msg.commands.save`，渲染时再求值，所以标题会跟着 locale 变。
- **不需要编译步骤**：目录是普通 TS，裸 Node（type stripping）、Vite、Vitest 都能原样加载，符合 ADR-0009。Project 的 dev server 不用加插件。
- **工具链**：缺键检测交给 `tsc`。伪本地化是一个约 30 行的目录变换（`en-XA`）。硬编码文案检测用 Biome 2.6 的 GritQL 插件，已实测能报出 JSX 文本和字面量 `title`/`aria-label`（§6.4）。未使用键检测用一个 vitest 用例（§6.4）。
- **代价**：译者要改的是 TS 文件而不是 ICU/PO 文件，翻译平台（TMS）不能直接导入；也没有现成的抽取工具。第一版只有 en-US，这个代价还没有发生。真接外部翻译时有一条不推翻调用方的升级路径（§6.6）。

**次选**：Paraglide JS 3（编译期生成带类型的消息函数）。类型安全和 tree-shake 最好，但对这个仓库有三处摩擦：要多一个编译步骤（Vite 插件或 CLI 生成文件再提交）；工具链依赖重（`@inlang/sdk` → `@lix-js/sdk`、kysely，包本身 4.5 MB）；它的 `setLocale` 默认整页重载，而 Editor 页面里跑着 App Worker，不能重载，只能走官方标为「狭窄逃生口」的 `reload: false`，再自己接响应式。

**不推荐**：i18next（运行时字符串键，类型靠模块增强加类型体操，Solid 绑定不成熟，对单语言起步的桌面编辑器过重）；FormatJS（ICU 最标准，但参数类型要靠 ESLint 规则自动补，本仓库用 Biome）；Lingui（宏需要 Babel/SWC 变换，逻辑模块因此不能被裸 Node 加载，且 `@lingui/solid` 6.12.0 的 peer 只到 Solid 1.9）；`@solid-primitives/i18n`（基本就是我们要自写的那几行，但 `{{ }}` 模板参数没有类型，没有复数，3.0.0 只支持 Solid 2）。

---

## 1. 版本与维护现状（2026-11-23）

| 包 | 最新版（日期） | 许可证 | 解包体积 | 说明 |
|---|---|---|---|---|
| `solid-js` | 2.0.3（2026-11-19）；2.0.0 发布于 2026-11-17；1.9.20 同日仍在发 | MIT | 873 KB | 2.0 的响应式核心拆成独立的 `@solidjs/signals` 2.0.3 |
| `@solid-primitives/i18n` | 3.0.0（2026-11-17），上一版 2.2.1（2025-04-27） | MIT | 46 KB | peer `solid-js ^2.0.0`、`@solidjs/web ^2.0.0`；2.x 对应 Solid 1 |
| `i18next` | 27.2.6（2026-11-23），27.0 发布于 2026-11-07 | MIT | 619 KB | 极活跃；peer `typescript ^5 \|\| ^6 \|\| ^7` |
| `solid-i18next` | 0.0.8（2026-11-04） | — | — | peer `i18next ^25.8.13 \|\| ^26.0.0`（还不支持 27）、`solid-js ^2.0.0-rc.14` |
| `@mbarzda/solid-i18next` | 1.4.1（2023-11-07） | — | — | 停更，peer `solid-js >=1.8` |
| `i18next-icu` | 2.7.1（2026-11-19） | — | — | peer `intl-messageformat >=10.3.3 <13` |
| `@formatjs/intl` | 6.2.1（2026-11-23） | MIT | 116 KB | 依赖 `intl-messageformat` 12.2.1 |
| `intl-messageformat` | 12.2.1（2026-11-23） | **BSD-3-Clause** | 118 KB | 依赖 `@formatjs/icu-messageformat-parser`（261 KB） |
| `@lingui/core` / `@lingui/solid` | 6.12.0（2026-11-03）；`@lingui/solid` 首发 2026-06-16 | MIT | 44 KB / 19 KB | `@lingui/solid` peer `solid-js ^1.8.0 \|\| ^1.9.0`，**不含 Solid 2** |
| `@inlang/paraglide-js` | 3.2.2（2026-11-10），3.0 发布于 2026-11-03 | MIT | 4.46 MB | 依赖 `@inlang/sdk` 4.x（→ `@lix-js/sdk`、kysely、typebox）、unplugin、jiti；`package.json` 的 repository 已指向 `generaltranslation/paraglide-js` |
| `typesafe-i18n` | 5.27.1（2026-02-11），上一版 2023-08 | MIT | 2.9 MB | 基本停更，不列为候选 |

体积只是解包体积，不是打包后的 gzip 大小。Editor 是桌面应用，页面从本地 dev server 加载，体积不是主要因素。

## 2. 本仓库带来的约束

1. **源码直出（ADR-0009）**：`packages/*/src` 必须能被裸 Node 24、Vite、Vitest 原样加载，不能有只有打包器才懂的 import。Editor 的 `.tsx` 本来就要 JSX 变换，但逻辑模块（`*.ts`）和它们的单元测试跑在 Vitest 的 `unit` project（Node 环境，没有任何 Vite 插件）里。**凡是要宏/编译插件才能运行的 i18n 方案，都会让逻辑模块离开这个循环**（Lingui 宏；Paraglide 则要求先生成文件）。
2. **tsconfig**：`isolatedDeclarations`、`erasableSyntaxOnly`、`exactOptionalPropertyTypes`、`noUncheckedIndexedAccess`，编译器是 TypeScript 7.0.2。导出的目录对象里，函数必须写参数和返回类型注解（`isolatedDeclarations` 的要求），这恰好就是参数类型安全的来源。原型在这些选项下 `tsc -b` 通过（实测）。
3. **Editor 页面的 dev server**：`editor-electron/src/server.ts` 用 `createServer({ configFile: false, plugins: [icicle(), editorPage()] })` 起 Project 的 dev server。要加 i18n 编译插件，只能加在 `editorPage()` 里，而且是在**用户的 Project** 的 dev server 上跑（Paraglide 的 Vite 插件会往 outdir 写生成文件，路径要指向 editor 包而不是 Project 目录）。
4. **Biome 的全局变量限制**：`packages/*/src/**`（含 `editor`）禁用 `navigator`、`window`、`document`、`Date`。初始 locale 不能在 editor 包里读 `navigator.languages`，应由页面启动代码（`editor-electron/src/page/main.ts`，不在限制范围内）传给 `startEditor`。`Date` 被禁用不妨碍格式化：`Intl.DateTimeFormat#format` 接受毫秒时间戳。
5. **Solid 版本未定，但对本方案影响很小**：Solid 2.0 刚发布 6 天。本方案只依赖 `createSignal`。有两个细节：
   - Solid 2 的 setter 不立即生效：`setX(v); x()` 在下一个微任务或 `flush()` 之前返回旧值（`solid-js` 2.0.3 包内 CHEATSHEET.md）。测试里切 locale 之后要先 `flush()` 再断言；逻辑代码在 `await setLocale()` 之后立刻同步取文案，会拿到旧语言。
   - `solid-js` 2.0.3 的 `exports` 在 `node` 和 `worker` 条件下解析到 `dist/server.js`（非响应式的 SSR 构建）。Node 里的 Vitest 直接 import `solid-js` 时拿到的是服务端构建。`@solidjs/signals` 没有这个分叉（`exports` 只有 `test`/`development`/`default`），`solid-js` 的浏览器构建本身也从 `@solidjs/signals` import。所以原型直接用 `@solidjs/signals`，在 Node 里也是真响应式（实测）。这个问题属于框架迁移票（单元测试的 resolve conditions），i18n 这里不额外引入。

## 3. 候选逐项

### 3.1 基线：TS 消息目录 + `Intl.*` + signal（推荐，原型见 §7）

- **响应式**：`m()` 读一个 signal，JSX 编译成的绑定会订阅它。切换 locale 时，只有读过 `m()` 的绑定和 memo 会重跑（实测：一个 memo 在切换后正好多跑 1 次）。
- **组件外 / 命令注册表**：`m()` 是普通函数，任何模块都能调。命令注册表存选择器 `(msg: Messages) => string`，由命令面板、菜单、快捷键提示在渲染时求值。这样类型完整，也不需要字符串键。错误提示、toast 这类事件时刻生成的文案，在生成时用当时的语言即可。
- **消息格式**：插值用模板字符串；复数用 `plural(count, {one, other, …})`，内部是 `Intl.PluralRules`，`#` 替换成本地化的数字；选择用普通 `switch` 或对象查表；有序数可以用 `Intl.PluralRules({type:"ordinal"})`。**不是 ICU 字符串**，但 ICU 的 plural/select/number/list 都有对应。
- **富文本**：消息函数接收调用方提供的渲染回调，类型是泛型 `<T>(p: {name: string; strong: (text: string) => T}) => (string | T)[]`。目录不依赖 JSX 类型，组件传 `(t) => <strong>{t}</strong>`。语序由译文决定（实测，见 `removeComponent`）。
- **类型安全**：键、参数名、参数类型、目录完整性、译文的参数签名，全部由 `tsc` 检查（实测，§7）。没有字符串键，所以不需要模块增强，也不需要类型层解析。
- **目录与加载**：每个 locale 一个文件，内部按面板分节（`entityTree.*`、`inspector.*`）。需要的话也可以按面板拆文件，再用对象展开合并。en-US 静态 import，作为源和兜底；其他语言用 `() => import("./zh-CN.ts")` 懒加载。`setLocale` 有「后发者胜」的保护（实测）。
- **编译步骤**：无。
- **工具**：见 §6.4。没有现成的抽取工具，但因为不写源语言字符串作键，本来就不需要抽取。
- **测试**：普通 vitest，Node 环境，不需要插件（实测）。
- **许可证、体积、维护**：自有代码约 100 行，零第三方依赖（signal 来自 Solid 本身）。

### 3.2 `@solid-primitives/i18n` 3.0.0

- 提供 `flatten`（嵌套目录展平成点路径）、`translator(dict accessor, resolveTemplate)`、`resolveTemplate`（`{{ name }}` 替换）、`richText`（`<tag>…</tag>` 映射到 JSX）、`chainedTranslator`/`proxyTranslator`，加载方式是 Solid 2 的异步 `createMemo` 配合 `<Loading>`（发布包 README 与 `dist/index.d.ts`）。
- **类型**：键有类型（`keyof Flatten<Dict>`）。**函数型条目的参数完全有类型**，但 `{{ }}` 字符串模板的参数类型是 `BaseTemplateArgs = Record<string, unknown>` 且可选，要逐条用 `template<{name: string}>()` 标注才有类型。`richText` 的文档明说标签名与渲染表之间「can't be caught at compile time」。
- **没有复数和格式化**，要自己接 `Intl.PluralRules`。
- **框架绑定**：`dist/index.js` import 了 `solid-js` 的 `DEV`，`.d.ts` import 了 `@solidjs/web` 的 `JSX`。3.x 只支持 Solid 2，2.x 只支持 Solid 1。
- **结论**：等于本方案的函数型目录，再加一个点路径 `t("a.b")` 风格的 API。点路径键对类型推导更重，也更难做未使用键检测。它能提供的只有 `richText`（无类型），不值得为此绑定 Solid 大版本。

### 3.3 i18next 27 （+ Solid 绑定）

- **类型**：通过 `declare module 'i18next' { interface CustomTypeOptions { resources: … } }` 增强，键是 `ParseKeys<…>`，插值参数由 `InterpolationMap` 从 `{{var}}` 字符串里推出，内建格式映射到类型：`number`/`currency` → `number`、`datetime` → `Date`、`list` → `readonly string[]`（i18next 仓库的类型文档，经 context7）。复数用 `_one`/`_other` 后缀键加 `count` 选项。缺参是否在 `tsc` 报错：未核实。
- **ICU**：需要 `i18next-icu` 插件加 `intl-messageformat`。
- **Solid**：没有官方绑定。`solid-i18next` 0.0.8 还不支持 i18next 27；`@mbarzda/solid-i18next` 2023 年后停更。自写绑定很简单（`languageChanged` 事件里 bump 一个 signal，`t` 先读这个 signal）。
- **工具**：`i18next-cli` 1.94（SWC 抽取、lint、类型生成）很完整。
- **结论**：功能最全，但运行时是字符串键加一层很重的类型体操，后端加载、语言检测、命名空间这些能力 Editor 都用不上。它的价值在大规模多语言与 TMS 生态，与「第一版只有 en-US」不匹配。

### 3.4 FormatJS（`@formatjs/intl` 6 / `intl-messageformat` 12）

- **消息格式**：完整 ICU MessageFormat（plural/select/selectordinal/number/date skeleton/富文本标签），是 TMS 支持最广的格式。
- **类型**：消息 id 可以通过全局增强 `FormatjsIntl.Message { ids: keyof typeof messages }` 收窄。参数类型要靠 `formatjs/enforce-message-types` **ESLint** 规则的 `generateTypes` 自动补泛型，或者 `FormatjsIntl.MessageArguments` 映射表（FormatJS 文档，经 context7）。本仓库只用 Biome，要拿到参数类型得为此引入 ESLint，或者自己写生成器。`declare global { namespace … }` 是环境声明，`erasableSyntaxOnly` 下允许。
- **Solid**：无绑定，`createIntl` 加 signal 即可。
- **编译**：运行时可以直接解析 ICU 字符串（无编译步骤）；`@formatjs/cli compile --ast` 是可选的预编译。
- **结论**：适合做「以后要接 TMS 时」的运行时（§6.6），不适合当第一版的类型安全基座。

### 3.5 Lingui 6

- 宏（`t`、`msg`、`<Trans>`、`plural`）在构建时展开成 ICU 消息。消息 id 默认由源文本生成，`lingui extract` 产出 PO 目录，`lingui compile` 编译成运行时目录（Lingui 官方文档 library rules，经 context7）。Solid 下要把 `@lingui/babel-plugin-lingui-macro` 加进 `vite-plugin-solid` 的 babel 选项，或者用 `lingui({ macroTransform: true })` 放在 `solid()` 之前（Lingui Solid 教程）。
- **工具最完整**：抽取、统计缺失、伪本地化（CLI 依赖 `pseudolocale`）、PO 文件对译者友好。
- **对本仓库的问题**：
  1. 用了宏的逻辑模块在裸 Node 和 Vitest `unit` project 里都跑不了，除非给 Vitest 也加变换，违背 ADR-0009 的精神。
  2. `@lingui/solid` 6.12.0 的 peer 是 `solid-js ^1.8.0 || ^1.9.0`，不支持 Solid 2。
  3. 「抽取 → 编译」是两步生成流程。
  4. 文档明确要求「Do not call t … at module level」，命令注册表这类模块级常量要改用 `msg` 描述符再在渲染处 `i18n._()`。
- **结论**：适合「源语言字符串即键、专职译者走 PO」的产品团队，不适合这里。

### 3.6 Paraglide JS 3

- **模型**：消息存在 `messages/{locale}.json`（inlang 消息格式；复数和选择写成 `declarations` + `selectors` + `match` 变体，`plural` 底层是 `Intl.PluralRules`；富文本是 `{#link}…{/link}` 标记），编译成带类型的 ESM 函数 `m.greeting({ name })`。未用到的消息可以被 tree-shake（Paraglide README 与 docs/variants.md、docs/markup.md）。
- **类型安全**：键和参数都有类型（README 的「Fully Typesafe」，`emitTsDeclarations` 生成 `.d.ts`）。
- **locale 切换**：`setLocale()` 默认会整页重载或导航；`setLocale(locale, { reload: false })` 被文档标为「client-only escape hatch」，用于「persistent authoring or real-time workspace」这类必须保住内存状态的表面，不会帮你重渲染，也不会改 `<html lang>`（docs/basics.md）。Editor 正是这种情况：页面里跑着 Edit/Play App 的 Worker 和撤销历史。接 Solid 的办法是 `overwriteGetLocale(() => localeSignal())`，让每个消息函数读 signal，从而被追踪。这一点是**推断，未实测**。
- **编译步骤**：要么在 `editorPage()` 里加 `paraglideVitePlugin`（在用户 Project 的 dev server 上），要么用 CLI 生成后提交。ADR-0009 允许「提交代码生成的结果」，但多了一个「改 JSON → 重新生成 → 提交」的环节，生成物也要排除在 Biome 之外。
- **工具**：inlang 生态（Sherlock VS Code 扩展、ESLint/oxlint 规则、机器翻译）。依赖很重（`@inlang/sdk` → `@lix-js/sdk`、kysely），只在开发期需要。
- **按 locale 懒加载**：Paraglide 的模型是按消息 tree-shake，而不是按 locale 分包。具体生成结构未核实。
- **结论**：如果以后要在多个前端之间共享消息、接 inlang 工具链，它是最好的选择。对一个只有 en-US 的桌面编辑器，编译步骤、重依赖和 `reload:false` 逃生口的代价都高于收益。

## 4. 对比表

| | 基线（推荐） | @solid-primitives/i18n | i18next | FormatJS | Lingui | Paraglide |
|---|---|---|---|---|---|---|
| Solid 细粒度更新 | signal，实测 | 自带（accessor） | 自写绑定 | 自写绑定 | `@lingui/solid`（仅 Solid 1） | `overwriteGetLocale` + signal（推断） |
| 组件外 / 命令注册表 | `m()` 或选择器 | `t()` 闭包 | `i18next.t` | `intl.formatMessage` | 只能用 `msg` 描述符 | `m.*()` |
| 复数/选择 | `Intl.PluralRules` 函数 | 无 | 后缀键 / ICU 插件 | ICU | ICU | 变体 |
| 富文本 | 泛型回调，有类型 | `richText`，无类型 | 绑定组件 | 标签回调 | `<Trans>` | 标记 + 适配器 |
| 键类型 | tsc | tsc | 模块增强 | 全局增强 | 无键（源文本） | 生成 |
| 参数类型 | tsc（函数签名） | 仅函数条目 | `InterpolationMap` | 要 ESLint 自动补 | 宏里是 JS 表达式 | 生成 |
| 编译步骤 | 无 | 无 | 无 | 可选 | **必须**（宏 + extract + compile） | **必须**（生成） |
| 裸 Node / Vitest unit | 是（实测） | 要 Solid 2 | 是 | 是 | 否 | 生成后是 |
| 缺键 | tsc | tsc | 类型 + CLI | CLI | CLI | lint |
| 伪本地化 | 自写约 30 行（实测） | 无 | 插件 | 无内建（未核实） | 内建 | 未核实 |
| TMS 友好 | 否（TS 文件） | JSON 可 | 是 | 是（ICU） | 是（PO） | 是（JSON + 插件） |
| 依赖 | 0 | 1（绑定 Solid 大版本） | 2–3 | 3 | 5+，含 Babel | 开发期重 |

## 5. Intl 在 Electron 与 Node 中的可用性（实测）

用同一个脚本在 Node 24.20.0（仓库的 Vitest 环境）和 Electron 45.4.1（`ELECTRON_RUN_AS_NODE=1`，同一个二进制、同一份 ICU 数据）里检查：

| | Node 24.20.0 | Electron 45.4.1 |
|---|---|---|
| ICU / Unicode | 78.3 / 17.0 | 78.2 / 17.0（Chromium 156.0.8078.100，V8 15.6） |
| `NumberFormat`、`DateTimeFormat`、`RelativeTimeFormat`、`ListFormat`、`PluralRules`、`DisplayNames`、`Segmenter`、`Collator`、`DurationFormat`、`Locale` | 全部存在 | 全部存在 |
| `supportedLocalesOf`（en-US、zh-CN、ja-JP、de-DE、ar-EG、ru-RU、pl-PL、fr-FR、ko-KR、pt-BR、he-IL） | 每个构造器 11/11 | 每个构造器 11/11 |

两边输出逐字相同，例如：`de-DE` 数字 `1.234.567,891`；`zh-CN` 单位 `16.67毫秒`；`zh-CN` 相对时间 `昨天`；`ru-RU` 复数 1/2/5/21 → `one,few,many,one`；`ar-EG` 0/1/2/3/11/100 → `zero,one,two,few,many,other`；`DurationFormat` `1 min, 5 sec`。

- Node 官方二进制默认是 full-icu，所以 Vitest 里格式化结果与 Electron 一致。不同 ICU 小版本之间可能有细微的 CLDR 差异（这里是 78.3 对 78.2，没有观察到）。断言格式化结果的测试应显式传 locale，不要依赖进程默认 locale（`LANG` 环境变量会影响 Node 的默认值）。
- 渲染进程没有单独实测，但它和 `ELECTRON_RUN_AS_NODE` 用的是同一个二进制和同一份 `icudtl.dat`（推断）。
- 结论：所有需要的 `Intl.*` 在两边都可用，**不需要任何 polyfill**。`Intl.DurationFormat` 也可以用（帧时间、动画时长）。

## 6. 推荐方案的设计要点

### 6.1 文件与 API（原型已实现）

```
packages/editor/src/i18n/
  format.ts   formatters(locale) → { number, list, plural }，按 locale 缓存
  en-US.ts    export const enUS = {...}; export type Messages = typeof enUS
  zh-CN.ts    export const zhCN: Messages = {...}       // 只是示范，第一版不交付
  pseudo.ts   pseudoLocalize(catalog) → 同形状的伪本地化目录
  i18n.ts     m()、locale()、fmt()、setLocale(locale)
```

- 每个目录在文件顶部绑定**自己 locale 的** formatter（`const { plural } = formatters("zh-CN")`），所以复数规则跟着目录走，不跟着全局状态走，也没有循环 import（仓库开着 `noImportCycles`）。
- `fmt()` 给组件格式化目录之外的数字和列表（Inspector 数值、统计）用，读的是当前 locale。
- 初始 locale 由页面启动代码决定，然后传给 `startEditor`：URL 参数 `?locale=en-XA` 优先（E2E 和 agent 用），其次是 `navigator.languages` 里第一个受支持的语言，最后回退到 en-US。
- 页面根部加一个 effect 同步 `<html lang>`。`dir` 先固定为 `ltr`，布局用逻辑属性（`margin-inline-start` 等），给 RTL 留路。

### 6.2 Solid 中的用法

```tsx
<h2>{m().entityTree.title}</h2>
<button aria-label={m().commands.play} />
<p>{m().inspector.removeComponent({ name: c.name, strong: (t) => <strong>{t}</strong> })}</p>
```

命令注册表：

```ts
type Command = { id: string; title: (msg: Messages) => string; run(): void };
// 命令面板：<For each={commands}>{(c) => <li>{c.title(m())}</li>}</For>
```

### 6.3 加一门语言

1. 复制 `en-US.ts` 为 `xx-YY.ts`，标注 `: Messages`，翻译。缺消息、多消息、参数签名不对都会让 `tsc` 失败。
2. 在 `i18n.ts` 的 `catalogs` 里加一行 `"xx-YY": async () => (await import("./xx-YY.ts")).xxYY`。`Locale` 类型由这张表推出，语言选择器直接列它的键。

如果要真正做到「只加文件」，可以用 Vite 的 `import.meta.glob`，但裸 Node 不认识它，违背 ADR-0009。一行注册换来源码直出，划算。

### 6.4 工具：缺失、未使用、硬编码、伪本地化

- **缺失键 / 多余键 / 参数错**：`tsc`。原型用 `@ts-expect-error` 固化了 5 种错误（未知键、缺参数、参数类型错、目录缺消息、译文读不存在的参数），`pnpm typecheck` 通过即说明它们都是真错误（实测，另外把指令去掉后逐条看到了 TS2551/TS2741/TS2322）。
- **未使用键**：一个 vitest 用例，把 `enUS` 展平成 `entityTree.title` 这样的路径，在 `packages/editor/src/**/*.{ts,tsx}` 的源码文本里找 `.entityTree.title`，找不到就失败。前提是约定「总是写完整路径 `m().a.b`，不把 `m().a` 存进变量」。没有原型。
- **硬编码文案**：Biome 2.6 的 GritQL 插件。下面这个规则在 Biome 2.6.8 上实测能报出 JSX 文本和字面量 `title`/`aria-label`/`placeholder`/`alt`，放过 `{m().x}`：

  ```grit
  engine biome(1.0)
  language js(typescript,jsx)

  or {
    JsxText() as $node where { $node <: r"(?s).*[A-Za-z].*" },
    JsxAttribute(name=$name, initializer=$node) where {
      $name <: r"aria-label|title|placeholder|alt",
      $node <: r"(?s)\s*=?\s*\".*"
    }
  } where {
    register_diagnostic(span=$node, message="User-facing text goes through the message catalog.")
  }
  ```

  在 `biome.json` 里用 `"plugins": [{ "path": "…grit", "includes": ["packages/editor/src/**/*.tsx"] }]` 限定到 Editor。注意 GritQL 正则里的括号会被当作捕获组（实测报 `regex pattern matched 1 variables`），所以要写成不带括号的形式。
- **伪本地化**：`en-XA` 是 `pseudoLocalize(enUS)`：加重音、加长约 40%、加方括号，函数型消息也包装了（实测 `[Ƥĺàý ~~]`）。界面上没被括号包住的文字就是漏网的硬编码；被截断的方括号说明布局放不下长文案。Electron E2E 可以开 `?locale=en-XA` 跑一遍关键面板，检查溢出。这正是地图里「伪本地化 / 文案溢出检查是否进验收」那一项的低成本做法。

### 6.5 测试

- 逻辑模块里的文案直接断言 en-US 字符串。
- 切换语言的测试：`await setLocale(…)` 之后先 `flush()` 再断言（Solid 2 的批处理语义）。测试之间用 `afterEach` 恢复 en-US。
- 组件测试（浏览器）断言可访问名称时，同样取 `m()` 里的值，不要复制字面量，这样改文案不会打碎测试。

### 6.6 升级路径（如果以后要接外部翻译 / TMS）

调用方只看到 `m().section.key(params)`，所以可以只换目录的**来源**：

1. en-US 仍是 TS 源目录（类型的唯一来源）。
2. 其他语言改成 ICU JSON（`{"entityTree.selected": "{count, plural, other {已选择 # 个实体}}"}`），运行时用 `intl-messageformat` 把每条编译成函数，组装成 `Messages` 形状。
3. 一个 vitest 用例用 `@formatjs/icu-messageformat-parser` 解析每条译文，检查它用到的参数是 en-US 函数参数的子集，并且每个键都存在。这样把 `tsc` 的检查换成测试期检查。

这一步需要 1 个运行时依赖加 1 个开发依赖，组件代码不用改。在那之前不引入。

## 7. 原型（本分支）

- 位置：`packages/editor/src/i18n/{format,en-US,zh-CN,pseudo,i18n}.ts` 与 `i18n.test.ts`。为了在 Node 里得到真正的 Solid 2 响应式，`editor` 加了依赖 `@solidjs/signals` 2.0.3（catalog 里写死版本）。仅限研究分支。
- 运行：`pnpm vitest run packages/editor/src/i18n`（7 passed），`pnpm typecheck`（通过），`pnpm check`（无新问题）。`packages/editor` 的其余测试和 `test/package-graph.test.ts` 也通过。
- 用例覆盖：
  1. 带类型参数的复数（`1,200 entities selected`）与列表格式化。
  2. 切到 zh-CN 后，命令注册表的标题 memo 重算且只重算一次；zh-CN 懒加载。
  3. `fmt()` 跟随 locale（`Mesh和Light`）。
  4. 富文本回调。
  5. `en-XA` 伪本地化（含函数型消息）。
  6. 连续切换时后发者胜。
  7. 5 条 `@ts-expect-error` 类型检查。
- 没做：Solid 组件里的实际渲染（JSX 变换属于框架迁移票）、未使用键测试、GritQL 规则接入仓库的 `biome.json`（现有 Preact 界面全是硬编码文案，接入会让 `pnpm check` 失败）。

## 8. 风险与开放问题

- **译者体验**：TS 目录要求译者会读函数签名。只要没有外部译者，这就不是问题；有了就走 §6.6。
- **目录规模**：几百条消息的 `typeof enUS` 对 TS 7 毫无压力（推断：这是普通对象类型，不涉及模板字面量类型体操）。i18next、`@solid-primitives/i18n` 那类点路径展平类型在大目录上才会慢。
- **Solid 版本**：如果框架票选了 Solid 1.9，就把 `@solidjs/signals` 换成 `solid-js` 的 `createSignal`，并给单元测试配 `browser` 条件，否则 Node 里拿到的是非响应式的服务端构建。Solid 2 下没有这个问题。
- **`Intl` 对象创建成本**：`format.ts` 按 locale 缓存 `PluralRules` 和整数 `NumberFormat`；`number(value, options)` 每次新建 `NumberFormat`。如果 Inspector 拖拽时每帧格式化很多数值，再按 options 加缓存。
