# 现成的玩法零件

这些类型随引擎提供，用到时直接写，不需要启用插件。

| 入口 | 行为与范围 |
| --- | --- |
| `TileSet`、`TileMap`、`TileSprites`、`TileColliders` | 正交网格按 16×16 分块。零为空格，缺失编号显示品红并跳过碰撞。检查器提供画笔、擦除、连通填充和撤销重做。渲染和物理可以分别设置活动区域。 |
| `SpriteFrames.Clip` | 把图集编号、帧时长、事件转为普通的阶梯动画通道。矩形整帧切换，多个播放槽取最大权重，叠加层只在覆盖权重达到一半时替换。图集布局变化时用新 Tile Set 重建 Clip。 |
| `FollowCamera` | 每个视图各持有一个实例并注册其 System。对根相机调用 `Follow`，设置目标、轨道、碰撞半径和半衰期。传送后调用 `Teleport`，失去目标时保留上次姿态。 |
| `GameCatalog`、`GameLocale` | `.locale` 支持词条回退、变量检查、字体选择、`one-other` 或 `other` 复数策略和 `en-XA` 伪语言。Changed 通知 UI 失效。项目自行决定需要随包携带的字形。 |
| `InputWindow`、`RollbackSession` | 游戏提供无托管引用的状态、输入和结果以及纯单步函数。随机数状态也放入快照。预测和权威结果分开，`TryTakeConfirmed` 顺序交付一次确认事件。网络传输、重连、物理世界快照和跨宿主同步由项目另行设计。 |

签名和字段见手册的 [Icicle.Core](../reference/api/Icicle.Core.md)。
