# 几个人一起玩

最多八个人玩同一局游戏。每台机器上都跑着完整的 World，网络上只传每名玩家做了什么：同样的输入走出同样的结果，所以大家看到的是同一局。桌面版和网页版可以在同一个房间里。

一个游戏要做的有三件：说清[一名玩家能做什么](#每名玩家做什么)，让[每台机器算得一样](#让每台机器都一样)，给玩家一个[进房间的菜单](#进同一个房间)。延迟由引擎藏起来，不用写代码。

[湖上灯火](../../IcicleEngine/Examples/LakeLights)是一个双人游戏，下面的代码大多来自那里：

```bash
icicle new Lake --example lake-lights
icicle editor Lake
```

## 在编辑器里试两名玩家

1. 选**文件 ▸ 项目设置…**，在**插件**页启用**多人游戏**（示例已经启用）。也可以在 `project.icicle` 里写一行 `[plugins."icicle.net"]`。运行按钮旁边会出现玩家人数。
2. 选 2，再按运行。游戏视图分成两块，每名玩家一块，各有自己的 World 和画面。
3. 点哪一块，键盘和鼠标就给哪名玩家，下面的名字会变色。`Shift+F1` 收回。

项目设置的**多人游戏**一页可以给两人之间加上不好的网络：延迟、抖动和丢包。这几项只在编辑器里有用。每块画面下方写着那名玩家的游戏领先几拍、每秒改正几次，意思见[操作马上生效](#操作马上生效)。一拍是一步，六十分之一秒。

![编辑器里的两名玩家，各有自己的画面](../images/several-players.webp)

编辑器每一拍都比较两个 World。一有不同就停下，并说出是哪个 Entity、哪个 Component 的哪个字段、两边各是什么值、最后是谁写的：

```text
After tick 541 icicle.Transform.translation[0] of "spark_17" is 5.6810303 for player 1 and 5.681015 for player 2.
The System "lake.sparks" wrote it last.
```

检查器和其他工具看的是玩家 1。运行时用手改一个值，只会改到玩家 1 的 World，游戏也会这样停下。

## 每名玩家做什么

**先说清一名玩家在一拍里能做什么。**这个结构就是网络上传的全部：

<!-- code: Examples/LakeLights/Src/Game.cs#input -->
```csharp
/// <summary>What one player does in a tick. This is all that goes to the others.</summary>
[IcicleInput("lake.Pad")]
public partial struct Pad
{
    [IcicleField(Min = -1, Max = 1)]
    public float X;
    [IcicleField(Min = -1, Max = 1)]
    public float Z;
    /// <summary>Draws the string in.</summary>
    public bool Pull;
    /// <summary>Begins, or begins again.</summary>
    public bool Go;
}
```

它写的是“按着”，不是“刚按下”。某名玩家的消息晚到时，引擎会重复上一拍的输入，这样写就不会多跳一次。最多 32 字节。

**再从键盘、鼠标和手柄填好它。**这个函数只在玩家自己的机器上运行，可以读输入、窗口和界面：

<!-- code: Examples/LakeLights/Src/Game.cs#keys -->
```csharp
private static readonly IRegistrable Keys = PlayerInput.Define("lake.keys", static (ref Pad pad, InputStateStore input, Menu menu) =>
{
    var (x, z) = input.Axis2d("skate");
    pad = new() { X = (float)x, Z = (float)z, Pull = input.IsPressed("pull"), Go = menu.TakeGo() || input.IsPressed("go") };
});
```

把 `Keys` 写进 Plugin 的 `register`，`Pad` 就跟着登记好了，不用再写 `Pad.Definition`。一个游戏只有一种输入。

**System 只看所有人的输入。**`Players<Pad>` 在每台机器上都一样：

| | |
| --- | --- |
| `players[2]` | 玩家 2 这一拍的输入。不在场的人什么都不做 |
| `players.Before(2)` | 玩家 2 上一拍的输入。现在按着而上一拍没有，就是刚按下 |
| `players.Here` | 谁在场 |
| `players.Joined` | 谁在这一拍进来 |

号码是 `uint`，从 1 开始。拿它算位置时先转成 `int`，例如 `(int)player * 2 - 4`，不然减到负数会变成四十亿。

一个人玩也是同样的代码，这时 `Here` 里只有玩家 1。有人离开时，下一拍的 `Here` 里就没有那个号码了，怎么办由游戏决定。湖上灯火让灯笼接过绳子：

<!-- code: Examples/LakeLights/Src/Game.cs#hold -->
```csharp
/// <summary>Two hold the string at all times. The lantern takes over from a player who leaves, at the same place, and gives it to one who comes.</summary>
private static readonly SystemDefinition HoldSystem = SystemDefinition.Define(
    "lake.hold",
    on: CoreSchedules.Update,
    run: static (Players<Pad> players, Query<Mut<Skater>, Mut<Transform>, Mut<Visibility>> skaters) =>
    {
        var (one, two) = (players.Here.Contains(1), players.Here.Contains(2));
        bool Holds(uint player) => player switch { 1 => one || !two, 2 => two, _ => !(one && two) };

        Vector3? left = null;
        foreach (var (skater, at, shown) in skaters)
        {
            if (Holds(skater.Value.Player) || shown.Value.Mode == VisibilityMode.Hidden) continue;
            left = at.Value.Translation;
            shown.Value = new Visibility { Mode = VisibilityMode.Hidden };
        }
        foreach (var (skater, at, shown) in skaters)
        {
            if (!Holds(skater.Value.Player) || shown.Value.Mode != VisibilityMode.Hidden) continue;
            at.Value = at.Value with { Translation = left ?? at.Value.Translation };
            skater.Value = skater.Value with { Speed = default };
            shown.Value = new Visibility();
        }
    });
```

**每人一个相机。**所有玩家的相机都在 World 里，每台机器只画自己的那一个。相机和 Audio Listener 的 `player` 写着给谁用，0 是给所有人：

<!-- code: Examples/LakeLights/Src/Game.cs#camera -->
```csharp
/// <summary>Each player has a camera in the World, which goes along with the skater a little.</summary>
private static readonly SystemDefinition CameraSystem = SystemDefinition.Define(
    "lake.camera",
    on: CoreSchedules.Update,
    after: ["lake.skate"],
    run: static (TimeData time, Query<Camera, Mut<Transform>> cameras, Query<Skater, Transform> skaters) =>
    {
        foreach (var (camera, at) in cameras)
        foreach (var (skater, there) in skaters)
        {
            if (skater.Player == 0 || skater.Player != camera.Player) continue;
            var wanted = new Vector3(0.35f * there.Translation.X, 13, 17 + 0.25f * there.Translation.Z);
            at.Value = at.Value with { Translation = at.Value.Translation + (wanted - at.Value.Translation) * Math.Min(1, 2.5f * time.Dt) };
        }
    });
```

[过场动画](cutscenes.md)放给所有人看：不写 `camera`，它就盖在每名玩家自己的相机上。

只给这台机器看的东西，例如“你是红色”，从 `LocalPlayer` 得知这里坐的是几号。

## 让每台机器都一样

三条规矩：

**一、写进 World 的计算用 `SimMath`。**`MathF.Sin`、`MathF.Pow`、`Vector3.Lerp`、`Quaternion.Slerp` 这类函数在不同机器上末位可能不同，启用多人游戏后编译器会给出警告 `ICICLE010`，并写明换成什么。`string.GetHashCode()` 和 `HashCode` 每次运行都给出不同的数，也会得到这个警告。加减乘除、`MathF.Sqrt`、取整、点积、叉积、归一化和四元数乘法到处都一样，照常使用。

**二、状态放进 World。**放在 Component 或 Resource 里，不放在类的字段、静态变量或闭包里：游戏[退回去改正](#操作马上生效)时，World 外的东西不会跟着退回去，World 就会和别人的不同。随机数用 `Rng`。

放不进去的，例如自己写的原生库或一个很大的数组，做成 Object Resource，并实现 `IGoesBack`，引擎退回去时就会带上它：

```csharp
public sealed class Tides : IResource<Tides>, IGoesBack
{
    public static ResourceDefinition<Tides> Definition { get; } = ResourceDefinition.DefineObject<Tides>("game.Tides", state: false);

    private readonly List<float> _levels = [];

    // A copy that nothing changes any more.
    public object Capture() => _levels.ToArray();

    // The same copy may be needed again. If it is IDisposable, it is disposed when it is not.
    public void GoBack(object image)
    {
        _levels.Clear();
        _levels.AddRange((float[])image);
    }
}
```

换关用的 `SceneTransition` 自己就是 `IGoesBack`。把它放在这样一个 Resource 里，在 `Capture` 和 `GoBack` 里转交给它。

**三、只有这台机器知道的事，不写进 World。**按键、窗口大小、界面、存档和真实的时钟都是。要影响游戏，就经过输入。一个 System 既读这些又写 World，游戏不会启动，并说明是哪一个：

```text
The System "lake.aim" takes icicle.InputState, which is another on the machine of each player, and writes
lake.Skater: the Worlds of the players would come apart.
```

一个从头到尾不变、在每台机器上都一样的对象，例如读好的一张表，在定义里写上 `local: false`，写 World 的 System 就能用它：`ResourceDefinition.DefineObject<Prices>("game.Prices", state: false, local: false)`。

`Extract` 和 `Render` 里的 System 是每台机器为自己的画面运行的，重走时不再运行，所以也不能改大家共有的东西。

引擎看不出来的有：静态字段、`DateTime.Now`、`Task`，直接要整个 `World` 的 System，以及没有写成 `ResMut` 就被改动的对象。

`GameClock` 不能只在一台机器上停下或变速。要暂停，把它写进输入，让一个 System 使大家一起停。

## 操作马上生效

游戏不等别人的消息。玩家自己的操作当拍就生效，别人这时在做什么是猜的：还和刚才一样。消息到了，发现猜错，游戏就退回那一拍，带着真正的输入重新走到现在，这叫一次改正。重走的几步不画出来，改正过的角色在画面上很快滑到该在的地方。

线路的往返时间决定自己的操作晚几拍生效：

| 往返 | 领先 8 拍 | 等所有人（领先 0） |
| --- | --- | --- |
| 40 毫秒 | 0 拍 | 5 拍 |
| 80 毫秒 | 0 拍 | 7 拍 |
| 150 毫秒 | 3 拍 | 11 拍 |

丢包会让操作更晚：往返 80 毫秒、丢包百分之一时，分别是 9 拍和 15 拍。

项目设置的**多人游戏**一页里有三项：

- **最多领先**是 8 拍。线路需要更多时，多出来的变成延迟。设为 0，游戏不猜，等所有人的消息到了才走。
- **最小延迟**是 0 拍，不领先的游戏至少 1 拍。调大后操作晚一点生效，要猜的就少一点，别人的角色也滑得更少。
- **最大延迟**是 15 拍。

动作、平台、竞速和合作闯关保持 8。回合制、策略和解谜设为 0 就够。有几百个物体同时在动的物理游戏也设为 0，因为一次改正要在一帧里重走领先的几拍。哪台电脑重走得太慢，引擎就让它少领先几拍，操作随之晚一点，画面仍然流畅。

有几件事不能退回去：

- **声音、日志和屏幕上的字**不会因为重走而重复，但猜错而响了的一声就是响了。
- **保存和重新开始**等到那一拍确定才做，游戏照常往下走。进度放在不读按键、窗口和界面的 System 里存。读这些又不写 World 的 System 只属于这台机器，它一要求就存，即使那一拍后来改正了：音量、语言这样的设置在那里存正好，分数不行。
- **资产**在开局前加载好。一局中间新要一个，游戏会停到那一拍确定为止。菜单这样只属于这台机器的 System 自己加载的资产，游戏的其他 System 看不到；它放不掉大家在用的资产，换上去的内容也只有自己看得到。`AssetStore.HasPendingWork`、`Jobs` 和 `AssetInfo.Import` 说的是这台机器，不要按它们改 World。

## 进同一个房间

房间的名字是玩家互相说好的一个词，不分大小写，最多十个汉字或三十二个字母。一个人创建，其他人加入。`NetSession` 是一个 Resource，System 和菜单都能拿到，下面的 `session` 就是它：

<!-- code: Examples/LakeLights/Src/Menu.cs#start screen -->
```csharp
rows.Add(Button("alone", "Play alone", Go, isFirst: true));
rows.Add(Text("friend", "Or with a friend. Agree on a word:", 15, Quiet, top: 14));
rows.Add(Field("word", _word, "such as pinecone", text => _word = text));
rows.Add(Row(
    Button("create", "Create it", () => session.Create(_address, _word, players: 2)),
    Button("join", "Join it", () => session.Join(_address, _word))));
rows.Add(Field("relay", _address, "ws://…", text => _address = text, isSmall: true));
if (session.ProblemText is { } problem) rows.Add(Text("problem", problem, 14, Rose));
```

- `Create` 和 `Join` 之后，游戏从起始场景重新开始，所有人的种子相同。要让大家带着同一个关卡或存档开始，把它写进 `Create` 的 `data`，在 World 里从 `StartData` 读。
- `NetSession.State` 说明现在是独自玩、正在连接、一起玩，还是断线重连。没成功时，`Problem` 和 `ProblemText` 说明原因。
- 晚来的人会飞快地补上前面的部分，补完才进场。局越长，补得越久。
- 断线后会自动重连三十秒，`State` 这时是 `Returning`。游戏停在原地，按键不起作用，只有 `Extract` 和 `Render` 里的 System 还在运行，所以“正在重连”这样的文字要由 `Extract` 里的 System 显示。
- 十秒没有消息，在其他人那里就算离开了；回来时还是原来的号码，除非位子已经给了别人。
- `Leave` 离开房间，独自重新开始。

所有人要用同一个版本。版本不同时，中继会拒绝加入。桌面版和网页版从同样的源码和资源发布，就是同一个版本。

## 中继

玩家不直接相连，都连到一个中继。它只转发输入，不懂游戏，也不读写文件。

```bash
icicle relay                         # 只有这台电脑连得上：ws://127.0.0.1:7777
icicle relay --host 0.0.0.0          # 同一个网络里的人都连得上
```

在互联网上，中继要放在做加密的网页服务器后面。用 `https` 打开的网页也只能连 `wss://`。以 Caddy 为例，它自己申请证书，把 `/relay` 交给中继，其余的是网页版游戏：

```text
play.example.com {
	root /srv/lake-lights
	reverse_proxy /relay 127.0.0.1:7777
	file_server {
		precompressed
	}
}
```

游戏里的地址就是 `wss://play.example.com/relay`。

中继有这些上限，写死在程序里：一百个房间，每个房间八个人，一局一小时，人多而且动作一直在变时会短一些。发来读不懂的东西、或者发得比玩家多得多的连接会被断开。它没有账号，知道房间名字的人都能进，所以词要起得难猜一点。它也不管连接来自哪里，一个人就能占满所有房间：对所有人开放时，在前面的网页服务器里限制每个地址的连接数。

## 找出不同

发布的游戏每秒比较一次。一有不同，这一局就散了，每台机器接着独自玩：`Problem` 是 `WorldsDiffer`，`ProblemText` 写着哪两名玩家、在哪一拍。那时说不出是哪个字段，所以先在自己这里找。比较的是存进场景文件的那些内容：从场景实例里来的实体不在其中，要等它们碰到别的实体才看得出不同。

```bash
icicle run Lake --players 2 --script Lake/checks.run --script Lake/Checks/Blue.run
icicle run Lake --frames 600 --sync-test 8
```

第一条不开窗口，让两份[检查脚本](record-and-check.md#写一个检查)各玩一名玩家，每一拍都比较。没有脚本也能用，例如 `icicle run Lake --players 2 --frames 600`。第二条只要一名玩家：它在每一步之后倒退 8 步，用同样的输入再走一遍，结果不同就指出[漏在 World 外面的状态](record-and-check.md#找出留在-world-外面的状态)。

## 自己重新开始一局

不连网也可以让游戏从头再来，带上种子和最多 64 KB 自己的数据：

```csharp
static void StartAgain(IHost host, byte level) =>
    _ = host.StartAgainAsync(new StartData(seed: 7, data: new byte[] { level }));
```

新的一局从起始场景开始，在 World 里读 `StartData` 就能拿到这些数据；第一次打开时 `Data` 是空的。同样的 `StartData` 加同样的输入，每次结果都相同。没能启动时，桌面版会继续原来的那一局；网页和手机上只放得下一局，旧的先结束，新的才开始，没能启动就显示错误代码。发布的游戏里静态字段不会清空，而 `icicle desktop` 会重新载入代码，所以试的时候看不出来；要留到下一局的东西放进 `HostStorage`。

## 目前没有的

- 分屏、语音、聊天、找人配对、换主机。
- 分担计算：每台机器都要算得动整个 World，人多不会更轻松。
