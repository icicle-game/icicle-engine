# 确定性契约：同一 Host 构建内可复现，与 Worker 数量无关

> **Note:** Host 构建现在指 .NET 运行时与引擎构建；[ADR-0023](0023-jolt-build-variants-and-determinism-exception.md) 给物理开的例外已由 [ADR-0078](0078-jolt-physics-dual-target-backend.md) 取消。
>
> **Note:** 已由 [ADR-0098](0098-own-mathematics.md) 修订：引擎自带数学函数，结果跨处理器、跨桌面与浏览器也一致；下文“不保证跨浏览器或跨 Host 一致”、“代价太大”和“lockstep 联网不在目标之内”不再成立。

只要 Host 构建相同（JS 引擎版本和引擎构建都相同），并且初始 Scene、随机种子、输入脚本和每次 Step 的 `dt` 序列都相同，App 跑出的 World 状态 hash 就必须相同，与 Worker 数量和是否启用多核都无关。不保证跨浏览器或跨 Host 一致：ECMAScript 的 `Math.sin` 一类函数允许各实现有差异，要跨实现一致就得自带数学库，代价太大，而且 lockstep 联网不在目标之内。GPU 结果在不同适配器上不能逐位复现，所以 gameplay 状态永远不依赖 GPU 回读，渲染结果只用带容差的黄金图像来比对。之所以把「与 Worker 数量无关」写进契约，是因为 agent 要靠「1 个线程和 N 个线程跑出相同 hash」来验证并行调度，也要靠 hash 做存档往返和回放检查。

## Consequences

- 时间和随机数都由 App 掌握：System 不读墙钟，也不用 `Math.random`。实时 Driver 传入的真实 `dt` 也只是普通输入。
- 并行执行带来的结果不能依赖完成顺序：命令合并顺序和实体 ID 分配都必须确定。这会排除一部分「谁先做完谁先提交」的调度优化。
- NaN 只算一个值：同一段运算得到的 NaN 的符号和 payload 会随 JIT 层、数学函数和线程变化，所以 `f32` 字段写入时统一成 `0x7fc00000`，World Hash 与存档因此不受影响。直接写列的代码仍可能在列里留下别的 NaN 位；把 f32 列当整数读，读到的 NaN 位不在契约内。
- 物理也在契约范围内。如果 Jolt 在某些配置下做不到，必须在物理接入的决策里明确列为例外。
