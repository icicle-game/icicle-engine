# 示例

示例是做好的完整项目，每个有一个主题。复制一份就能改：

```bash
icicle new Trail --example lantern-trail
icicle desktop Trail                                # 在窗口里玩
icicle editor Trail                                 # 在编辑器里打开
icicle run Trail --script Trail/checks.run          # 跑它自带的检查，不开窗口
```

| 名字 | 主题 |
| --- | --- |
| `star-catch` | 接星星，2D。[入门教程](tutorial/star-catch.zh-CN.md)做的就是它 |
| `lantern-trail` | [灯塔小径](#灯塔小径)：菜单、改键、存档、切关、录制与回放 |
| `lake-lights` | [湖上灯火](#湖上灯火)：两个人联机，也可以一个人玩 |
| `cliff-gate` | [山门](#山门)：用笔刷画出来的山谷，和一扇由逻辑图控制的门 |
| `night-watch` | [守夜人](#守夜人)：由状态树控制的角色，加一段过场动画 |
| `dawn-cloister` | [晨雾回廊](#晨雾回廊)：雾、阴影、反射、贴花、分层材质 |
| `tidal-station` | [潮汐水电站](../IcicleEngine/Examples/TidalStation/README.md)：第一人称场景、游戏自己的着色模型、实时全局光照、水和雾、画面设置 |
| `feature-gallery` | 十一个展厅，每个讲一项功能：实时全局光照、虚拟几何、粒子、反射、卡通着色、动画、世界流送、世界里的界面、布娃娃、水、草地。草地里有小山、小路、树和风里的草，人走过时草会让开 |
| `benchmark` | 六种压力负载，各四档。`icicle bench --stress all` 运行的就是它 |
| `crowd`、`physics-pile`、`orrery`、`swarm` | 成千上万的动画角色、刚体、层级实体和精灵 |

模板不一样，它们是起点：只有一个简短的 `Src/Game.cs` 和必需的素材。用 `icicle new <目录> --template empty|3d|2d|first-person|third-person|platformer` 新建。

## 灯塔小径

[灯塔小径](../IcicleEngine/Examples/LanternTrail) 是一个独立的两关收集游戏。每关点亮三盏灯，再走到最右侧的灯塔。主菜单、暂停和改键属于示例。输入动作、游戏时钟、存档、切关和回放由引擎提供。触摸屏可以直接点按钮和相邻格。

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

`trail.status` 可读取模式、关卡、坐标和灯数。示例的 [checks.run](../IcicleEngine/Examples/LanternTrail/checks.run) 通过 `input.send` 发送真实格式的按键并检查九处状态。将新建项目中的第二关改成无法到达终点的布局，第一关仍能留在内存中。修复资源后可以重试。具体破坏与恢复步骤由 [示例测试](../IcicleEngine/Tests/Icicle.Cli.Tests/ExamplesAndTemplatesTests.cs) 在临时项目中执行。

在编辑器使用 Game 面板查看菜单与游玩画面。灯塔小径使用屏幕 UI，没有供独立三维视口显示的场景几何。Game 面板调整尺寸后，静态菜单在下一次绘制时也会按新尺寸重新布局。

## 湖上灯火

[湖上灯火](../IcicleEngine/Examples/LakeLights)里，两个人牵着一串灯在结冰的湖上滑行。灯碰到火花，树上就亮起一盏。碰到霜花，灯串会熄灭两秒半。六十盏都亮就赢了。

| 意图 | 键盘 | 手柄 |
| --- | --- | --- |
| 滑行 | WASD、方向键 | 左摇杆 |
| 收短灯串 | 空格 | A |
| 开始、再来一局 | Enter | Start |
| 离开 | Esc | Back |

两个人一起玩，先开一个中继，再各自打开游戏，输入同一个词。一个人按 Create it，另一个人按 Join it：

```bash
icicle new Lake --example lake-lights
icicle relay
icicle desktop Lake --adapter hardware       # 在两个终端里各运行一次
```

有人离开时，灯笼接过灯串的另一头，这一局继续。它的检查同时玩两边：`checks.run` 是红色的玩家，`Checks/Blue.run` 是蓝色的，最后蓝色离开。`Checks/Alone.run` 是一个人玩。

```bash
icicle run Lake --players 2 --script Lake/checks.run --script Lake/Checks/Blue.run
```

代码怎样写，见[几个人一起玩](guides/several-players.md)。

## 山门

```bash
icicle new Pass --example cliff-gate
icicle run Pass --script Pass/checks.run --adapter software --out Shots \
  --shot 3:Start --shot 11:Open --shot 15:Raised --shot 19:Undo --shot 23:Reload
icicle editor Pass
```

[山门](../IcicleEngine/Examples/CliffGate)使用两块踏板。按左键踩下左侧，再按两次右键，经中间空地踩下右侧。重复停在踏板上只计一次，离开后再次进入才加分。空格让左侧隆起一座小山，再按一次就没有了。按 `cliff.status` 返回的分数、门状态和小山在不在来检查行为。示例脚本包含七处断言。

在编辑器选择 `Assets/Door.logic` 可调整阈值、连接、预览和撤销。逻辑图是可选插件（`[plugins."icicle.logic"]`），游戏写入 `icicle.Logic.inside`。Update 按依赖顺序执行，随后从组件读取 `score` 和 `open`。规则只接受整数和布尔值，最多 256 个节点，拒绝循环和错误的输入类型。运算集合在 [LogicGraph.cs](../IcicleEngine/Src/Icicle.Core/Logic/LogicGraph.cs) 中定义。此版本没有循环、任意 C# 执行或通用脚本虚拟机。

山谷在 `Assets/Valley.scene` 里，是一个实体：`Assets/Ridge.terrain` 是地面的高度，`Assets/Pines.plants` 写着哪里长松树，松树是示例自己的模型 `Assets/Pine.glb`。在编辑器里选中它，用视口里的笔刷就能继续改。空格把高度换成 `Assets/Raised.terrain`，也就是同一块地、左边多一座山。写法见[地形和植物](guides/terrain-and-plants.md)。

门、踏板和走路的人由代码生成，带有 `SceneComponents.Generated`。保存 Scene 时会跳过带此标记的整棵子树，World Hash 仍覆盖运行时状态。游戏加载时应根据原始资产再创建这类实体。

## 守夜人

```bash
icicle new Watch --example night-watch
icicle run Watch --script Watch/checks.run --adapter software
icicle desktop Watch
```

[守夜人](../IcicleEngine/Examples/NightWatch)是一个潜行小游戏：用 WASD、方向键或左摇杆偷走宝物，带回绿色垫子。守卫的行为由 `Assets/Guard.statetree` 决定，写法见[用状态树控制角色](guides/state-trees.md)。第一次偷到宝物会播放 `Assets/Cutscenes/Alarm.cutscene`，按 `Esc` 或手柄 B 键跳过，写法见[过场动画](guides/cutscenes.md)。示例脚本让玩家走进守卫的视线，再触发警报：看完一次，跳过一次，检查二十二处状态。

## 晨雾回廊

```bash
icicle new Cloister --example dawn-cloister
icicle run Cloister --script Cloister/checks.run --adapter software
icicle desktop Cloister --adapter hardware
```

[晨雾回廊](../IcicleEngine/Examples/DawnCloister)用一座晨雾里的回廊展示画面效果。左右键或 `1` 到 `6` 换视点，空格关掉全部效果做对比。效果都写在 `Assets/Scenes/Cloister.scene` 里，在编辑器里选中对应的 Entity 就能改。代码只负责换视点、转动星盘和登记命令行的名字。

| 视点 | 效果 | 在哪里设置 |
| --- | --- | --- |
| 1 拱廊 | 体积雾、页式太阳阴影、环境光遮蔽与间接光 | `environment` 的 `volumetricFog`、`fogScattering`、`aoEnabled`、`ssilEnabled`，`sun` 的 `virtualShadows` |
| 2 湿地面 | 屏幕空间反射、贴花 | `environment` 的 `ssrEnabled`，`mosaic` 与 `puddle_1` 到 `puddle_6` 的 `icicle.Decal` |
| 3 琥珀玻璃 | 折射、吸收、景深 | `AmberGlass.material` 的 `transmissionFactor`、`thicknessFactor`、`attenuationColor`，视点的 `focus` 与 `blur` |
| 4 漆、青铜、天鹅绒 | 清漆层、各向异性、绒毛 | `Lacquer`、`BrushedBronze`、`Velvet` 三个 `.material` |
| 5 星盘 | 运动模糊、圆形光源的软阴影 | `environment` 的 `motionBlurEnabled`，`heart` 的 `sourceRadius` |
| 6 花园 | 草坪、高度雾、雾体积、远处清晰的阴影、水池 | `lawn` 的 `icicle.Plants`，`breeze` 的 `icicle.Wind`，`environment` 的 `fogHeightFalloff`，`mist` 的 `icicle.FogVolume`，`sun` 的 `shadowDistance`，`water` 的 `icicle.Water` |

空格的做法可以照搬：`plain` 是一个罩住全场、优先级更高的 `icicle.Volume`，带一份没有效果的 `icicle.PostProcess`，把它的 `weight` 从 0 改成 1 就盖住场景的设置。灯放在发光的网格里面时，网格用 `alphaMode = "blend"` 的材质，它不投影，光才照得出来。

全部效果同时打开，适合独立显卡。软件渲染只用来跑检查。

