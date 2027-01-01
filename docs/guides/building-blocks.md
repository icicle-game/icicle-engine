# 现成的玩法零件

这些类型随引擎提供，用到时直接写，不需要启用插件。

| 入口 | 行为与范围 |
| --- | --- |
| `TileMapInstance`、`TileMap`、`TileSet` | 给一个实体加上 `icicle.TileMapInstance`，选好 `.tilemap`，瓦片就画出来，标为实心的挡住 2D 物理。见[下面](#瓦片地图)。 |
| `SpriteFrames.Clip` | 把图集编号、帧时长、事件转为普通的阶梯动画通道。矩形整帧切换，多个播放槽取最大权重，叠加层只在覆盖权重达到一半时替换。图集布局变化时用新 Tile Set 重建 Clip。 |
| `FollowCamera` | 给根相机加上 `icicle.FollowCamera`，选好目标和距离，相机就平滑跟随，被挡住时靠近。见[下面](#跟随相机)。 |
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

在代码里做地图时，把 Tile Set 的句柄作为 `tileSetHandle` 交给 `TileMap`：`new TileMap(64, 16, ["地面"], tileSetHandle: tiles)`。再用 `assets.Create` 存成资产，把句柄写进 `Map`。没有 Tile Set 的地图不会出现，日志会说一次是哪张。

## 跟随相机

跟着谁、多远、看目标身上哪一点，都在场景里设好。游戏只在玩家转动视角时改 `Yaw` 和 `Pitch`：

<!-- given
[IcicleComponent("doc.Player")] public partial struct Player { public Entity Camera; public float Yaw; public float Pitch; }
-->

```csharp
static readonly SystemDefinition Look = SystemDefinition.Define(
    "mygame.look",
    on: CoreSchedules.Update,
    run: static (Query<Player> players, Query<Mut<FollowCamera>> cameras) =>
    {
        foreach (var (_, player) in players)
            if (cameras.TryGet(player.Camera, out var camera))
                camera.Value = camera.Value with { Yaw = player.Yaw, Pitch = player.Pitch };
    });
```

- 相机按 `HalfLife` 滑到新的位置，换一个 `Target` 也是滑过去。第一次有目标时直接就位。
- 把目标传送到别处后，写 `Jumps = true`，相机在这一步直接到它身后，引擎随后把它关掉。
- 目标没了，相机停在原地。
- `FollowCameraState` 说明眼下有没有被挡住、有没有目标，只读。
- 几个玩家各有相机时，给每个相机都加一个。
