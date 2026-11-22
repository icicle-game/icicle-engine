# 调度：显式约束加注册顺序得出线性顺序，Commands 只在 Schedule 结束时回放，变更检测到 Chunk × Component

System 是一份数据描述：注册名、参数规格和 `run` 函数。参数规格（Query、Resource 读写、Commands、Message 读写、World 独占）在 App 构建时汇总成 Access。构建时每个 Schedule 都被冻结成一个线性顺序：先满足显式的 `before` / `after` / System Set 约束，剩下的按注册顺序排，也就是先按 Plugin 的添加顺序，再按 Plugin 内部的添加顺序。两个 Access 冲突的 System 一定按这个线性顺序先后执行；不冲突的可以并发。Single-Thread Executor 直接按线性顺序运行，Parallel Executor 只让互不冲突的 System 重叠，所以任何 Executor 的结果都等于按线性顺序运行的结果。只靠注册顺序定下先后的冲突对，会作为 ambiguity 写进 Schedule Report。默认只报告不报错，可以配置成报错。

结构变更只能通过 Commands 进行。Sync Point 只出现在每次 Schedule 运行结束时（fixed update 每迭代一次算一次运行）和 Exclusive System 的前后。Commands 按（System 在线性顺序中的位置，切片序号，记录序号）排序，然后在 App Thread 上回放。Entity 在回放时分配。Commands 里新生成的 Entity 先拿到一个临时 id（负数），回放时换成真实的 Entity，Component 里 `entity` 类型字段中的临时 id 也一并替换。System 内部按 Chunk 切片并行时，每片包含固定数量的 Chunk，切法与 Worker 数无关。

变更检测的粒度是 Chunk × Component：一个 System 只要以写访问迭代到某个 Chunk，就把这个 Chunk 的这一列标记为在本 System 的 tick 上改过，不管它实际有没有写。tick 是由线性顺序和帧序号算出来的确定值，不是运行时的计数器。`changed(C)` 过滤返回的是整个 Chunk。实体级的"添加了 / 移除了"由声明了跟踪的 Component 在回放时产生 Lifecycle Message 来表达。

World Hash 是 World 状态的规范化 hash，只覆盖状态，不覆盖派生数据。它包括：已注册的 Component 名字和版本；按 Entity 升序排列的每个实体，以及它的 Component（按注册名排序，字段按字节取值）；标记为状态的 Resource，包括 Time 和 Rng 的状态。Entity 本身和 `entity` 类型字段都换成实体在升序中的名次再参与 hash，所以存档后再读档、Entity 被重新分配之后，hash 不变。Children 索引、change tick、Instance Pool 槽位这类派生数据不参与 hash。Object Component 和对象 Resource 只有在提供了序列化函数时才参与，否则列进 hash 的清单里，标为"未覆盖"。

## Considered Options

- **becsy 式自动加"写者在前、读者在后"的边**：拒绝。它会悄悄改变代码里写下的顺序，两个 System 互相读对方写的组件时还会成环。
- **Bevy 式把未定序的冲突当错误**：不作为默认。不同第三方 Plugin 碰到一起时，使用方就得跨 Plugin 补注解。所以默认只报告，确定性由注册顺序保证。
- **Bevy 式自动插入 `ApplyDeferred`**：拒绝。哪里出现 Sync Point 会取决于哪些 System 用了 Commands，难以预测，也难以展示给 agent。需要立刻生效的结构变更，放到下一个 Schedule 或者交给 Exclusive System。
- **逐实体逐组件的 tick（Bevy）**：拒绝。每行每个组件要多 8 字节，而且 JS 本来就拦截不了 typed array 的写入，粒度再细也做不到真正准确。
- **在 Task Pool 里预留实体 ID、按完成顺序合并 Commands**：拒绝。这违反 ADR-0003，ADR-0007 也已经否决过。
- **World Hash 直接包含 Entity 的原始值**：拒绝。读档后世代和空洞都会变，save → load → hash 相等就无法成立。

## Consequences

- 同一个 Schedule 里生成的 Entity，要到下一个 Schedule 才能被 Query 看到。这一点要写进 System 的文档和报错提示。
- 带写访问的 Query 即使一行也没改，也会把迭代到的 Chunk 标成脏的。很少真正写入的 System 应该拆成只读 Query 加 Commands，或者在 Chunk 级别提前跳过。
- Pool Worker 用 Schedule 的结构 hash 核对自己重新注册出来的线性顺序（ADR-0007）。线性顺序完全由注册决定，这个核对因此成立。
- 渲染侧的上一帧变换保存在 GPU 侧（上传前复制一份），World 不为它做双缓冲。
