# 命令行（Dev Console）

在运行的游戏里改开关和数值，不用重新构建。

`desktop` 和编辑器打开的游戏，按 `` ` `` 打开和关闭命令行。发布的游戏默认不带，用 `publish --dev-console` 带上。在编辑器里要先点一下视口或 Game View，按下鼠标后键盘回到编辑器。

| 输入 | 结果 |
| --- | --- |
| `render.bloomEnabled` | 显示当前值、默认值和范围 |
| `render.bloomEnabled off` | 改数值。向量写成 `physics.gravity 0 -3 0` |
| `render.ssrEnabled on; app.timeScale 0.2` | 一行多条 |
| `reset render.ssrEnabled`、`reset all` | 撤销在命令行里做的改动 |
| `help shadow` | 列出名字里有这几个字的变量和命令 |
| `clear` | 清空输出 |

输入时自动列出补全，带当前值和说明。正在游戏的文本框里用中文输入法打字时，`` ` `` 归输入法，先点一下别处。Tab 接受，↓ 进入列表，↑ 翻历史，Esc 关闭，PageUp、PageDown 和滚轮滚动输出。

`render.*`、`gi.*`、`audio.*` 和 `physics.gravity` 盖在场景的设置上面，不写进场景，游戏重开后就没有了。命令行的输入不进 `--record` 的录制，录制时不要用它改数值。

游戏登记自己的变量和命令，System 从 `ConsoleValues` 读取。没带命令行的发布版读到默认值：

<!-- given
[IcicleComponent("doc.Enemy")] public partial struct Enemy { public float Speed; }
-->

```csharp
static readonly ConsoleVariable EnemySpeed = new("mygame.enemySpeed", FieldSchema.F32.Default(4f).Bounds(0, 20), "敌人每秒走多远。");

static readonly ConsoleCommand Spawn = new("mygame.spawn", "生成敌人。",
    call => call.Print($"生成了 {call.Arguments[0]} 个"), ("count", FieldSchema.U32.Bounds(1, 50)));

// register 列表里加上 EnemySpeed、Spawn 和 Walk。
static readonly SystemDefinition Walk = SystemDefinition.Define(
    "mygame.walk",
    on: CoreSchedules.Update,
    run: static (ConsoleValues console, TimeData time, Query<Enemy, Mut<Transform>> enemies) =>
    {
        var speed = console.Get<float>(EnemySpeed);
        foreach (var (_, at) in enemies)
            at.Value = at.Value with { Translation = at.Value.Translation + Vector3.UnitX * speed * time.Dt };
    });
```

agent 和脚本用协议方法 `console.run` 执行同样的命令。

引擎自带的全部变量和命令见[手册](../reference/console.md)。
