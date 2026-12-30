# 录制、回放和自动检查

同一个构建、同样的输入，跑出来的结果逐位相同。所以一次试玩可以录下来重放，一个玩法可以写成检查。

## 录一次试玩

```bash
icicle desktop Trail --record attempt.run
icicle run Trail --script attempt.run
```

第一行在窗口里玩，退出时把输入、每一步的时长和 World Hash 存进 `attempt.run`。第二行不开窗口，重放同样的输入，并逐步核对 World Hash。不一致时，它会说明从哪一帧开始不同。

项目的起始存档和设置也影响结果，重放时用同一份。文本框里打的字不会录下来。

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

## 找出两次运行从哪里开始不同

```bash
icicle run Trail --script attempt.run --hash-every 10 --report before.json
icicle run Trail --script attempt.run --hash-every 10 --report after.json
icicle diff before.json after.json
```

适合在改完引擎或游戏之后，确认行为没有变。
