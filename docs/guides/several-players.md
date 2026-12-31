# 几个人一起玩

最多八个人玩同一局游戏。每台机器上都跑着完整的 World，网络上只传每名玩家按了什么：同样的输入走出同样的结果，所以大家看到的是同一局。桌面版和网页版可以在同一个房间里。

[湖上灯火](../../IcicleEngine/Examples/LakeLights)是用它做的双人游戏，下面的代码都来自那里：

```bash
icicle new Lake --example lake-lights
icicle editor Lake
```

## 在编辑器里试两名玩家

1. 选**文件 ▸ 项目设置…**，在**插件**页启用**多人游戏**（示例已经启用）。也可以在 `project.icicle` 里写一行 `[plugins."icicle.net"]`。运行按钮旁边会出现玩家人数。
2. 选 2，再按运行。游戏视图分成两块，每名玩家一块，各有自己的 World 和画面。
3. 点哪一块，键盘和鼠标就给哪名玩家，下面的名字会变色。`Shift+F1` 收回。

项目设置的**多人游戏**一页可以给两人之间加上不好的网络：延迟、抖动和丢包。玩家自己的操作也会来得更晚，因为它要等到人人都收到才生效。这几项只在编辑器里有用。

![编辑器里的两名玩家，各有自己的画面](../images/several-players.webp)

编辑器每一拍都比较两个 World。一有不同就停下，并说出是哪个 Entity、哪个 Component 的哪个字段、两边各是什么值、最后是谁写的：

```text
After tick 541 icicle.Transform.translation[0] of "spark_17" is 5.6810303 for player 1 and 5.681015 for player 2.
The System "lake.sparks" wrote it last.
```

检查器和其他工具看的是玩家 1。运行时用手改一个值，只会改到玩家 1 的 World，游戏也会这样停下。

## 每名玩家做什么

**先说清一名玩家在一拍里能做什么。**一拍是六十分之一秒。这个结构就是网络上传的全部：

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

只给这台机器看的东西，例如“你是红色”，从 `LocalPlayer` 得知自己是几号。

## 进同一个房间

房间的名字是玩家互相说好的一个词，不分大小写，最多十个汉字或三十二个字母。一个人创建，其他人加入：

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
- 断线后会自动重连三十秒，`State` 这时是 `Returning`。游戏停在原地，按键不起作用，只有 `Extract` 和 `Render` 里的 System 还在运行，所以“正在重连”这样的文字要放在 `Extract` 里显示。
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

## 让每台机器都一样

三条规矩：

**一、写进 World 的计算用 `SimMath`。**`MathF.Sin`、`MathF.Pow`、`Vector3.Lerp`、`Quaternion.Slerp` 这类函数在不同机器上末位可能不同，启用多人游戏后编译器会给出警告 `ICICLE010`，并写明换成什么。`string.GetHashCode()` 和 `HashCode` 每次运行都给出不同的数，也会得到这个警告。加减乘除、`MathF.Sqrt`、取整、点积、叉积、归一化和四元数乘法到处都一样，照常使用。

**二、状态放进 World。**放在 Component 或 Resource 里，不放在类的字段、静态变量或闭包里。随机数用 `Rng`。

**三、只有这台机器知道的事，不写进 World。**按键、窗口大小、存档、时钟都是。要影响游戏，就经过输入。一个 System 既读这些又写 World，游戏不会启动，并说明是哪一个：

```text
The System "lake.aim" takes icicle.InputState, which is another on the machine of each player, and writes
lake.Skater: the Worlds of the players would come apart.
```

引擎看不出来的有：静态字段、`DateTime.Now`、`Task`，以及直接要整个 `World` 的 System。

`GameClock` 不能只在一台机器上停下。要暂停，把它写进输入，让一个 System 使大家一起停。

## 找出不同

发布之后，每秒也会比较一次。一有不同，这一局就散了，每台机器接着独自玩：`Problem` 是 `WorldsDiffer`，`ProblemText` 写着哪两名玩家、在哪一拍。那时说不出是哪个字段，所以先在自己这里找：

```bash
icicle run Lake --players 2 --script Lake/checks.run --script Lake/Checks/Blue.run
icicle run Lake --frames 600 --sync-test 8
```

第一条不开窗口，让两份[检查脚本](record-and-check.md#写一个检查)各玩一名玩家，每一拍都比较。没有脚本也能用，例如 `icicle run Lake --players 3 --frames 600`。第二条只要一名玩家：它在每一步之后倒退 8 步，用同样的输入再走一遍，结果不同就指出漏在 World 外面的状态。带物理的游戏目前会报不同，因为物理还不能倒退。

## 自己重新开始一局

不连网也可以让游戏从头再来，带上种子和最多 64 KB 自己的数据：

```csharp
static void StartAgain(IHost host, byte level) =>
    _ = host.StartAgainAsync(new StartData(seed: 7, data: new byte[] { level }));
```

新的一局从起始场景开始，在 World 里读 `StartData` 就能拿到这些数据；第一次打开时 `Data` 是空的。同样的 `StartData` 加同样的输入，每次结果都相同。没能启动时，桌面版会继续原来的那一局。发布的游戏里静态字段不会清空，而 `icicle desktop` 会重新载入代码，所以试的时候看不出来；要留到下一局的东西放进 `HostStorage`。手机上暂时不支持。

## 目前没有的

- 手感：玩家自己的操作也要等大约五十毫秒以上才生效。适合合作、策略和节奏不极端的动作游戏。
- 分屏、语音、聊天、找人配对、换主机。
- 分担计算：每台机器都要算得动整个 World，人多不会更轻松。
