# 用状态树控制角色

守卫在巡逻、追赶、搜索之间切换，这类“现在该做什么”的规则写在一个 `.statetree` 文件里，不用写成一堆 `if`。

状态树决定 Entity 现在有哪些 Component，System 负责做事。在项目设置里启用**状态树**，也就是 `project.icicle` 里的 `[plugins."icicle.stateTree"]`，再给 Entity 加上 `icicle.StateTree`，指向一个 `.statetree`。下面是节选：

```toml
format = "icicle.stateTree@1"

[[states]]
name = "duty"

[[states.transitions]]
to = "chase"
when = [{ component = "watch.Sight", field = "sees", op = "is", value = true }]

[[states]]
name = "walk"
parent = "duty"

[states.components."icicle.NavAgent"]
speed = 1.8
active = 1

[[states.transitions]]
to = "rest"
when = [{ component = "icicle.NavAgentState", field = "status", op = "is", value = "arrived" }]
```

| 写在状态里的 | 作用 |
| --- | --- |
| `parent` | 在哪个状态里面。里外各层同时激活，最多 8 层，整棵树最多 256 个状态 |
| `when` | 全部成立才能进入 |
| `components` | 激活时给 Entity 的 Component，没写的字段取默认值，离开时去掉。Entity 原来就有的也一样会被覆盖和去掉，但其他 Component 还需要的会留下。里外两层不能给同一个 |
| `set` | 进入时写一次的字段，Entity 要有这个 Component |
| `transitions` | `to` 加上 `on`（事件）、`after`（在这个状态里过了几秒）、`when`（条件）里的至少一项，写了的都要满足 |

条件的 `op` 有 `present`、`absent`、`is`、`isNot`、`less`、`atMost`、`greater`、`atLeast`，以及比较距离的 `closer`、`farther`（字段是 Entity 或位置，数值是米）。名字和类型在加载时检查。

- **先后。** 从最里面的状态往外找第一条能走的转移，最后是整棵树的 `[[transitions]]`。走完接着找，直到没有能走的。一步超过 16 次会报错并写明在哪两个状态之间打转。
- **进入。** 目标和它里面的状态重新进入，外面共同的状态不动。目标里面有状态时，按列表顺序取第一个能进入的。目标进不去就试下一条。从外面转到已经激活的状态不算转移，所以“看见就追”可以一直成立。
- **重新开始。** 换状态时先去掉旧状态给的 Component，再加上新状态给的，由它派生的 Component 也从头开始。相邻两个状态都给 `NavAgent`、都等“已到达”，也会各走各的路。
- **打转。** 两条转移互相指向对方，条件又都不受状态影响，就会打转，例如一直成立的“看见玩家”。示例把 `caught` 放在 `duty` 外面，正是为了抓到人以后不再回到 `chase`。
- **改文件。** 运行中改了文件，Entity 按新文件重新进入原来的状态；那个状态没有了或进不去，就从头开始。换成另一个状态树总是从头开始。
- **时机。** 在 Update 运行，编辑时不运行。要影响本步判断的 System 用 `before: [StateTreePlugin.StepSystemId]`，用到状态所给 Component 的用 `after`。

System 发事件：

<!-- given
[IcicleComponent("doc.Guard")] public partial struct Guard { public float Speed; }
-->

```csharp
static readonly SystemDefinition Alarm = SystemDefinition.Define(
    "mygame.alarm",
    on: CoreSchedules.Update,
    before: [StateTreePlugin.StepSystemId],
    run: static (Query<Guard> guards, MessageWriter<StateTreeEvent> events) =>
    {
        foreach (var (guard, _) in guards) events.Write(new StateTreeEvent { Entity = guard, Name = "alarm" });
    });
```

身体由动画状态机负责，两边只隔着几个参数。`watch.animate` 把这一步实际走了多快写进 `speed`，站、走、跑按它混合，所以状态树给什么速度都合适。守卫带着 `watch.Turn`（“休息”和“张望”两个状态给的）时，`looking` 为真，`Guard.animgraph` 转到张望。举灯笼和扛宝物各是一个只管手臂的叠加层：

<!-- given
[IcicleComponent("doc.Turn")] public partial struct Turn { public float Speed; }
-->

```csharp
static readonly SystemDefinition Animate = SystemDefinition.Define(
    "mygame.animate",
    on: CoreSchedules.Update,
    run: static (Query<CharacterState, Opt<Turn>, Mut<AnimationController>> guards) =>
    {
        foreach (var (state, turn, graph) in guards)
            graph.Value = graph.Value.WithParam(0, state.Velocity.Length()).WithParam(1, turn.HasValue ? 1f : 0f); // 序号是参数在图里的次序
    });
```

在编辑器选中 `.statetree` 可以编辑，资产面板的“新建”里有“新建状态树”。播放时选中带状态树的 Entity，检查器显示激活的状态、待了多久，以及最近几次转移的原因。agent 和脚本用协议方法 `ai.state_tree` 读到同样的内容，用 `ai.send_event` 发事件。

完整的例子是[守夜人](../examples.md#守夜人)。
