# Scene Overrides 的路径：精确 Entity id 优先，否则取最长的 Scene Instance 前缀；附加 Entity 落在它父链终点所在的最内层实例；查不到即 stale，解析失败即报错

本 ADR 取代三处否认覆盖的说法：

- ADR-0031 Considered Options 里"那就是 Prefab 覆盖了，范围太大"；
- ADR-0041 里"覆盖有意不做"；
- ADR-0066 视口单击一条里的理由"子树是派生内容，改了也会丢"。

Scene Overrides 已经实现：Scene Instance 根上的 `icicle.SceneOverrides`，以及 Scene Variant 的 `overrides`。经 `world.apply` 或组件片段粘贴改子树成员时，最小差量记入根的 Scene Overrides，改动不会丢。视口单击仍提升到实例根，这条交互不变。

下面的规则大多记录已有行为。"解析失败即报错"一节和等待加载中的嵌套 Scene 是本 ADR 带来的改变：以前这两种情况的错误被吞掉，按猜出的路径或 stale 处理。

**路径。** 路径是相对 Scene Instance 的 Scene Id 路径，用 `/` 连接。Scene Id 本身可以含 `/`，所以不能按 `/` 切段来解析。

**解析。**
- 先找 Scene 里 id 完全相同的 Entity。
- 找不到时，取最长的、指向 Scene Instance 的前缀，把 `/` 之后的部分放到那个嵌套实例的 Scene 里，按同一规则继续解析。
- 例如 `zone` 和 `zone/shop` 都是实例时，`zone/shop/counter` 属于 `zone/shop`。
- 一个 Entity 被这个实例自己的 Scene Overrides 加上 `icicle.SceneInstance` 后，它下面的路径也归它，按它改写后引用的 Scene 继续解析。
- 附加 Entity 自己是 Scene Instance 时也一样：它在落点上拥有下面的路径，和 base 实例一样参与最长前缀，也一样按它引用的 Scene 继续解析。

**定义与来源。**
- 路径的定义来自 Scene 本身（先解析 Variant 链），再叠加沿途每个嵌套实例自己写的 Scene Overrides。实例自己的 Scene Overrides 不算在内。
- 定义有四种来源：
  - base：Scene 的 Entity，Variant 继承来的也算；
  - Variant：Scene Variant 自己声明的 Entity；
  - 嵌套实例：嵌套 Scene Instance 里的 Entity，附加的实例和 Scene Overrides 变出来的实例也算；
  - 附加：Scene Overrides 加进来的 Entity。
- 把 Scene Variant 实例上的改动写回源文件时，按路径的最外层 Entity 是不是 Variant 自己的来分：自己的直接写进 `entities`，继承来的并入 `overrides`。附加 Entity 按它的锚来分，附加实例里面的条目跟着这个实例走。

**附加 Entity 落在哪里。**
- 从附加 Entity 沿 `parent` 往上走，链上可以经过同一集合里的其他附加 Entity；遇到的第一个非附加 Entity 叫锚。
- 锚本身是嵌套实例，或在嵌套实例里时，附加 Entity 折叠进最内层的那个实例。它的路径是：该实例的路径，加 `/`，再加 id 依次去掉每层实例 id 前缀后剩下的部分。
  - 所以 `{id = "sight", parent = "gun/mount"}` 和 `{id = "gun/sight", parent = "gun/mount"}` 都落在 `gun/sight`。
- 锚不在任何实例里时，路径就是 id。

**外层改内层的附加 Entity。**
- 外层的 `entities` 和 `removedEntities` 只在内层附加 Entity 落下的那一个路径上命中它。这里的外层可以是外层实例的 Scene Overrides，也可以是 Scene Variant 实例。
- 命中后，改写并入它的组件；移除则把它和挂在它下面的附加 Entity 一起去掉。

**查不到即 stale。**
- 没有命中任何定义的路径不会被删掉，留在 Scene Overrides 里。
- 它由 `scene.instance_overrides` 的 `staleTargets` 报告，生成时跳过。
- 实例自己的 Scene 尚未就绪时，它没有任何路径。

**条目对组件的作用。** `SceneEntityOverride` 是唯一的规则：`ApplyTo` 把一个条目作用到 Entity 列出的组件上，`Then` 把内外两个条目合成一个，结果与先后作用相同。生成、嵌套折叠、写回源文件和撤销都用它。对 Object Component，`set` 是整体替换，`{}` 也是一个值，照样记录；它没有可以单独撤销的字段，带 `field` 的撤销报 invalid params，写回期间又改过的整条保留。
- `set` 改已有组件的字段；组件可以是列出的，也可以是因为别的组件依赖它才有的。Object Component 整个替换。
- `add` 从默认值开始，已有该组件时也一样。
- `remove` 忽略没有的组件；剩下的组件还依赖它时报错。
- `set` 的目标没有该组件时报错。附加 Entity 也按这条规则，不会顺带新建组件。
- 内层条目不知道它作用的 Entity，所以内层条目单独不成立时，外层条目可以补救它；除此之外，合成与先后作用的结果和报错一致。
- 记录成员的改动是它的逆：移除组件后，World 会留下它依赖的组件，这时把留下的组件记成 `add`，重新生成后两边一样。反过来，写入一个组件会带回它依赖的组件：先前记成 `remove` 的，这时撤掉那条移除，并记下它现在的值与基底的差别。为 Scene Instance 增加的 Entity 按同一条规则记录，只是基底没有给它列出任何组件。
- 撤销后剩下的条目若不再成立，撤销报 invalid params，什么都不改。

**撤销与写回的范围。** `scene.instance_revert_override` 和 `scene.instance_apply_to_source` 只处理 target 本身及归它所有的条目。条目（`entities`、`removedEntities` 的键，附加 Entity 的落点或锚）的路径就是 target，或按上面的解析规则（先精确 id，再最长实例前缀；stale 路径也有 owner 链）落在 target 这个实例里，才算归它。只在字符串上共享前缀的 Entity 不算：`zone` 和 `zone/shop` 是同一 Scene 里的两个实例时，对 `zone` 的操作不带上 `zone/shop` 的条目；`shop` 是 `zone` 的 Scene 里的实例时，`zone/shop/…` 归 `zone`。target 不是实例时，只匹配它自己和锚在它上的附加 Entity。外层 Scene Overrides 分给嵌套实例的那一份，以及外层 `removedEntities` 连带去掉的内层条目（附加 Entity 按落点），也按这条归属规则判断，不按字符串前缀。

**解析失败即报错。**
- 以下情况报 `SceneError`，不当作 stale：路径经过的嵌套 Scene 加载失败或已释放、Variant 链或组件表非法、嵌套的 Scene Overrides 不是合法集合、嵌套深度超过 Variant 深度上限。编辑入口（查看 overrides、撤销、写回源文件、结构编辑、`world.apply` 改成员）把它报成 invalid params。
- 路径经过的嵌套 Scene 还在加载时，编辑报 bad state。
- 折叠需要某个嵌套 Scene 来确定附加 Entity 落在哪，而它还在加载时，实例等它就绪后再生成（`NotReady`）。

`ScenePathMap` 实现以上规则。它只读 Scene 文档，不读已生成的 Entity。嵌套 Scene 用到时才解析，附加 Entity 查到时才确定落点，所以一个落在坏 Scene 里的附加 Entity 不会挡住对其他嵌套实例里 base Entity 的编辑。Entity 与路径的对应仍由 Scene Instance ledger 负责。

## Considered Options

- **按路径字符串前缀判断**（旧做法）：拒绝，Scene Id 可以含 `/`。
- **为附加 Entity 生成一串候选路径去匹配**（旧做法）：拒绝。含 `/` 的 Scene Id 与嵌套实例写起来一样，猜会命中错的 Entity；嵌套 Scene 未加载时还会悄悄换一种结果。
- **从已生成的 Entity（ledger）推路径**：拒绝。未生成的实例、Scene Variant 和尚未加载的嵌套 Scene 里都没有 Entity。嵌套实例生成后，它自己写的 Scene Overrides 已与外层合并，拿不到 base 定义。
- **生成实例时为它存一张完整的路径表**：拒绝。嵌套 Scene 重新加载时只重新生成嵌套实例，外层存的表会过期；而且每次生成都要解析全部嵌套 Scene。现在的做法是编辑时按文档建表，嵌套 Scene 用到才解析。
