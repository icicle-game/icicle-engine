# 现成的玩法零件

这些类型随引擎提供，用到时直接写，不需要启用插件。

| 入口 | 行为与范围 |
| --- | --- |
| `TileMapInstance`、`TileMap`、`TileSet` | 给一个实体加上 `icicle.TileMapInstance`，选好 `.tilemap`，瓦片就画出来，标为实心的挡住 2D 物理。见[下面](#瓦片地图)。 |
| `SpriteFrames.Clip` | 把图集编号、帧时长、事件转为普通的阶梯动画通道。矩形整帧切换，多个播放槽取最大权重，叠加层只在覆盖权重达到一半时替换。图集布局变化时用新 Tile Set 重建 Clip。 |
| `FollowCamera` | 每个视图各持有一个实例并注册其 System。对根相机调用 `Follow`，设置目标、轨道、碰撞半径和半衰期。传送后调用 `Teleport`，失去目标时保留上次姿态。 |
| `GameCatalog`、`GameLocale` | `.locale` 支持词条回退、变量检查、字体选择、`one-other` 或 `other` 复数策略和 `en-XA` 伪语言。Changed 通知 UI 失效。项目自行决定需要随包携带的字形。 |

签名和字段见手册的 [Icicle.Core](../reference/api/Icicle.Core.md) 和 [Icicle.Physics](../reference/api/Icicle.Physics.md)。

## 瓦片地图

地图第一格的左下角就在实体的位置，一格是 1 米见方；实体的缩放改变格子大小，移动和旋转也都算数。在检查器里打开 `.tilemap` 可以用画笔、擦除和连通填充改地图，能撤销，改完场景里马上就是新的。编号 0 是空格；Tile Set 里没有的编号画成品红，不挡东西。

- `Drawn` 决定画不画，`Solid` 决定挡不挡 2D 物理。
- `AreaCenter` 和 `AreaSize` 说明地图的哪一部分在世界里，以格为单位，从左下角数。大小是 0 就是全部。瓦片按 16×16 的块来去，一块只要碰到区域就整块都在。

地图很大时，让区域跟着玩家走：

<!-- given
[IcicleComponent("doc.Player")] public partial struct Player { public float Speed; }
-->

```csharp
static readonly SystemDefinition Area = SystemDefinition.Define(
    "mygame.area",
    on: CoreSchedules.Update,
    run: static (Query<Mut<TileMapInstance>> maps, Query<Transform, With<Player>> players) =>
    {
        foreach (var (at, _) in players)
        foreach (var (_, map) in maps)
            map.Value = map.Value with { AreaCenter = new Vector2(at.Translation.X, at.Translation.Y), AreaSize = new Vector2(48f, 32f) };
    });
```

要画得远、只在玩家附近挡东西，就放两个实体，用同一张地图：一个只 `Drawn`，一个只 `Solid`，各有各的区域。多人游戏里的区域要包住所有玩家，不要按本机的相机来算。

在代码里做地图时，用 `assets.Create` 存成资产，再把句柄写进 `Map`。
