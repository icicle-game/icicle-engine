# 水：海、湖和池塘

**放一片水。** 在**文件 ▸ 项目设置…** 的**插件**页打开**水**，然后选**添加 ▸ 水**。场景里会多出一个装满水的盒子：拖它的边改大小，选中它就能在检查器里改浪和颜色。

盒子就是水。水面在盒子顶上，浪在那里上下起伏；盒子只能绕 Y 轴转。画出来的只有水面，没有侧面，所以四周要有岸或池壁。

| 想要 | 改什么 |
| --- | --- |
| 静水或大浪 | **浪高**（`waveHeight`）：从最低的谷到最高的峰，0 是静水。**波长**（`waveLength`）是最长的浪，`waveHeading` 是浪往哪边走 |
| 水的颜色 | **颜色**（`color`）是深水的颜色，**清澈度**（`clarity`）是能看多深：到这个深度还剩三分之一的光 |
| 岸边的泡沫 | **泡沫深度**（`foam`）：多浅的地方起泡沫，0 是没有 |
| 一直铺到地平线的海 | 在体积的**标志**里勾上**无边界**，水面高度仍是盒子的顶 |
| 倒影 | 打开后期处理的**屏幕空间反射**（`ssrEnabled`），水面就映出画面里的东西；画面外的由天空和反射探针补上 |

编辑时浪不动，点运行才动。

写成文件是这样。在 `project.icicle` 里启用：

```toml
[plugins."icicle.water"]
```

在场景里：

```toml
[[entities]]
id = "lake"

[entities.components."icicle.Transform"]
translation = [0.0, -2.0, 0.0]

[entities.components."icicle.Volume"]
shape = "box"
halfExtents = [20.0, 2.0, 20.0]           # 水面在 y = 0

[entities.components."icicle.Water"]
waveHeight = 0.2
waveLength = 8.0
clarity = 5.0
```

**漂浮。** 动态刚体按密度浮沉：密度 500 的箱子一半在水里，超过 1000 的沉底。密度写在碰撞体的 `density` 上，默认是 1000，所以想让它浮就要改小。瘫软的人物也会浮起来。`flow` 是水流，带着刚体和角色走。

**游泳。** 角色走进深水会自己浮起来，照常移动就是游。代码只需要知道角色在不在水里，好换动作：

```csharp
/// <summary>会游泳的角色。</summary>
[IcicleComponent("mygame.Swimmer")]
public partial struct Swimmer
{
    /// <summary>身体的中间是不是已经没入水里。</summary>
    public bool Swims;

    public static SystemDefinition Look { get; } = SystemDefinition.Define(
        "mygame.swim",
        on: CoreSchedules.Update,
        run: static (World world, Query<Mut<Swimmer>, Transform> swimmers) =>
        {
            foreach (var (swimmer, at) in swimmers) swimmer.Value = new Swimmer { Swims = Water.DepthAt(world, at.Translation) > 0f };
        });
}
```

上岸要有台阶或斜坡，角色在水里跳不出来。

**水下。** 给水的实体再加一个后期处理，比如指数雾加一点调色。相机没入浪里，画面才变成那样，不用写代码。`Examples/FeatureGallery` 的第十个展厅就是这样做的：按 `0` 进去，按空格潜水。

要点：

- 几片水叠在一起时，以最高的水面为准。`waveLength` 不大于 0 的水不会画出来，日志里会说明。
- 水面下的半透明物体（粒子、混合材质）会照原样画在水面上，水下的玻璃看不见。隔着玻璃看水没有问题。
- 水不会出现在反射探针的画面里，2D 刚体也不会浮。
- 在地形上挖一个坑，再放一片水，就是池塘，见[地形和植物](terrain-and-plants.md)。
