# ECS 存储：archetype + 固定行数的 Chunk，每个 Component 一列、按 WGSL 布局放在 Page 里

> **Note:** 存储已改为 C#（[ADR-0076](0076-dotnet11-dual-target-migration.md)）：没有 Page，每个 Chunk 自己占一块原生内存；Entity 是 64 位值，世代 31 位（[ADR-0077](0077-idiomatic-dotnet11-modernization.md)）。

World 按 Archetype 存放组件数据：Component 集合相同的 Entity 放在同一个 Archetype 里。Archetype 由 Chunk 组成，每个 Chunk 的行数固定（默认 256，App 构建时可以配置成别的 2 的幂），里面每个 Component 占一列，另有一列存 Entity。Chunk 从 Page 里分配，Page 用完就再分配一个新 Page。删除一行时用末行填洞；Archetype 留着一个变空的 Chunk 给自己下次用，再多的归同样大小的 Archetype 共用，没有空余时它们也会取走留着的那个；这些由 C++ 做（ADR-0073）；Archetype 创建后不再回收。迭代顺序是 Archetype 的创建顺序，其次是 Chunk 的分配顺序，最后是行顺序。这几个顺序都由 Commands 的回放顺序决定，与 Worker 数无关。

Component 由 Component Schema 定义。字段类型只有三种 4 字节标量 `f32`、`i32`、`u32`，以及由它们组成的 `vecN`、`matCxR`、定长数组；另外有 `entity`（存成两个 u32）、`enum`（存成 u32，带名字表）和定长字符串 `fixedString(N)`（最多 N 个 UTF-8 字节，N 是 4 的倍数，补零存放）。一个 Component 对应一列，列里每个元素按 WGSL storage（host-shareable）布局排布，例如 `vec3` 按 16 字节对齐。这条规则对所有 Component 都适用，不区分 GPU 是否可见。这样，同一份声明就能派生出字节布局、TS 类型和 JSON Schema 2020-12，GPU 可见的列也能原样交给 `writeBuffer`。没有字段的 Component 叫 Tag：它是 Archetype 的一部分，但不占列。Object Component 的值是任意 JS 对象，它也是 Archetype 里的一列，只不过这一列是只存在于 App Thread 上的 JS 数组。访问 Object Component 的 System 会自动成为 Pinned System。

Component 的身份是带命名空间的注册名加一个整数版本，例如 `icicle.Transform` v1，而不是 TS 类名或模块路径。Scene、检查协议、World Hash 和 Task Pool 都只认注册名。字段布局一旦改变就必须升版本，同时注册一个从旧版本迁移过来的函数。注册时分配的稠密序号只在单个 App 内部使用，不对外暴露。

Entity 是一个 JS number：低 32 位是 index，再往上 21 位是世代，整体落在安全整数范围内。存进 Component 字段时，它占两个 u32。Entity 的位置表（世代、Archetype、Chunk、行）同样放在 Page 里，所以 Task Pool 上的 System 也能按 Entity 去随机读取别的实体的组件。Entity 只在 App Thread 回放 Commands 时分配。

关系不进入 Archetype。父子关系由普通 Component `ChildOf { parent: entity }` 表达，反向的 Children 索引在回放时维护，因此不会出现每个父实体各占一个 Archetype 的情况。频繁开关的状态用字段里的标志位表示，不靠增删 Tag。

## Considered Options

- **按 Entity index 直接下标的稀疏存储（bitECS、becsy）**：拒绝。GPU 上传需要连续且只包含存活实体的区间；Chunk 粒度的变更检测和按 Chunk 切片并行，在这种存储上都无从谈起。
- **每个 Archetype 一张可增长的表（Bevy Table）**：拒绝。在 JS 里"增长"就意味着换一块新的 SAB，再把它重新分发给所有 Worker；而 growable SAB 又不能直接交给 `writeBuffer`。
- **每个字段一列的纯 SoA**：拒绝。在 JS 里写 `x[i]` 确实更顺手，但 GPU 需要的是每个元素一个 struct。纯 SoA 下每个 Component 要上传 N 次，Instance Pool 也得跟着变成 SoA。行游标可以补回这份便利。
- **按字节预算定容量的 Chunk（Unity 的 16 KiB）**：拒绝。这样每个 Archetype 的行数都不一样，切片和逐 Chunk 的元数据都会变复杂。行数固定后，"Chunk × 行"的寻址处处一致。默认的 256 行仍然要用基准测试来校准。
- **用类名或模块路径当 Component 的键**：拒绝。Bevy 0.20 移动一个模块，就逼着所有场景文件和 BRP 调用方一起改。
- **flecs 式会碎片化 Archetype 的关系对 `(ChildOf, parent)`**：拒绝。父实体多、每个父实体的子实体少时，迭代成本会高出一个数量级。
- **用 BigInt 表示 Entity，或者把 Entity 压进 32 位**：拒绝。BigInt 太慢；压进 32 位后，世代位不够用。

## Consequences

- 只在 CPU 上用的 Component 也要承担 `vec3` 补齐到 16 字节的内存开销。在意这点的话，就拆成标量字段。
- 增删 Tag 会迁移 Archetype。不碎片化的 sparse 存储预留为 Component Schema 的一个存储选项，加入时不改 Query 的 API。
- Instance Pool 的槽位不等于 Chunk 的行号。渲染侧把槽位写在自己的 Component 字段里（作为 Required Component 随可渲染组件一起插入），并自己维护槽位到 Entity 的映射。ECS 只负责提供 Lifecycle Message 和脏的 Chunk 列。
- 可变长度的数据（骨骼姿态、路径点）不能放进 Component 字段，只能放进由 Resource 持有的缓冲区，用偏移字段引用；或者拆成多个 Entity；又或者放进 Object Component（这样会被钉在 App Thread 上）。
- 有默认值的字段在列里存的是与默认值异或后的字（全零即默认值），所以列的原始字不等于字段的值。代码里按名字读写一个字段只有一种写法：从 Component Schema 取一次带类型的 `ColumnField<T>`（`schema.Column<T>("name")`），再用 `column.Get(field, row)` 和 `column.Set(field, row, value)` 读写，Resource 用 `field.Read(words, 0)`。字段在行里的位置、异或掩码、与 `T` 的转换只有它知道；类型不符时在取的那一刻报错；读写不分配内存。别处不自己拼偏移和掩码，模板也一样，架构测试会拦下新的写法；按原始字读写的循环要先有基准数据，再把文件列进测试的名单。例外有三处：core 的 Transform 传播与 `TransformData` 的整行读写、Animation Player 与 Animation Layers 的槽位，这两处实测改用 `ColumnField<T>` 会变慢；由 Animation Clip 指定、运行时才知道是哪个的动画字段，走字段自己的通用编解码。
- 普通 Resource 用 `ResourceDefinition.Define<T>` 声明，System 用 `ctx.Resource<T>("time").Dt` 读、`ctx.SetResource("state", value)` 写，默认值已经算在内，不分配内存；代码不再按字下标读 `dt`、`elapsed`。`T` 就是这一行的内存布局，所以字段之间有对齐空隙（例如 `u32` 后面跟 `vec2`）或大小不符的声明当场报错；这样的 Resource 仍用 `ColumnField<T>` 逐字段读。Object Resource 同样用 `ctx.Resource<T>`。
- 矩阵和长数组仍按原始字读取，位置用 `schema.UnmaskedOffset("name")` 取：字段一旦有了默认值它就报错，不会悄悄读错。没有默认值的 Component（如 GlobalTransform）的列也可以按原始字读取与上传。
