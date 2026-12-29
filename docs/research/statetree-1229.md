# State Tree 调研（角色 AI）
日期 2026-12-29。只查文档与论坛，没有运行或构建任何东西。

标记：
- 无标记：打开过该页面并读到。页面由抓取工具转述，枚举值与引号内文字可信，长句是意译。
- 〔摘要〕：只看到搜索结果摘要，页面正文没能读到。
- 〔论坛〕：用户或个人发言，不是官方文档。
- 〔推断〕：由几条来源推出，来源没有直接这样写。
- ⚠：没能核实。

虚幻引擎源码需要登录，没有查；凡需源码才能确定的都标了 ⚠。

## 1. 模型
### 状态里有什么
- 官方定义：层级状态机，把行为树的选择器与状态机的状态、转移合在一起。〔摘要〕[概览][ov]
- 概览图列出五个元素：根、选择器状态、进入条件、任务、转移。[概览][ov]
- 状态类型五种：State（任务 + 子状态）、Group（只有子状态）、Linked（跳到本树另一状态）、LinkedAsset（跳到另一资产的根）、Subtree（可被链接的子树）。[状态类型](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/EStateTreeStateType)
### 怎样选中一个状态
- 从根开始往下走，逐个检查进入条件；条件通过且有子状态，就继续到子状态。[概览][ov]
- 有子状态但一个都选不中时，父状态也不算选中，即使它自己的条件通过。[概览][ov]
- 选择只在启动和转移时发生，不像行为树那样持续重选。[概览][ov]
- 选择方式（[枚举](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/EStateTreeStateSelectionBehavior)，[选择器页](https://dev.epicgames.com/documentation/unreal-engine/statetree-selectors-overview?lang=en-US)）：

| 方式 | 含义 |
|---|---|
| None | 不能被直接选中 |
| Try Enter | 有子状态也停在这里 |
| Try Select Children In Order | 按列表顺序试；没有子状态时等同 Try Enter |
| At Random | 打乱顺序后依次试 |
| Highest Utility | 条件通过者中分数最高；同分取列表靠前的 |
| Random Weighted By Utility | 按归一化分数抽取 |
| Try Follow Transitions | 不进入，改为尝试触发它的转移 |

- 效用分：每个 Consideration 输出 0–1，AND 取小、OR 取大，再乘状态的 Weight（默认 1）。内置三种：浮点 + 响应曲线、枚举查表、常数。[选择器页](https://dev.epicgames.com/documentation/unreal-engine/statetree-selectors-overview?lang=en-US)
- Consideration 基类在 API 页仍标为实验性。[模块][mod]
### 同时激活什么、何时 tick
- 选中叶子会激活从根到叶子的整条路径。[概览][ov]
- 一个状态的所有任务并行运行，直到状态退出。[概览][ov]
- 一次 tick 做两件事：更新任务、触发转移；也提供只做其中一半的函数。[执行上下文](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/FStateTreeExecutionContext)
- 任务有开关：`bShouldCallTick`、`bShouldCallTickOnlyOnEvents`、`bConsideredForScheduling`。[任务基类][task]
- 5.6 起任务可以设定 tick 间隔或完全关闭 tick。〔摘要〕[5.6 教程](https://dev.epicgames.com/community/learning/tutorials/9m3Yy/unreal-engine-5-6-da-state-tree)
### 何时算完成
- 传统规则：激活状态中第一个任务结束，状态就完成。[概览][ov]
- 现在可选 Any（任一任务完成）或 All（全部完成）。[完成类型](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/EStateTreeTaskCompletionType)
- 单个任务可以不参与完成判定（`bConsideredForCompletion`）。[任务基类][task]
- `StateCompleted` 在完成后、选新状态前调用，顺序是反向（后面的任务先收到）；由条件转移换状态时不调用。[StateCompleted](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/FStateTreeTaskBase/StateCompleted)
### 转移
- 触发：OnStateCompleted / Succeeded / Failed、OnTick、OnEvent、OnDelegate。[触发枚举](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/EStateTreeTransitionTrigger)
- 目标：指定状态、Parent、NextState、NextSelectableState、NextParent、NextSelectableParent、整树 Succeeded / Failed。[目标枚举](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/EStateTreeTransitionType)
- 检查顺序：从激活的叶子往根；第一个成立**且能选出状态**的转移生效。[概览][ov]
- 优先级 Low / Normal / Medium / High / Critical：同时触发时取最高优先级中的第一个。[优先级](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/EStateTreeTransitionPriority) 合起来是「先比优先级，再按叶到根」。〔推断〕
- 其他字段：条件列表（全部通过）、延迟秒数与随机偏差、所需事件、是否重新激活目标、带给目标任务的 Payload。[转移结构](https://dev.epicgames.com/documentation/en-us/unreal-engine/API/Plugins/StateTreeEditorModule/FStateTreeTransition)
- 选择失败的回退只有两种：无、下一个可选兄弟。[回退枚举](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/EStateTreeSelectionFallback)
- 每帧转移次数有上限（用户在 5.6 代码里看到 5 次），用来防止无限循环。〔论坛〕[事件消费](https://forums.unrealengine.com/t/state-tree-event-consumption/2686706)
- 5.9 起运行时报告每个状态和任务的完成状态；强制转移会跳过进入条件。[5.9 说明](https://dev.epicgames.com/documentation/unreal-engine/unreal-engine-5-9-release-notes?lang=en-US)
### 共享父状态会怎样
- 退出从旧叶子到公共祖先，再从公共祖先进入到新叶子。例：`Root.Colors.Green → Red` 只退 Green、进 Red。〔论坛〕[60 分钟贴][f60]
- 引擎区分两种变化：Changed（真的激活或停用）、Sustained（之前已激活，仍是新状态的父级）。[变化类型](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/EStateTreeStateChangeType)
- `bShouldStateChangeOnReselect` 为真时，任务即使之前已激活也会收到 EnterState / ExitState。[任务基类][task] 蓝图默认为真。〔论坛〕[60 分钟贴][f60]
- ⚠ 两条说法有张力：第一条说公共父级不动，第三条说默认会再收到一次进入。Epic 页面没讲清何时发生，需要看源码。我们应当自己写死规则。
- 完成而没有匹配转移时，完成向祖先传递，可能一直到根并重新进入整棵树。〔论坛〕[60 分钟贴][f60]

## 2. 数据
- **参数**：资产的输入，外部可改，用来定制同一棵树。[概览][ov]
- **上下文数据**：由 Schema 决定，例如 Actor 类树的上下文就是该 Actor。[概览][ov] Schema 还能限制可用节点。〔摘要〕[60 分钟教程](https://dev.epicgames.com/community/learning/tutorials/lwnR/unreal-engine-your-first-60-minutes-with-statetree)
- **Evaluator**：在树启动、停止和每次 tick 运行，向树暴露数据。[概览][ov]
- **全局任务**：从树启动运行到停止，早于根状态启动，所以首次选择时数据已就绪。[概览][ov] Epic 教程说 Evaluator 已基本被全局任务取代。〔摘要〕[60 分钟教程](https://dev.epicgames.com/community/learning/tutorials/lwnR/unreal-engine-your-first-60-minutes-with-statetree)
- **绑定范围**（[概览][ov]）：
  - 进入条件：公共数据 + 父状态的任务
  - 转移条件：公共数据 + 当前与父状态的任务
  - 任务：公共数据 + 当前与父状态中**更早**的任务
- 绑定值在 Tick 和 ExitState 前复制，可分别关闭。[任务基类][task]
- **事件**：Tag + 可选 Payload（任意结构）+ 可选 Origin，先进队列再处理。[事件](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/FStateTreeEvent)、[模块][mod]
- **实例数据**：树的运行时状态放在 `FStateTreeInstanceData`，含节点数据、事件队列、转移请求，可多个实例共用一个事件队列。[实例数据](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/FStateTreeInstanceData)
- 节点函数是 `const`（如 `StateCompleted`），可变状态经 Context 访问。[StateCompleted](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/FStateTreeTaskBase/StateCompleted) 即「节点定义共享、数据按实例分开」。〔推断〕
### Mass（大量单位）
- 子系统按树分配实例数据，返回句柄；实体只存句柄片段。[子系统](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/MassAIBehavior/UMassStateTreeSubsystem)、[MassAIBehavior][mai] ⚠ 内部如何排布没有写。
- 每一组不同的 Mass 数据需求生成一个处理器。[处理器](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/MassAIBehavior/UMassStateTreeProcessor)
- 不是每帧 tick：信号唤醒后才运行；信号发给单个实体，不带数据。[Mass 概览](https://dev.epicgames.com/documentation/unreal-engine/overview-of-mass-gameplay-in-unreal-engine)
- 因此任务里的 DeltaTime 是距上次 tick 的时间，可能很大。〔论坛/个人笔记〕[Mass 笔记](https://x157.github.io/UE5/Mass/StateTree)
- 树的逻辑只负责设置实体数据，具体工作由处理器完成。[Mass 概览](https://dev.epicgames.com/documentation/unreal-engine/overview-of-mass-gameplay-in-unreal-engine)
- City Sample 的人群用它，交通不用；场景有数千 AI。[City Sample](https://dev.epicgames.com/documentation/en-us/unreal-engine/city-sample-project-unreal-engine-demonstration)

## 3. 与行为树、平面状态机的区别
| | 行为树 | 平面状态机 | State Tree |
|---|---|---|---|
| 决策时机 | 每次 tick 从根走 | 转移触发时 | 启动与转移时 |
| 激活的是 | 被 tick 到的节点 | 一个状态 | 根到叶整条路径 |
| 节点结果 | SUCCESS / FAILURE / RUNNING | 无统一约定 | 状态成功或失败，驱动转移 |
| 共用逻辑 | 子树 | 每个状态各写一遍转移 | 写在父状态上 |

来源：[概览][ov]、[BT.CPP 基础](https://www.behaviortree.dev/docs/learn-the-basics/BT_basics/)、[BT 书](https://ar5iv.labs.arxiv.org/html/1709.00084)；平面状态机一列的后两格是〔推断〕。

- BT 书：状态机直观、易实现；要反应快就需要很多转移，删一个状态要改所有指向它的转移。行为树模块化，决定权在父节点。[BT 书](https://ar5iv.labs.arxiv.org/html/1709.00084)
- 一篇机器人对比论文：两者的任务表现相同，但任务变复杂后行为树更容易维护。[对比论文](https://arxiv.org/abs/2405.16137)
- 适合 State Tree：行为有明确阶段（巡逻、追击、搜索），由事件切换，每阶段持续较久。〔推断〕
- 适合行为树：要不断按优先级重新评估大量并列选项。〔推断〕
- 可以混用：虚幻有在行为树里运行 State Tree 的任务 [GameplayStateTree](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/GameplayStateTreeModule)；LimboAI 有承载行为树的状态 BTState [LimboHSM](https://limboai.readthedocs.io/en/stable/hierarchical-state-machines/create-hsm.html)。
### 用户反映的弱点
- **性能不一定更好**：5.7 实测 400 个 NPC，默认设置下执行次数是行为树的 57 倍、总耗时 18 倍，因为默认每帧 tick；统一为 0.5 秒后仍约 2 倍。〔论坛〕Epic 人员回复：预期应比行为树快；自测 400 个时平均帧率高 6 帧；建议用事件或委托代替 On Tick 转移。[性能贴](https://forums.unrealengine.com/t/statetree-performance-vs-behaviortree/2705328)
- **NextState 失败会回到根**：目标条件不通过时整次转移失败；5.4 为此加了 NextSelectableState。〔论坛〕[贴](https://forums.unrealengine.com/t/ue5-3-2-possible-bug-state-tree-transition-fails-when-new-states-condition-evaluates-false-rather-than-select-next-sibling-state/1908196)
- **父任务影响完成**：5.8 升级后，父状态带任务的树不再在子状态间转移，报告「无法触发完成转移，跳回根」；5.8.2 仍存在。〔论坛〕[贴](https://forums.unrealengine.com/t/state-tree-transitions-failing-when-parent-state-has-a-task/2746724)
- **重新选中时用旧事件数据**：5.7 的问题，支持人员认为不正确并立案。〔论坛〕[贴](https://forums.unrealengine.com/t/state-tree-reselecting-state-using-stale-event-data/2714514)
- **只写进入条件不会打断**：用户看到玩家后仍先走完 Move To；回答是必须写转移。也有人说写了转移仍不打断，没有结论。〔论坛〕[贴](https://forums.unrealengine.com/t/unreal-state-tree-abort-functionality/2297455)
- **完成与事件同帧**：调试器显示先经 Idle 再到 Combat，用户觉得父子顺序难懂。〔论坛〕[贴](https://forums.unrealengine.com/t/confusing-state-transition-behavior-show-in-rewind-debugger-on-event-trigger/2706227)

## 4. 内置任务与条件
- **虚幻通用条件**：比较 bool / int / float / enum / name、两点距离、随机、对象有效/相等/类型、GameplayTag（单个、容器、查询）。[模块][mod]
- **虚幻任务**：Delay、Debug Text [快速入门][qs]；Move To、运行环境查询 [GameplayStateTree](https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/GameplayStateTreeModule)；并行运行另一棵树 [模块][mod]。
- **Mass 任务**：LookAt、站立、原地动画、找可达点、沿路径走、找逃离点、智能对象的查找/占用/使用。[MassAIBehavior][mai]
- 虚幻**没有**列出内置的「播放动画」通用任务或「感知」条件；感知由游戏转成事件或绑定数据。〔推断，只看了上面三个模块页〕
- **Unity Behavior**（节点图，非 State Tree）：Wait、Navigate To Target、Patrol、Look At、设置 Animator 参数、Find Closest With Tag、碰撞检测、收发事件、Abort、Cooldown、Time Out。[节点类型](https://docs.unity3d.com/Packages/com.unity.behavior@1.0/manual/node-types.html)
- **LimboAI**：PlayAnimation、Wait、CheckVar、InRange、TimeLimit 等。[LimboAI](https://limboai.readthedocs.io/en/stable/behavior-trees/introduction.html)
- **自定义**：虚幻派生任务基类，重写 EnterState / Tick / ExitState [任务基类][task]，蓝图用 `StateTreeTaskBlueprintBase` [快速入门][qs]；Mass 派生 `FMassStateTreeTaskBase` [MassAIBehavior][mai]；Unity 由编辑器生成 C# 脚本〔摘要〕[自定义节点](https://docs.unity3d.com/Packages/com.unity.behavior@1.0/manual/create-custom-node.html)。

## 5. 编辑器与调试
- 虚幻用**层级列表**：「+ Add State」添加，拖到另一状态上成为子状态；任务、条件、转移在右侧 Details 编辑；绑定从下拉选。[快速入门][qs]（「列表而非节点图」由操作方式推断。）
- 5.9 在动画框架 UAF 一节新增了 StateTree 图视图；⚠ 是否也用于 AI 树没有写。[5.9 说明](https://dev.epicgames.com/documentation/unreal-engine/unreal-engine-5-9-release-notes?lang=en-US)
- 调试器（[调试器](https://dev.epicgames.com/documentation/unreal-engine/statetree-debugger-quick-start-guide)）：
  - 录制 trace，可保存再加载
  - 时间轴显示每个实例的激活状态，可拖动、逐帧、跳到上/下一个有变化的帧
  - 详情列出全局任务、Evaluator、任务、转移及当时的数据
  - 断点：进入/退出状态和任务、转移时
  - 可强制指定条件的结果；可同时调试多个进程
- 转移原因：官方页没有专门说明；5.8 教程说详情会显示引起变化的 On Event 转移。〔摘要〕[5.8 守卫教程](https://dev.epicgames.com/community/learning/tutorials/DY690/guard-ai-with-statetree-in-unreal-engine-5-8-patrol-chase-search-blueprints-only)
- 断点只在编辑器会话内有效。[调试器](https://dev.epicgames.com/documentation/unreal-engine/statetree-debugger-quick-start-guide)
- Unity：选一个对象，在图节点上用图标显示状态。[Unity 调试](https://docs.unity3d.com/Packages/com.unity.behavior@1.0/manual/debug.html)
- LimboAI：查看运行场景中任意行为树的执行。[LimboAI README](https://raw.githubusercontent.com/limbonaut/limboai/master/README.md)

## 6. 第一版可以不做什么
参照：Epic 社区的 5.8 守卫教程只用 Patrol（GoToPoint、Wait）、Chase（Follow、Hold）、Search（GoToLastSeen、LookAround），根上有一条高优先级事件转移 PlayerSeen → Chase，Chase 上有 PlayerLost → Search，外加两个自定义任务。〔摘要〕[5.8 守卫教程](https://dev.epicgames.com/community/learning/tutorials/DY690/guard-ai-with-statetree-in-unreal-engine-5-8-patrol-chase-search-blueprints-only)

以下取舍是我的判断，不是来源的说法：

| 第一版要 | 第一版不要 |
|---|---|
| State、Group；Try Enter、按顺序选子状态 | 随机、效用、Try Follow Transitions |
| 完成/成功/失败、事件、tick 三类触发 | 委托触发、转移 Payload |
| 指定状态、下一个可选兄弟、树成功/失败 | Next Parent 等其余目标 |
| 优先级、固定延迟 | 延迟随机偏差 |
| 参数、上下文、全局任务、绑定 | Evaluator、属性函数 |
| 事件 + 小型载荷 | 多实例共享事件队列 |
| 层级列表 + 实时激活状态 + 转移记录 | 节点图、断点、录制文件 |
| 单资产 | 链接资产、并行树、运行时替换 |

五种行为可以这样对应：巡逻、追击、搜索、攻击、逃跑各为一个状态组；看见/丢失/受伤是事件；血量低是条件。

## 7. 没能核实
- Epic 的「60 分钟」「Tickless」「守卫 AI」教程正文抓不到，只有摘要。
- 5.6 官方发行说明抓不到；5.9 说明最后约 1.9 万字符没有读。
- Sustained 状态何时调用任务的 Enter / Exit；Mass 实例数据的内存布局；Delay 任务的字段。
- 没有找到 State Tree 在确定性模拟或回放方面的官方说明。
- 没有查 Bevy 的 crate，前面的来源已经够用。

## 对我们的建议
1. 选 State Tree 模型：根到叶全部激活，只在启动和转移时选择。
2. 与动画状态机分开；AI 只写动画参数或请求，不共用资产。
3. 树资产只读共享；每个单位的数据放 ECS 组件：激活路径、任务数据、计时、事件。
4. 写死共享父级规则：公共祖先不退出也不重进；目标状态及其以下总是重进。
5. 写死转移顺序：优先级高者先，其次叶到根，再按列表顺序。
6. 每步先更新任务，再判转移；每单位每步的转移次数设上限，超出时报错，不静默截断。
7. 「下一个」默认指下一个**可选**兄弟，避免虚幻 NextState 跳回根的问题。
8. 完成规则按状态选 Any / All，任务可标为不参与；完成无人处理时的行为要明确写出并显示在调试器里。
9. 默认不每步 tick：任务声明需要每步、按间隔或只等事件，用固定步计数，不用墙钟。
10. 随机一律来自模拟的随机种子；事件按固定顺序入队，保证回放一致。
11. 绑定在加载时检查类型和范围，错了就拒绝加载；运行时不用反射。
12. 首批任务：Delay、Move To、Look At、播放动画、设置参数、发送事件、找逃离点。首批条件：比较数值、距离、标签、有无目标、随机。
13. 编辑器用层级列表加右侧属性；第一版就要有实时激活路径和「为何转移」记录（触发、条件结果、来源状态）。
14. 用一个五行为敌人模板验收；效用选择、链接资产、节点图等有实际需求再加。

[ov]: https://dev.epicgames.com/documentation/en-us/unreal-engine/overview-of-state-tree-in-unreal-engine
[mod]: https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule
[task]: https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/StateTreeModule/FStateTreeTaskBase
[f60]: https://forums.unrealengine.com/t/tutorial-your-first-60-minutes-with-statetree/1901811/3
[mai]: https://dev.epicgames.com/documentation/unreal-engine/API/Plugins/MassAIBehavior
[qs]: https://dev.epicgames.com/documentation/unreal-engine/statetree-quick-start-guide?lang=en-US
