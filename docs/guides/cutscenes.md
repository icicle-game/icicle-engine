# 过场动画

过场动画把镜头、人物动作、声音、字幕、游戏事件和关键帧排在一条时间线上，存放于 `.cutscene`。

它做的事会留下：事件、关键帧的最后一个值、人物最后站的位置。只是给人看的部分用完就还回去：镜头、动作、声音、字幕、淡入淡出和黑边。

在项目设置里启用**过场动画**，也就是 `project.icicle` 里的 `[plugins."icicle.cutscene"]`。它需要**动画**；有声音就再启用**音频**。

## 在编辑器里做

1. 建一个实体，添加**过场动画**组件，选中它，在时间轴里点**新建过场动画**。文件会建好并交给它。
2. 在视口里飞到想拍的位置，点**添加 › 添加镜头… › 从当前视角新建机位**。场景里多了一个带 `icicle.Shot` 的机位，时间轴里多了一段镜头。
3. 把播放头拖到别的时刻，再从**添加**里选动作、声音、字幕、事件、关键帧或淡入淡出。动画片段和声音也可以从资产面板直接拖进来。

时间轴里：

- 拖动一段可以移动它，拖动边缘可以改长短。最后一个镜头的右边缘就是整段的结尾。`Delete` 删除，`Ctrl+D` 在后面放一份副本。
- 拖播放头，场景就停在那一刻：人物摆好姿势，灯和机位到位。**结束预览**让场景恢复原样，场景文件不会被改动。
- 眼睛按钮是**从镜头里看**：视口显示玩家会看到的画面，连同淡入淡出和黑边。关掉以后，视口回到你原来的视角。
- 选中一段，它的字段就在检查器里，排在过场动画组件下面。带警告标记的段有问题，例如名字对不上，原因写在同一处。

机位是普通的实体，可以随时改。选中它，用**移到当前视角**（`Ctrl+Shift+F`）放到视口现在的位置，这个命令对任何实体都有用。

## 文件

下面是[守夜人](../examples.md#守夜人)的警报，略去了灯光的关键帧：

```toml
format = "icicle.cutscene@1"
duration = 5.6
bars = 2.35            # 黑边之间画面的宽高比；不写就没有黑边

[[shots]]
at = 0.0
view = "view_guard"

[[shots]]
at = 2.2
view = "view_thief"

[[shots]]              # 没有 view：回到游戏自己的相机
at = 4.2
blend = 1.4            # 用 1.4 秒移过去；不写就是切换

[[clips]]
at = 0.0
who = "guard"
clip = "icicle.animationClip:Assets/Animations/look.anim"
length = 4.4
loop = true
mark = "post"          # 站到 post 那里去做

[[sounds]]
at = 0.0
sound = "icicle.audio:Assets/Audio/Bell.wav"
length = 5.0
loop = true
fadeOut = 1.0

[[events]]
at = 4.4
name = "alarm"

[[keys]]               # 机位在这两秒里慢慢推近
who = "view_guard"
path = "icicle.Transform.translation"
times = [0.0, 2.2]
values = [-1.6, 1.6, -4.5, -2.3, 1.6, -5.0]
```

| 块 | 字段 |
| --- | --- |
| `shots` | `at`、`view`、`blend`、`ease`（`smooth` 或 `linear`） |
| `clips` | `at`、`who`、`clip`、`length`、`from`（从片段的第几秒开始）、`speed`、`loop`、`fadeIn`、`fadeOut`（不写都是 0.2 秒）、`mark` |
| `sounds` | `at`、`sound`、`who`（从谁那里传来，不写就不分位置）、`bus`、`gain`、`length`、`loop`、`fadeIn`、`fadeOut` |
| `texts` | `at`、`length`、`text`、`speaker` |
| `events` | `at`、`name`、`payload`、`value` |
| `keys` | `who`、`path`（`<组件>.<字段>`）、`interpolation`、`times`、`values` |
| `fade` | `color`、`times`、`values`（0 看得见画面，1 只剩颜色）。它只有一个，写成 `[fade]` |

读文件和 `asset.write` 做同样的检查，出错时会说明是第几个块。

## 在游戏里播放

一条消息开始播放，另一条跳过。过场动画到了某个事件，游戏会收到 `CutsceneEvent`：

<!-- given
[IcicleComponent("doc.Relic")] public partial struct Relic { public bool Taken; public bool Shown; public Entity Alarm; }
[IcicleComponent("doc.Guard")] public partial struct Guard { public bool Alarmed; }
-->

```csharp
static readonly SystemDefinition Alarm = SystemDefinition.Define(
    "mygame.alarm",
    on: CoreSchedules.Update,
    run: static (InputStateStore input, CutsceneNow now, Query<Mut<Relic>> relics, Query<Mut<Guard>> guards,
        MessageReader<CutsceneEvent> told, MessageWriter<PlayCutscene> plays, MessageWriter<SkipCutscene> skips) =>
    {
        foreach (Mut<Relic> relic in relics)
        {
            if (!relic.Value.Taken || relic.Value.Shown) continue;
            relic.Value = relic.Value with { Shown = true };
            plays.Write(new PlayCutscene { Cutscene = relic.Value.Alarm });
        }
        if (now.Playing && input.IsKeyJustPressed("Escape")) skips.Write(new SkipCutscene()); // 不写是哪一个，就跳过全部
        foreach (var e in told)
        {
            if (e.Name != "alarm") continue;
            foreach (Mut<Guard> guard in guards) guard.Value = new Guard { Alarmed = true };
        }
    });
```

读玩家输入的系统在 `now.Playing` 为真时让路，玩家就不会在看不见的时候走动。

- **镜头。** 跟拍：把机位放在人物下面作子级。推拉：给机位的位置打关键帧。盯住一个人：填 `lookAt`。手持感：填 `shake`。
- **给谁看。** 不写 `icicle.Cutscene` 的 `camera`，镜头就放在主相机上；几个人一起玩时，每名玩家都在自己的画面里看到它，没有自己相机的人在给所有人看的那台相机里看到；结束后各自回到自己的相机。只占窗口一角的公用相机不算，它是小地图一类的东西。写了 `camera`，只有看那台相机的人看得到。相机本身不动，所以读相机位置的系统不知道正在放镜头。
- **远处的地方。** 拍到的地方有 Sub-Scene 时会自动载入，玩家身边的也不会卸掉。载入要一点时间，镜头切得很远时先让画面黑一下。
- **人是谁。** `who`、`view`、`mark` 先在 `cast` 里找，再找同一个场景实例里的，最后找整个世界的 Scene Id。游戏里生成的实体用 `icicle.Cutscene` 的 `cast` 给。开始时找不到就报错，说明是哪一个；播放途中有人消失不算错。
- **动作**盖在动画图上面。动画图在下面照常走，淡出时接到它当时的样子。`mark` 让人物站到那里，并随片段里的位移走，人物放大了就走得更远，和脚步一致；这一段播完，人物留在走到的地方，重新归游戏管。
- **跳过**等于一步走到结尾：没到的事件按顺序发出，`Skipped` 为真；关键帧和站位取最后的值。跳过的几秒里世界的其余部分不会动，需要谁在别处，就在结尾给他一个 `mark`。
- **会改变游戏的事放进事件里**，不要按时间去猜。这样看完和跳过得到同样的结果。
- **字幕。** 引擎不画字。`CutsceneNow.Text` 给出当前这句，通常是 `.locale` 的键，由游戏的界面去画。
- **存档**里只留场景自己的实体，场景实例里面的不存。要在播放途中存档，就把 `icicle.Cutscene` 直接放在场景里。
- 游戏在 `PostUpdate` 里写同一个字段的系统排在后面，由它说了算。

## 检查

协议方法 `cutscene.state` 给出正在播放的时刻、镜头、动作、声音和字幕，还有不能播放的原因（`problem`），以及它说的是文件里的哪几块（`blocks`：列表的名字与序号，从 0 数起）。`cutscene.preview` 在编辑模式里把场景停在某一秒。写检查脚本时，看完和跳过各查一次，守夜人的 `checks.run` 就是这样做的。
