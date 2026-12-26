# 暂停的 App 按需 Redraw：只跑 Edit Mode 会跑的 System，不推进时间、不轮转 Message

实时 Driver 暂停后不再 Step，而渲染在 Step 里，所以暂停的 App 改了 View Override、Highlight、Debug Draw，或者经 Inspection Method 写了 World，画布都不会更新，暂停后的点选、换相机和 Gizmo 也就看不见。为此引入 **Redraw**：`App.redraw()` 按 Step 的 Schedule 顺序运行一次 Edit Mode Step 会跑的那组 System（`startup` 除外）：`update` 和 `fixedUpdate` 默认整组跳过，`first`、`postUpdate`、`last`、`extract`、`render` 只跑 `edit` 为 `run` 的 System；不改 Time 和帧号，不跑 `fixedUpdate`，不调用 `messages.endStep()`，不更新 Step Profile 和 `timings`；跑完照常通知 `onStep` 的监听者。第一个 Step 之前它什么也不做。实现时复用 Step 的 Schedule Runs，按次跳过非 `run` 的 System：本次 Schedule Run 交给 Executor 的 System Run 只有 `run` 的那些，冲突依赖只在它们之间算，被跳过的 System 不进 `after`。System 的参数和变更检测游标与 Step 共用，Task Pool 的 Worker 照旧按位置找 System。

触发是按需的：每个 App 都注册 `RedrawRequest` 资源（同 Frame Pacing，这样 Inspection 分发器和渲染侧不用管 App 有没有 Driver），`drive` 插入它的值；Inspection 分发器在每个非 `read` 方法之后调用它的 `request()`，渲染侧在本帧有管线还在编译时、等编译完成后再调用一次。只有 Driver 正在驱动、App 已暂停时，请求才会在下一帧变成一次 Redraw；多次请求合并成一次，并受 Frame Pacing 约束。修订：原生 Host 上运行中的 Edit Mode App 和 Editor App 也按需运行，只在有请求时才在下一帧 Step 一次（原先每帧都 Step），空闲之后的第一个 Step 的 dt 为 0。会累积历史的效果在输入变化后继续请求帧，直到历史收敛：DDGI 请求的帧数是让 hysteresis^N 小于 0.005 的最小 N，时间超分请求一个完整的抖动周期（`JitterPhaseCount` 帧）；World、View 或异步到达的管线和上传有任何变化，都从头计数。其他运行中的 App 和没有 Driver 的 App（无头运行、Run Script）不受影响。

不变式与 ADR-0027 相同，并且是验收用例：暂停中的 App 只做 Redraw、不经写入时，World Hash 不变；有 Redraw 与没有 Redraw 的两次运行，之后 `app.step` 得到的 World Hash 序列相同。

## Considered Options

- **显式的 `render.redraw` 方法，由客户端在每次改动后调用**：拒绝。每个调用方都得记得补这一次调用，忘了的表现只是画面不动，很难查。
- **暂停时每帧无条件重画**：拒绝。Node 上 `icicle serve` 暂停后仍会满负荷占用 CPU。
- **只重跑 `extract` 和 `render`**：拒绝。暂停中改的 Transform、Visibility 要经过 `postUpdate` 的派生 System 才能到 `GlobalTransform`，否则上不了屏。
- **用 `app.step(0)`**：拒绝。它会跑 Simulation System、推进帧号、轮转 Message，破坏确定性。
- **为 Redraw 另建一套 Schedule Runs**：拒绝。System 参数和变更检测游标会分成两份，Task Pool 的 Worker 也要认识第二套。

## Consequences

- `App` 多了 `redraw()`；`onStep` 的语义变为每次 Step 或 Redraw 之后。
- 按需运行的 App 空闲时不 Step、不渲染；凡是改变它要画的东西的来源都必须请求一帧。
- 暂停中，`render.pick` 在一次写入之后、下一帧之前仍然报告 `stale`；下一帧的 Redraw 之后不再报告。写入指每个 write 与 control 方法的调用，包括只改 Resource、Render Hiding 或 View Override 的；只因 `path` 参数写了文件的 read 方法不算，它不改 App。
- `render.pick`、`render.view_info`、`render.screenshot` 说的「上一帧」包括 Redraw 画的帧。
- 以后在 Edit Mode 里运行的派生 System，也会在暂停的 Play App 的 Redraw 里运行，所以它们必须满足 ADR-0027 的不变式。
- Redraw 画的帧不计 GPU 时间：它沿用上一个 Step 的 Step Number，计时会在同一编号下多出一份 GPU Frame Profile，所以 Redraw 既不产生 GPU Frame Profile，也不进 Frame Stats 的整帧 GPU 时间。暂停中 Profiler 看到的仍是最后几个 Step 的帧。
