# 层级顺序是状态：同级顺序和根顺序进 Scene 和 World Hash，`reparent` 按位置挂接

每个父 Entity 的子 Entity 有先后（**同级顺序**），没有父的根 Entity 也有先后（**根顺序**），两者合称**层级顺序**，属于 World 的状态。存储沿用 ADR-0032 的 Entity 表侵入式链表：子 Entity 挂在父的链上，根串成另一条链，根链的链头只在 App Thread 上（`World.roots()`）。不为顺序新增 Component。生成时、挂到新的父上时、移除 ChildOf 时，Entity 排到所在链的末尾；ChildOf 改成同一个父时位置不变；`World.reorder(e, before?)` 在同一条链里挪动，并在 Change Feed 里记一条 `reorder`（Component 为 `icicle.ChildOf`）。

Scene 按层级先序写出：根按根顺序排，每个 Entity 后面紧跟它的子树，子 Entity 按同级顺序排。加载照旧按文件顺序生成，所以文件顺序就是层级顺序。手写文件里子实体写在父实体之前仍然合法，保存后规整为先序。World Hash 给每个实体多记一个字，即它在同级（或根）中的名次，所以只有顺序不同的两个 World hash 也不同。Scene 覆盖的范围仍与 World Hash 相同。

协议上，`world.apply` 新增 `reparent {entity, parent, before?, keepWorldTransform?}`，单写方法是 `world.reparent_entity`。`keepWorldTransform` 时，按 Transform 链算出旧的世界矩阵，再求出新父下的本地 Transform（切变丢弃）。所有会改变位置的写操作（`reparent`、改 ChildOf、销毁），逆操作都恢复原来的父和位置。`world.duplicate` 的副本紧跟在原件后面。`world.hierarchy` 按层级顺序返回所有 Entity。

Scene Instance 不生成"自己套自己"的子树：某个祖先是同一个 Scene 的 Scene Instance 时，它不生成，记一条错误日志。

## Considered Options

- **显式顺序字段**（`ChildOf.order` 或单独的 SiblingIndex，整数或浮点）：拒绝。agent 写 Scene 时要维护编号；整数插队要给兄弟重新编号，diff 大；浮点会用尽精度；根没有 ChildOf，还要再加一个 Component。链表已经存在。
- **父上存 Children 数组**（Unity、Bevy）：拒绝。与 ChildOf 双写，同一条关系在 Scene 里写两遍。
- **顺序只进 Scene、不进 World Hash**：拒绝。破坏"Scene 覆盖范围等于 World Hash"；Editor 用 hash 判断未保存，重排后不会提示保存。
- **根按 Entity 编号排**：拒绝。编号随分配变化，replace 读档后顺序会乱；根也需要能排序。
- **用层级先序直接当 World Hash 的规范顺序，去掉按内容细分**：暂不做。代码会更少，但这是对 hash 的整体改写；现在只加一个字，以后可以再简化。

## Consequences

- 根的生成顺序现在属于内容：同样的实体按不同顺序生成，hash 不同。Entity 编号和分配历史仍然不影响 hash。
- 名次字写在实体自己的字的末尾，所以规范顺序仍先按 Component 内容排，名次只在内容相同时区分。
- 撤销销毁时，逆操作多一个 `reparent`，实体回到原来的位置，不再排到末尾（取代 ADR-0019 Consequences 中的对应条目）。
- Scene Instance 生成的 Entity 可以销毁，也可以撤销：这时逆操作的 `spawn` 和 `reparent` 带 `restore: true`。带它的 `spawn` 可以进 Scene Instance，但父必须存活；带它的 `reparent` 在现有的兄弟之间归位时不受 Scene Instance 限制，换父仍照常检查。不带它时仍然拒绝。服务端不记录谁被销毁过（撤销历史在客户端，ADR-0018），所以不核对它是否真的来自一次销毁。
- 撤销销毁时，逆操作还让原来指向它的 Component 和 Resource 重新指向它，用带 `restore: true` 的 `mutate` 和 `set_resource`：只写指向它的字段，也只核对这些字段。要写的 Entity 或 Component 已经不在时，`mutate` 什么也不做（结果为 `null`），不让整批失败；值里一同指名的别的 Entity 已不在时，该处写成没有，核对时也只要求那里指向的已不在。字段的值变了仍是 `icicle.conflict`。
- 逆操作不因次要信息已不在而失败：归位的 `reparent` 都带 `restore: true`，原来的下一个兄弟已死或已换父时排到末尾；写回旧值的 `insert` 也带它，值里指名而已不在的 Entity 当作没有。父不是次要信息：旧父已死时仍以 `icicle.no_entity` 失败。普通销毁的逆操作里 `spawn` 不带 `restore`，否则父后来成了 Scene Instance 时，撤销会把 Entity 放进去；所以指向子树之外的 Component 在 `spawn` 之后用带 `restore` 的 `insert` 写回。带 `restore` 的 `spawn` 和 `set_resource` 对已不在的 Entity 规则相同。
- 除普通销毁的 `spawn` 外，逆操作的每一条都带 `restore: true`（只有 `world.apply` 收它）。要写的 Entity 已不在时，有 `expect` 则是 `icicle.conflict`，强制（去掉 `expect`）则这一条什么也不做，同批其余照常；所以一个已死的 Entity 不会让客户端的撤销栈卡住。`expect` 里指名的 Entity 已不在也是 `icicle.conflict`，不论是否 `restore`，只有恢复指向的 `mutate` 和 `set_resource` 按上一条核对。唯一不能强制的是旧父已死：`spawn`、改 ChildOf、`reparent` 的逆操作都没有可放回的地方，仍以 `icicle.no_entity` 失败。
- 逆操作里的 Entity 有 Scene Id 就写 Scene Id，没有才写编号：撤销销毁会让 Entity 换一个编号，写编号的更早一条撤销就再也找不到它。没有 Scene Id 的 Entity 只在同一批里能跟到新编号，跨批时是 `icicle.conflict`。
- 每条逆操作的 `expect` 只含它要写回的 Component 或 Resource 在那次写入之后的值；派生的 Component 不在内，引擎自己会改它们。`spawn` 的逆操作（`despawn`）会带走整棵子树，所以它的 `expect` 是一个列表，逐个写出子树里每个 Entity 和它的全部 Component：之后加上的 Component、改过的值、挂到下面的 Entity 都是冲突。`expect` 是对象时照旧只核对列出的 Component。逆操作的值按全等核对：开放表（`icicle.SceneOverrides`、Object Component 和 Object Resource）里之后加上的条目也是冲突；只写回部分字段的 `mutate` 和 `set_resource` 仍只核对那些字段。调用方自己写的 `expect`（不带 `restore`）可以只写一部分。`scene.instance_revert_override` 和 `scene.instance_set_override` 返回的逆操作由同一处生成，规则相同。
- `world.apply` 的 Schema 逐种列出每个操作的键，拒绝未知键；`reparent` 必须写 `parent`，移到根写 `null`。拼错的键不会再被当作没写。
- `world.duplicate` 的副本里，原件有 Scene Id 的得到 `<去掉末尾 -n 的 id>-<最小空闲 n>`，并由 `sceneId` 返回；原件没有的，副本也没有。
- 第一次保存旧文件时可能出现一次性的重排 diff。写死的 World Hash golden 需要重新生成。
- System 的 `hierarchy()` 参数只提供 `children`，不提供根顺序。
