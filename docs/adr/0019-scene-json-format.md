# Scene 格式：JSON，文件顺序就是生成顺序，覆盖范围与 World Hash 相同

> 格式部分（JSON、两空格缩进、`null` 写法）已被 ADR-0046 取代；覆盖范围、实体顺序、Scene Id、版本表与迁移仍以本文为准。

Scene 是 `*.scene.json` 文件，头部是 `"format": "icicle.scene@1"` 和一张 Component 版本表（`{"icicle.Transform": 1, …}`），然后是可选的 `resources`（只含标记为状态的 Resource，如 Time 和 Rng）和 `entities` 数组。每个实体是 `{"id": <Scene Id>, "components": {<注册名>: <值>}}`。Scene 覆盖的范围与 World Hash（ADR-0012）严格相同：派生数据（GlobalTransform、Children 索引、Instance Pool 与 Sprite Pool 槽位、Sort Key）不写；Object Component 和对象 Resource 只有提供了序列化函数才写，否则在保存结果里列为"未覆盖"。于是 `load(save(W))` 的 World Hash 等于 `W` 的 World Hash，这是 Scene 的验收不变式。

**`entities` 的顺序有意义**：保存时按 Entity 升序写出（修订：改为层级先序，见 ADR-0042），加载时按文件顺序生成。World Hash 不依赖这个顺序，它按内容排列实体（ADR-0012）。这里有意偏离研究里"实体按 id 排序"的建议：按 id 排序会打乱作者写下的生成顺序。在文件中间插入一个实体是合法的，它就在那个位置生成。

其余规则都为了让同一状态逐字节相同、diff 最小：Component 按注册名排序，字段按 Component Schema 的声明顺序排列；等于默认值的字段省略，全部是默认值的 Component 写成 `{}`，Tag 也写 `{}`；会被 Required Component 自动补上、而且全是默认值的 Component 整个省略；`vecN` 和矩阵写成数组，`enum` 写名字，定长字符串写原文，`f32` 写成能还原出同一个 f32 的最短十进制；`entity` 类型的字段写目标的 Scene Id（没有目标写 `null`），父子关系就是 `"icicle.ChildOf": {"parent": "player"}`；资产引用写成 `"<种类>:<路径或名字>"` 字符串，由拥有该资产的 Plugin 负责它与运行时句柄的双向映射。两空格缩进，结尾换行。Component 版本低于当前注册版本时，按注册的迁移函数逐级升级；高于当前版本时报错。每个 App 能生成自己的 Scene JSON Schema，agent 写 Scene 前可以先校验。

Scene Id 是 `[A-Za-z0-9_.:/-]+` 字符串，在一个 World 内唯一，存在一个只活在 App Thread 上、带序列化函数的 Component 里（它因此参与 World Hash）。代码生成的实体可以没有 Scene Id；保存时按它在文件中的位置给它生成 `~<n>`，但不写回 World，所以保存不改变 hash。以 `~` 开头的 id 只在文件内部用于引用，加载时不会变成 Scene Id，这样读档后的 World 与存档前一样没有 Scene Id，hash 才能相等。

## Considered Options

- **实体按 Scene Id 排序**（研究建议，Godot 式）：拒绝。见上，会打乱作者写下的生成顺序。
- **Scene Id 用 UUID**：拒绝。agent 和人都读不懂，diff 里全是噪声；可读的名字（`player`、`player/sword`）由作者决定，冲突在加载时报错。
- **Component 键带版本（`icicle.Transform@1`）**：拒绝。每个实体都重复一遍版本，升级时要改每一处；一个文件里同一个 Component 只会有一个版本，放在头部即可。
- **在 Scene 里写 Entity 原始数值**：拒绝。Entity 只在一次运行内有效。
- **Bevy BSN 式的 patch 语法或自定义文本格式**：拒绝。JSON 有现成的 schema 校验，agent 也最熟。

## Consequences

- 作者想让某个 Component 不进存档，就要把它声明成派生数据；同时它也不进 World Hash。两者用的是同一个分类。
- 撤销一次销毁会在末尾重新生成实体，再保存时它在 Scene 里的位置随之变化；World Hash 只看内容，不变。（修订：逆操作恢复位置，见 ADR-0042）
- 检查协议里的 `entity` 字段用数值，Scene 里用 Scene Id 字符串；协议的输入两种都接受，字符串按 Scene Id 解析。与 Scene 一样，省略或写 `null` 表示没有 Entity，而不是 Entity 0。
