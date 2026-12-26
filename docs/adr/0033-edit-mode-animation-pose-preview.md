# Edit Mode 的姿态预览只写入所选 Scene Instance 的派生子树

`animation.preview { entity, clip, time }` 是一个仅在 Edit Mode 使用的写 Inspection Method。目标是导入角色的 Scene Instance，时间单位为秒，限制在 Clip 的闭区间内。它用和运行时相同的 Channel 采样算法更新该实例派生子树中匹配的 Transform、MorphWeights 和其他可动画 Component（例如 Sprite）。下一次 Edit Step 传播并绘制子树。Agent 可以用 `world.query` 读取姿态。Scene 和 World Hash 仍按 Scene Instance 规则只记录实例本身，普通 Edit Step 继续保持 World Hash 不变。

每个 App 保留一个预览。预览记录被覆盖字段的原值和最近写入值，用于清除、切换目标和换 Clip。恢复时保留预览期间其他写入和重新生成的 Entity。Scene 重载后可重新采样。Animation Player 的槽、Time 和 Spring Bone 状态不参与。Clip 由现有 Asset 接口加载，加载或参数校验失败时保留上一次成功的姿态。`animation.clear_preview {}` 清除当前预览。

只读的 `animation.preview_state { entity?, since? }` 返回 `{ cursor, updates }`，可用 `rpc.subscribe` 订阅，只读连接也能用。`updates` 含一个快照 `{ preview, instance }`，`since` 等于当前游标时为空；游标是快照内容的哈希，所以等值的采样不产生通知，切换 Clip、清除和失效都会。`preview` 是最近一次成功采样的数字 Entity、Clip 的规范引用、秒数和时长，没有预览时为 null。读取不改变 World。`instance` 是 `entity` 所指 Scene Instance 的 `loading`、`ready` 或带可读原因的 `unavailable`，`entity` 缺省、已消失或不是 Scene Instance 时为 null。只有成功生成了当前 Scene 的子树才是 `ready`。SpawnedScene 记录每次实际生成在该 World 中的序号，生成失败时为 0。预览记下它采样时的序号，序号变化或实例消失后快照不再报告它，所以同一 Scene Asset 的重新生成、Scene 替换和 App 重建都结束预览。加载中的新 Scene 和失败的重载不重新生成子树，原预览保持。

编辑器通过 Inspection Protocol 以当前 App 内所选实例的数字 Entity 订阅快照。Clip 选择、时间读数和时间轴跟随该实例的有效预览，开始采样前等待实例成功生成子树。拖动请求在途时，原生时间轴保留最近的输入位置。离开选择会清除该实例的预览，进入 Play 或在编辑器中打开其他 Scene 会清除 Edit App 的预览。App Session 重建后从新 App 读取状态。预览不产生 Undo 记录。

## Considered Options

- 用 Play App 或普通 Animation Player 的固定槽控制时间。为一个定格姿态创建会执行 Game System 的 App，会牵涉暂停时机、模拟状态和额外场景生命周期。
- 把预览矩阵直接交给渲染侧。需要另做一套姿态传播和形变数据，协议的 World 查询也会失去采样结果。
- 允许预览修改任意 Entity 的可动画字段。普通 Entity 会进入 Scene 和 World Hash，恢复需要介入存档与撤销。派生子树已有恰当的持久化边界，足以覆盖导入角色。

修订：预览分姿态层和表情层、编辑器预览目标与时间轴播放，见 ADR-0044。
