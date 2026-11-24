# Pose Preview 分姿态层和表情层，表情层归 VRM Plugin；时间轴在客户端驱动播放

本 ADR 修订 ADR-0033。Pose Preview 仍是每个 App 一个、只写所选 Scene Instance 派生子树、不进 Undo 的临时预览，现在分两层：姿态层是 Animation Clip 在某一秒的采样（`animation.preview`）；表情层是 VRM Expression 的输入权重（`vrm.preview_expressions { entity, weights }`），由 VRM Plugin 按运行时同样的规则求值，写进派生子树中被绑定的 MorphWeights 项。两层共用一份写入日志，任何一层变化都先按逆序还原整份日志，再依次重放姿态层和表情层，因此叠加顺序和运行时一致：Clip 在前，Expressions 覆盖它所绑定的 Morph Target。换目标、清除或失效都结束整个预览。表情层存在时，VRM 根带派生 Component `icicle.vrm.ExpressionPreview`，它不进 Scene，也不进 World Hash；渲染侧据此在 Edit Mode 下混合 Material 的颜色和纹理变换，Component 移除后恢复原 Material。Look At 和 Spring Bone 在预览中仍不运行。

只读的 `vrm.expression_state { entity, since? }` 可订阅，给出每个 Expression 的输入权重和求值后的有效权重：Edit Mode 下输入来自表情层，Play Mode 下来自 `icicle.vrm.Expressions`。只读的 `animation.clip_keys { clip }` 按 Animation Target 返回合并后的关键帧时间。`vrm` 和 `animation` 一样是引擎保留的 Namespace。

编辑器的时间轴是一个独立的 Panel，预览目标是所选 Entity 自身或最近的 Scene Instance 祖先，目标变化时清除预览（修订 ADR-0033 中「离开选择会清除该实例的预览」）。Edit Mode 下的播放由客户端驱动：按帧推进时间，乘以速度，连续调用 `animation.preview`，同一时刻只有一个请求在途。

## Considered Options

- 临时写用户 Entity 上的 `icicle.vrm.Expressions`，并让 Expressions 求值在 Edit Mode 下运行：该 Entity 进 Scene、World Hash 和 Undo，预览期间保存会把预览值写进文件。
- 用派生 Component 加一个在 Edit Mode 下每步求值的 System：每步写入绕开了预览的写入日志，结束预览时 MorphWeights 无法还原到姿态层或 Scene 的值。
- 表情预览与姿态预览各自独立：两者写同一批 MorphWeights，各自的还原日志会互相覆盖。
- 引擎侧的预览播放器（带速度和循环的 Edit Mode 时钟）：Edit Step 恒为 `dt = 0`，要另造时钟；预览也会变成有状态的播放器，这正是 ADR-0033 放弃 Animation Player 的原因。
- 在 `asset.info` 的 describe 里给出每个 Channel 的关键帧时间：结果按 Channel 重复，而且客户端在加载期间轮询 `asset.info`，每次都要带上整份时间表。
