# 录制、回放和自动检查

同一个版本、同样的输入，跑出来的结果逐位相同，换一台电脑也一样。所以一次试玩可以录下来重放，一个玩法可以写成检查。

## 录一次试玩

```bash
icicle desktop Trail --record attempt.run
icicle run Trail --script attempt.run
```

第一行在窗口里玩，边玩边把输入、每一步的时长和 World Hash 存进 `attempt.run`，出错的那一步也在里面。第二行不开窗口，重放同样的输入，并逐步核对 World Hash。

录制记着自己是哪个版本录的，代码、引擎和资产都算在内：

- **版本没变**：每一步都必须和录制相同。第一处不同就以错误停下，并说明是哪一步。
- **版本变了**：照样用同样的输入跑到底。结果的 `notes` 写明录制来自别的版本、变的是代码还是资产，以及最晚从哪一步起和录制不同。这不算错误，退出码不因此改变。改动前后的两次运行用 [`icicle diff`](#找出两次运行从哪里开始不同) 比较。

项目的起始存档和设置也影响结果，重放时用同一份。录下来的是按了哪个键，不是打出了什么字；在文本框里按的键不会录。

## 玩家那里出错了

发布的桌面游戏会从启动开始记下玩家按了什么。正常退出时，这份录制会删掉。出错时它留在玩家的电脑上，出错窗口会写明位置。

```text
Linux    ~/.local/share/icicle/project-<存储 ID>/crash/3.run.gz
Windows  %APPDATA%\icicle\project-<存储 ID>\crash\3.run.gz
macOS    ~/Library/Application Support/icicle/project-<存储 ID>/crash/3.run.gz
```

最多留最新的三份。引擎不会把它发到任何地方，要玩家自己发给你。

拿到文件后，用**同一个版本**的游戏播放：

```bash
./Trail --replay 3.run.gz              # 在窗口里按原来的速度重演
./Trail --replay 3.run.gz --headless   # 不开窗口，尽快跑完
```

它会在同一步以同一种异常结束。如果中途走了样，它会说明最晚从哪一步开始不同。版本或补丁不一样时，它会拒绝播放，并列出两边的版本。所以每次发布的成品都要留一份。

想在项目里调试，用 `icicle run Trail --script 3.run.gz`。游戏自己的系统[只用 `SimMath`](several-players.md#让每台机器都一样) 时，项目和发布版的结果逐位相同；用了 `MathF.Sin` 或 `Vector3.Lerp` 就可能走样，这时看结果里的 `notes`。

- 录制里有：按键的位置、鼠标和手柄、每一步的时长、窗口大小、随机种子、系统、处理器和显卡型号、异常的类型和经过的方法名。
- 游戏用 `IHost.StartAgainAsync` 重新开始时，录制也从那里重新开始，并记下交给它的 `StartData`。
- 录制里没有：打出来的字、存档、日志、异常的文字说明、文件路径、用户名和电脑名。
- 游戏读过存档时，重演会说出是哪一个。存档不在录制里，结果可能因此不同。
- 游戏自己从按键事件里读文字（例如自制的输名字界面）时，对那些按键调用 `InputFrameStore.MarkTyped`，它们就不会进录制。

不想要这个功能，就在发布窗口里关掉**出错录制**，或者发布时加 `--no-crash-recordings`。网页版和手机版目前没有录制。

## 写一个检查

检查是同一种文件，只是用手写：在第几帧发什么输入，然后期望什么。

```toml
format = "icicle.run@1"

[[steps]]
frame = 2
call = "input.send"
[steps.params]
events = [{ kind = "key", code = "ArrowRight", phase = "down" }]

[[steps]]
frame = 34
call = "world.get_components"
[steps.params]
entity = "basket"
components = ["icicle.Transform"]
[steps.expect]
components."icicle.Transform" = { translation = [{ "$approx" = [4.8, 0.3] }, -4.0, 0.0] }
```

- `call` 是任意一个[协议方法](../reference/methods.md)，游戏自己登记的也可以。
- `expect` 只比较写出来的字段。数值可以写成 `{ "$approx" = [值, 误差] }`、`{ "$gte" = 值 }` 或 `{ "$lte" = 值 }`。
- 有一条不符，命令的退出码就不是 0，适合放进自动构建。

项目里的脚本通常叫 `checks.run`：

```bash
icicle run Trail --script Trail/checks.run
icicle run Trail --script Trail/checks.run --shot 34:walked --out Shots   # 第 34 帧截图
```

截图可以和存好的基准图比较，用 `--golden <目录>`。

## 找出留在 World 外面的状态

```bash
icicle run Trail --script Trail/checks.run --sync-test 8
```

它在每一步之后倒退 8 步，用同样的输入再走一遍。结果不同就停下，并说出是哪个 Entity 的哪个 Component、两次各是什么值。原因多半是一个值放在类的字段、静态变量或闭包里，把它移进 Component 或 Resource。

不是游戏自己做的事不会再来一遍：脚本从外面改的值和输入的控制台命令、界面用掉的按键、刚读完的资产。之后的比较从那里重新开始，结果里的 `restarts` 是这样的次数。

## 找出两次运行从哪里开始不同

```bash
icicle run Trail --script attempt.run --hash-every 10 --report before.json
icicle run Trail --script attempt.run --hash-every 10 --report after.json
icicle diff before.json after.json
```

第一行在改动之前跑，第二行在改完引擎或游戏之后跑，第三行确认行为没有变。录制、手写的检查和玩家发来的录制都可以这样比较。

- `ok` 是 `true`：两次运行走到同一帧，记下的 World Hash 都相同。
- 有一帧不同：`frame` 是这一帧，`differences` 是那时 World 里不同的值。
- 一次比另一次早结束，例如改完以后中途出错：也算不同，`note` 写明各走到哪一帧。

`differences` 来自把两次运行各重放一遍，用的是**现在**的代码。两次之间改过代码时，前一份代码已经不在，所以只有 `frame`，没有 `differences`。想看到具体的值，就把改动做成设置或换一份脚本，用同一份代码跑两次。
