# 可玩模板与发布验证

以下命令从仓库根目录运行。需要 .NET 11 SDK 和 [README](../README.md) 中的原生库。示例使用 Bash，`icicle` 指向本次 Release 构建的命令行程序。

```bash
dotnet build IcicleEngine/IcicleEngine.slnx -c Release
icicle=IcicleEngine/Src/Icicle.Cli/bin/Release/net11.0/icicle
"$icicle" new Trail --template lantern-trail
"$icicle" run Trail --script Trail/checks.run --adapter software
"$icicle" desktop Trail --adapter software --record attempt.run
"$icicle" run Trail --script attempt.run --executor single
"$icicle" run Trail --script attempt.run --executor parallel --threads 2
```

## 灯塔小径

[LanternTrail](../IcicleEngine/Templates/LanternTrail) 是一个独立的两关收集游戏。每关点亮三盏灯，再走到最右侧的灯塔。主菜单、暂停和改键属于模板。输入动作、游戏时钟、存档、切关和回放由引擎提供。触摸屏可以直接点按钮和相邻格。

| 意图 | 键盘 | 手柄 |
| --- | --- | --- |
| 移动 | 方向键、WASD 或改键后的 IJKL | 十字键 |
| 继续、确认、通关后回菜单 | Enter | A |
| 新游戏 | N | X |
| 暂停、返回、恢复 | Esc | Start 或 B |
| 打开设置 | O | Back |
| 设置中切换方向键以外的移动键 | Enter | A |
| 设置中切换英语与简体中文 | T | 右肩键 |
| 重试 | R | Y |
| 暂停或加载失败后回主菜单 | M | 左肩键 |

`trail.status` 可读取模式、关卡、坐标和灯数。模板的 [checks.run](../IcicleEngine/Templates/LanternTrail/checks.run) 通过 `input.send` 发送真实格式的按键并检查九处状态。将新建项目中的第二关改成无法到达终点的布局，第一关仍能留在内存中。修复资源后可以重试。具体破坏与恢复步骤由 [模板测试](../IcicleEngine/Tests/Icicle.Cli.Tests/ExamplesAndTemplatesTests.cs) 在临时项目中执行。

在编辑器使用 Game 面板查看菜单与游玩画面。灯塔小径使用屏幕 UI，没有供独立三维视口显示的场景几何。Game 面板调整尺寸后，静态菜单在下一次绘制时也会按新尺寸重新布局。

## 山门

```bash
"$icicle" new Pass --template cliff-gate
"$icicle" run Pass --script Pass/checks.run --adapter software --out Shots \
  --shot 3:Start --shot 11:Open --shot 15:Raised --shot 19:Undo --shot 23:Reload
"$icicle" editor Pass
```

[CliffGate](../IcicleEngine/Templates/CliffGate) 使用两块踏板。按左键踩下左侧，再按两次右键，经中间空地踩下右侧。重复停在踏板上只计一次，离开后再次进入才加分。空格切换左侧山坡的笔刷效果。按 `cliff.status` 返回的分数、门状态和重建块数检查行为。示例脚本包含七处断言。相同软件 GPU 和构建下，撤销后的画面应与抬升前一致，重载后应回到初始状态。

在编辑器选择 `Assets/Door.logic` 可调整阈值、连接、预览和撤销。游戏启用 `LogicPlugin.Instance` 并写入 `icicle.Logic.inside`。Update 按依赖顺序执行，随后从组件读取 `score` 和 `open`。规则只接受整数和布尔值，最多 256 个节点，拒绝循环和错误的输入类型。运算集合在 [LogicGraph.cs](../IcicleEngine/Src/Icicle.Core/LogicGraph.cs) 中定义。此版本没有循环、任意 C# 执行或通用脚本虚拟机。

`Assets/Ridge.terrain` 保存世界坐标的离散高度和植被种子。示例在文件基础上叠加几座程序化山丘。`TerrainStream` 在每次同步时更新观察点附近的 49 个块。细、粗网格共享边缘采样，法线使用块外一圈高度。对相邻版本或撤销，未触及这圈范围的块可以跳过逐点比对。跨多个版本会比较实际样本。同步成功前保留旧资源，瞬时持有量最多为常驻上限的两倍。调用者在 World 线程、查询遍历之外同步与释放，物理端按需要选择 `TerrainColliders`，只为近处细网格生成静态碰撞体。示例本身展示渲染和规则，碰撞验证由独立的 Jolt 测试执行。

程序生成的地形、植被、瓦片和山门示例实体带有 `SceneComponents.Generated`。保存 Scene 时会跳过带此标记的整棵子树，World Hash 仍覆盖运行时状态。游戏加载时应根据原始资产再创建这类实体。

## 守夜人与状态树

```bash
"$icicle" new Watch --template night-watch
"$icicle" run Watch --script Watch/checks.run --adapter software
"$icicle" desktop Watch
```

[NightWatch](../IcicleEngine/Templates/NightWatch) 是一个潜行小游戏：用 WASD、方向键或左摇杆偷走宝物，带回绿色垫子。守卫的行为由 `Assets/Guard.statetree` 决定。示例脚本让玩家走进守卫的视线，再触发警报，检查十处状态。

状态树决定 Entity 现在有哪些 Component，System 负责做事。游戏的 `requires` 加上 `StateTreePlugin.Instance`，Entity 加上 `icicle.StateTree`，指向一个 `.statetree`。下面是节选：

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

```csharp
// paramsMap: ["events"] = SystemParam.WriteMessages(StateTreePlugin.Event)
ctx.MessagesWriter("events").Write(new Dictionary<string, object?> { ["entity"] = guard, ["name"] = "alarm" });
```

身体由动画状态机负责，两边只隔着几个参数。`watch.animate` 把这一步实际走了多快写进 `speed`，站、走、跑按它混合，所以状态树给什么速度都合适。守卫带着 `watch.Turn`（“休息”和“张望”两个状态给的）时，`looking` 为真，`Guard.animgraph` 转到张望。举灯笼和扛宝物各是一个只管手臂的叠加层：

```csharp
var speed = Vector3.Distance(at, stride.Last) / dt;
row.Set(AnimationComponents.AnimationController, graph.WithParam(0, speed).WithParam(1, looking ? 1f : 0f)); // 序号是参数在图里的次序
```

在编辑器选中 `.statetree` 可以编辑，资产面板的“新建”里有“新建状态树”。播放时选中带状态树的 Entity，检查器显示激活的状态、待了多久，以及最近几次转移的原因。agent 和脚本用协议方法 `ai.state_tree` 读到同样的内容，用 `ai.send_event` 发事件。

## 运行约定

- **输入。** 逐帧读取 `ActionTransitions`，固定更新消费跨帧保留的变化序列。同一步内各系统观察到相同序列。短按、双击和多个绑定合并后仍按发生顺序报告。UI 消费、失焦和暂停会影响交给游戏的输入。`ActionMapConfig` 可通过 `ToJson` 和 `Parse` 持久化。
- **时间。** `App.Clock.Paused` 和 `Scale` 在下一次 Play Step 入口生效。暂停期间仍会运行 First、资源提交、允许 Edit 的派生系统和绘制。菜单按未缩放时钟刷新。恢复保留原有固定步余量，后台时间不会积累成补算。Driver 级暂停和 Redraw 维持各自的调试语义。
- **切关。** 持有一个 `SceneTransition`，请求后在资源提交之后调用 `Update`，用无副作用的校验函数验收候选实体。加载进度为已发现的依赖数。`Cancel`、加载失败或校验失败继续保留原关卡。激活新关时释放原关卡实体和无其他引用的依赖。各关使用局部编号，原本的根实体仍是根，场景自带的父子关系照常生效。常驻相机、音频、设置和会话资源由游戏拥有。运行时新生的独立根实体需要由游戏负责清理。
- **数据。** 每个 Project 的 `project.icicle` 必须有 `settings.storageId`，新项目由 `icicle new` 写入，缺少时用 `icicle ids --fix` 补写。各平台的存档只按此值定位，与窗口标题和发布名无关。发布更新时保留此值，独立游戏分配不同值。`PlayerStorage` 按档案划分进度与设置。`SaveStore<T>` 会阻止高版本降级覆盖、损坏覆盖和过期的并发替换。显式 `RestorePreviousAsync`、`ResetAsync` 和 `RemoveAsync` 各有不同效果。旧槽位迁移须指定来源，`ImportAsync` 仅导入空目标，保留原数据。多写入者保证见 [Save Slot](../GLOSSARY.md)。
- **回放。** 对同一构建、项目内容、起始状态和宿主，按 Step 保存 dt、输入、种子和资源提交顺序，用 World Hash 定位第一次差异。外部服务、未记录的文件变化和图像像素不在确定性保证内。录制过滤界面消费的键与文本输入。分享之前检查项目路径、输入和游戏状态。模板的起始存档和设置会影响回放，复测时使用同一初始档案。
- **类库。** Project 的 `.csproj` 可以用 `<ProjectReference>` 引用自己的类库。`run`、`desktop`、`editor`、`bake` 和 `publish` 都把类库目录下的 `.cs` 文件与游戏一起编译，编辑类库也会触发代码重建。类库不能带 NuGet 包、`<Compile>`、`<Using>` 或自定义编译常量，遇到时报错并指明是哪个类库的哪一项。
- **故障。** 切关错误可由游戏菜单重试。不可恢复的启动及帧错误显示短诊断码，宿主提供重启或退出路径，避免自动重试。调试时另查本机日志。桌面图形提示已在 Linux X11 流程验证，其他平台需独立核验。

## 可选玩法模块

| 入口 | 行为与范围 |
| --- | --- |
| `TileSet`、`TileMap`、`TileSprites`、`TileColliders` | 正交网格按 16×16 分块。零为空格，缺失编号显示品红并跳过碰撞。检查器提供画笔、擦除、连通填充和撤销重做。渲染和物理可以分别设置活动区域。 |
| `SpriteFrames.Clip` | 把图集编号、帧时长、事件转为普通的阶梯动画通道。矩形整帧切换，多个播放槽取最大权重，叠加层只在覆盖权重达到一半时替换。图集布局变化时用新 Tile Set 重建 Clip。 |
| `FollowCamera` | 每个视图各持有一个实例并注册其 System。对根相机调用 `Follow`，设置目标、轨道、碰撞半径和半衰期。传送后调用 `Teleport`，失去目标时保留上次姿态。 |
| `GameCatalog`、`GameLocale` | `.locale` 支持词条回退、变量检查、字体选择、`one-other` 或 `other` 复数策略和 `en-XA` 伪语言。Changed 通知 UI 失效。项目自行决定需要随包携带的字形。 |
| `InputWindow`、`RollbackSession` | 游戏提供无托管引用的状态、输入和结果以及纯单步函数。随机数状态也放入快照。预测和权威结果分开，`TryTakeConfirmed` 顺序交付一次确认事件。网络传输、重连、物理世界快照和跨宿主同步由项目另行设计。 |

## 晨雾回廊与画面效果

```bash
"$icicle" new Cloister --template dawn-cloister
"$icicle" run Cloister --script Cloister/checks.run --adapter software
"$icicle" desktop Cloister --adapter hardware
```

[DawnCloister](../IcicleEngine/Templates/DawnCloister) 用一座晨雾里的回廊展示画面效果。左右键或 `1` 到 `6` 换视点，空格关掉全部效果做对比。效果都写在 `Assets/Scenes/Cloister.scene` 里，在编辑器里选中对应的 Entity 就能改。代码只负责换视点、转动星盘和登记命令行的名字。

| 视点 | 效果 | 在哪里设置 |
| --- | --- | --- |
| 1 拱廊 | 体积雾、页式太阳阴影、环境光遮蔽与间接光 | `environment` 的 `volumetricFog`、`fogScattering`、`aoEnabled`、`ssilEnabled`，`sun` 的 `virtualShadows` |
| 2 湿地面 | 屏幕空间反射、贴花 | `environment` 的 `ssrEnabled`，`mosaic` 与 `puddle_1` 到 `puddle_6` 的 `icicle.Decal` |
| 3 琥珀玻璃 | 折射、吸收、景深 | `AmberGlass.material` 的 `transmissionFactor`、`thicknessFactor`、`attenuationColor`，视点的 `focus` 与 `blur` |
| 4 漆、青铜、天鹅绒 | 清漆层、各向异性、绒毛 | `Lacquer`、`BrushedBronze`、`Velvet` 三个 `.material` |
| 5 星盘 | 运动模糊、圆形光源的软阴影 | `environment` 的 `motionBlurEnabled`，`heart` 的 `sourceRadius` |
| 6 花园 | 高度雾、雾体积、远处清晰的阴影 | `environment` 的 `fogHeightFalloff`，`mist` 的 `icicle.FogVolume`，`sun` 的 `shadowDistance` |

空格的做法可以照搬：`plain` 是一个罩住全场、优先级更高的 `icicle.Volume`，带一份没有效果的 `icicle.PostProcess`，把它的 `weight` 从 0 改成 1 就盖住场景的设置。灯放在发光的网格里面时，网格用 `alphaMode = "blend"` 的材质，它不投影，光才照得出来。

全部效果同时打开，适合独立显卡。软件渲染只用来跑检查。

## 命令行（Dev Console）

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

```csharp
static readonly ConsoleVariable EnemySpeed = new("mygame.enemySpeed", FieldSchema.F32.Default(4f).Bounds(0, 20), "敌人每秒走多远。");

static readonly ConsoleCommand Spawn = new("mygame.spawn", "生成敌人。",
    call => call.Print($"生成了 {call.Arguments[0]} 个"), ("count", FieldSchema.U32.Bounds(1, 50)));

// Plugin 的 register 加上 EnemySpeed 和 Spawn，System 的 paramsMap 加上：
//   ["console"] = SystemParam.Res(ConsoleValues.Resource)
var speed = ctx.Resource<ConsoleValues>("console").Get<float>(EnemySpeed);
```

agent 和脚本用协议方法 `console.run` 执行同样的命令。

## 发布与真窗口检查

```bash
"$icicle" publish Trail --target desktop --profile aot --out ReleaseAot
"$icicle" publish Trail --target desktop --profile split --out ReleaseSplit
"$icicle" publish Trail --target web --out ReleaseWeb
"$icicle" publish Trail --target web --wasm-threads --out ReleaseWorker
"$icicle" preview ReleaseWorker/Trail-web --host 127.0.0.1 --port 8080
```

桌面发布按目标 RID 解析原生库，先检查文件格式与架构，再替换发布目录。跨操作系统 NativeAOT 构建会提前报错。分包需要目标平台完整的原生依赖。开发期只运行引擎组件生成器及从目标框架解析的 System.Text.Json 生成器，发布游戏不需要 Roslyn。

在独立的 960×540 X11 测试显示器，按生成结果的 `entry` 启动 Linux 程序，带上 `--software --width 960 --height 540 --title TestTrail`。另一终端执行下列对应检查。桌面脚本需要 Pillow、xwd 和 xdotool，浏览器脚本需要 Playwright 及 Chromium，浏览器检查按画面、Web Audio 状态、存储和 HTTP 206 确认。脚本把截图留在输出目录。

```bash
python3 IcicleEngine/Scripts/SmokeLanternDesktop.py --out DesktopShots
ICICLE_HEADED=1 ICICLE_RESIZE_CYCLES=16 node IcicleEngine/Scripts/SmokeLanternTrail.cjs http://127.0.0.1:8080 WebShots
```

### 发布版的 ECS 工作线程

用 v1.11.0 或更新版本重新发布一次游戏，即可在桌面 AOT、split 和 Android 上调整 ECS 线程。默认 `auto` 在宿主支持并行时使用 `max(1, 可用逻辑处理器数 - 2)` 个工作线程。线程数只控制 ECS 工作线程，系统之间的数据依赖仍决定哪些任务可以并行。

每次启动从上到下选用第一个可用来源，整组选项一起生效，来源之间不合并。

1. 桌面游戏的启动参数。运行 `./Trail --executor parallel --threads 4` 使用四个工作线程，`./Trail --executor single` 使用单线程。单次覆盖不会修改存档。`--threads` 取 1 到 256 的整数。桌面游戏与 `icicle desktop` 共用启动参数，`./Trail --help` 会列出全部参数。遇到未知参数、非法取值或 `--executor single` 加 `--threads` 时，游戏不会启动，而是在 stderr 输出原因和帮助，退出码为 2。
2. `runtime.toml`。桌面放在游戏可执行文件旁，Android 放在应用的外部文件目录（通常为 `Android/data/<包名>/files/`）。删除文件即可恢复玩家设置。
3. 游戏保存的玩家偏好。水电站的画面设置里可点击「ECS 线程」切换自动、单线程或 2、4、6、8 个工作线程。保存后完全退出游戏并重新启动。

以下配置指定四个工作线程。可将 `executor` 改为 `"auto"`、`"single"` 或 `"parallel"`。`workers` 可省略或填 0 以使用默认数量。单线程模式请省略它或填 0。错误的配置会阻止启动，可修改或移除文件后重试。

```toml
[ecs]
executor = "parallel"
workers = 4
```

其他游戏也可从设置菜单直接保存偏好。把 `new EcsSettings(ExecutorMode.Parallel, 4)` 换成 `new EcsSettings()` 可清除偏好。浏览器和 iOS 上的发布版不读取这个偏好。游戏可读取每个 App 都有的 `LaunchPolicy` 资源：`EcsPreference` 表示这次启动是否采用偏好，只有桌面和 Android 上的发布版为 true，浏览器和 iOS 上的发布版以及 `icicle run`、`icicle desktop`、编辑器里的启动都为 false；`Executor`（`Single` 或 `Parallel`）和 `Workers` 是这个 App 实际使用的 Executor 与工作线程数。

```csharp
var storage = world.GetObjectResource<IHostStorage>(CoreResources.Storage)!;
if (world.GetObjectResource<LaunchPolicy>(LaunchPolicy.Resource)?.EcsPreference == true)
    await new EcsSettings(ExecutorMode.Parallel, 4).SaveAsync(storage);
```

## 原生移动工程

从源码检出目录执行。导出会复制游戏代码、清单和内容包，并引用本地引擎项目与原生库。移动端不支持桌面分包、跳过烘焙或 Web 的线程开关。更新应用时保持原有项目标识、应用 ID 和签名。构建产物放在独立目录，避免移动端的 Roslyn 排除设置污染开发用的 obj 目录。

```bash
"$icicle" publish Trail --target android --out Mobile
./IcicleEngine/Scripts/BuildMobileNative.sh android-arm64
dotnet publish Mobile/Trail-android/Trail.csproj -c Release -r android-arm64 \
  -p:IcicleExcludeRoslyn=true --artifacts-path "$PWD/Build/AndroidArm64" -o "$PWD/Packages/AndroidArm64"

"$icicle" publish Trail --target ios --out Mobile
./IcicleEngine/Scripts/BuildMobileNative.sh iossimulator-arm64
dotnet build Mobile/Trail-ios/Trail.csproj -c Release -r iossimulator-arm64 \
  -p:IcicleExcludeRoslyn=true --artifacts-path "$PWD/Build/IosSimulator"
```

Android 验证环境使用 .NET 11 Android 工作负载、JDK 21、Android SDK、NDK r27、Rust 工具链与 `ANDROID_NDK_ROOT`。模拟器把上方的 `android-arm64` 改为 `android-x64`，使用独立输出目录。安装前核对所选 APK 的签名。示例冒烟脚本针对 API 35、1080×2280、440 dpi 竖屏的独立模拟器，会实际触发 Home、低内存与强制停止。应用 ID 取自导出的 csproj。

```bash
python3 IcicleEngine/Scripts/SmokeLanternAndroid.py --serial emulator-5592 --package "$APPLICATION_ID" --out AndroidShots
```

Android 使用 SurfaceView、Vulkan 和应用专属存储。缓存由导出时的清单及资源包摘要共同标识。校验通过可复用，损坏则重新安装并检查 CRC。iOS 工程使用 UIKit 和 Metal，模拟器原生库需在 macOS 和 Xcode 环境构建。真机的 `ios-arm64` 还需要部署签名。本仓库的 Linux 验证涵盖 Android 模拟器和 iOS 引用程序集编译，iOS 原生链接、设备输入法、音频打断和真机性能仍需目标平台实测。
