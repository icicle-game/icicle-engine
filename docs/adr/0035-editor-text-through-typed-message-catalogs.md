# Editor 界面文案经类型化的 TS 消息目录

> 已被 ADR-0062 取代：Solid Editor 已退役，自绘 GPU Editor 的文案机制、语言、语气与术语以 ADR-0062 为准。分节目录、`typeof enUS` 类型、具名参数函数、`matchLocale` 与 en-XA 伪本地化的思路由它沿用。

Editor 自己写的所有面向用户的文本（标签、标题、按钮、ARIA 名称、提示、空状态、状态文字、确认框、Editor 产生的错误消息）都从消息目录读取，不写死在组件里。不引入 i18n 库：消息目录是普通 TS 对象，加 `Intl.*` 和一个 Solid signal，没有编译步骤，裸 Node、Vite、Vitest 都能原样加载（ADR-0009）。

- **结构**：`packages/editor/src/i18n/`。`en-US/` 是源目录，每个分节一个文件（`shell` 是外壳；`dock` 是 Dock 自己的文案和给辅助技术的播报；`commands` 是 Editor Command 的标题，键是命令 id 的 camelCase；`keys` 是快捷键里显示的键名；其余每个 Dock 面板一个，名字与面板 id 一致），`type Messages = typeof enUS`。其他语言各一个文件 `export const xxYY: Messages = {…}`，再在 `i18n.ts` 的 `catalogs` 表里加一行。目录文件只能 import `../format.ts`，因此 Node 里的 E2E 和根目录测试能直接 import（`@icicle-engine/editor/messages`）。
- **读取**：固定两层 `m().<section>.<key>`。消息是字符串，或只接一个具名参数对象、签名带注解的函数；数值参数传 `number`，由目录用自己 locale 的 `formatters` 格式化。不解构 `m()`、不存进变量或模块常量、不用动态键；按状态取文案写成选择器表。
- **逻辑模块**：持续显示的状态暴露为数据（如 Pose Preview 的 `PoseStatus`、撤销冲突的 `UndoConflict`），由组件映射成消息，切换语言后跟着变；事件发生时生成的、给用户看的错误在生成时读 `m()`；程序错误和日志保持英文字面量。Electron 主进程不产生自写文案：原生对话框的标题和过滤器名由页面传入，Project 外的文件返回 `{ outside }`。
- **数据原样显示**：Entity 名、Component 类型 id、字段路径、枚举值、Asset Path、引擎返回的错误等是数据，承载它们的元素加 `translate="no"`。
- **locale**：页面启动代码依次取 `?locale=`、用户的语言偏好（值为 `"system"` 时跳过）、`navigator.languages`，交给 `matchLocale`，都不匹配时用 `en-US`；`await setLocale(…)` 之后才调用 `startEditor`。根组件把 locale 同步到 `<html lang>`。`matchLocale` 先做精确匹配，再按"语言 + 书写系统"匹配（`Intl.Locale#maximize()`）：`zh`、`zh-SG` 是 Hans，匹配 zh-CN；`zh-TW`、`zh-HK` 是 Hant，跳过这个标签，继续看下一个（修订：原为只按语言匹配）。`setLocale` 后发者胜，写入经 `flush`，resolve 后 `m()` 和依赖它的 memo 立即可见。没有运行时缺键回退，由 `tsc` 保证目录完整。交付 `en-US` 和 `zh-CN`（修订：原为第一版只交付 `en-US`），外加伪本地化 `en-XA`：它只由精确的 tag 选中，填充用汉字（修订：原为 `~`），所以也能顺带检查 CJK 字形回退和行高。语言偏好取 `"system" | "en-US" | "zh-CN"`，是用户级偏好，不属于 Project；Editor 用 View 菜单里的单选命令切换，切换时不重载页面。
- **检查**：`tsc` 抓缺键、多键、参数错和译文签名错；Biome GritQL 插件 `biome/ui-text.grit` 抓 Editor JSX 里的硬编码文案；根目录 `test/editor-messages.test.ts` 抓未使用的消息；`untranslated(root)` 在 `en-XA` 下找出没走目录的文本，组件测试和一个 Electron 冒烟 E2E 用它。`clipped(root)` 找出纵向被裁切的文字，en-XA 和 zh-CN 的 Electron 冒烟 E2E 都用它。`zh-CN.test.ts` 找出原样抄英文的译文，有意相同的条目列在白名单里。

## Considered Options

- **Paraglide JS 3**：拒绝。多一个编译步骤，开发期依赖重；默认 `setLocale` 整页重载，而 Editor 页面跑着 App Worker，不能重载。等要和其他前端共享消息时再考虑。
- **i18next、FormatJS、Lingui、`@solid-primitives/i18n`**：拒绝。分别要靠类型体操做字符串键、靠 ESLint 查参数类型、靠宏编译且只支持 Solid 1、模板参数没有类型。
- **单文件 en-US 目录**：拒绝。多个切片并行改文案时冲突集中在一个文件里；分节以后 `index.ts` 的冲突只有一行。

## Consequences

- 加一门语言 = 加一个目录文件 + `catalogs` 表里一行，调用方不改。要接外部翻译平台时，只把其他语言的来源换成 ICU JSON + `intl-messageformat`。
- 译者改的是 TS 文件。
- 新的 Editor 组件里写死的文案在 `pnpm check` 失败；`.ts` 逻辑模块里的字符串规则抓不到，靠上面的约定、代码审查和 `en-XA` 用例兜底。
- E2E 用 `enUS.*` 取名称，并以 `?locale=en-US` 打开页面，不受机器系统语言影响。
- 改 en-US 目录的改动，要在同一个改动里写好 zh-CN 译文：漏写时 `tsc` 失败，原样抄英文时 `zh-CN.test.ts` 失败。译名以 zh-CN 目录 `index.ts` 顶部的译名表为准。
- 随包的 Noto Sans SC 可变字体约 4.5 MB，排在系统 CJK 字体之后兜底，按 `unicode-range` 用到才加载。
