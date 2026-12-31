# Editor 的界面文案全部经类型化的 Message Catalog，首发 en-US 与 zh-CN 并可即时切换；协议、日志与 CLI 保持英文；文案遵守一份语气、大小写与术语规则

> **Note:** 目录机制已由 [ADR-0077](0077-idiomatic-dotnet11-modernization.md) 取代：文案在 `I18n/*.json`，由源生成器生成强类型键。语言、语气与术语仍以本文为准。

现有自绘 GPU Editor 的标签写死英文、Tooltip 写死中文（`editor-workbench.ts` 的 dock 标签 Tooltip），同一个界面混着两种语言。退役的 Solid Editor 用过类型化消息目录（ADR-0035），机制可行，但它绑在 Solid signal 和 JSX 上。本 ADR 取代 ADR-0035，把同一思路改写到 ADR-0059 的 Editor App 与 ADR-0060 的"整树重建"模型上，并补上它没有的语气、大小写与术语规则。

## 范围：什么走目录，什么不走

**走目录**（Editor 自己写给人看的每一段文字）：Panel 标题、标签页、菜单名与菜单项、Editor Command 的标题与描述、按钮、字段标签、占位文字、Tooltip（标题行、描述行、不可用原因行）、无障碍名称、空状态、状态栏文字与操作回执、Toast、确认框、Settings 页、Start Screen、Quick Pick 条目、内置 Theme 名与 Layout 预设名、主题诊断与对比度报告的说明文字、Editor 产生的面向用户的错误，以及引擎自己的 Component、字段与枚举值的名字（文件、协议、复制的文字和控制台仍用原来的词）。

**不走目录，作为数据原样显示**：Entity 名、游戏自己的 Component 类型名、字段名与枚举值（由 schema 按固定规则人性化，各语言相同）、Asset Path 与文件名、用户 Theme 与 Named Layout 的名字、Theme Token 名（`surface.panel`）、日志行、引擎与协议返回的错误 `message`、GPU 名称、快捷键键名（`Ctrl`、`Shift`、`F5`、`Space` 按键盘印字，任何语言都不译）、语言自称（`English (US)`、`简体中文`）。

**永远是英文、不本地化**（面向 agent 与开发者，见下文"与协议的关系"）：Inspection Protocol 与 Host Method 的一切输出、`editor.*` 方法的结果、日志、`throw` 的程序错误、`icicle` CLI 与 MCP 的输出。

## 机制

位置 `packages/editor/src/i18n/`，不引入 i18n 库，没有编译步骤，Node 与 Vitest 原样加载。

```
i18n/
  en-US/<section>.ts     源目录，一个分节一个文件
  en-US/index.ts         export const enUS = { shell, menus, commands, ... }; export type Messages = typeof enUS
  zh-CN/<section>.ts     与 en-US 同名的分节
  zh-CN/index.ts         export const zhCN: Messages = {...}；文件头是译名表与 zh-CN 文风
  format.ts              formatters(locale): Formatters
  pseudo.ts              pseudoLocalize(enUS): Messages（en-XA）
  locale.ts              Locale、LanguagePreference、LANGUAGE_NAMES、matchLocale、catalog(locale)
  terms.ts               BANNED_TERMS（界面禁用词，见"术语"）
```

**分节**：`shell`（头部、状态栏、窗口标题）、`start`（Start Screen）、`menus`（顶层菜单名）、`commands`（Editor Command 标题与描述）、`panels`（Panel 标题，键为 Panel id 的 camelCase）、`dock`、`palette`、`settings`、`common`（Cancel、Discard 这类通用按钮）、`themeDiagnostics`，以及每个 Panel 一节，名字与 Panel id 的 camelCase 一致（`hierarchy`、`viewport`、`game`、`inspector`、`assets`、`console`、`timeline`、`vfxGraph`、`profiler`、`themeEditor`）。

**消息形态**：一条消息是字符串，或只接一个具名参数对象、带签名注解的函数。不用 ICU MessageFormat 语法：参数、复数与选择都是 TS，参数名与类型由 `tsc` 查。

```ts
// en-US/assets.ts
import { formatters } from "../format.ts";
const f = formatters("en-US");
export const assets = {
  emptyFolder: "This folder is empty.",
  importing: (p: { done: number; total: number }): string =>
    `Importing ${f.integer(p.done)} of ${f.integer(p.total)}`,
  selected: (p: { count: number }): string =>
    f.plural(p.count, { one: "# asset selected", other: "# assets selected" }),
};
```

- **复数**：`f.plural(count, forms)`，`forms` 是 CLDR 类别（`zero | one | two | few | many | other`，`other` 必填），`#` 代表按本 locale 格式化的数。每个目录用自己 locale 的 `formatters`，所以复数规则是自己的；zh-CN 只写 `other`。
- **选择**：写成 TS 的三元或查表，不另造语法。
- **键检查在编译期**：`type Messages = typeof enUS`，其他目录注解为 `Messages`；缺键、多键、参数名或类型错、函数签名不符都是 `tsc` 错误。**没有运行时缺键回退**，因为不可能缺键。
- **按编码映射的分节**：`themeDiagnostics` 的类型是 `Record<ThemeDiagnosticCode, (p: ThemeDiagnosticParams) => string>`，`ThemeDiagnosticCode` 是 `packages/ui` 导出的闭合联合类型。新增一个诊断码而不写文案，`tsc` 失败。以后任何引擎产生、Editor 想本地化的文字，都必须先变成这样一个闭合的 `code` 联合，不靠匹配英文字符串翻译。

**读取：从 `BuildContext` 读，没有模块级的"当前语言"**。ADR-0060 的 `ctx: BuildContext` 增加三个字段：`ctx.msg: Messages`、`ctx.fmt: Formatters`、`ctx.locale: Locale`。控件与 Panel 写 `ctx.msg.<section>.<key>`，固定两层，不解构、不存进模块常量、不用计算出来的键（编码分节除外）。切换语言与切换主题同一条路：Editor 换掉 `state.locale`、`state.messages`，把树标脏，下一帧整树重建，即时生效，不重启、不重建 Editor App。测试可以用任意 locale 构建同一棵树。

**状态里不存已渲染的字符串**：Toast、状态栏回执、对话框、Editor Command 的标题都存选择器或数据，在构建时才取文案，所以切换语言后已经弹出的 Toast 也跟着变。

```ts
interface EditorCommand {
  id: string;                                        // "scene.save"
  title: (msg: Messages) => string;                  // (msg) => msg.commands.sceneSave
  description?: (msg: Messages) => string;
  menu?: MenuId;                                      // "file" | "edit" | "entity" | "view" | "window" | "help"
  // ...
}
interface Toast { kind: "info" | "warning" | "error"; text: (msg: Messages) => string; detail?: string; actions?: CommandRef[] }
```

`detail` 是原样显示的数据（通常是协议错误的 `message`），不经目录。

**`packages/ui` 的控件没有内置文案**：滚动条、颜色字段、数值字段这类控件需要的每段文字都由调用方传入，引擎包里没有任何面向用户的界面字符串。UI 树的 `UiText`（ADR-0062 的文本节点字段）新增 `verbatim?: boolean`，不影响绘制，只供下文的伪本地化检查使用；Editor 显示数据时一律经 `verbatim(text)` 建节点。

**无障碍名称**：ADR-0062 的 `UiNode.name` 一律来自目录。纯图标按钮的 `name` 就是它的 Editor Command 标题，Tooltip 标题行、Command Palette 与 `editor.ui_tree` 读的是同一份；`name` 不含快捷键。

**Command Palette 搜索**：同时匹配当前语言的标题、en-US 标题和命令 id，所以 zh-CN 用户输入 `save` 或 `保存` 都能找到。条目显示为 "菜单名: 标题"（en-US `File: Save Scene`，zh-CN `文件：保存场景`）。en-US 目录始终在内存里，代价为零。

## 语言

**首发 en-US 与 zh-CN**，外加开发用的伪本地化 `en-XA`。理由一行：用户写中文，Noto Sans SC 子集已经决定随引擎附带（字体票），旧 Editor 证明维护两份目录的成本可接受；源文案仍是英文（项目约定"界面文案用英文"指的是源目录与代码）。

- `Locale = "en-US" | "zh-CN" | "en-XA"`；`LanguagePreference = "system" | "en-US" | "zh-CN"`。`en-XA` 不出现在任何选择列表里，只能由精确的 tag 选中（`--locale en-XA` 或手写 `settings.toml`）。
- **en-XA**：字符串里的拉丁字母换成带变音的同形字（`a→á`、`e→é`…），整条包进 `［` `］`，并在右括号前补 `ceil(0.3·长度)` 个"汉"字；函数消息只包裹与补字，不改参数值。它同时检查漏走目录的文字、30% 的长度膨胀和 CJK 字形回退与行高。
- **匹配**：`matchLocale(tags)` 依次看每个 tag：先精确匹配（不区分大小写），再按"语言 + 书写系统"匹配（`Intl.Locale#maximize()`）：`zh`、`zh-SG`、`zh-Hans-*` 得 zh-CN；`zh-TW`、`zh-HK`（Hant）跳过这个 tag 看下一个；任何 `en-*` 得 en-US；全都不匹配用 en-US。
- **启动时的语言**，依次取：`icicle editor --locale <tag>`（只管本次会话，不写偏好；不是已发布 locale 时以错误退出并列出可用值，与 `--theme` 一致）→ `settings.toml` 的 `[appearance] language`（`"system"` 时跳过；非法值当作 `"system"`，并弹一次 Toast）→ 系统语言 → en-US。
- **系统语言**：`packages/node-io` 的 `user-config.ts` 增加 `systemLanguages(env): string[]`：依次取 `LANGUAGE`（冒号分隔列表）、`LC_ALL`、`LC_MESSAGES`、`LANG`，去掉 `.UTF-8` 与 `@…` 后缀、`_` 换成 `-`，忽略 `C` 与 `POSIX`；最后追加 `Intl.DateTimeFormat().resolvedOptions().locale`（Windows、macOS 走这一项）。`cli` 的 `icicle editor` 构建 Editor App 时把结果注入，Editor 包自己不读环境变量。

**偏好与切换**：

```toml
# <config>/icicle/editor/settings.toml
[appearance]
language = "system"      # "system" | "en-US" | "zh-CN"
theme = "glacier"
# ...ADR-0060 的其余外观键
```

- 放在 `[appearance]`：语言在 Settings 的 Appearance 页，ADR-0060 的热重载规则（监听 `settings.toml`、100 ms 去抖、外观键变了立即应用）因此原样覆盖它。写入同 ADR-0060：重读文件、只改一个键、临时文件加 rename。
- **Editor Command** `view.language`，args `{ language?: LanguagePreference, persist?: boolean = true }`：带 `language` 时切换并写偏好；不带时打开 Quick Pick，列出 System、English (US)、简体中文，上下移动即实时预览，Enter 确认，Esc 还原（与 `view.theme` 同一套交互）。不绑默认快捷键。标题 en-US "Change Language…"，zh-CN "更改语言…"。
- **入口**：View 菜单 › Language 子菜单（三项单选，就是带参数的 `view.language`）；Settings › Appearance 第一行 "Language" 下拉；Command Palette。
- 语言名一律用自称，不随界面语言变：`English (US)`、`简体中文`。"System" 一项写成 `msg.settings.languageSystem({ name })`，en-US `System (简体中文)`，zh-CN `跟随系统（English (US)）`，括号里是系统解析出的语言。
- **Tooltip 的语言就是界面语言**，与 Tooltip 所属控件读同一份目录；不再有"标签英文、Tooltip 中文"。

**字体与排版**：不按 locale 换字体。Text Engine（`text-engine-and-bundled-fonts` 那份 ADR）按脚本分段，紧挨汉字的引号与标点自动取 Noto Sans SC 的全宽字形；它不在中西文之间自动加空，所以 zh-CN 目录手写半角空格（见 zh-CN 文风）。字号沿用 ADR-0060 的 `type.*`，zh-CN 不另设字号，最小 11 px 的底线照旧。

## 与协议的关系

- **协议保持英文**：Inspection Protocol 与 Host Method 的错误 `message`、日志、`editor.*` 结果、`icicle` CLI（含 `icicle theme check`）与 MCP 的输出都是英文，与用户选的界面语言无关。agent 读到的、写进测试与文档的总是同一套字。
- `editor.commands` 的 `title` 是 en-US 标题；`editor.state.theme.available[].name` 对内置主题是 en-US 名，对用户主题是文件里的名字。agent 要对照中文截图，读仓库里的 zh-CN 目录即可，不在协议里加本地化字段。
- 引擎包（`core`、`gpu`、`render`、`ui`、`host-*`、`node-io`）不 import 目录；`packages/editor` 只在构建界面的代码里读 `ctx.msg`，它自己的日志与程序错误写英文字面量。
- **主题诊断**：ADR-0060 的诊断定形为 `ThemeDiagnostic { severity: "error" | "warning", code: ThemeDiagnosticCode, path: string, params: Record<string, string | number>, message: string }`。`message` 是 `packages/ui` 生成的英文，供协议与 CLI；界面里显示 `ctx.msg.themeDiagnostics[code](params)`，`path`（TOML 键路径）原样显示。对比度报告一行由 `msg.themeEditor.contrastRow({ fg, bg, ratio, floor })` 组成，Token 名原样，比值 `fmt.decimal(ratio, 1)`。
- **界面显示协议错误**：标题句来自目录、说明 Editor 想做什么失败了；协议错误的 `message` 作为 `detail` 原样显示在下一行（`type.caption`、可选中复制），不改写、不翻译、不按字符串匹配去换成别的话。
- **新增协议能力**：`editor.state` 增加 `locale: { active: Locale, preference: LanguagePreference, available: Locale[] }`（read）。切换走现有的 `editor.run_command {id: "view.language", args: {language}}`，不另开方法。

## 语气与格式

**大小写只有一条判断：给东西起名字的用 Title Case，读起来是一句话的用 Sentence case。**

| Title Case | Sentence case |
|---|---|
| Panel 标题、标签页、菜单名与菜单项、Editor Command 标题、按钮、对话框标题、Settings 页名与分区标题、字段与开关标签、列标题、分段控件与下拉的选项、Tooltip 标题行、内置 Theme 与 Layout 预设名 | Tooltip 的描述行与不可用原因行、占位文字、空状态、Toast、对话框正文、状态栏回执与进度、视口里的临时提示、诊断说明 |

- **Title Case 的规则**：首词与末词大写；冠词（a、an、the）、并列连词（and、but、or、nor、so、yet）和不超过四个字母的介词（as、at、by、for、from、in、into、of、off、on、onto、to、via、with）小写；连字符两侧都大写（`Sub-Emitter`）。例：`Save Layout As…`、`Reveal in File Manager`、`Add from Assets…`、`Snap to Grid`。
- **Sentence case 里的术语**：普通名词小写（entity、component、scene、asset、project、layout、theme）；Panel 名与界面里有名字的地方保持大写（Viewport、Inspector、Command Palette、Start Screen）；Component 与 Asset 的类型名是专名（Animation Player、Mesh Renderer、Animation Clip）。例："No entities in this scene."、"Select an entity in the Viewport"。
- **缩写**按惯用写法：UI、GPU、CPU、FPS 作标签时全大写，作单位时 `fps` 小写（`60 fps`）；产品名 `icicle` 永远小写。不用全大写的标签（ADR-0060）。

**Editor Command 标题**：动词开头的动宾短语（`Save Scene`、`Frame Selection`、`Create Empty Entity`）。三种例外：打开或聚焦 Panel 的命令用 Panel 标题（`Hierarchy`）；开关命令写开启时的状态（`Snap to Grid`、`Reduce Motion`、`Show Stats`），菜单里打勾，不写 `Toggle X`；带参数的单选项（某个 Theme、Layout、语言）显示选项本身的名字，挂在父子菜单下。

**省略号**：动作还需要用户再给输入才会发生（打开对话框、Quick Pick、文件选择、表单、要求起名）时，标题末尾加 `…`（U+2026，不写三个点）；打开一个本身就是目的地的界面（Settings、某个 Panel）不加。例：`Open Project…`、`Save Scene As…`、`Change Theme…`、`New Theme…`、`Settings`、`New Scene`（立即执行，首次保存才问路径）。

**Tooltip**（ADR-0058"每个纯图标按钮都有 Tooltip"的具体形状）：
1. 标题行：Command 标题（Title Case），快捷键右对齐、`type.caption`、`text.tertiary`，写成 `Ctrl+K`；
2. 描述行（可选，最多两行）：动词开头的祈使短语，不加句号（"Move the camera to fit the selection"）；不写默认值，不重复标题；
3. 不可用原因行（仅不可用时）：以 `Available …` 或 `Requires …` 开头（"Available while playing"、"Requires a selection"），不加句号。
不对应动作的项（状态栏的帧率、GPU）标题行是名词短语（`Frame Rate`），描述行说明它显示的是什么。

**标点**：完整句子（空状态、Toast、对话框正文）以句号结尾；标签、标题、Tooltip、占位文字、状态栏不加句号。不用感叹号；不写 "please"、"successfully"、"Oops"、"Something went wrong"、"Error:"、"Failed to"。可用缩约形（couldn't、isn't），标题里不用。引用用户给的名字用弯引号 `“Default”`；并列信息用前后带空格的 `·`（`60 fps · 16.6 ms`）；补充说明用前后带空格的 em dash（`No selection — showing scene settings`）；尺寸用 `×` 且不加空格（`1920×1080`）。占位文字写"动词 + 搜索对象"（`Filter entities`、`Search commands`），不加省略号。空状态是 "No <things> <context>." 加最多两个 Command 链接，不写 "press" 或 "click"，快捷键放括号里（`… or create an entity (Ctrl+N)`）。确认框按钮写具体动词（`Delete Theme`、`Discard Changes`），不用 `OK` / `Yes` / `No`，取消一律 `Cancel`。操作回执用过去时、不加句号（`Saved main.scene`），进度用 `Importing 3 of 12`。

**错误消息 = 发生了什么 + 怎么办**：
1. 标题句：用户的动作失败写 `Couldn't <动词> <对象>.`（"Couldn't save “main”."）；状态不对写 `<对象> <is/has> <问题>.`（"“fjord” has 2 errors."）。
2. 第二句（只在用户确实能做点什么时）：祈使句说怎么办（"Check that the folder is writable."），或者给最多两个动作按钮，动作就是 Editor Command（`Retry`、`Open Themes Folder`）。
3. `detail`：引擎或协议的原始 `message`，原样附在下面。
不写堆栈，不只给错误码，不责怪用户（不写 "You entered an invalid …"，写 "Snap step must be greater than 0."）。

**数字与单位**：
- 显示用的数（状态栏、计数、统计、报告）经 `ctx.fmt`：`integer(n)` 带千分位（`1,204`），`decimal(n, digits)` 固定小数位，`percent(r)` 整数百分比（`67%`），`quantity(n, unit, digits)` 写成"数 + 空格 + 单位符号"，单位符号在所有语言里相同：`ms`、`s`、`fps`、`m`、`px`、`KB`、`MB`、`GB`（按 1000 进位，与单位字面意思一致）；`°` 与 `%` 不加空格。精度：毫秒 1 位小数、fps 整数、百分比整数、距离按字段精度。不用 `Intl` 的 unit 样式，免得 zh-CN 变成 "16.6毫秒"。
- 可编辑的数值字段（Inspector、Settings 输入框）是数据，与语言无关：不分组、小数点固定 `.`、按字段精度取最短表示，输入也只认 `.`。
- 时间：Play 状态标签 `mm:ss.t`（`00:12.4`）；七天内的相对时间用 `Intl.RelativeTimeFormat(locale, { style: "narrow" })`（`2h ago`、`2小时前`），更早的用 `Intl.DateTimeFormat(locale, { dateStyle: "medium" })`。列表用 `Intl.ListFormat`。

**zh-CN 文风**（写在 zh-CN `index.ts` 文件头）：句内用全角标点（，。：；“”），省略号用单个 `…`；汉字与拉丁字母、数字之间留一个半角空格，全角标点两侧不留；命令标题是动宾结构（"保存场景"），按钮 2–4 字；不用"请""您""点击"，必须称呼时用"你"；不用感叹号；复数只写 `other`；错误同样是"发生了什么 + 怎么办"（"无法保存“main”。检查该文件夹是否可写。"）；快捷键键名、单位符号、Component 类型名与字段名不译。

## 术语

界面用词以 `GLOSSARY.md` 为准。下表是界面里出现的词和 zh-CN 译名；"禁用"一列的词不得出现在任何目录里（`terms.ts` 的 `BANNED_TERMS`，按词边界、不区分大小写匹配）。

| 概念 | en-US 界面 | zh-CN 界面 | 禁用 |
|---|---|---|---|
| Editor | Editor；产品名 icicle | 编辑器 | Studio、IDE |
| Project | Project | 项目 | Workspace、Solution |
| Project Template | Template | 模板 | Starter、Boilerplate |
| Example | Example | 示例 | Sample、Demo |
| Scene | Scene | 场景 | Level、Map、Prefab |
| Entity | Entity | 实体 | GameObject、Actor、Game Object |
| Component | Component | 组件 | Property、Properties、Attribute |
| Resource（ECS） | Resource | 资源 | Singleton |
| Asset | Asset | 资产（不用"资源"） | Content Folder |
| Panel | Panel；各 Panel 用标题 | 面板 | Tool Window、Pane |
| Island | 不出现在界面 | — | — |
| Hierarchy | Hierarchy | 层级 | Outliner、Scene Graph |
| Viewport | Viewport | 视口 | Scene View |
| Game View | Panel 标题 Game；句中 Game View | 游戏 / 游戏视图 | Game Window、Play View |
| Inspector | Inspector | 检查器 | Details |
| Asset Browser | Panel 标题 Assets；句中 Asset Browser | 资产 / 资产浏览器 | Content Browser、Project Browser |
| Console | Console | 控制台 | Output Log |
| Timeline | Timeline | 时间轴 | Dopesheet、Sequencer |
| VFX Graph | VFX Graph | VFX 节点图 | — |
| Profiler | Profiler | 性能分析 | Performance Monitor |
| Theme Editor | Theme Editor | 主题编辑器 | — |
| Command Palette | Command Palette | 命令面板 | Quick Open、Omnibox |
| Editor Command | Command | 命令 | Hotkey |
| Keymap | Keymap；单条绑定叫 Shortcut | 键位映射 / 快捷键 | Keybinding、Hotkeys |
| Layout / Named Layout | Layout；内置的叫 preset | 布局 / 预设 | Workspace |
| Theme | Theme | 主题 | Skin、Color Scheme |
| Density | Density：Default、Compact | 密度：默认、紧凑 | Compact Mode |
| UI 缩放 | UI Scale | 界面缩放 | Zoom（指界面时） |
| User Preferences | Settings（模态框名） | 设置 | Preferences、Editor Settings |
| Selection | Selection；句中 selected | 选中项 / 所选 | Active Object |
| Edit Mode / Play Mode | Edit / Play | 编辑 / 运行 | PIE、Play In Editor、Simulate |
| Play / Pause / Step / Stop | Play / Pause / Step / Stop | 运行 / 暂停 / 单步 / 停止 | — |
| Gizmo | Gizmo | Gizmo（不译） | Manipulator |
| Ground Grid | Ground Grid | 地面网格 | Floor |
| View Mode | View Mode：Lit、Unlit、Wireframe… | 视图模式：光照、无光照、线框… | Draw Mode、Shading Mode、Debug View |
| Start Screen | 不显示标题，头部写 icicle | 起始界面 | Welcome、Launcher、Hub、Project Manager |
| Undo Group | Undo / Redo（`Undo Move`） | 撤销 / 重做 | — |

内置 Theme 名：Glacier / 冰川、Light / 浅色、Basalt / 玄武岩、High Contrast / 高对比度。Layout 预设：Default / 默认、Animate / 动画、VFX / VFX。顶层菜单：File / 文件、Edit / 编辑、Entity / 实体、View / 视图、Window / 窗口、Help / 帮助（Window 菜单指 Editor 的原生窗口及其中的 Panel，不是 Panel 的别名）。

禁用词按概念定，不按字面一刀切：`Perspective` 作为相机投影可用，作为 Layout 不可用；`Node` 在 VFX Graph 里指节点图节点可用，不能指 Entity。这类词不进 `BANNED_TERMS`，靠代码审查。

## 检查

- **`tsc`**：缺键、多键、参数错、译文签名错、诊断码缺文案。
- **Biome GritQL 插件 `biome/editor-ui-text.grit`**（`pnpm check`）：在 `packages/editor/src/**`（不含 `i18n/**` 与测试）里，字符串字面量或模板字面量含字母或汉字，且作为 `name`、`label`、`title`、`tooltip`、`placeholder`、`description`、`text`、`heading`、`message`、`hint` 属性的值，或作为 `text(…)`、`button(…)`、`toast(…)` 的参数，报错；`i18n/zh-CN/` 以外的任何文件出现汉字，报错（含 `packages/ui`）。`verbatim(…)` 的参数豁免。
- **`packages/editor/src/i18n/*.test.ts`**：
  - `messages.test.ts`：en-US 每个键在源码里至少以 `.<section>.<key>` 出现一次（编码分节除外），抓未使用的消息；
  - `title-case.test.ts`：`menus`、`commands`（标题）、`panels` 三节的每条英文都符合上面的 Title Case 规则；
  - `terms.test.ts`：en-US 与 zh-CN 目录的源文件文本里没有 `BANNED_TERMS`，也没有 `!`、`！`、`...`（三个点）；
  - `zh-CN.test.ts`：找出与 en-US 原样相同的译文，有意相同的（`Gizmo`、`VFX`、`FPS` 等）列在白名单里。
- **伪本地化用例**：`untranslated(tree)` 遍历构建好的 UI 树，报告既不以 `［` 开头、也没有 `verbatim` 标记的文本节点；每个 Panel 的组件测试在 en-XA 下跑一遍。`clipped(layout)` 报告行盒高于容器（纵向被裁切）的文本节点；无头截图在 zh-CN 与 en-XA 下各跑一组用它检查。横向省略是设计内的行为，不算裁切。
- **截图**：`icicle editor-shot` 增加 `--locale <tag>|all`，默认 en-US；非 en-US 的文件名带前缀 `<locale>-<theme>-<state>.png`。验收截图以 en-US 为准，zh-CN 与 en-XA 只用于检查裁切与回退。

## Considered Options

- **沿用 ADR-0035 原样（Solid signal + `m()` 全局函数）**：拒绝。新 Editor 没有 Solid；ADR-0060 已定"没有模块级的当前主题、经 `BuildContext` 传 Token"，文案走同一条路，切换语言就是整树重建，测试能用任意 locale 构建。
- **ICU MessageFormat 字符串 + `intl-messageformat`**：拒绝。参数与复数只能运行时校验，要么加库要么写解析器；TS 函数由 `tsc` 查类型，复数靠 `Intl.PluralRules` 已经够用。将来接外部翻译平台时，只把非源语言换成 ICU JSON。
- **字符串键 `t("scene.save")`**：拒绝。要靠类型体操才能查键与参数，"未使用的消息"也难查；两层属性访问天然可查。
- **把界面文字做成品牌字符串类型，让 `packages/ui` 的控件只收它**：拒绝。`packages/ui` 也给游戏用，游戏传普通字符串；品牌类型会把 Editor 的规则强加给引擎包。GritQL 规则加 en-XA 运行时检查覆盖同样的漏洞。
- **只发 en-US**（ADR-0035 最初的做法）：拒绝。用户写中文，CJK 字体反正随引擎附带；不发 zh-CN 时，现在中文 Tooltip 这类需求会以写死的方式回来。
- **默认语言固定 en-US、不跟系统**：拒绝。偏好默认 `system` 让中文系统开箱即中文；测试、截图与 agent 都显式指定 `--locale`，不受机器影响。
- **Tooltip 固定中文、界面固定英文**（现状）：拒绝。同一界面两种语言，读的人要来回切换；Tooltip 与控件读同一目录。
- **协议输出跟随界面语言**：拒绝。agent 的解析、测试断言和文档会随用户设置变化；协议是机器接口。
- **把协议错误按英文字符串匹配后翻译**：拒绝。引擎改一个词就静默失效；要本地化就先给它闭合的 `code`。
- **Component 类型名与字段名也翻译**：拒绝。它们是代码里的标识符，agent、脚本、文档与 Scene 文件都用英文名；翻译后在 Inspector 里看到的名字与写代码时用的对不上。
- **全部 Sentence case**（Windows 11、Material 的做法）：拒绝。游戏引擎编辑器（UE、Unity、Godot）的命令、标签与字段普遍用 Title Case，Component 字段名人性化后也是 Title Case；"名字 Title、句子 Sentence"一条规则就能判断。
- **单位走 `Intl.NumberFormat` 的 unit 样式**：拒绝。zh-CN 会输出"16.6毫秒""0.5米"，编辑器里的物理量应保持国际符号。
- **语言放 `[general]` 表**：拒绝。语言在 Settings 的 Appearance 页，放进 `[appearance]` 正好复用 ADR-0060 的热重载与写入规则。

## Consequences

- 取代 ADR-0035。沿用它的分节目录、`typeof enUS`、具名参数函数、`matchLocale` 的书写系统匹配、en-XA 与 zh-CN 白名单检查；不再有 Solid signal、JSX 规则、`translate="no"` 与 Electron 相关条目。
- 补充 ADR-0059：`editor.state` 增加 `locale`；`editor.commands[].title` 明确为 en-US。补充 ADR-0062：`UiText` 增加 `verbatim`；`editor.ui_tree` 的 `name` 是屏幕上实际显示的文字，因此跟随界面语言——它是屏幕的镜像，不是协议自己的说明文字；agent 按 `id` 与 `role` 定位节点，需要稳定文字时以 `--locale en-US` 启动。补充 ADR-0060：`BuildContext` 增加 `msg`、`fmt`、`locale`；`settings.toml` 的 `[appearance]` 增加 `language`；`ThemeDiagnostic` 定形为带 `code` 与 `params`。ADR-0061 中的三处示例文案按本文规则改写（主菜单按钮 Tooltip、`Reset to “Default”`、Viewport 空状态）。
- 加一门语言 = 加一个目录文件夹 + `catalog()` 里一行 + `LANGUAGE_NAMES` 一项 + `LanguagePreference` 一个值；调用方不改。
- 改 en-US 目录的改动必须在同一个改动里写好 zh-CN 译文：漏写时 `tsc` 失败，原样抄英文时 `zh-CN.test.ts` 失败；新术语先进 zh-CN `index.ts` 的译名表。每个 Panel 的实施票都自带它那一节的 en-US 与 zh-CN。
- 旧 `editor-workbench.ts` 的英文标签与中文 Tooltip 随它一起删除，不迁移。
- `.ts` 逻辑模块里不在上述属性名或调用里的字符串，GritQL 抓不到，靠"状态存选择器不存字符串"的约定、代码审查与 en-XA 用例兜底。
- GB2312 以外的罕见汉字、繁体与日文汉字依赖系统字体回退；在没有 CJK 字体的 Linux 上，用户自己的数据（Entity 名等）可能显示豆腐块，界面文案本身不受影响。
