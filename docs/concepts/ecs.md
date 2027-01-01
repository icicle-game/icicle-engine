# 各部分怎样配合

一页说清楚引擎由哪些东西组成，以及一帧里发生什么。

## 数据和规则分开

| 东西 | 是什么 | 例子 |
| --- | --- | --- |
| **World** | 游戏此刻的全部数据 | |
| **Entity** 实体 | 一个编号，本身什么也没有 | 一颗星星 |
| **Component** 组件 | 挂在实体上的一组数据 | `Transform`、`Sprite`、`Star` |
| **Resource** 资源 | 整个游戏只有一份的数据 | 得分、时间、玩家的输入 |
| **Message** 消息 | 一步之内发出、由别人处理的事情 | 播放一个声音、碰到了触发器 |
| **System** 系统 | 每一步运行一次的函数，处理符合条件的实体 | 让星星下落 |

“星星”不是一个类，而是一个带有 `Transform`、`Sprite` 和 `Star` 的实体。给它加一个 `Spin`，它就会转；去掉，就不转。代码不用认识“会转的星星”。

组件可以带一个图标，编辑器里就更好认：`[IcicleComponent("mygame.Star", Icon = "favorite", IconRank = 95)]`。`Icon` 是引擎图标里的一个名字，全部名字在 `IconCatalog.Names`。实体有好几个组件时，层级面板显示 `IconRank` 最大的那个；不写就是 0，从不代表实体。引擎自己的从 5（场景实例）到 90（相机）。

<!-- given
[IcicleComponent("doc.Star")] public partial struct Star { public float Speed; }
-->

```csharp
static readonly SystemDefinition Fall = SystemDefinition.Define(
    "mygame.fall",
    on: CoreSchedules.Update,
    run: static (TimeData time, Query<Star, Mut<Transform>> stars) =>
    {
        foreach (var (star, at) in stars)
            at.Value = at.Value with { Translation = at.Value.Translation - Vector3.UnitY * star.Speed * time.Dt };
    });
```

参数的类型就是说明：读 `TimeData` 和 `Star`，改 `Transform`。引擎据此安排顺序，把互不相干的系统放到不同线程上，编辑器和手册也从这里知道谁在用什么。

| 写法 | 意思 |
| --- | --- |
| `Query<A, B>` | 同时有 A 和 B 的实体 |
| `Mut<A>` | 会修改 A |
| `Opt<A>` | 可以没有 A |
| `With<A>`、`Without<A>` | 只看有没有，不读内容 |
| `Changed<A>` | A 刚被改过的实体 |
| `ResMut<R>` | 会修改资源 R，不写就是只读 |
| `MessageReader<M>`、`MessageWriter<M>` | 读消息、发消息 |
| `Commands` | 新建和删除实体、加减组件，在系统运行完以后生效 |

## 一步的顺序

一步按下面的次序运行，这些阶段叫 **Schedule**，写在系统的 `on:` 里。

| 阶段 | 做什么 |
| --- | --- |
| `First` | 收进输入、加载好的素材和场景。暂停时也运行 |
| `FixedUpdate` | 每次时长相同，一步里运行零次到几次。物理和角色在这里移动 |
| `Update` | 游戏规则，大多数系统写在这里。暂停时不运行 |
| `PostUpdate` | 动画、层级里的位置、声音跟上刚才的变化。暂停时也运行，适合界面 |
| `Extract`、`Render` | 把要画的抄出来，画出这一帧 |

同一阶段里，用 `before:` 和 `after:` 说明先后。引擎自带的系统和它们的次序见[手册](../reference/systems.md)。

## 插件和登记

一个**插件**（Plugin）是一份清单：它带来哪些组件、资源、系统。引擎由插件组成，你的游戏也是一个，写在 `CreatePlugin` 里。启动时，全部清单合成一张不再改变的表，叫 **Registry**。没有登记的东西，用到时会直接报错，不会悄悄不起作用。

引擎的一部分插件是可选的，由 `project.icicle` 决定，见[可选插件](plugins.md)。

## 哪里错，就在哪里报错

引擎不猜，也不带着错误的值往下走。

- **字段说明自己接受什么。** 场景、检查器和命令行都按 `Min` 和 `Max` 检查，消息在发出时检查，默认值也必须合适。系统改组件时不检查，需要的话自己用 `Math.Clamp`。
- **`Mut<A>` 只在循环里有效**，存到外面编译不过。以后还要改同一个实体，记住 `Entity`，再用 `TryGet` 去取。它返回 false 时，不要用取出来的值。
- **`Commands.Spawn` 给的 `Entity` 只在这个系统这一次运行里能用。** 以后用 `Query` 去找。
- **`parallel: true` 是一句保证。** 系统用了只能由一个线程碰的东西，游戏就不启动，并说明是哪个参数。

```csharp
/// <summary>有人敲门时发出。</summary>
[IcicleMessage("mygame.Knock")]
public partial struct Knock
{
    /// <summary>听到的声音。没有声音的 Knock 发不出去。</summary>
    [IcicleField(AssetKind = "icicle.audio", Required = true)]
    public AssetHandle Sound;

    /// <summary>多用力，1 是平常敲门。</summary>
    [IcicleField(Min = 0, Max = 3)]
    public float Force = 1f;

    public Knock(AssetHandle sound) => Sound = sound;
}
```

`knocks.Write(new Knock(sound) { Force = 5f })` 会在发出它的系统里报错，说 5 超过了 `force` 的上限 3，而不是等到收消息的那一边才出问题。

## 场景和素材

**场景**（`.scene`）是一份实体和组件的清单，是文本文件，可以在编辑器里改，也可以手改。**素材**（Asset）是图片、模型、声音、材质这些文件。它们用 10 个字符的编号互相引用，所以改名和移动不会断开引用；编号写在文件里，或者旁边的 `.import`、`.uid` 文件里，要一起移动。

## 同样的输入，同样的结果

同一个版本，给同样的种子和输入，每一步之后的 World 在每台机器上都逐位相同，用一个数（**World Hash**）就能比较。所以试玩可以[录下来重放](../guides/record-and-check.md)。为了保持这一点，随机数用 `Rng`，时间用 `TimeData`，不要用 `Random.Shared` 和 `DateTime.Now`；正弦、乘方、插值和旋转用 `SimMath`，不要用 `MathF.Sin`、`Vector3.Lerp` 和 `Quaternion.Slerp`，它们在另一台机器上末位不同。

## 谁在操作游戏

编辑器、命令行和 AI agent 都是客户端，通过同一套[协议方法](../reference/methods.md)读写 World。编辑器能做的，脚本也能做。

更准确的定义见[术语表](../../GLOSSARY.md)，每个决定的原因见[决策记录](../adr)。
