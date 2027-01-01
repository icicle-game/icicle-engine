# 地形和植物：堆山，种草，起风

**放一块地。** 在**文件 ▸ 项目设置…** 的**插件**页打开**地形**和**植物**，然后选**添加 ▸ 地形**。你会得到一块 256 米见方的平地，带草地的材质和四种还没种下的植物：草、花、灌木、树。启用了物理的话，人和东西也能站在上面。

**堆山。** 选中地形，视口里出现笔刷栏。选一个工具，在地面上拖动：

| 工具 | 作用 | 按住 Shift |
| --- | --- | --- |
| **抬高**、**降低** | 堆山、挖坑 | 换成另一个 |
| **平滑** | 抹平尖角和台阶 | |
| **整平** | 把周围拉到落笔处的高度：修路、建房子的地基 | |
| **种植** | 种下选中的那种植物 | 清除 |

`[` 和 `]` 改笔刷大小，半径和强度也可以直接填。每一笔是一步撤销，松开鼠标就写进文件。

**种草。** 选**种植**，在旁边选种哪一种，然后在地上刷。刷得越久越密，到**每平方米**的数目为止。植物只长在你准许的地方：在检查器的**种类**里，每一种都可以规定最大坡度、最低和最高高度，所以刷草时不必绕开悬崖和池塘。在视口里点到草或树，选中的是它长在的那块地；拖到草上的东西放在地面上。

常改的还有：

- **可见距离**：多远以外看不见。近处全部画出来，往外逐渐变稀，所以越近越省。小草 60 米就够，树要远。
- **实心树干**：打开它，树就是撞得到的，也在全场都有。没有树干的植物只画在相机附近，人能直接穿过去。
- **形状**选**网格**，再选一个模型，就能种自己的石头、花或树。它的材质里**随风摆动**（`windSway`）不是 0，风就吹得动它；`windHeight` 是它多高的地方才完全跟着风走。

**起风。** 选**添加 ▸ 风**。整个世界只有一股风：**朝向**、**速度**，和**阵风**有多强。3 时草轻轻动，12 以上草会倒伏。没有风的组件，空气就是静止的。编辑时草弯着不动，点运行才动。风不推刚体。

**拨开草。** 给人物脚下的实体加 `icicle.PlantPusher`，走过的草就让到两边。`radius` 是影响多远。离相机最近的 16 个有效。

做成的样子见 `Examples/FeatureGallery` 的第十一个展厅：从第十个再按一次右方向键。有小山、池塘和一圈小路，按 WASD 可以自己走。`Examples/DawnCloister` 的草坪也是种出来的。

## 文件

在 `project.icicle` 里启用：

```toml
[plugins."icicle.terrain"]

[plugins."icicle.plants"]
```

地形和植物各是一个文件，和场景分开存放。场景里只写用哪一个：

```toml
[[entities]]
id = "meadow"

[entities.components."icicle.Transform"]  # 可以移动，不能转也不能缩放

[entities.components."icicle.Terrain"]
heights = "icicle.terrain:md2t1a2b3c"
material = "icicle.material:md4ma1b5c6"

[entities.components."icicle.Plants"]
paint = "icicle.plants:md2p1a2b3c"

[entities.components."icicle.RigidBody"]  # 这两个让地面撑得住东西
kind = "static"

[entities.components."icicle.Collider"]
shape = "heightField"
friction = 0.6
```

`.terrain` 每米一个高度，最大 2048 米见方，在检查器的**大小**里改。`.plants` 先列出种类，再写哪里种得多密：

```toml
format = "icicle.plants@1"
size = 192
kinds = [
  { name = "Grass", perSquareMeter = 14.0, minHeight = -0.55 },
  { name = "Bushes", shape = "bush", perSquareMeter = 0.15, minSize = 0.7, maxSize = 1.3, align = 0.0, range = 150.0, shadow = true },
  { name = "Trees", shape = "tree", perSquareMeter = 0.02, maxSize = 1.4, align = 0.0, shadow = true, trunk = { radius = 0.2, height = 3.0 } },
]
```

两个文件都按 32 米一块分开写，所以两个人改不同的地方，版本库能自动合并。

每棵植物站在哪里由种类的名字和格子的编号算出来，每台机器都一样。多刷一笔只会多长几棵，已有的不动。改名会换一批位置。

## 用代码换一块地

山塌了，路通了：准备两个 `.terrain`，到时候换上另一个。新的地面准备好之前，旧的还在。

```csharp
/// <summary>按下按键，山就塌了。</summary>
[IcicleComponent("mygame.Landslide")]
public partial struct Landslide
{
    /// <summary>塌了以后的地面。</summary>
    [IcicleField(AssetKind = "icicle.terrain")]
    public AssetHandle After;

    public static SystemDefinition Fall { get; } = SystemDefinition.Define(
        "mygame.landslide",
        on: CoreSchedules.Update,
        run: static (InputStateStore input, Query<Landslide, Mut<Terrain>> grounds) =>
        {
            if (!input.JustPressed("blast")) return;
            foreach (var (slide, ground) in grounds) ground.Value = ground.Value with { Heights = slide.After };
        });
}
```

`Examples/CliffGate` 的空格键就是这样做的。

## 要点

- **先有地形、后启用物理**的话，那块地没有碰撞体，自己加上静态的 `icicle.RigidBody` 和形状为**高度场**的 `icicle.Collider`。
- 地面只挡从上面来的东西。抬高地面时被埋住的刚体会掉下去。
- 导航网格烘焙时，地面和实心树干都算在内。它每边最多 2048 格，默认格子 0.25 米，也就是 512 米。更大的地面把格子调大，或者用 `NavBoundsVolume` 只烘焙角色会走的部分。
- 地面不够大时把它做大，不要并排放两块：箱子滑过接缝时会弹起来。
- 地面上没有洞，悬崖也不能往里凹。山洞用网格做，摆在地形旁边。
- 没有树干的植物不属于世界：画多少、画不画，World Hash 都一样。
- 花费主要看相机附近种得多密。展厅里那片草地在快的独立显卡上约半毫秒，在处理器自带的最小显卡上约三十毫秒，后者要把草种稀、把可见距离改短。软件渲染画草很慢。
- 池塘是一个坑加一片水，见[水](water.md)。
