# System 之间并发：Task Pool 按任务派发、内置 Parallel Executor 按冲突前驱放行；Message 与 Hierarchy 搬进 Page，读者窗口在 System Run 开始时定下

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

Task Pool 不再一次只跑一个 System Run：派发单位改成**任务**，即切片 System 的一段连续 Slice，或者整个不切片、非 Pinned 的 System Run。每个 Worker 同一时间只跑一个任务，不同 System Run 的任务可以同时在不同 Worker 上运行，App Thread 同时在跑 Pinned System。ADR-0030 的原语因此多了非阻塞的一半：`taskPool().submit(run, from, to)` 立即返回，`completed(wait)` 交回任务已全部完成、可以 `finish()` 的 System Run。内置 Parallel Executor 只用这组公开原语：按每个 System Run 的 `after` 计数，计数归零就进入 ready 队列；队列按线性位置排序，非 Pinned 的提交给 Task Pool，Pinned 的由 App Thread 依次运行，App Thread 无事可做时才阻塞等待。确定性不靠完成顺序，而靠三条：冲突的 System Run 一定按线性顺序先后执行（`start()` 检查，ADR-0030）；tick 由位置决定；Commands、Message 写入和日志都按（位置，切片序号，记录序号）合并。所以 World Hash 与 Worker 数、任务怎么切、谁先完成都无关。

此前让 System 被迫 Pinned 的两项共享状态搬进 Page。**Message** 每种类型一份分段的追加日志，值按 Component Schema 存成字，段从 Page 里分配，过期的整段归还；读者的游标留在 App Thread 上，跟着 System 走。读者在一次 System Run 里看到的是固定的**窗口**：它上次读过之后写入、还没过期的 Message，在 `start()` 时定下。冲突规则保证此时所有更早的写者都已完成、所有更晚的写者都还没开始，所以窗口与按线性顺序运行时完全相同。这次运行里任何一个 Slice 迭代过它，游标才前移到窗口末尾；不迭代就留着，下次再读，与原来"没看的仍然未读"一致。**Hierarchy** 的 Children 索引改成 Entity 表（原来的位置表）里的侵入式双向链表：每个 Entity index 多四个字，记第一个、最后一个子 Entity 和前后兄弟。它只在回放 Commands 时维护，Schedule Run 期间是只读的，任何线程都能沿链表读。System 用新的 `hierarchy()` 参数读它，Access 记为读 `icicle.Hierarchy`，不再是 Object Resource，也不再 Pinned。

## Considered Options

- **只让切片 System 的 Slice 交错，不切片的 System 仍在 App Thread 上**：拒绝。动画的 apply System 和 Spring Bone 之外，多数 gameplay System 不切片；它们和 Pinned 的物理同步、Extract 前的整理工作重叠，正是多核在 System 层面生效的主要来源。
- **ready 队列按上一帧实测的关键路径排优先级**：不作为内置策略。墙钟数据每次都不同，调度行为难以复现和解释；按线性位置排，单列运行时就退化成参照顺序。按关键路径排的 Executor 可以由第三方按 ADR-0030 写出来，用 Step Profile 的数据校准。
- **SAB 里的无锁任务队列，Worker 自己去取（work stealing）**：暂不采用。比 `postMessage` 少几十微秒的派发延迟，但任务的 Page、layout 和窗口参数仍要随任务送到，协议要重写；先用每个 Worker 一个任务、完成时经共享计数唤醒 App Thread，基准显示派发成为瓶颈再换，换的是 Task Pool 内部，不动原语。后来 ADR-0073 把派发换成共享内存里的信，仍由 App Thread 分派。
- **App Thread 也去跑任务队列里的 Slice**：暂不采用。一个 System Run 的 Slice 分在 App Thread 和 Worker 两边，Commands 要按 Slice 下标落位，还会拖慢随后就绪的 Pinned System。App Thread 只在没有 Worker 空闲、自己也没有就绪的 Pinned System 时，就地运行不切片的 System Run。
- **跨 Schedule 重叠**（`update` 的尾巴和 `postUpdate` 的头一起跑）：拒绝。Schedule Run 结束时的 Sync Point 要在没有任何 System 运行时回放 Commands（ADR-0012），`run(schedule)` 也要在返回前结束 Schedule Run（ADR-0030）。
- **Message 随任务拷贝**（派发时把读者的未读值结构化克隆给 Worker）：拒绝。切片读者每个 Worker 各拷一份，一次大批生成产生的上万条 Lifecycle Message 每个读者都要拷；Page 里的日志零拷贝，单线程模式下布局也相同。
- **Message 读者按"迭代一次就前移游标"**（原来的语义）：拒绝。切片读者只有第一个 Slice 能看到 Message，结果取决于切片；窗口固定后，同一次运行里所有 Slice、每次迭代看到的都一样。代价是同时读写同一种 Message 的 System 要到下一次运行才读到自己写的值。
- **Worker 直接把 Message 写进 Page**：暂不采用。写入量事先未知，要么原子地预留位置（顺序取决于完成先后），要么每个 Slice 预留一段再压实；Worker 的写入仍经结果缓冲区回传，由 App Thread 在 `finish()` 时按 Slice 顺序追加。
- **Hierarchy 在每个 Sync Point 重建成 Page 里的 CSR 数组**：拒绝。每次有 ChildOf 变化就是 O(n) 重建，一个 Step 里可能有多个 Sync Point；链表的增删是 O(1)，原来按 `indexOf` 删兄弟还是 O(兄弟数)。
- **Children 作为派生 Component**：拒绝。子 Entity 个数可变，放不进定长字段（ADR-0011），父 Entity 也会因此多一个 Archetype。
- **保留 `res(Hierarchy)` 并让 Object Resource 能跨线程**：拒绝。Object Resource 的定义就是只在 App Thread 上；为一个特例打破它，不如给 Hierarchy 一个自己的参数。
- **新增"独占但不同步"的 System 标记，供物理步进不与 Task Pool 重叠**：不需要。Jolt 的步进本来就是 Exclusive System，和所有 System 冲突，自然独占运行（ADR-0007）。

## Consequences

- `clampTicks` 会改写所有 Chunk 的 change tick，不能在别的 System Run 运行时进行，所以改到 Schedule Run 开始和结束时：这次 Schedule Run 的 tick 区间跨过钳制边界，就在开始时先钳制。
- 一个 Worker 在任务中死亡时，App Thread 要等其余在途任务结束或死亡后才让 Step 失败，不让任何 Worker 在 Step 失败之后还写 Page。
- 不切片、非 Pinned 的 System 也会在 Worker 上运行，它写的 POD Resource 直接写进 Page，它的 Commands 和 Message 写入照样经结果缓冲区回传。
- Task Pool 每个任务都要知道 World 的 layout。World 自己数结构版本：行、Chunk、Archetype、Message 的段和 Asset 数据一变就加一，别的写入（写列、Resource、调整兄弟顺序）不加。版本变了才下发，每个版本只编码一次进共享内存，所有 Worker 读同一份；Archetype、Chunk 与位置表 Worker 直接读共享内存里的表（ADR-0073），不在 layout 里。layout 多在 Sync Point 改变，但 Schedule Run 中途写 Message 也会打开新段，所以有任务在外时新的 layout 写进新的共享内存，不就地改写旧的。
- Slice 的划分只取决于结构，所以每个 Query 按结构版本留着上次的划分。什么都没记录的任务不回结果。
- 同一 Archetype 里少数特别重的 Entity 不能靠切分拆开：它们常常在同一个 Chunk 里相邻，而一个 Chunk 最多切成 `slicePartitions` 段。给它们一个 Tag，自成 Archetype，就有自己的 Slice。
- `logger()` 不再让 System Pinned：System Run 写的日志先缓冲，Worker 上写的经结果缓冲区回传，到 Schedule Run 结束（或 Step 失败）时按（位置，切片序号，记录序号）写进 App 的日志，帧号在写入时盖上。所以 `log.read` 的顺序与 Executor、Worker 数和完成先后无关；Step 失败时，已经写下的记录（包括失败的 Worker 任务里抛错之前写的）排在 Host 的错误记录之前。代价是日志在 Schedule Run 结束前读不到。
- Asset 数据同理：Asset Kind 提供 `encode`（`decode` 能把它同步还原成相等的数据，且不再 load 别的 Asset），就会在 Page 里保存每个已就绪 Asset 的数据副本，按 Asset Handle 索引。`assetData(kind)` 参数读的就是这份副本，每个线程每个版本解码一次，所以不 Pinned。副本由 `icicle.applyAssetLoads` 随 load、reload、release 一起更新。它因此成为 Exclusive System：更新时没有读者在运行，Worker 也会收到新的 layout。Animation Clip 就是这样让 advance 和 apply System 不再 Pinned 的。
- Hierarchy 的读者可以切片，Transform 传播于是能按根切片、用显式栈遍历，深层级不再有爆栈风险。Entity 表每个 index 从 16 字节变成 32 字节。
- 并发是否生效靠 **Step Profile** 观察：最近一次 Step 里每个 System Run 在哪个线程、何时开始和结束，以及每个 Schedule 的并发度与关键路径。它取决于机器与负载，不参与 World Hash；Worker 的时间戳按各自线程的时间原点换算到同一时钟上。
