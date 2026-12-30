# 根运动：让动画带着角色走

有些动画自己会往前走：走路、冲刺、转身。根运动把这段路程从姿态里取出来，交给角色去走，脚就不会在地上打滑。

**1. 在模型的 `.import` 文件里写明路程取自哪个节点。** 一般是胯部：

```toml
[rootMotion]
node = "Armature/Hips"
clips = ["Walk", "Lunge"]   # 只写真正会移动的动画；省略则处理每一个动了这个节点的动画
turn = true                 # 转身也算路程，默认 true
height = false              # 上下也算路程（翻越、攀爬），默认 false
```

导入之后，动画本身变成原地动作，路程另外存放。手写的 `.anim` 用 `[root]` 表直接给出 `times`、`move`（每个关键帧三个数，单位米）和 `turn`（弧度，向左为正）。

**2. 给播放动画的 Entity 加上 `icicle.RootMotion`：**

```toml
[entities.components."icicle.RootMotion"]
drive = "character"
```

- `transform`（默认）：直接移动这个 Entity，会穿墙。适合过场和背景人物。
- `character`：移动它自己或上方最近的 `CharacterController`，会被墙和陡坡挡住。需要物理。

游戏代码不用改。`CharacterMove.Velocity` 仍然是玩家想要的速度：播放带路程的动画时由动画决定速度，播放原地动画时由它决定，过渡期间按权重混合。跳跃和重力照常；只有 `height = true` 的动画在移动时才接管高度。

要点：

- 不加 `icicle.RootMotion`，这些动画就在原地播放。
- 待机动画的胯部常有轻微晃动，不要写进 `clips`，否则待机时玩家推不动角色。
- 用 `character` 时动画按物理步推进。动画参数最好在 `FixedUpdate` 里设置；在 `Update` 里设置的，下一个物理步才生效。
- 覆盖层只有在遮罩包含这个节点时才影响路程，叠加层从不影响。
- 想知道这一步走了多少，读 `icicle.RootMotionStep`；它由引擎写入，不要改。
- 一个角色只能由一个人物带动；上方没有 `CharacterController` 时会报错。

例子：`Examples/FeatureGallery` 的动画展厅里，绕圈走的那个人物没有一行代码。
