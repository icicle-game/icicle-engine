# ECS 的核心是 C++：Chunk、Commands 回放与 Transform 传播编成一个 WASM，System 仍是 TypeScript

ADR-0072 拒绝过把 Page 放进 `WebAssembly.Memory`。对照 Flecs 实测之后推翻它：结构变更与 Transform 传播的内核在 C++ 里快 4–10 倍，接进引擎后整帧比全 TypeScript 的实现快 1.8–8.5 倍（见 Consequences），而 ADR-0007、ADR-0011 的契约（Page、Chunk、迭代顺序、Commands 的顺序、World Hash）一条都不用改。

**C++ 只换核心。** `packages/core/native/ecs.cpp` 里是：Chunk 的分配与回收、Commands 的回放、Transform 的传播。System、Query、调度、Executor、Message、Resource 仍是 TypeScript，Game 的写法不变。没有第二份 TypeScript 实现；旧实现在随机改动下的摘要固定在 `ecs-random.test.ts` 里作对照。`placeSubtree` 按调用者的 Query 过滤，仍是 TypeScript。

**一块共享内存。** 每个 World 一块 `WebAssembly.Memory`（`shared`，至多 4 GiB，增长时旧的视图照样有效），Page、位置表、Archetype 与 Chunk 的表、Commands 的缓冲都在里面，地址就是字节偏移。Worker 各建一个实例、各有 1 MiB 自己的区域（栈、暂存、传播的栈），直接读同一份表，所以 Worker 要的 layout 只剩 Resource、Message、Asset 的位置。没有跨源隔离的页面里构造不出、也发送不了 `SharedArrayBuffer`，但 `WebAssembly.Memory` 照样给出共享内存（Chromium、Firefox、WebKit 都试过），那里用 Single-Thread Executor，代码相同。

**Commands 记成字。** 记录时就把值编码成一行的字（临时 Entity 以特殊世代表示，`MARK` 分开各 Slice），Worker 的缓冲跟在任务结果后面，回放时整段交给 C++。于是值在记录时取样、记录时报错：此后改动传进去的数组不再影响结果，坏的值在 System 里抛出，读值的 getter 里再记的 Commands 排在它前面。没有字可记的（Object Component、奇怪的 Entity）作为记录放在旁边。C++ 遇到它不做的（跟踪的 Component、有 Object Component 的 Archetype、没见过的转移与 Component 列表、`observe`）就停在那条 Command，由 TypeScript 在同一份表上做完再继续，所以 World 的直接 API 与回放共用一份结构。

**等待不发消息。** 一条 `postMessage` 比一个小任务还贵。跑过任务的 Worker 先短暂自旋再 `Atomics.wait`，下一个任务写在共享内存的信里；装不下的（要带 layout、参数太多、没见过的 Schedule）仍走消息。消息带着任务序号，Worker 先跑完它之前的信；每跑一段就让出线程（Node 用 `setImmediate`，其余用 MessageChannel），好让定时器与未处理的 rejection 出来。

**构建照 ADR-0064、0072**：`scripts/build-wasm.sh` 固定 wasi-sdk 34 的 sha256，手工重建；产物（16 KB）以 base64 写在 `ecs-wasm.ts` 里，因为 `createWorld` 是同步的；里面记着源文件的 sha256，测试核对。不用异常、RTTI、libc，没有启动代码，`-ffp-contract=off`。矩阵用 f64 算再收窄成 f32，与 JavaScript 逐位相同（NaN 的位除外）。

## Considered Options

- **改用 Flecs**：拒绝。没有确定的迭代与回放顺序，浏览器里的多线程要另配，Component Schema、变更检测、World Hash 都得重做；层级的速度自己的核心已经追平。
- **System 也写成 C++**：拒绝。Game 用 TypeScript 写是引擎的前提；剩下的差距（增删实体、组合很多时）主要就在这里，接受。
- **留着 TypeScript 实现作为后备**：拒绝。三家浏览器与 Node 都能用，两份逐位对齐的实现改一次就要改两次。
- **每行或每条 Command 调一次 C++**：拒绝。来回的次数比内容贵；`place` 与 `replay` 都整批交。
- **不共享的内存**：拒绝。增长会让所有视图失效，Worker 也看不到。
- **原生插件（Node）**：拒绝。实测核心只比 WASM 快 5–42%，接进引擎大多不到 20%，不值得多一份构建。

## Consequences

- 对 5102003a（全 TypeScript），Node、14 核、机器有负载、5 次中位数：单线程 1.8–6.5 倍，8 线程 2.0–8.5 倍，14 线程 1.8–7.3 倍。10 万层级单线程 10.1 ms 变 1.8 ms，8 线程 3.5 ms 变 0.48 ms，与 Flecs 相当；增删实体、组合很多时单线程仍比 Flecs 慢 1.7–9 倍。数据与程序在 `research/ecs-cpp-core` 分支。
- 上限：Page 一共 4 GiB、65 536 个 Archetype、2¹⁸ 个 Chunk，层级里有后续同级的祖先 8 万多层；用尽时抛出 RangeError，World 保持原样。
- 每个 World 预留 4 GiB 的地址空间（不占内存），所以一个进程里的 World 不能以万计。
- 引擎要求 WebAssembly：禁止它的 Content Security Policy 下建不出 App。
- 改 `native/ecs.cpp` 之后要重建产物；`world.ts`、`kernels.ts` 里的字偏移要与 C++ 的结构一致。
