# 序列化：引擎的作者文件是 TOML，按 `.i<类型>` 命名，由 JSON Schema 驱动的规范发射器写出

本 ADR 取代 ADR-0019 的格式部分（JSON、两空格缩进、`null` 写法）；ADR-0019 的覆盖范围、实体顺序、Scene Id、版本表与迁移仍然有效。

引擎定义格式、由人和 agent 编写、进版本库的文件一律是 TOML：Project Manifest 是 Project 根目录下固定名字的 `project.iproject`，Scene 是 `.iscene`，Material 是 `.imaterial`，Import Settings 是紧挨源文件的 `<源文件全名>.iimport`，Run Script 是 `.irun`。以后新增的作者文件沿用 `.i<类型>`，类型取术语表词条的小写。数据模型不随格式变化：Inspection Protocol 里的 Scene、Material、Run Script 仍是同样的 JSON 对象，格式版本号（`icicle.scene@1` 等）只描述数据形状，与语法无关。TOML 只出现在文件边界。不是作者文件的照旧：`package.json`、Endpoint File、Import Cache 记录、Asset Manifest、Baked Data、命令输出和测试快照。Editor 自己的偏好与 Layout 文件也是 TOML，但不进版本库，直接用解析库读写，不走规范写法。

读宽写窄。读取用 smol-toml，接受 TOML 1.1；语法错误报行列，结构错误仍由各格式原有的解码器报带路径的错（如 `entities[3].components.icicle.Transform.translation[1]`）。Scene 和 Material 的读取先看第一个非空白字符：是 `{` 就按 JSON 解析，否则按 TOML，因为 Importer 产出的 Scene 和 Material 是 JSON 文本；Run Script 和组件片段同样兼容 JSON。Project Manifest 和 Import Settings 只读 TOML。写出只有一个函数：给定值和它的 JSON Schema，按 Schema 的属性声明顺序排键（其余键保持给定顺序），按 Schema 的 `number` / `integer` 区分浮点和整数，只输出 TOML 1.0 的子集。表中的对象写成子表标题，只有 Scene 的实体和 Run Script 的步骤写成表数组，其余数组内联；所有键都以 `$` 开头的对象写成内联表；字符串只用基本字符串，只转义 TOML 要求转义的字符，所以资产引用永远是不含转义的原文。浮点写成 JS 最短往返十进制，没有小数点时补 `.0`，`-0.0`、`nan`、`inf` 原样写出；f32 的最短十进制由生产方取。同样的数据写出的字节因此逐字节相同；引擎重写文件时不保留注释。

TOML 没有 null。作为对象成员的 null 省略这个键；Scene 里 Entity 和 Asset 字段数组的空位写 `""`，读入时 `""` 与 null 同义；含 Entity 的字段在文件里缺席，表示无目标，而不是原始的 Entity 0，因为文件里的 Entity 只能是 Scene Id。Run Script 里的 null 有语义（期望值为 null 与“不检查”不同），写作 `{ "$null" = true }`。其余位置出现无法表示的 null，写出时报错并给出路径。

Scene 的布局是一个 `format` 键、一张 Component 版本表 `[components]`、可选的 `[resourceVersions]` 和 `[resources."<id>"]`，然后是按文件顺序排列的 `[[entities]]`：每个实体一行 `id`，每个 Component 一张子表 `[entities.components."<注册名>"]`，一行一个字段。全是默认值的 Component 写成空的子表标题。这样改一个字段只改一行，git 的 hunk 头会显示实体的 `id`。组件片段用同一个函数和同一份 Component 值的 Schema 写出。

从 JSON 迁移不做双读：`icicle migrate` 按 Project 的 Registry 把旧文件逐个转成规范 TOML，并改写其中指向旧扩展名的引用；每个新文件重新解析、与原值比较一致之后，才删除旧文件。Host 只认新文件名，找不到 Project Manifest 时提示运行这个命令。

## Considered Options

- **通用库的 stringify**：拒绝。分不清 f32 和整数，`-0` 写成 `0`，null 被静默丢掉或抛错，键序随库而变。
- **由 Component Schema 驱动发射器**：拒绝。只有 Scene 有 Component Schema；所有作者文件都有引擎生成的 JSON Schema，一个由 JSON Schema 驱动的发射器就覆盖了全部格式。
- **每个 Component 一行内联表**：拒绝。改一个字段要改整行，合并冲突粒度变粗，内联的匿名资产会变成超长行。
- **null 一律写成占位值**：拒绝。省略键对 Scene 足够；只有 Run Script 需要区分 null 与缺席。
- **保留注释的往返编辑**：拒绝。现有的保留格式库会改写数值类型或删掉注释，而引擎写出的本来就是规范输出。保留原文只在移动资产时按 token 替换引用。
- **兼容期内同时读旧文件名**：拒绝。每个读取点都多一条要测、日后要删的分支；引擎没有发布，一次性转换的代价更小。
- **Scene 版本表改名**：拒绝。会变成数据模型的改动，带来全仓库的修改和格式升级，换来的只是可读性。
- **Project Manifest 用自由文件名**：拒绝。浏览器和 core 必须不列目录就能找到它。

## Consequences

- `core` 有了第一个第三方运行时依赖 `smol-toml`（零依赖、纯 ESM，满足源码直出）。浏览器 bundle 增加约 6.6 KB（gzip）。
- 解析 TOML 比 JSON 慢约 5 倍：1000 个实体的 Scene 约需 6 ms。
- Editor 保存会丢掉 Scene 文件里手写的注释。
- 内联匿名资产在 Scene Schema 里没有字段类型，其中的数字按值写出，整数值写成整数。
- f32 的 `-0`、NaN、±Infinity 能在文件里往返；Inspection Protocol 仍是 JSON，传输时这些值照旧变成 null。
- `AssetKind.author` 接收资产的 JSON 形态，`asset.write {json}` 按扩展名写出规范 TOML，但不校验、不省略默认值。
