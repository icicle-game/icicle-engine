# 研究：面向多线程与 GPU 的 ECS 内核设计

> Ticket: icicle-game/icicle-engine#4 · 调研日期 2026-11-22
> 一手来源快照：Bevy `main` @ `8c3f961`（`bevy_ecs` 0.20.0-dev）、flecs `master` @ `85188ed`（v4.2）、bitECS `main` @ `1585cdb`（0.4.0）、becsy `main` @ `c92f00b`（0.16.1）、Unity Entities 1.3.15 / Entities Graphics 1.3.2 手册、WebGPU / WGSL / WebIDL 规范源码（gpuweb、whatwg `main`）、MDN。
> 下文 `[B]`=Bevy 源码路径（相对 `crates/`），`[F]`=flecs `docs/`，`[BX]`=becsy 仓库，`[bit]`=bitECS 仓库，`[U]`=Unity 手册，`[GPU]`=WebGPU 规范 `spec/index.bs`。标 **（推断）** 的是我的工程推论，标 **（未验证）** 的是没有一手来源确认的说法。

## TL;DR

**推荐形态：archetype + 固定容量 chunk 的 SoA 存储，全部放在少量“固定长度” SharedArrayBuffer（SAB）页里；System 在注册时声明 access，调度器预计算冲突位集；结构变更一律走二进制 Command buffer，在自动插入的 sync point 统一应用；变更检测做到 chunk×component 粒度，正好作为 GPU 增量上传的粒度。**

具体到 icicle-engine（TypeScript + Worker + WebGPU）：

1. **线程拓扑**（推断）：主线程只做 DOM/输入/转发；一个 *coordinator worker* 持有 World 元数据（entity index、archetype 表、调度器），并且因为主线程不能 `Atomics.wait`（MDN），它负责阻塞等待；N 个 *system worker* 只读写 SAB 里的列数据；`GPUDevice` 只存在于一个线程（它目前不能跨线程共享，见 §5），由这个线程调 `queue.writeBuffer`。
2. **存储**：`Archetype → Chunk[]`，每个 chunk 固定行数，每个组件一列（Unity：16 KiB chunk、每组件一个数组 + 一个 entity ID 数组 [U]；Bevy：`Table` 为列式 SoA [B]）。列的元素布局 = 该组件的 WGSL struct 布局（std430 对齐，`vec3<f32>` 按 16 字节步长）。这样同一个 chunk 列既是 JS 的 `Float32Array` 视图，也能原样 `writeBuffer` 进 GPU `array<T>`。
3. **SAB 必须是固定长度**：WebIDL 规定 `AllowSharedBufferSource` 只接受 `IsFixedLengthArrayBuffer` 为真的 buffer，growable SAB 不能直接传给 `writeBuffer`（[WebIDL] + [GPU] 签名）。所以用“页分配器 + 多个固定大小 SAB”，不要用 `SharedArrayBuffer.grow()`。
4. **调度**：每个 System 产出 `Access{reads, writes}` 位集（Bevy `Access::is_compatible` = 双方写集合与对方读集合不相交 [B]）；schedule 构建时两两预计算 `conflicting_systems` 位集，运行时“依赖已完成且与 running 集合不冲突”即可派发 [B]。顺序规则采用 becsy 的“读者排在写者之后”自动边 [BX]，并把剩下的写-写歧义当作构建错误（Bevy 有这个检测，但默认是 `Ignore` [B]）。这样默认就是确定性的，对 AI agent 复现很重要。
5. **两级并行**：System 之间（不冲突的 System 并发）加上 System 内部（按 chunk 切片 `par_iter`，flecs 让同一实体在 sync point 之前固定落在同一线程 [F]）。
6. **结构变更**：System 内禁止直接增删组件或实体（flecs staging、Unity “不能在 job 里做结构变更”、Bevy `Commands` 都这么做）。每个 worker 写自己的二进制 command 流，命令带 sort key（Unity 用 `ChunkIndexInQuery`，保证并行回放确定 [U]），在自动插入的 sync point 单线程回放（Bevy auto `ApplyDeferred`、flecs 按读写自动插 sync point）。实体 ID 可以在 worker 里用 `Atomics` 并发预留，spawn 推迟到 sync point（Bevy 的 allocate/spawn 两段式 [B]）。
7. **变更检测**：每个 chunk 的每一列一个 `changeTick`，拿到可写访问就更新（Unity 语义：“accessed as writeable”，不保证真的改了 [U]；flecs 也是 table 级计数器 [F]）。JS 拦不住 typed array 写入，只能这样做。这个 tick 同时决定哪些 chunk 列需要重新上传 GPU。
8. **关系/层级**：用 Bevy 式非碎片化关系（`ChildOf(Entity)` 组件 + 由 hook 维护的 `Children`）[B]。不要默认用 flecs 那种 `(ChildOf, parent)` pair 进 archetype，它会让每个 parent 一张表，碎片化严重 [F]。

**反面教训**：becsy 自称多线程 ECS，但文档写着“multi-threading is not yet implemented”，`ThreadedPlan` 是空实现 [BX]；bitECS 明确不提供多线程 API，结构变更要用户自己排队回主线程 [bit]。JS 生态里没有现成的、可用的多线程 ECS 可以照抄。所以第一版要让单线程 executor 和多 worker executor 共用同一套 System/Access API，先用单线程跑通 TDD，再换 executor（推断）。

---

## 1. 组件存储布局

### 1.1 各家做法

| 引擎 | 主存储 | 次存储 | 来源 |
|---|---|---|---|
| Bevy | `Table`：列式 SoA，`ImmutableSparseSet<ComponentId, Column>` + `entities: Vec<Entity>`；archetype 与 table 多对一（只差 SparseSet 组件的 archetype 共用一张 table）；archetype/table 创建后永不回收 | `StorageType::SparseSet`：“fast addition and removal… slower iteration” | `[B] bevy_ecs/src/storage/table/mod.rs:186-206`，`archetype.rs:1-15`，`component/mod.rs:763-770` |
| Unity Entities | archetype → 16 KiB chunk；chunk 内每组件一个数组 + entity ID 数组；容量取决于组件大小；删行时末行填洞（swap-remove）；chunk 空了就销毁 | shared component（按值分 chunk） | `[U] concepts-archetypes` |
| flecs | archetype = table，每种组件组合一张表；cached query 缓存匹配的 table 列表 | `Sparse` trait（指针稳定，但增删仍触发 archetype 变化）、`DontFragment`（稀疏存储且不分表，全稀疏查询走更快的 `sparse_query`） | `[F] Queries.md:50-90`，`ComponentTraits.md:683-684, 2166-2169` |
| bitECS | 无 archetype：组件 store 由用户定义，推荐 SoA，直接用 eid 下标；每实体一组 bitmask，query 是增量维护的 sparse set | — | `[bit] docs/Intro.md`，`src/core/Query.ts:379-396` |
| becsy | 无 archetype：每组件每字段一个同质 buffer；按组件选择 `sparse`（按 eid 直接索引）、`packed`（eid→index 查表 + 值 buffer，可弹性增长）、`compact`（线性扫描）；`maxEntities` 创建后不能增大 | — | `[BX] docs/guide/architecture/components.md:454-487`，`world.md:38` |

### 1.2 结论：archetype + 固定 chunk，SoA 列 = WGSL 布局

- **选 archetype/chunk，不选 bitECS/becsy 那种 eid 直接索引**（推断）。理由：(a) GPU 上传要的是“一段连续、只含活实体的区间”，chunk 列天然满足；eid 索引的稀疏数组有空洞，上传前得先 gather。(b) 按 chunk 切片做 `par_iter` 很自然（flecs 按 table 切成 N 段 [F]，Bevy 有 `Query::par_iter` [B] `system/query.rs:1302`）。(c) chunk 级 change tick 只在 archetype/chunk 模型下有意义。
- **固定容量 chunk，而不是 Bevy 那种一张 table 一个可增长 Vec**：JS 里“增长”意味着换一个新 SAB 并重新分发视图给所有 worker。固定 chunk 可以从页池里分配，worker 只需要在 sync point 收到新增 chunk 的描述（推断）。Unity 的 16 KiB 是 CPU 缓存取向的经验值 [U]；我们还要兼顾 `writeBuffer` 的调用粒度，建议按行数定容量（例如 256 行，**未验证，需基准**）。
- **列元素布局 = WGSL host-shareable 布局**：`array<vec3<f32>>` 步长是 16 字节（WGSL 规范示例：“element stride is 16 = roundUp(AlignOf(vec3<f32>), SizeOf(vec3<f32>))”，`wgsl/index.bs:12057-12058`）。GPU 可见组件在声明时就按 WGSL 规则排布（vec3 补成 vec4，或拆成标量列），JS 侧用 `stride/offset` 访问。纯 CPU 组件不受此约束。
- **组件只能是 POD**：worker 之间不能共享 JS 对象，SAB 只能装字节（MDN：结构化克隆让双方引用同一 data block）。字符串、数组之类托管数据放进 sparse/side 存储，只在 coordinator 线程上可访问（becsy 也有 `restrictedToMainThread` 组件，会被迫合并到主线程 lane [BX] `src/planner.ts:212-225`）。
- **稀疏 / tag 组件**：MVP 只做 table 存储。频繁开关的状态（如 `Visible`）先用“列里的标志位”，不用增删组件，避免 archetype 迁移。Unity 也提醒频繁移动实体代价高 [U]（推断：Bevy SparseSet、flecs DontFragment 留作后续扩展点）。

## 2. 同一份数据如何同时服务并行 System 和 GPU 上传

### 2.1 一手事实

- `GPUQueue.writeBuffer(buffer, bufferOffset, AllowSharedBufferSource data, dataOffset, size)`：**可以直接传 SAB 支撑的 typed array**，而且规范在调用时就做“a copy of the bytes held by the buffer source”（[GPU] `spec/index.bs:14259-14264, 14321`）。也就是说，调用返回后 worker 立即改 SAB 是安全的。
- WebIDL：`AllowSharedBufferSource = (ArrayBuffer or SharedArrayBuffer or [AllowShared] ArrayBufferView)`；没有 `[AllowResizable]` 时，只接受 `IsFixedLengthArrayBuffer` 为真的 buffer（whatwg/webidl `index.bs:9150-9182, 15117`）。**growable SAB 不能传给 writeBuffer。**
- `GPUDevice` 等 WebGPU 对象目前不可序列化/转移（规范里唯一带 `Serializable` 的接口是 `GPUPipelineError`）；多线程共享 device 只是 `POSTV1(multithreading)` 的暂定文本（[GPU] `spec/index.bs:628-632, 1375-1377`）。WebGPU 本身 `Exposed=(Window, Worker)`，所以 device 可以放在 worker 里，但只能放在一个线程。
- 默认限制：`maxStorageBuffersPerShaderStage = 8`，`maxStorageBufferBindingSize = 128 MiB`，`maxBufferSize = 256 MiB`（[GPU] `spec/index.bs:1753-1754, 1817-1818, 1851-1852`）。
- Unity DOTS instancing：每个 instanced 属性一个 32 位 metadata，低 31 位是 `unity_DOTSInstanceData` 中该 batch 首实例的字节地址，最高位表示“按 instanceID 索引的数组”，地址 = `Addr0 + sizeof(T) * instanceID`（Unity 2022.3 手册 `dots-instancing-shaders`）。可见 Unity 的 GPU 布局也是“每属性一段数组”，和 chunk 列同构。
- Bevy 走另一条路：主世界 → 独立 render world 抽取（extract），并可流水线化（第 N 帧渲染与第 N+1 帧模拟并行，`[B] bevy_render/src/pipelined_rendering.rs:100-110`）；GPU preprocessing 只上传精简的 `MeshInputUniform`，再由 compute 推导完整 `MeshUniform`（`[B] bevy_pbr/src/render/gpu_preprocess.rs:1-7`，`mesh.rs:583`）。

### 2.2 推荐做法

- **GPU instance pool（推断）**：每种 GPU 可见组件在 GPU 上有一段与 CPU chunk 一一对应的区域，`gpuSlot = chunkGlobalIndex * chunkCapacity + row`。因为只有 8 个 storage buffer 绑定位，**不要每个组件一个 GPUBuffer**：做一个大 buffer，按组件分区，再用 metadata/offset 表寻址（Unity 的 `unity_DOTSInstanceData` 就是这个思路）。超过 128 MiB 时再分页。
- **上传 = 遍历脏 chunk 列，逐列调用 `writeBuffer(poolBuf, regionOffset, columnView)`**。脏判定用 §4 的 chunk-column tick。swap-remove 和 archetype 迁移会弄脏源、目标两个 chunk，这些也要上传。
- **为什么不用 Bevy 式 extract 拷贝**：Bevy 需要 extract，是因为 Rust 的 render world 是独立的 `World`。我们的 SAB 列本身就是可上传的字节，加上 `writeBuffer` 有拷贝语义，相当于免费拿到“快照”。但这只在 *render 线程调用 writeBuffer 时，sim 线程没在写这些列* 的前提下成立，所以上传必须放在帧末 sync point 里，或者 GPU 可见列做双缓冲（见 Open uncertainties）。
- **剔除与 indirect 输入**：GPU-driven 管线的实例输入直接读 pool（推断）。要不要学 Bevy 的“精简输入 + compute 展开”，交给 GPU-driven 管线研究 ticket 决定。

## 3. System 访问声明、依赖图与冲突检测

### 3.1 一手事实

- **Bevy**：`Access { reads, writes, archetypal }`，writes ⊆ reads；`is_compatible` ⇔ `self.writes ∩ other.reads = ∅ 且 other.writes ∩ self.reads = ∅`（`[B] bevy_ecs/src/query/access.rs:226-237, 430-434`）。`FilteredAccess` 额外带 DNF 形式的 With/Without 过滤集，两个都写 `C` 的 query 若过滤条件互斥（如 `With<A>` vs `Without<A>`），仍判定为兼容（同文件 `586-592, 769-787`）。
- **Bevy 多线程 executor**：schedule 初始化时两两比较 system access，填好每个 system 的 `conflicting_systems: FixedBitSet`；运行时 `can_run` 检查：exclusive system 必须独占、`!Send` system 要求本地线程空闲、`conflicting_systems ∩ running_systems = ∅`（`[B] bevy_ecs/src/schedule/executor/multi_threaded.rs:66-71, 188-205, 531-565`）。依赖边来自用户显式写的 `before/after/sets`；**有冲突又没定序的叫 ambiguity，`ambiguity_detection` 默认 `LogLevel::Ignore`**（`schedule/schedule.rs:1911-1916, 1973`）。
- **becsy**：query 声明 entitlement（`read/write/create/update`），`write` 包含其余三项，`with/without` 自动视为 `read`；`create`/`update` 不授予 `has`，“as a trade-off for being able to run concurrently”（`[BX] docs/guide/architecture/queries.md:55-98`）。**自动约束：对每种组件，所有写者排在所有读者之前**（`src/planner.ts:187-195`，docs `systems.md:146-148`），并提供 `before/after/inAnyOrderWith/beforeWritersOf…` 来覆盖。它还会按组件把系统合并到 lane 再降到线程数（`planner.ts:196-265`），但 `ThreadedPlan` 是空实现（`planner.ts:97-109`）。
- **flecs**：pipeline 按 phase（`OnLoad…OnStore`）加 `DependsOn` 拓扑排序，同层按 system entity id 排；分析 system 的 `in/out` 来决定在哪插 sync point（`[F] Systems.md:834-1000`）。多线程 system 在所有 worker 上跑同一个 system、按 table 切片分摊，而不是不同 system 并发（`Systems.md:1590, 1684`）。
- **Unity**：ECS 记录各 system 读写哪些组件，后续 system 的 `Dependency` 自动包含读写重叠的前序 job handle（`[U] systems-scheduling-jobs`）。

### 3.2 推荐做法

- **访问声明的来源**：由 query 定义、资源参数和 `Commands` 参数自动汇总成 `Access`（Bevy SystemParam 或 becsy entitlement 那样）。TS 里不能靠类型推导拿到运行时信息，所以 System 用数据描述来定义（例如 `{ query: [read(Transform), write(Velocity)], res: [...] , run }`）。这份描述本身就是 agent 可读的元数据（推断）。
- **ComponentId 位集**：组件注册时分配一个稠密 id，`Access` 用 `Uint32Array` 位集；冲突检测是 O(组件数/32) 的位与。MVP 先省掉 Bevy 的 DNF 过滤精化，只在 profiling 证明需要时再加（推断）。
- **定序规则**：(1) 显式 `before/after/set`；(2) becsy 的“写者 → 读者”自动边；(3) 同一组件的多个写者之间**不**按注册顺序隐式定序，写-写冲突没有显式定序时，用 Bevy 的 ambiguity 检测**直接报错**（我们把默认值从 `Ignore` 改成 `Error`）。这样结果总是确定的，便于黄金图像测试和 agent 复现（推断）。
- **执行器**：照搬 Bevy 的“预计算 conflict 位集 + ready 队列 + running 位集”。coordinator worker 维护这些位集，通过 SAB 里的任务环形队列 + `Atomics.notify` 派发给 system worker（推断；派发延迟**未验证**）。
- **System 内并行**：对热点 system 提供 `parIter`，按 chunk 区间切给 worker。参照 flecs，同一实体在两次 sync point 之间固定由同一 worker 处理，以保留缓存局部性 [F]。
- **JS 特有约束**：worker 之间不能传函数，每个 worker 必须加载全部 system 模块；becsy 也提醒“a system may be instantiated more than once”，构造函数不能有副作用（`[BX] docs/guide/architecture/systems.md:57`）。所以 System 的定义要做成“模块级、可重复实例化”的。

## 4. 变更检测

| 方案 | 粒度 | 代价 | 来源 |
|---|---|---|---|
| Bevy | 每实体每组件两个 `Tick`（`added_ticks`/`changed_ticks` 列），对比 system 的 `last_run`；u32 环绕要周期性扫描钳制（`CHECK_TICK_THRESHOLD = 518_400_000`） | 每行 8 字节额外列 + 周期扫描；靠 `Mut<T>` 的 DerefMut 自动标记 | `[B] storage/table/column.rs:27-30`，`change_detection/mod.rs:21-26`，`tick.rs` |
| Unity | 每 chunk 每组件一个 `ChangeVersion`，拿到可写访问即更新，“doesn’t guarantee that anything has changed” | 极低；粒度粗 | `[U] systems-version-numbers` |
| flecs | 每 table 每组件一个计数器，外加一个结构变化计数器；以 `out/inout` 迭代就算改动，除非显式 skip | 低；需显式开启 | `[F] Queries.md:4170-4195` |
| becsy | `trackWrites`/`trackMatches` 反应式 query，用 SAB 上的环形 log 记录写入 | 每次写入一条 log 记录 | `[BX] docs/guide/architecture/queries.md:146-170`，`src/datatypes/log.ts` |

**推荐**：Unity/flecs 式 **chunk×component tick**（推断）。JS 不能在不加 Proxy/访问器的前提下拦截 typed array 写入，而访问器会毁掉热路径性能，所以“声明了 write 并迭代到该 chunk 即视为脏”是唯一实际可行的语义。它也恰好对应 GPU 上传粒度。需要实体级“刚添加/刚移除”的事件（如渲染实例注册）时，在 command 回放阶段生成，这个时机天然串行（推断）。

## 5. 结构变更在并行下的处理

### 5.1 一手事实

- **flecs**：`progress()` 期间世界只读，`add/remove/set` 进入每线程各自的命令队列（staging），在 sync point 合并；sync point 会在“某组件可能有待处理命令且下一个 system 要读它”时自动插入（`[F] Systems.md:1337-1400`）。
- **Bevy**：`Commands` 在 `ApplyDeferred` 时按序应用；有 deferred 参数的 system 与依赖它的 system 之间自动插入 `ApplyDeferred`（`[B] system/commands/mod.rs:40-55`，`schedule/auto_insert_apply_deferred.rs:1-9`）。实体创建拆成 allocate（可并发）和 spawn（需独占 World）两步，`EntityAllocator` “fully concurrent”（`entity/mod.rs:60-74, 768-770`）。
- **Unity**：结构变更 = 创建/销毁实体、增删组件、设置 shared component 值；“can't make structural changes directly in a job”，结构变更是 sync point 的主因（`[U] concepts-structural-changes`）。ECB 的 `ParallelWriter` 可线程安全录制，“Playback is always single-threaded on the main thread”；按 sort key 排序后回放，使用 `ChunkIndexInQuery` 可得到确定性结果；ECB 中创建的临时实体在回放时被替换为真实实体（`[U] systems-entity-command-buffers`、`…-use`、`…-playback`）。
- **becsy**：删除的组件保留到下一帧末，让反应式系统还能读到（`[BX] docs/guide/architecture/entities.md:110-139`）；删除实体需要对其所有组件有 write 权，推荐打 `ToBeDeleted` tag，由专门系统处理（同文件 `172-200`）。
- **bitECS**：worker 里不能调 `addEntity/removeEntity/addComponent`，文档建议用 SAB 队列把命令送回主线程（`[bit] docs/Multithreading.md:14-79`）。

### 5.2 推荐做法

- **二进制 command 流**：每个 worker 在自己的 SAB 环形缓冲里写 `[opcode, sortKey, entity, componentId, payloadLen, payload…]`，与 bitECS 的 SAB 队列思路一致，但做成通用协议（推断）。
- **确定性**：sortKey = `(systemOrder, chunkIndexInQuery, rowOrSeq)`。回放前做稳定排序，保证无论 worker 怎么调度，回放结果都一样（Unity 的做法）。
- **实体预留**：entity index 的空闲表与 generation 放在 SAB；worker 用 `Atomics.add` 从“预留段”取 id，spawn 在回放时真正落进 archetype（Bevy 两段式）。被释放的 id 只在 sync point 回收，避免 ABA（推断）。
- **自动 sync point**：System 声明 `commands` 访问；schedule 构建时，若 system B 读了某组件，而前面有 system A 可能为该组件写命令，就在 A→B 边上插入 `ApplyCommands`（flecs 与 Bevy 两家的规则合并）。默认每帧末必有一个。
- **回放线程**：coordinator worker 单线程回放（Unity/Bevy/flecs 都是单线程应用）。回放时顺带：迁移行（swap-remove）、更新 chunk tick、维护关系反向表、产出“新增/删除 GPU 实例”的事件表。

## 6. 关系与层级

- flecs 的 pair `(ChildOf, parent)` 是“fragmenting”关系：每个 parent 一张表；parent 多、子少时，“difference between a system that iterates over 1 vs. 1000 tables can be over an order of magnitude”；新的 `Parent` 层级不碎片化，在 prefab 场景下“over an order of magnitude”的提升（`[F] HierarchiesManual.md:510-530, 590-607`，`Relationships.md:2245-2253`）。
- Bevy：`Relationship` 是普通组件（`ChildOf(pub Entity)`），插入时由 component hook 在目标上维护 `RelationshipTarget`（`Children`），只支持一对多（`[B] bevy_ecs/src/relationship/mod.rs:30-95`）。
- **推荐**：Bevy 式。`ChildOf` 是一个 4/8 字节的 POD 列（entity id），`Children` 反向表放在 coordinator 侧的 side storage，在 command 回放时维护。变换传播做成普通 system，按层级深度分组做 `parIter`（推断）。

## 7. App / Plugin / Schedule（简）

- Bevy：`Plugin` 可以就是 `fn(&mut App)`，调 `add_systems(Schedule, …)`（`[B] bevy_app/src/plugin.rs:25-35`）。flecs：pipeline 本身是一个 query，在 system 实体上做 phase + `DependsOn` 拓扑排序 [F]。
- **推荐**：`Plugin = (app) => void`，只往 App 注册组件、资源、system 描述和 schedule label。schedule 构建（排序、冲突、sync point 插入）在 `app.build()` 时一次性完成，并输出一份 JSON 形式的调度图，供 agent 检查与 diff（推断；对接 agent 接口 ticket）。

## 8. 平台硬约束清单（Web）

- SAB 需要 secure context + cross-origin isolated（COOP/COEP 响应头），否则构造函数被隐藏，`postMessage` SAB 会抛错（MDN `SharedArrayBuffer`）。开发服务器和部署都要配这两个头。
- SAB 不是 Transferable，而是靠结构化克隆共享同一 data block（MDN）。
- 主线程不能 `Atomics.wait`，只能用 `Atomics.waitAsync`（MDN `Atomics.wait`）。所以阻塞式调度循环必须在 worker 里跑。
- growable SAB 存在（`maxByteLength`/`grow()`，只能增长，MDN），但不能直接交给 `writeBuffer`（§2.1）。
- WebGPU 对象不能跨线程，device 单线程归属（§2.1）。

## Open uncertainties

1. **Worker 派发延迟**：`Atomics.notify` 唤醒 + SAB 任务队列的实际延迟、每帧可承受多少 sync point，**未测**。这决定 System 间并行是否划算，可能只有 System 内 `parIter` 值得跨线程。需要原型基准。
2. **chunk 容量**：16 KiB（Unity）对 JS typed array + `writeBuffer` 调用次数是否合适，**未验证**。chunk 太小会导致 `writeBuffer` 调用过多，可能要做“相邻脏 chunk 合并上传”，或改成每 archetype 一个大连续区。
3. **上传与模拟的重叠**：要做 Bevy 式“渲染第 N 帧、同时模拟第 N+1 帧”的流水线，GPU 可见列需要双缓冲或帧末拷贝。MVP 建议先串行（帧末 sync → 上传 → 下一帧），**性能影响未测**。
4. **浏览器实现细节**：规范保证 `writeBuffer` 在调用时复制，但 Chrome/Firefox/Safari 对 SAB 源是否有额外拷贝、性能是否一致，**未验证**。growable SAB 被拒的行为也只依据规范，**未在浏览器实测**。
5. **WebGPU 多线程**：如果未来 `POSTV1(multithreading)` 落地（device 可跨 worker 共享），上传可以分散到各 worker，本设计的“单 GPU 线程”约束会放松。时间表未知。
6. **JIT 多态**：一个通用 `parIter` 回调面对不同 archetype 的列视图，可能触发 V8 megamorphic，**未验证**，可能需要按 query 生成专用迭代函数。
7. **Bevy 版本漂移**：引用的 Bevy 是 `main` 上的 0.20.0-dev，executor/relationship 的 API 细节可能在发布版里变化；本文只依赖其机制，不依赖 API 名称。
8. **Entities Graphics 的增量上传**：Unity 是否只上传脏 chunk，没有找到官方文档确认，只有论坛的间接说法，所以本文没有把它当依据。
