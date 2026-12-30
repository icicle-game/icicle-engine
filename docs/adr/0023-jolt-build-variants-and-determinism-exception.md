# Jolt 构建变体：共享内存可用时用官方多线程构建，否则用官方单线程构建；两者结果不保证一致，列为确定性契约的例外

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).
>
> **Note:** 已由 [ADR-0078](0078-jolt-physics-dual-target-backend.md) 取代（[ADR-0076](0076-dotnet11-dual-target-migration.md) 的 Bepu 后端也已移除）：Jolt 自官方源码编译，开启跨平台确定性，不再有两个构建变体。

`physics-jolt` 只用 npm 包 `jolt-physics` 的两个官方构建，不自编译。Host 报告共享内存可用、且能生成线程时，在 `start` 里加载 `jolt-physics/wasm-multithread`（pthreads + SIMD）；否则加载 `jolt-physics/wasm`（单线程，**不带 SIMD**）。Plugin 配置可以强制其中一个。都用独立 `.wasm` 文件的变体，不用把 Wasm 以 base64 内嵌在 JS 里的 `*-compat` 变体：内嵌的 Wasm 不能边下载边编译，要先整体解码，解码前后两份还同时占内存。物理步进运行时不与 Task Pool 并发（ADR-0007），所以 Jolt 的工作线程数和 Task Pool 用同一份核数预算：默认 `min(15, max(0, coreBudget − 2))`，可配置；单线程构建没有工作线程。

ADR-0003 要求结果与是否启用多核无关，物理在这一点上做不到：两个构建是不同的二进制（一个开 SIMD、一个不开），Jolt 只保证"同一二进制、同样的调用顺序"时逐位一致。所以带物理的 App 在共享内存可用与不可用两种模式下，World Hash 可能不同，这是确定性契约的一个明确例外。在同一个构建内，契约照常成立：Jolt 的结果与它的工作线程数无关，Task Pool 的 Worker 数也不影响物理的调用顺序，因此"1 个线程与 N 个线程 hash 相同"的检查在多线程构建上仍然有效。

接受的代价：降级模式（没有跨源隔离）下物理慢约 4 倍；多线程构建初始化时一次性预建 16 个 pthread Worker，与实际用几个无关；Wasm 堆固定 128 MB、不能增长，世界规模受 Jolt 的 `maxBodies` 等预分配参数限制，超出时创建刚体失败并报告，不会崩溃。

## Considered Options

- **骨架就自编译**（单线程 + SIMD、`CROSS_PLATFORM_DETERMINISTIC`、可增长内存、较小的 pthread 池）：暂不采用。要在 CI 里维护 emsdk 6.0.13 和 CMake 构建，产物还要随 Jolt 版本更新；骨架的目标场景用不到这些收益。触发条件：降级模式成为主要发行形态（需要单线程 + SIMD）；要求两种模式或不同浏览器之间逐位一致（回放、联机，需要确定性构建并把一致性变成测试）；场景装不下 128 MB；或者 16 个预建 Worker 的内存与启动开销在目标设备上实测不可接受。自编译仍然是官方 Jolt 源码，只改构建选项和 `JoltJS.idl` 胶水，不违反"只用官方 Jolt"。
- **任何模式都用单线程构建**：拒绝。跨源隔离时白白慢 4 倍、放弃多核，只为了换一个跨模式一致性，而联机与跨模式回放不在骨架目标内。
- **任何模式都用多线程构建**：做不到。它的 Wasm 堆本身就是 SharedArrayBuffer，没有跨源隔离时无法实例化。
- **`*-compat` 变体**：拒绝作为默认。原因见上；只有当某个打包器无法解析独立 `.wasm` 的 URL 时，才作为配置里的退路。

## Consequences

- CI 跑两种 Host 画像（ADR-0007）时，带物理的 hash 断言要分开写：每种画像各自与自己的基准比较；跨画像只报告差异，不判失败。
- `jolt-physics` 必须能被裸 Node 和 Vite 原样加载（ADR-0009）：用 `import.meta.url` 定位 `.wasm` 和 pthread 脚本，Vite 侧要把 `jolt-physics` 排除在依赖预构建之外。多线程构建在浏览器 App Worker 里再嵌套创建 pthread 还没有实测，属于 Browser Host 切片的验收项。
- 多线程构建下 Jolt 的回调跑在 pthread 上，碰撞事件的收集代码要通过 Jolt 的 worker 脚本机制装到每个 pthread 里，在步进前就绪；单线程构建上同一段代码直接在 App Thread 上运行。
