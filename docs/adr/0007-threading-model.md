# 线程模型：App Thread 独占结构与不可共享状态，Task Pool 只跑共享数据上的任务

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

WebGPU 的设备不能跨线程，共享内存要求页面 cross-origin isolated，浏览器主线程又不能阻塞等待。在这三条约束下，App 永远只活在一个 **App Thread** 上：浏览器里是页面主线程创建的一个专用 Worker（拿到转移过来的 OffscreenCanvas），Node 里默认就是调用方所在的线程。App Thread 持有 World 的结构（实体、archetype、chunk 列表），运行 Executor 的协调逻辑，在同步点按确定顺序回放 Commands，并独占一切不能跨线程共享的状态：GPU Session 与 Render Graph、物理世界、非 POD 的组件和资源数据。访问这些状态的 System 是 **Pinned System**，只在 App Thread 上运行。并行的部分交给 **Task Pool**：一组预先启动的 Worker，只在 Page 里的组件列上读写，结构变更只能记成 Commands，从不改 World 的结构。Step 仍然是同步调用。

渲染和物理不另开线程。渲染是 Step 末尾的 **Extract** 阶段加上 Render Graph 的 build/compile/execute，都在 App Thread 上：渲染侧只在 Extract 里读 World：把本帧变脏的 GPU 可见数据上传进 Instance Pool 等 GPU 存储（`writeBuffer` 接受 Page 视图，并在调用时复制，所以不需要跨帧保留的 CPU 快照；行到 Instance Pool 槽位不是一一对应，按槽位重排可以在 CPU 上收集，也可以交给 compute 散射），把相机、灯光、设置等少量状态复制进渲染自己的对象；Extract 之后渲染侧不再持有任何指向 World 的引用。物理步进是 App Thread 上的一个 Pinned System，运行时独占（不和 Task Pool 任务重叠），由物理后端用它自己的线程做内部并行。

组件数据放在固定大小的 **Page** 里，Page 在每个 World 一块的共享 `WebAssembly.Memory` 里（ADR-0073），不论 Host 是否报告共享内存可用：报告的是能不能把它发给 Worker。Page 从不移动；需要更多空间就增长那块内存，各线程已有的视图照样有效。

没有共享内存时（非 cross-origin isolated），拓扑退化为「页面主线程 + 一个 App Worker」：Single-Thread Executor、没有 Task Pool；App Thread 的位置、渲染与物理的位置都不变，物理换用单线程构建。嵌入方也可以把 App 直接放在浏览器主线程上，这时当前线程不能阻塞，同样只能用 Single-Thread Executor。Executor 是可替换部件，Single-Thread Executor 是参照实现：任何 Executor 跑出的 World hash 都必须与它相同。

## Considered Options

- **独立的 Render Worker 持有设备，与模拟流水线并行**（多核研究的建议）：暂不采用。GPU-driven 之后，渲染的 CPU 开销是 Extract 的上传加上几十个 Pass 的录制，draw 数只随 Draw Bucket 增长；独立渲染线程换来的重叠收益是这几毫秒，代价是多一帧延迟、GPU 可见列要双缓冲或在两个线程间开 Extract 窗口、资产到 GPU 资源的流程也要跨线程。Extract 这条缝从第一天就强制存在，以后要加 Render Thread 时 Render Feature 不用改。
- **独立的 Physics Worker，命令缓冲进、SAB 快照出**（Jolt 研究的建议）：不采用。Jolt 的多线程构建自己就在内部并行；gameplay 和物理大多在 Transform 上冲突，能重叠的部分很少；而且跨线程同步等待需要共享内存，降级模式下没法用，会变成两套代码路径。放在 App Thread 上，两种模式只差一个构建变体。
- **App 放在浏览器主线程，用 `Atomics.waitAsync` 做 join，Step 变成异步**：拒绝。Step 和每个阶段的 join 都要变成 await，库式调用的 API 变差，还会和 DOM、输入争主线程。
- **三缓冲的 CPU 渲染快照**：拒绝。多一次拷贝、GPU 可见数据占三倍内存、每份缓冲都要各自累积脏标记，而且在同一线程上根本没有需要它的消费者。
- **非 isolated 时用 `postMessage` 转移 `ArrayBuffer` 维持一个任务池**：拒绝。数据只能单一持有，多个读者就得各拷一份，复杂度远超收益。
- **Task Pool 里用 `Atomics` 并发预留实体 ID**：拒绝。预留顺序取决于线程完成顺序，违反确定性契约；实体 ID 在 App Thread 回放 Commands 时按确定顺序分配。

## Consequences

- Task Pool 的每个 Worker 要拿到和 App Thread 相同的 System：它们 import 同一组 Plugin 模块，重复一遍注册（不建 World），用注册顺序标识 System，并核对调度的结构 hash。所以 Parallel Executor 要求 App 能由「模块 + 可结构化克隆的配置」重建；由内存中的闭包拼出来的 App 只能用 Single-Thread Executor。
- 渲染代码（Render Feature、GPU Session 上的辅助函数）不能引用 World，只能消费 Extract 的产物。这条在骨架里就要守住，即使渲染和模拟在同一线程上。
- 输入、Host IO 的完成回调、检查协议的请求都在 App Thread 的两次 Step 之间处理，在下一次 Step 开始时作为输入进入 World；Step 进行中不处理。截图读回等异步 GPU 操作同样在 Step 之外完成。
- 异步的回调不一定回到 App Thread，所以"两次 Step 之间"由 **World Turn** 保证，而不是由线程保证：谁碰 World 谁先取得 turn，turn 互不重叠。一次 Step 或 Redraw 连同监听者、一个 handler 第一次挂起之前的部分、它挂起之后碰 World 的每一段、调用的收尾，各是一个 turn。挂起的调用不占 turn，它可能正在等一次 Step。持有 turn 的线程可以在里面再取，handler 因此能 Step 自己的 App；System 运行期间不行，那时 World 只走了半个 Step。两个 App 的 turn 只朝一个方向嵌套：Editor App 的 turn 里取被编辑 App 的 turn，反过来不行，否则两个线程会互相等待。
- 重建 App 时，旧 App 的 World 在一个 turn 里存成快照，之后旧 App 不再 Step，也以 BadState 拒绝 Inspection 的 write 与 control 调用（read 照常），直到换成新 App 或重建失败；否则快照之后的那些改动会丢。
- Task Pool 属于单个 App：App 构建时启动，销毁时终止。默认大小是 `max(1, coreBudget − 2)`（扣掉页面主线程和 App Thread），`coreBudget` 由 Host 给出、可被配置覆盖。物理后端声明它自己的内部线程数，它们只在物理步进独占运行时工作，所以不从 Task Pool 里扣。
- 引擎代码不自行检测 `crossOriginIsolated` 或是否在主线程，只看 Host 报告的能力：能否生成线程、共享内存是否可用、当前线程能否阻塞、核数预算。Node Host 可以按配置谎报这些能力，模拟非 isolated 的浏览器和「App 在浏览器主线程」两种情形，测试据此覆盖降级路径。
