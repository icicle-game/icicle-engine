# Executor 的运行原语：引擎持有 System Run，Executor 只决定何时、在哪个线程上运行；换 Executor 只能重建 App

> **Note:** 第三方 Executor 目前不能接入：App 选项与 `host.rebuild_app` 只接受 `auto`、`single`、`parallel`。

第三方 Executor 拿到的不是 `bindParams`、Commands 缓冲、`world.tick` 这些零件，而是引擎事先备好的 **Schedule Run** 和 **System Run**。确定性靠的那几件事都留在引擎里：每个 System Run 的 tick 由它在线性顺序里的位置算出（Schedule Run 开始时的 tick 加上序号），参数绑定和 Query 的 `changed` 基准跟着 System 走，Commands 按（位置，切片序号，记录序号）回放，Exclusive System 前后的 Sync Point 由 System Run 自己做。Executor 只决定 System Run 的先后和线程：在 App Thread 上跑，或者交给 App 的 Task Pool。原语在运行时检查 ADR-0012 的规则，违反时以点名的错误让这次 Step 失败，不会让 hash 悄悄偏离：与本 System Run 冲突的更早 System Run 还没完成就开始、同一 System Run 在 App Thread 上不按顺序跑切片、Schedule Run 结束时还有 System Run 没跑、`run(schedule)` 返回时 Schedule Run 没有开始和结束。Single-Thread Executor 和 Parallel Executor 也改成只用这组原语实现，所以内置 Executor 能做到的，第三方不改引擎源码也能做到。Executor 仍是 App 选项，构建后冻结；要换 Executor 就重建 App（`host.rebuild_app` 带 `executor`），不做运行中热切换。在 App Worker 或 CLI 里，第三方 Executor 用 `{ module, export }` 地址给出，因为函数不能跨线程传递。

## Considered Options

- **公开零件（`bindParams`、`CommandBuffer.replay`、`world.tick`、`QueryData.begin/resume`、`MessageStore`）**：拒绝。灵活性最高、每个 System 的开销最低，但第三方要自己重新推出 tick 序列、切片 Commands 的顺序和 Exclusive 前后的 Sync Point，任何一处推错都只表现为 hash 不同，而且查不出是哪一步错了。这些零件也会因此冻结成公开 API。
- **只开放策略钩子**（例如只允许替换切片的分发方式）：拒绝。第三方无法从零写 Executor，System 之间的调度也换不了。
- **不做检查的快速模式**：拒绝。每个 System Run 的检查只是看一下冲突的前驱是否完成，量级是每 Step 几十次数组读取；为它省下的开销换来静默的 hash 偏离，不值得。
- **运行中热切换 Executor**：拒绝。Task Pool 的 Worker 是按构建时的 Registry 和 Schedule hash 起的；热切换要重启 Worker，等于重建 App，却不遵守 ADR-0001 的构建后冻结。
- **把 Executor 做成 Registry Entry（Backend）**：拒绝。要不要起 Task Pool，必须在 Plugin 解析之前定下（ADR-0017）。
- **第三方自带线程，公开 Task Pool 的消息格式**：拒绝。Worker 重建 App、核对 hash、领任务的协议是引擎内部的；第三方要离开 App Thread，就用 App 的 Task Pool。

## Consequences

- Query 的 `changed` 过滤所用的 Component 算作读访问。不然两个 Access 不冲突的 System 换个先后，读者就会永远错过写者在本次 Schedule Run 里的写入。冲突对、ambiguity 和 Schedule hash 会因此变化。
- 重建 App 后，变更检测和 Message 都从头开始（World 经 Scene 带过去，ADR-0012）。所以比较两种 Executor 的 hash 时，两边都要从同一次重建开始跑，不能拿「先跑 single 再重建成 parallel」去比一直跑 single 的结果。
- 第三方 Executor 要用 Task Pool，就必须满足 Parallel Executor 的条件：Host 能共享内存、能阻塞、能起线程，并且根 Plugin 都可寻址。不满足时在构建期报 `executor/unsupported-host` 或 `executor/not-rebuildable`。
- System 之间的并发（同时跑两个不冲突的 System Run）在这组原语里可以表达（System Run 给出冲突的前驱），当时 Task Pool 一次只跑一个 System Run 的切片；ADR-0032 把派发单位改成任务，补上非阻塞的 `submit` / `completed`，System 之间才真正重叠。
