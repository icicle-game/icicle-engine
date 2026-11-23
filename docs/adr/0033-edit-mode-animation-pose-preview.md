# Edit Mode 的姿态预览只写入所选 Scene Instance 的派生子树

`animation.preview { entity, clip, time }` 是一个仅在 Edit Mode 使用的写 Inspection Method。目标是导入角色的 Scene Instance，时间单位为秒，限制在 Clip 的闭区间内。它用和运行时相同的 Channel 采样算法更新该实例派生子树中匹配的 Transform 和 MorphWeights。下一次 Edit Step 传播并绘制子树。Agent 可以用 `world.query` 读取姿态。Scene 和 World Hash 仍按 Scene Instance 规则只记录实例本身，普通 Edit Step 继续保持 World Hash 不变。

每个 App 保留一个预览。预览记录被覆盖字段的原值和最近写入值，用于清除、切换目标和换 Clip。恢复时保留预览期间其他写入和重新生成的 Entity。Scene 重载后重新选择目标即可预览。Animation Player 的槽、Time 和 Spring Bone 状态不参与。Clip 由现有 Asset 接口加载，加载或参数校验失败时保留上一次成功的姿态。`animation.clear_preview {}` 清除当前预览。

编辑器通过 Inspection Protocol 为所选实例显示 Clip 选择和一条以秒为单位可拖动的时间轴。选择变化、进入 Play、打开其他 Scene 和 App Session 重建会结束当前预览。编辑器根据请求的发出顺序仅显示最近一次拖动的结果，预览不产生 Undo 记录。

## Considered Options

- 用 Play App 或普通 Animation Player 的固定槽控制时间。为一个定格姿态创建会执行 Game System 的 App，会牵涉暂停时机、模拟状态和额外场景生命周期。
- 把预览矩阵直接交给渲染侧。需要另做一套姿态传播和形变数据，协议的 World 查询也会失去采样结果。
- 允许预览修改任意 Entity 的可动画字段。普通 Entity 会进入 Scene 和 World Hash，恢复需要介入存档与撤销。派生子树已有恰当的持久化边界，足以覆盖导入角色。
