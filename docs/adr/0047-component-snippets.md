# 组件片段：复制粘贴 Component 用引擎按 Scene 编码写出的文本

Editor 要能把一个 Entity 上的 Component 复制到别的 Entity 上，包括在 Play App 里复制、粘到 Edit App 里。`world.get_components` 给出的 JSON 不能直接放进剪贴板：其中 Entity 字段是数值，只在一个 App 的一次运行里有效；它也分不出 f32 和整数，写不出和 Scene 文件同形的规范文本。所以复制粘贴是 Scene Plugin 的两个 Inspection Method。`scene.copy_components` 把一个 Entity 的若干 Component 写成**组件片段**：`format = "icicle.components@1"`，加一张 `versions` 版本表，再加 `components` 下每个 Component 一张表。值按 Scene 的规则编码：省略默认值，Entity 字段写 Scene Id，资产写引用字符串，匿名资产内联。`scene.paste_components` 读回片段，按版本迁移，在本 World 里解析 Scene Id，再对每个目标 Entity 的每个 Component 发一个 `insert`。已有的 Component 整个替换，未写出的字段回到默认值；没有的就添加，Required Component 照常补上。这些写入一次原子完成，并返回逆操作。

片段的文本格式就是 Scene 文件的文本格式（ADR-0046），用同一个发射器写、同一个解析器读：`tomlText` 加上每个 Component 的 `sceneValueSchema`，读取用 `parseDocument`，所以 JSON 写的片段也能读。null 与空位的约定和 Scene 相同：含 Entity 的字段缺席表示无目标，数组空位写 `""`。全是默认值的 Component 和 Tag 写成空表；和 Scene 不同，被 Required 补上的 Component 也不省略。Scene 换格式，片段随之换。Editor 只负责把文本放进系统剪贴板、再取出来。agent 用同样两个方法，或者直接手写片段。

## Considered Options

- **Editor 内存剪贴板，存 `world.get_components` 的值**：拒绝。Entity 数值换了 App 就失效，agent 也用不上，等于 Editor 专有的能力（ADR-0020）。
- **Editor 自己序列化**：拒绝。界面代码只能 import 协议客户端，没有 Component Schema，写不出规范的 f32。
- **片段就是只有一个实体的 Scene**：拒绝。要造一个假的 id；Scene 会省略全默认的 Required Component，用户点名复制的会丢掉；粘贴的语义也和加载 Scene 不同。
- **粘贴按字段合并（merge patch）**：拒绝。片段省略了默认值，合并会留下目标上原来的非默认值，粘贴后两边并不相同。

## Consequences

- 不复制 `icicle.SceneId`。默认也不复制 `icicle.ChildOf`，点名时才复制。
- Entity 字段的目标如果没有 Scene Id，复制时清空；目标的 Scene Id 在粘贴的 World 里不存在，粘贴时清空。两种情况都在结果的 `unresolved` 里列出路径，不报错。`icicle.ChildOf` 的父被清空就是没有父：目标成为根，不会被销毁。
- Component 版本升级以后，旧片段照样能粘贴，走和 Scene 相同的迁移。
- 粘贴的错误路径以 `text` 开头：语法错误在 `text`，格式不对在 `text.format`，版本在 `text.versions.<id>`，字段值在 `text.components.<id>.<字段>`。
