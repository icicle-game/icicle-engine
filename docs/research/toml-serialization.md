# 研究：TOML 作为引擎序列化格式

问题：用 TOML 取代 JSON，作为项目、场景、材质等文件的序列化格式之前，需要先弄清哪些事实。调查日期为 2026-11-24。规范、其他引擎和校验工具的事实都来自一手来源，每条都附了链接。库的符合度、加载情况、体积和速度是本机实测，环境见文末「实验方法」。

## 结论与推荐

1. **解析库选 `smol-toml` 1.9.1。** 理由如下：
   - 它是唯一一个同时满足以下各条的候选：在 toml-test 的 1.0 与 1.1 有效用例上全部通过；零依赖、纯 ESM；在裸 Node 24、`worker_threads`、浏览器页面、浏览器 module Worker 里原样加载，经 Vite 8 加载也正常；纯 JS 解析里最快（1000 实体场景 5.6–6.9 ms）；体积最小之一（min 16.6 KB，gzip 6.6 KB）。
   - 它的 `stringify` 不能用来写规范输出：
     - 它分不出 f32 与整数，值为整数的 number 会写成整数。
     - `-0` 会写成 `0`。
     - 值为 `null` 的键被静默丢掉；数组里有 `null` 时直接抛错。
2. **写出由引擎自己完成**：用一个按 Component Schema 驱动的规范发射器，约 100 行，沿用现有的 `fieldJson` / `shortestF32`。f32 写最短十进制；没有小数点也没有指数时补 `.0`；`-0.0`、`nan`、`inf` 原样写。字符串需要自己转义，不能直接用 `JSON.stringify`，原因见 §3。
3. **读宽、写窄**：读用 TOML 1.1 解析器，手写的多行内联表、`\e` 都能读。规范输出只用 TOML 1.0 的子集，于是只认 1.0 的工具也能读（Tombi 的默认版本就是 1.0）。
4. **场景布局用 `[[entities]]` 加每个 Component 一个子表 `[entities.components."icicle.Transform"]`，一行一个字段**（下称布局 A）。这和 smol-toml、js-toml、@std/toml 的默认 `stringify` 输出一致，人和 agent 手写时最自然。
   - 1000 实体时，体积是两空格 JSON 的 60%，行数是一半。改一个字段只改一行。git 的 hunk 头会自动显示实体的 `id = "…"`。
   - 另一种写法是每个 Component 一行内联表（布局 B），行数再少 60%，但改任一字段都要改整行。组件里内联的匿名材质等嵌套对象会变成超长行。
5. **TOML 没有 `null`。** 需要定一条约定：
   - 字段为 null 时，键省略。现在等于默认值的字段本来就省略，null 正是 entity 和 asset 字段的默认值。
   - 定长数组里的空位写 `""`。Scene Id 至少一个字符，资产引用至少带 `种类:`，所以 `""` 没有歧义。
   - Scene JSON Schema 里的 `["string","null"]` 随之改掉。
6. **校验沿用现在的做法**：解析成普通对象之后，照旧交给 `decodeFields` 报带路径的错。TOML 的值域是 JSON 的子集（引擎不用日期类型），所以生成的 JSON Schema 能直接校验解析结果，Taplo 和 Tombi 也是这么做的。
   - 语法错误：smol-toml 的 `TomlError` 自带行列。
   - 带路径的 schema 错误需要行列时，在报错路径上用 `toml-eslint-parser` 的 AST 把路径映射到 `行:列`。实测约 25 行代码即可，见 §6。热路径不必引入它。
7. **不做注释保留的往返编辑。** 引擎写出的文件是规范输出，与今天的 JSON 一样不保留注释。候选的保留格式库各有缺陷，见 §2。

## 1. TOML 1.0 与 1.1

TOML 1.1.0 已经发布：CHANGELOG 记为 2025-12-18，GitHub release 发布于 2025-12-24（[CHANGELOG](https://github.com/toml-lang/toml/blob/main/CHANGELOG.md)，[release](https://github.com/toml-lang/toml/releases/tag/1.1.0)）。相对 1.0.0（2021-01-11）的变化：

- 内联表允许换行和尾逗号（#904）。1.0 原文："Inline tables are intended to appear on a single line. A terminating comma … is not permitted"。
- 基本字符串新增 `\xHH`（#796）和 `\e`（#790）转义。
- 日期时间和时间可以省略秒，例如 `14:15`（#894）。
- 整数和浮点的范围放宽为"实现可以支持任意大小，建议至少 64 位有符号整数和 binary64"（#1058，[1.1.0 规范](https://github.com/toml-lang/toml/blob/1.1.0/toml.md)）。
- 其余是澄清：注释不影响产出的表（#950）；dotted key 在何处定义表（#859）；允许亚毫秒精度（#805）。

TOML 1.0 里与引擎相关的规定（[1.0.0 规范](https://github.com/toml-lang/toml/blob/1.0.0/toml.md)）：

- **整数**："Arbitrary 64-bit signed integers … should be accepted and handled losslessly. If an integer cannot be represented losslessly, an error must be thrown." JS 的 number 只能精确表示到 2^53。引擎的整数字段都是 u32/i32，不受影响。
- **浮点**：按 IEEE 754 binary64；必须有小数部分或指数部分；"The decimal point, if used, must be surrounded by at least one digit on each side"。所以 `1` 是整数，`1.` 和 `.5` 非法。`-0.0`、`+0.0`、`inf`、`-inf`、`nan` 都合法。
- **没有 null**：规范全文没有 null 类型。
- **键序**："Key/value pairs within tables are not guaranteed to be in any specific order." 键序不是语义的一部分，但所有被测 JS 库都按文本顺序产出对象键。
- **数组可以混合类型**："Values of different types may be mixed." TOML 0.5 不允许，见 §2 里 @iarna/toml 的失败。
- **内联表自包含**：不能在大括号外再往里加键，也不能用它扩展已定义的表。同一个表、同一个键都不能定义两次。
- **表数组 `[[x]]`**：按出现顺序追加元素；`[x.sub]` 属于最近一个 `[[x]]` 元素。已经静态定义的数组（`x = []`）不能再用 `[[x]]` 追加。

官方一致性套件是 [toml-test](https://github.com/toml-lang/toml-test)。v2.0.0（2025-12-18）起默认测 1.1；`tests/files-toml-1.0.0` 和 `files-toml-1.1.0` 分别列出两个版本的用例。本次实测用的提交是 `96fd088`（2026-10-27）：1.0 有 208 个有效用例、509 个无效用例；1.1 有 218 个有效用例、502 个无效用例。

## 2. JS/TS 库

下表全部是实测：Node v24.20.0，Chromium 159 headless，Vite 8.3.8（仓库内版本），esbuild 0.28.2。

| 库@版本 | 许可 / 最近发布 | toml-test 1.0（有效 / 无效） | toml-test 1.1（有效 / 无效） | Node 24 与 worker_threads | 页面：原样 ESM / Vite | Worker：原样 ESM / Vite | min / gzip |
|---|---|---|---|---|---|---|---|
| **smol-toml@1.9.1** | BSD-3 / 2026-10 | 208/208，492/509 ¹ | 218/218，494/502 | ✅ ✅ | ✅ ✅ | ✅ ✅ | 16.6 KB / 6.6 KB |
| toml-eslint-parser@1.0.3 | MIT / 2026-01 | 207/208，508/509 | 217/218，499/502 | ✅ ✅ | ✅ ✅ | ❌² ✅ | 38.8 / 10.2 KB |
| @ltd/j-toml@1.38.0 | **LGPL-3.0** / 2023-01 | 208/208，501/509 | 只支持 1.0 | ✅ ✅ | ✅ ✅ | ✅ ✅ | 46.2 / 16.3 KB |
| toml@5.0.1 | MIT / 2026-10 | 207/208，498/509 ¹ | 217/218，500/502 | ✅ ✅ | ❌ CJS / ✅ | ❌ CJS / ✅ | 35.4 / 9.0 KB |
| js-toml@2.0.2 | MIT / 2026-11 | 208/208，500/509 ¹ | 218/218，502/502 | ✅ ✅ | ❌² ✅ | ❌² ✅ | **327.9 / 101.6 KB** |
| @decimalturn/toml-patch@3.3.3 | MIT / 2026-11 | 208/208，498/509 ¹ | 218/218，500/502 | ✅ ✅ | ✅ ✅ | ✅ ✅ | 86.1 / 26.2 KB |
| @rainbowatcher/toml-edit-js@0.6.5（WASM） | MIT / 2026-03 | 207/208，498/509 ¹ | 217/218，500/502 | ✅ ✅ | ✅ ✅ | ❌³ ❌³ | 打包失败（`node:fs`） |
| @std/toml@1.0.11（JSR） | MIT | 185/208，429/509 | 186/218，422/502 | ✅ ✅ | ✅ ✅ | ❌² ✅ | 14.3 / 4.5 KB |
| @iarna/toml@2.2.5 | ISC / **2020-04** | 190/208，482/509 | 189/218，474/502 | ✅ ✅ | ❌ CJS / ❌⁴ | ❌ / ❌⁴ | 打包失败（`stream`） |
| @shopify/toml-patch@0.3.0（WASM） | 未标许可 / 2025-04 | 只有 `echoToml` 和 `updateTomlValues`，没有通用 parse | | ✅ ✅ | ❌ / ❌⁵ | ❌ / ❌⁵ | 打包失败（`fs`、`path`、`util`） |

表注：

- ¹ 1.0 无效用例里没拒绝的，主要是 1.1 新增的语法：多行内联表、尾逗号、省略秒、`\x` 转义。smol-toml 有 17 个没拒绝，其中 9 个属于这一类。这些库是 1.1 解析器，没有 1.0 严格模式。smol-toml 在 1.1 下没拒绝的 8 个用例与 1.1 语法无关：6 个是不存在的日期，例如 2 月 29 日、30 日（`feb-29`、`feb-30`），引擎不用日期类型，不受影响；另 2 个是文件中间出现 BOM（`bom-not-at-start-02/03`）。
- 有效用例的唯一失败多是 `integer/long`：库用 number 返回 ±2^63 一类的大整数，丢了精度。
- @std/toml 漏掉了大量无效输入，例如 `array/extending-table`、注释里的控制字符。
- ² 依赖里有裸模块名，例如 `eslint-visitor-keys`、`chevrotain`、`@jsr/std__collections`。Chromium 159 的 module Worker 不继承页面的 import map，所以不经打包器加载不了。js-toml 在页面里也缺 `@chevrotain/gast`，另外依赖 CJS 的 xregexp。
- ³ shims 只在 `typeof window !== "undefined"` 时走浏览器分支，Worker 里抛出 "asynchronous init not support for current platform"。
- ⁴ 经 Vite 加载时报 "global is not defined"。
- ⁵ 是 wasm-bindgen 的 nodejs 目标，依赖 `require("fs")`；经 Vite 加载时报 "TextEncoder is not a constructor"。

ADR-0009 要求引擎包能被裸 Node、Vite 和 Vitest 原样加载，Task Pool 的 Worker 也要能加载。按这一条，能进入 core 的只有 **smol-toml、@ltd/j-toml、@decimalturn/toml-patch**：它们零依赖、纯 ESM，四种场景全过。j-toml 是 LGPL-3.0，2023 年后再无发布，而且只支持 1.0，所以排除。

**速度。** 1000 和 5000 实体的场景，由 showcase 场景复制而来；每个库都先验证了解析结果与源数据深相等，再计时；表中数值为中位数。单位：ms。

| | 解析 A，1000 实体 | 解析 B，1000 实体 | 序列化，1000 实体 | 解析 A，5000 实体 | 序列化，5000 实体 |
|---|---|---|---|---|---|
| `JSON.parse` / `JSON.stringify`（基线） | 1.24 | | 1.45 | 6.08 | 7.0 |
| **smol-toml** | **6.89** | **5.57** | 3.17 | **38.7** | 17.3 |
| @rainbowatcher/toml-edit-js（WASM） | 12.7 | 11.9 | 11.2 | 63.8 | 56.9 |
| @iarna/toml | 19.5 | 18.6 | 12.6 | 100.9 | 63.3 |
| @decimalturn/toml-patch | 28.3 | 26.2 | 88.2 | 149.8 | 407.7 |
| @ltd/j-toml | 30.5 | 30.5 | 135.6 | 180.3 | 624.8 |
| @std/toml | 32.1 | 35.1 | 6.6 | 304.7 | 36.6 |
| js-toml | 43.5 | 39.2 | 8.1 | 228.0 | 46.2 |
| toml | 44.2 | 49.8 | 不支持 | 223.1 | 不支持 |
| toml-eslint-parser（含 AST） | 44.3 | 42.3 | 不支持 | 234.9 | 不支持 |
| 本研究的规范发射器原型（布局 B） | | | 4.1 | | |

**序列化的行为差异**，同一组输入下实测：

| 输入 | smol | iarna | j-toml | js-toml | toml-patch | toml-edit-js | @std/toml |
|---|---|---|---|---|---|---|---|
| `1`（JS number） | `1` | `1` | `1.0` ⁶ | `1` | `1` | `1` | `1` |
| `-0` | `0` ❌ | `-0.0` | `-0.0` | `-0.0` | `-0.0` | `0` ❌ | `0` ❌ |
| `1e-7` | `1e-7` | **`1e-7.0`（非法 TOML）** | `1e-7` | `1e-7` | `1.0e-7` | `0.0000001` | `1e-7` |
| `{n: null}` | 静默省略 | 静默省略 | 抛错 | 抛错 | 抛错 | 静默省略 | **写成空表 `[n]`** |
| `["x", null]` | 抛错 | **静默丢成 `["x"]`** | 抛错 | 抛错 | 抛错 | **静默丢掉** | 抛错 |
| BigInt | 整数 | 整数 | 整数 | 整数 | 整数 | 抛错 | **静默丢掉** |

- ⁶ j-toml 把 number 一律当浮点，BigInt 当整数，按 JS 类型区分。smol-toml 加 `numbersAsFloat: true` 后行为相同，但 `-0` 仍写成 `0.0`。

**往返编辑（保留注释和格式）：**

- @decimalturn/toml-patch 的 `patch(src, obj)`：保留了注释和行内注释。
  - 标量位置原来是 `1.0`，改成 3 后仍写 `3.0`。
  - 数组元素 `1.0` 改成 4 后却写成 `4`，类型从浮点变成了整数。
- toml-edit-js 的 `edit(src, path, v)`：
  - 改顶层键 `game` 时抛出 "path key is empty"。
  - 替换 `components` 时整张表改成内联写法，表上方的注释被删除。
- toml-eslint-parser：AST 带 `range` 和 `loc`，可以按节点做文本替换，结果精确，但要自己写定位和替换逻辑。
- 以上缺陷加上第 7 点（引擎写出本来就是规范输出），说明不值得为往返编辑引入依赖。

## 3. 确定性输出：哪些要自己控制

同一数据要逐字节相同，规范发射器必须自己决定以下各项。没有一个通用 `stringify` 能全部满足：

| 项 | 规则建议 | 原因 |
|---|---|---|
| 整数还是浮点 | 按 Component Schema：f32 一律写浮点，u32/i32 和版本号写整数 | JS 的 number 不带这个区分。通用库要么写成整数，要么一律写浮点 |
| f32 的文本 | 沿用 `shortestF32(x)` 得到最短的可还原十进制，再取 `String(y)`；如果结果匹配 `^-?\d+$`，补 `.0` | JS 的 `Number#toString` 本来就输出能还原的最短形式，`1e-7`、`1e+21` 这类指数形式都是合法的 TOML 浮点 |
| `-0`、NaN、±Inf | 写 `-0.0`、`nan`、`inf`、`-inf` | TOML 都能表示。`scene.ts` 里"JSON 丢 -0、存不了 NaN 和 Inf"的 shortcut 注释可以撤掉 |
| null | 键省略；数组空位写 `""` | TOML 没有 null |
| 键序 | 头部（`format`、`[components]`）、实体按 Entity 升序、Component 按注册名、字段按 Schema 声明顺序（沿用 ADR-0019） | TOML 规定键序没有语义；但在同一个表里，标量键必须写在子表之前，否则会被归到后面的子表 |
| 键的引号 | 匹配 `[A-Za-z0-9_-]+` 的写成裸键，否则写成带引号的基本字符串。Component 注册名都含 `.`，所以总是写成 `"icicle.Transform"` | 引号写法要确定，不能随库而变 |
| 字符串转义 | 自己转义：`"`、`\`、U+0000–U+001F 中除 tab 以外的控制字符、U+007F；只用 `\b \t \n \f \r \" \\ \uXXXX`；不写多行字符串 | `JSON.stringify` 不转义 U+007F，而 TOML 要求转义；它还会把孤立代理写成 `\ud800`，TOML 不允许 `\u` 指向代理码点。所以孤立代理要报错 |
| 数组 | 一律内联，元素之间用 `, ` 分隔，单行，不加尾逗号 | 只用 1.0 子集 |
| 内联表 | `{ k = v, … }`，空表写 `{}`，单行，不加尾逗号 | 1.0 不允许多行内联表 |
| 空行与结尾 | 每个 `[[entities]]` 和每个子表前空一行，文件以 `\n` 结尾，不写 BOM | 与现在的 JSON 规则相同 |

f32 的写法举例：`0.1` 写成 `0.1`，`1` 写成 `1.0`，`1e-7` 写成 `1e-7`，`-0` 写成 `-0.0`，`Math.fround(0.1)` 经 `shortestF32` 后写成 `0.1`。

读取一侧建议宽松：f32 字段写成整数 `1` 也接受；smol-toml 默认把两者都返回为 number，行为天然如此。下次保存时，发射器会改写成规范形式。

## 4. 嵌套结构的取舍与实测

数据来源：把 showcase 场景复制成 N 个实体（坐标和旋转随机，按 f32 取最短十进制），每 4 个实体中有 1 个带 `icicle.ChildOf`。

```toml
# 布局 A：表数组 + 每个 Component 一个子表（smol-toml、js-toml、@std/toml 的默认 stringify 也是这个形状）
format = "icicle.scene@1"

[components]
"icicle.Transform" = 1

[[entities]]
id = "crate-2"

[entities.components."icicle.Transform"]
translation = [-2.0, 3.5, 0.95]
rotation = [0.0, -0.198669, 0.0, 0.980067]

# 布局 B：每个 Component 一行，用 dotted key 加内联表
[[entities]]
id = "crate-2"
components."icicle.Transform" = { translation = [-2.0, 3.5, 0.95], rotation = [0.0, -0.198669, 0.0, 0.980067] }
```

| 1000 实体 | 字节 | gzip | 行数 |
|---|---|---|---|
| JSON，两空格（`scene.save` 现在的写法：数组每个元素占一行） | 646,691 | 44,212 | 31,576 |
| TOML 布局 A | 386,186（60%） | 38,239（86%） | 15,759（50%） |
| TOML 布局 B | 368,061（57%） | 37,772（85%） | 6,444（20%） |

5000 实体时三者的比例与上表一致：JSON 3.24 MB，A 1.94 MB，B 1.85 MB。

用 `git diff` 对比的结果：

- **改一个字段**：
  - JSON 的改动只有一行，就是那个数字；但上下文只能看到 `"translation": [`，看不出是哪个实体。
  - A 改一行 `translation = [...]`，hunk 头自动显示 `@@ … @@ id = "crate-2"`。原因是 git 默认的 funcname 规则匹配顶格以字母开头的行，正好是实体的 `id` 行。
  - B 改的是整个 Component 那一行，上下文里直接有 `id = "crate-2"`。
- **插入一个实体**：JSON 增加 15 行，A 增加 9 行，B 增加 5 行；三者都是纯新增，没有改动已有行。
- **合并冲突粒度**：A 和 JSON 一样以字段为单位；B 以 Component 为单位，两人改同一个 Component 的不同字段时会冲突。

A 与 B 的体积只差 5%。A 的字段级 diff、与通用库默认输出同形、以及对嵌套值的容忍度（例如内联的匿名材质），都比 B 更合适，所以推荐 A。

`[[entities]]` 保留文件顺序，满足 ADR-0019 的"文件顺序就是生成顺序"。在文件中间插入一个 `[[entities]]` 块是合法的。

材质（`*.material.json`）、项目文件（`icicle.json`）、Import Settings 都是浅层结构，直接写成顶层键值对加一两个表即可。例如材质：

```toml
shadingModel = "icicle.pbr@1"

[params]
baseColorFactor = [0.6, 0.62, 0.6, 1.0]
metallicFactor = 0.0
roughnessFactor = 0.9
```

Run script（`*.run.json`）里有 `{ "$gte" = -100 }` 这类断言。这类键要加引号，TOML 1.0 允许混合类型数组，所以写得出来。但它的嵌套很深，1.0 的内联表又只能写在一行里，手写起来不如 JSON 顺手。是否迁移，应由迁移票单独决定。`.icicle/endpoint.json` 是机器之间交换的运行时文件，不属于项目或资产，没有迁移的理由。

## 5. 其他引擎的文本场景和资源格式

| 引擎与格式 | 实体和组件的组织 | 文件内引用 | 外部资源 | 优点 | 缺点 |
|---|---|---|---|---|---|
| **Godot 4** `.tscn` / `.tres`（[文档](https://docs.godotengine.org/en/stable/engine_details/file_formats/tscn.html)） | INI 风格的分节：`[gd_scene format=3 uid=…]`、`[ext_resource]`、`[sub_resource]`、`[node name= type= parent="Arm/Hand"]`、`[connection]`；属性写在节内 | `SubResource("id")`；节点用父路径表示层级，根节点没有 `parent`，它的子节点写 `parent="."` | 文件头部有显式的 `[ext_resource type= uid="uid://…" path="res://…" id="2_x"]` 表，值里用 `ExtResource("id")` 引用 | 外部资源表让依赖一目了然；id 用保存路径的 hash 作种子，已有 id 会复用，diff 稳定（[源码](https://github.com/godotengine/godot/blob/master/scene/resources/resource_format_text.cpp)） | 自定义语法；sub_resource 必须写在引用它之前；在编辑器外移动文件会让 `uid://` 和 `.uid` sidecar 漂移（[4.4 UID 说明](https://godotengine.org/article/uid-changes-coming-to-godot-4-4/)） |
| **Bevy** RON 格式 `DynamicWorld`（`.scn.ron`） | `( resources: {…}, entities: { "0v0": ( components: { "full::type::Path": value } ) } )`；组件按类型路径排序（[示例](https://github.com/bevyengine/bevy/blob/main/assets/serialized_worlds/load_scene_example.scn.ron)） | 实体键是运行时的 index 加 generation，加载时经 `SceneEntityMapper` 重映射 | 值里直接写路径，例如 `"models/x.gltf#Scene0"`；没有外部资源表 | 与 ECS 一一对应 | Rust 类型路径泄露到文件里；实体键是运行时 id，人读不懂 |
| **Bevy BSN** | 0.19（2026-06-19）以 `bsn!` 宏的形式发布：`#Name` 命名实体，`Children [ … ]` 表示子实体，场景按 patch 分层；0.20（2026-10-08）改为场景引用必须加 `@` 前缀，列表里的实体之间用 `--` 分隔（[0.19](https://bevy.org/news/bevy-0-19/)、[0.20](https://bevy.org/news/bevy-0-20/)） | 用名字 | 写路径字符串 | 支持继承和 patch，适合 prefab | **还没有一方的 `.bsn` 文件加载器**，0.20 仍列在 "What's Next"；语法还在变 |
| **Unity** YAML（[格式](https://docs.unity.com/en-us/engine/current/manual/working-with-scenes/text-scene-format/format-description)） | 每个对象一个 YAML 文档 `--- !u!<classID> &<fileID>`；GameObject 用 `m_Component: - {fileID: N}` 列出组件 | `{fileID: N}`，fileID 在文件内唯一但"任意分配" | `{fileID, guid, type}`，guid 存在每个资产的 `.meta` 里，丢了 `.meta` 引用就断（[文档](https://docs.unity.com/en-us/engine/current/manual/assets-and-media/import-assets/asset-metadata)）；prefab 实例用 `m_Modifications` 的 propertyPath 补丁表示 | 浮点可以写成十六进制，无损往返 | UnityYAML 是受限子集，不支持注释；官方建议"Avoid generating or editing Unity YAML files directly"；行级合并不可靠，需要专用的 UnityYAMLMerge（[Smart Merge](https://docs.unity.com/en-us/engine/current/manual/version-control/smart-merge)） |
| **Defold** `.collection` / `.go`（protobuf 文本格式，[proto](https://github.com/defold/defold/blob/dev/engine/gameobject/proto/gameobject/gameobject_ddf.proto)） | 平铺的 `instances` 列表，每项有 `id`、`prototype`（路径）、`children`（id 列表）和变换字段；`.go` 里列出 `components` | 实体之间用 id 引用，id 必须唯一，而且必须写 | 写路径字符串，字段带 `(resource) = true` 标注 | 结构平铺，id 由人来起 | 嵌入的对象是转义后的 protobuf 文本，被塞进一个字符串里，diff 和合并都很差（[官方博客](https://defold.com/2025/07/11/editor-scripting-update/)） |
| **O3DE** `.prefab`（JSON，[文档](https://docs.o3de.org/docs/engine-dev/architecture/prefabs/)） | `ContainerEntity`、`Entities{ "Entity_[id]": { Components{ "Component_[id]": {"$type": …} } } }`、`Instances` | 用别名，例如 `"Parent Entity": "ContainerEntity"` | 资产写成 `assetId`（UUID 加 subId）加 `assetHint`（路径）；嵌套 prefab 只存路径加 JSON-Patch | 省略默认值；嵌套 prefab 用 patch 表示 | 别名是数字 id，人读不懂；patch 失败时只给警告 |
| **Unreal** | `.umap` / `.uasset` 是二进制；UE5 的 One File Per Actor 把每个 Actor 拆成单独的文件，减少冲突（[文档](https://dev.epicgames.com/documentation/en-us/unreal-engine/one-file-per-actor-in-unreal-engine)） | | | | 不能用文本 diff |

对 icicle 的启示：

- 现行设计（ADR-0019 和 ADR-0024）已经覆盖了这些格式的长处：可读的 Scene Id 代替数字 id，资产路径本身就是身份、不用 GUID sidecar，组件按名字排序，省略默认值。换成 TOML 只是换语法，不必引入 Godot 式的外部资源表。资产引用已经是自描述的字符串，外部资源表只会带来"表和用处两处都要同步"的成本。
- 只有一处值得记下：Godot 的 `ext_resource` 表能让"本场景依赖哪些资产"变成头部一眼可见的清单。如果以后需要做依赖预取，可以从实体里扫描出来，不需要写进文件。

## 6. TOML 下的 schema 校验与带路径的错误

- 没有官方的 TOML schema 语言。toml-lang 的 #792 "Proposal: TOML Schema" 已于 2025-03-17 关闭，维护者说它"only sufficient for very basic files"（[issue](https://github.com/toml-lang/toml/issues/792)）。事实上的标准是**直接用 JSON Schema 校验解析结果**：SchemaStore 里有 133 个 `fileMatch` 以 `.toml` 结尾的 schema，Cargo.toml 和 pyproject.toml 都在其中（[catalog](https://www.schemastore.org/api/json/catalog.json)）。
- **Taplo**（0.10.0）：
  - 支持 JSON Schema Draft 4。
  - 关联 schema 的方式有 `#:schema` 注释指令、根上的 `$schema` 键、配置文件和 catalog。
  - 错误定位的做法：先把 DOM 转成 `serde_json::Value`，交给 `jsonschema` crate 校验，再沿错误的 `instance_path` 回到带 span 的 DOM 取文本范围（[schema/mod.rs](https://github.com/tamasfe/taplo/blob/master/crates/taplo-common/src/schema/mod.rs)）。
- **Tombi**（1.11.3）：
  - 支持 draft-07、2019-09 和 2020-12，`#:schema` 指令与 Taplo 兼容。
  - 它有自己的校验器，直接遍历带 span 的文档树，并按 TOML 类型区分日期时间（[validator](https://github.com/tombi-toml/tombi/tree/main/crates/tombi-validator/src/validate)）。
  - 默认 TOML 版本是 1.0（`x-tombi-toml-version`），还能用 `x-tombi-table-keys-order` 按 schema 排序键（[文档](https://tombi-toml.github.io/tombi/main/docs/json-schema/)）。

对引擎的做法：

1. **加载时不需要 JSON Schema 校验器**。现在的 `decodeFields` 本来就在普通对象上做手写校验，报 `entities[3].components.icicle.Transform.translation[1]` 这类路径，还带 `candidates` 和 `hint`。解析库只要把 TOML 变成对象，这部分可以原样复用。agent 拿到的仍是路径。
2. 语法错误：smol-toml 的 `TomlError` 带 `line`、`column` 和一段代码摘录。实测 `x = [1, 2` 报 "expected comma or end of structure"，位于 2:1；重复的 `id` 报 "trying to redefine an already defined table or value"，位于 3:1。
3. 路径错误需要行列时，在**报错路径上**再用 toml-eslint-parser 解析一次（`tomlVersion: "1.0"` 或 `"1.1"` 可选），把 `[…, "components", "icicle.Transform", "rotation", 1]` 映射到 AST 节点的 `loc`。实测在布局 A 下定位到 `125:18`，在布局 B 下定位到 `61:85`，约 25 行代码。它比 smol 慢约 7 倍，只在出错时运行，所以无所谓。
4. 每个 App 照旧生成 Scene JSON Schema（`scene.schema`），它对 TOML 解析出的对象同样有效，只是 null 要按 §3 改。IDE 用户可以在文件顶部写 `#:schema <路径>`，让 Taplo 或 Tombi 识别。但 schema 随 App 的注册表变化，而规范输出不保留注释，所以这只能算可选的便利，不进格式。

## 7. 对现有代码的影响（供实现切片参考）

- 涉及的格式字符串有：`icicle.scene@1`、`icicle.project@1/2`、`icicle.pbr|toon|unlit@N`（材质）、`icicle.run@1/2`。仓库里这类 JSON 文件约 20 个：examples、test/*-project、mcp 测试项目。
- 需要改的写出点：`scene.save` 现在用 `JSON.stringify(saved.scene, null, 2)`（`packages/core/src/scene.ts` 约第 937 行），以及材质和 Import Settings 的写出。需要改的读取点：`readSceneFile` 里的 `JSON.parse`，以及项目、材质、Import Settings 的读取。
- 检查协议（Inspection Protocol）的传输仍然是 JSON。`scene.save` 不带 `path` 时返回的是对象，不是文本，不受影响。TOML 只出现在文件边界。
- World Hash 只依赖内存里的值，不依赖文本，所以不受影响。现有的不变式 `load(save(W))` 的 hash 等于 `W` 的 hash，同样适用于 TOML，可以直接作为验收测试。
- 依赖：`core` 增加 `smol-toml` 一个运行时依赖，零传递依赖；发行 bundle 增加约 6.6 KB（gzip）。

## 实验方法

- 环境：Node v24.20.0，pnpm；Chromium 159.0.8154.6（Playwright 1.65.1，headless）；Vite 8.3.8 dev server；esbuild 0.28.2（`--bundle --minify --format=esm --platform=browser`）。
- 符合度：逐个读取 toml-test `96fd088` 的 `tests/files-toml-{1.0.0,1.1.0}`。有效用例要求解析结果与期望 JSON 一致：整数接受等值的 BigInt 或安全范围内的 number，浮点按 `Object.is` 比较并区分 `-0`，日期只做宽松比较。无效用例要求抛错。这个对比没有检查用 number 返回时的整数与浮点之分。
- 加载：
  - 「原样 ESM」：静态服务器直接提供 `node_modules`，页面通过 import map 解析裸模块名。module Worker 不继承 import map，所以 Worker 的入口改用绝对 URL，但依赖内部的裸模块名仍然无法解析。
  - 「Vite」：经 Vite dev server 加载，与引擎在浏览器和 Worker 里的实际路径相同。
  - Node：主线程和 `worker_threads` 各加载一次。
  - 每个库都实际解析并重新写出 showcase 场景，以此判定成功。
- 速度：每项先预热，再在 1.5 s 内取至多 200 次的中位数。机器与其他 agent 共享，绝对值有波动，但同一轮里各库的相对排序是稳定的。
- 实验脚本在会话的 scratchpad 里，不入库。用 §3 的规则和上面的方法可以复现。
