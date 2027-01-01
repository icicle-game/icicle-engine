# icicle-engine

基于 WebGPU 的 .NET 11（C#）双端（Native + WebAssembly）游戏引擎，面向 AI agent 操作与开发；ECS 承载 gameplay，同时支持 2D 与 3D。

## Language

### App 与运行

**App**:
一个独立的引擎实例，持有 World、已注册的 Plugin 和构建后冻结的调度；只能由 Step 推进。同一进程里可以同时存在多个 App。
_Avoid_: Engine instance, Game instance, Runtime, Context

**Plugin**:
向 App 登记 Registry Entry 的最小单元，以带 Namespace 的名字标识，可以依赖别的 Plugin，并接受一份纯数据的配置；它可以声明这份配置的 JSON Schema，构建 App 时据此补上默认值、拒绝不认识的键和错误的值。引擎自带的子系统和 Game 本身都是 Plugin。
_Avoid_: Module, Addon, Extension, Mod

**Optional Plugin**:
只在 Project Manifest 里有它的表 `[plugins."<id>"]` 时才装进 App 的 Plugin，表里的键就是它的配置；Editor、CLI 和发布的游戏都按同一份清单装。引擎的 Optional Plugin 由引擎固定提供，Game 或类库自己的由 Game 在代码里提供（`optional:`）；它需要的别的 Optional Plugin 也必须写进清单。
_Avoid_: Feature flag, Engine module, 可选模块

**Step**:
把 App 推进一帧的唯一原语；本帧的 `dt` 由调用方作为输入给出。
_Avoid_: Tick, Update

**Game Clock**:
游戏读写 `App.Clock` 或资源 `CoreResources.Clock` 的 `Scale` 和 `Paused`，下一次 Play Step 开始时生效。`Time.dt` 和 `Time.elapsed` 使用缩放后的秒数，`Time.frame` 仍按 Play Step 计。UI 用 `UnscaledElapsed`，基于 Driver 输入的时长。暂停或零速时 First 中的输入、菜单与资源加载继续，Startup 仍只执行一次，Extract、Render 照常，PostUpdate 和 Last 只执行允许 Edit 的系统，FixedUpdate、Update 及自定义 Schedule 跳过。暂停期间仍轮转 Message，清除待处理的固定步输入变化，保留已有固定步时间余量。Driver 调试暂停和 Redraw 不推进游戏时钟。

**Step Number**:
App 构建以来第几次 Step，从 0 起，Edit Mode 的 Step 也计。和 Time 的 frame 不同，Edit Mode 不推进 frame。取决于运行过程，不进 World Hash。
_Avoid_: Frame number（那是 Time 的 frame）, Tick

**Driver**:
决定何时调用 Step、每次给多大 `dt` 的外部推进者，例如跟随浏览器刷新的实时 Driver、无头运行用的固定步长 Driver。实时 Driver 受 Frame Pacing 约束，一次 Step 的 `dt` 最多 0.1 秒。Edit Mode 的 App 和 Editor App 由实时 Driver 按需推进：只在有东西经 `IRedrawRequest` 请求一帧时 Step，空闲一段后的第一个 Step 的 `dt` 为 0；Play Mode 的 App 每帧都 Step。
_Avoid_: Game loop, Ticker, Runner, Scheduler

**Step Source**:
替代时钟决定 Play App 这一帧走哪几个 Step 的对象（`IStepSource`）。Driver 每帧问它，它可以一个也不走，也可以走好几个而只画最后一个。
_Avoid_: Clock, Second Driver

**Start Data**:
一局游戏开始时带着的种子和最多 64 KB 自己的数据（`StartData`）。同样的 Start Data 加同样的输入，走出同样的 World。
_Avoid_: Save, Config, Launch arguments

**Step Image**:
两个 Step 之间取下的、下一个 Step 所依据的全部状态：World Image、Message、每个 System 看到哪里、输入和时钟。App 可以回到它。
_Avoid_: Snapshot, World Image（那只是其中的 World）

**Sync Test**:
每走一步就倒退几步，用同样的输入再走一遍，比较两次的 World，从而找出留在 World 外面的状态（`icicle run --sync-test`）。从外面来的改变、界面用掉的输入和新到的 Asset 不会再来一遍，之后的比较从头开始。只属于这台机器的 System 也再走一遍，但日志和屏幕上的字只有第一遍的。
_Avoid_: Replay, Determinism test

**Redraw**:
暂停的 App 不 Step、只按 Edit Mode 的规则运行派生、Extract 与渲染的一次运行，把渲染侧状态和 World 的当前样子画上屏；不推进时间和帧号，不轮转 Message。由 Driver 在每个非读取的 Inspection 调用之后的下一帧做。
_Avoid_: Re-render, Refresh, Repaint

**Frame Pacing**:
实时 Driver 在 GPU 还有 2 帧没做完时，让这一帧不 Step 的节流。只作用于实时 Driver。
_Avoid_: Throttle, Frame limiter

**Host**:
App 所在运行环境的适配层，向 App 提供 GPU 入口、线程、呈现目标、输入与文件 IO。目前有 Browser Host、Native Host、Desktop Host 和移动端（Android、iOS）的 Host。
_Avoid_: Platform, Environment, Target, Backend

**Browser Host**:
在支持 WebGPU 的浏览器里运行 App 的 Host，是 Web 发行的形态：一个页面在一个 canvas 上运行一个 App，不对外提供 Inspection Protocol 端点。
_Avoid_: Web build, Client

**Native Host**:
在原生 .NET 进程里无头运行 App 的 Host（`Icicle.Host.Native`），用于测试、CLI、CI 和 agent 驱动；没有窗口，渲染只输出到纹理与截图。
_Avoid_: Server, Node Host, Desktop

**Headless run**:
在 Native Host 上由固定步长 Driver 推进 App 的一次运行，不需要浏览器或显示器。
_Avoid_: Offline run, CI mode, Batch mode

**Launch Policy**:
App 交给 Game 只读查看的、关于这一次实际启动的事实：是否采用玩家保存的 ECS 偏好由 Host 的启动路径决定，只有桌面和 Android 上的发布版采用；App 实际建好的 Executor、Worker 数以及资产是否全部来自 Content Pack，由 App 在创建时填写。
_Avoid_: Platform constant, Runtime policy

### 扩展

**Registry**:
一个 App 里全部 Registry Entry 的总表，在 App 构建时冻结。
_Avoid_: Type registry, Catalog, Manifest, Container

**Registry Entry**:
Plugin 登记进 Registry 的一项可扩展内容，例如一个 Component、System、Render Feature 或 Shading Model；由种类和带 Namespace 的 id 标识，并记着登记它的 Plugin。
_Avoid_: Registration, Item, Extension point

**Namespace**:
Registry Entry 的 id 和 Plugin 名字的第一段；Plugin 只能在自己的 Namespace 下新增 Registry Entry。
_Avoid_: Prefix, Scope（npm scope 是另一回事）, Package

**Override**:
一个 Plugin 对别的 Plugin 登记的 Registry Entry 所做的替换或停用；被覆盖的 Registry Entry 保留原来的 id。
_Avoid_: Patch, Hook, Monkey-patch, Shadowing

**Plugin Group**:
一组有序、整体加入 App 的 Plugin，本身不是 Plugin。
_Avoid_: Bundle, Preset, DefaultPlugins（那是一个具体的组）

**Backend**:
某个由引擎定义、在一个 App 里只能有一份的契约的实现，例如物理后端或 Executor；同一契约的 Backend 互斥，选哪一个在组装 App 时决定。
_Avoid_: Provider, Service, Driver（Driver 是推进 Step 的一方）；Host 不是 Backend

**Registry Report**:
App 构建后导出的 Registry 记录，可以序列化：解析后的 Plugin 列表与各自的配置、每个 Registry Entry 的 id、种类、登记者和 Override 链，以及选中的 Backend。
_Avoid_: Plugin list, Registry dump, Manifest

### 线程与数据驻留

**App Thread**:
App 所在的那个线程：持有 World 的结构、执行 Step，并独占所有不能跨线程共享的状态，如 GPU Session、物理世界和非 POD 数据。一个 App 只有一个 App Thread。
_Avoid_: Main thread（浏览器页面主线程是另一回事）, Coordinator, Sim worker, Engine worker, Game thread

**World Turn**:
一个线程对一个 App 的 World 的一次独占：一次 Step 或 Redraw 连同它的监听者、一次 Inspection 调用第一次挂起之前的部分、挂起之后碰 World 的每一段、调用的收尾、销毁的开始。两个 World Turn 不重叠，不论在哪个线程上；同一线程可以在里面再取一个，System 运行期间除外。
_Avoid_: Step gate, World lock, Critical section

**Executor**:
决定每个 System Run 何时、在哪个线程上运行的可替换部件；tick、参数和 Commands 的回放顺序由引擎决定。内置 Single-Thread Executor 和 Parallel Executor 两种，前者是参照实现，任何 Executor 跑出的结果都必须与它相同。
_Avoid_: Scheduler, Runner, Dispatcher, Job system

**Task Pool**:
App 为它的 Executor 预先启动的一组 Worker，只在 Chunk 里的数据上运行任务（切片 System 的一段 Slice，或整个不切片的 System Run），从不改变 World 的结构；不同 System Run 的任务可以同时在不同 Worker 上运行。
_Avoid_: Worker pool, Thread pool, Job system

**Pinned System**:
只能在 App Thread 上运行的 System，因为它要访问不能跨线程共享的状态。
_Avoid_: Main-thread system, Local system, Exclusive system（独占是另一回事：指运行时不与其他 System 并发）

**Extract**:
Step 末尾在 App Thread 上的阶段：渲染侧只在这里读取 World，把本帧需要的数据上传到 GPU 或复制成自己的对象。
_Avoid_: Snapshot, Render sync, Render prep, Frame copy

### ECS

**World**:
一个 App 里所有 Entity、Component、Resource 和 Message 的总和。
_Avoid_: Scene（Scene 是数据描述）, Registry, Database

**Entity**:
一个由 index 和世代组成的标识，本身不带数据；index 被回收再用后，旧的 Entity 就失效了。
_Avoid_: GameObject, Actor, Node, eid, Handle

**Component**:
挂在 Entity 上的一类数据，以带命名空间的注册名加版本号标识。用 C# 写成一个 `partial struct`，字段的初始值就是默认值，`///` 注释就是说明。
_Avoid_: Property, Attribute, Trait

**Component Schema**:
一个 Component 的字段、默认值、范围、单位和说明。由它的结构体生成，内存布局和 JSON Schema 都从它得出。
_Avoid_: Type definition, Descriptor

**Tag**:
没有字段的 Component，只表示"有"或"没有"。
_Avoid_: Marker, Flag（Flag 指字段里的标志位）

**Object Component**:
值为任意 C# 托管对象的 Component，只存在于 App Thread 上。
_Avoid_: Managed component, Non-POD component, Ref component

**Required Component**:
插入某个 Component 时必须随之存在的另一个 Component；如果缺少，会以默认值自动补上。
_Avoid_: Dependency, Bundle

**Archetype**:
一个 Component 集合，以及拥有恰好这个集合的所有 Entity 的存储。
_Avoid_: Table, Signature, Type

**Chunk**:
Archetype 存储中行数固定的一段，每个 Component 占一列，自己占一块对齐的原生内存；Task Pool 的线程看到同一份。
_Avoid_: Block, Page, Batch

**Resource**:
不属于任何 Entity 的全局单例数据。
_Avoid_: Singleton, Global, Service

**Message**:
System 之间按类型缓冲传递的数据。从写入那一刻起到下一次 Step 结束前，读者都可以读到；读者在一次 System Run 里看到的是开始时定下的一段：它上次读过之后写入、尚未过期的 Message。
_Avoid_: Event, Signal

**Lifecycle Message**:
回放 Commands 时为声明了跟踪的 Component 产生的"已添加"或"已移除"Message。
_Avoid_: Hook, Observer, Trigger

**Hierarchy**:
由 ChildOf Component 和它的反向 Children 索引构成的父子关系，带层级顺序：每个父的子 Entity 有同级顺序，根 Entity 有根顺序；顺序属于状态，进 Scene 和 World Hash。销毁父 Entity 时连同其后代一起销毁。
_Avoid_: Scene graph, Parenting, Tree

**System**:
声明了 Access 的一段逻辑，由 Executor 在某个 Schedule 里运行；以注册名标识。Access 由它的参数类型说明。
_Avoid_: Job, Behavior, Script, Processor

**Access**:
一个 System 读写哪些 Component、Resource 和 Message，以及它是否必须是 Pinned System 或 Exclusive System。
_Avoid_: Dependencies, Permissions, Entitlement

**Query**:
System 的一种参数，按 Component 组合和过滤条件匹配 Entity，并给出对它们的读或写。
_Avoid_: View, Filter, Selector

**Exclusive System**:
运行时不与任何其他 System 并发、可以直接修改 World 结构的 System；总是 Pinned System。
_Avoid_: World system, Blocking system

**Commands**:
System 记录下来的延后结构变更（生成或销毁 Entity、增删 Component），在 Sync Point 按确定顺序回放。
_Avoid_: Command buffer, ECB, Deferred ops, Staging

**Sync Point**:
回放 Commands、改变 World 结构的时刻；只出现在每次 Schedule 运行结束时，以及 Exclusive System 的前后。
_Avoid_: Barrier, Flush, ApplyDeferred, Merge point

**Schedule**:
有名字的一组 System 及其顺序约束，在一次 Step 里作为整体运行零到多次，例如 fixed update 和 update。
_Avoid_: Stage, Phase, Pipeline, Loop

**Schedule Run**:
一个 Schedule 的一次完整运行，以 Sync Point 结束；fixed update 每迭代一次就是一次 Schedule Run。
_Avoid_: Pass, Iteration, Frame

**System Run**:
一个 System 在一次 Schedule Run 里的那一次运行，tick 由它在线性顺序中的位置决定。
_Avoid_: Job, Task, Invocation

**Slice**:
切片 System 的一次运行里对应一个 Chunk 或其中一段连续行的那一份。Slice 的划分与 Worker 数量无关。
_Avoid_: Batch, Partition, Work item

**System Set**:
有名字的一组 System，用来统一施加顺序约束，也供其他 Plugin 作为排序的锚点。
_Avoid_: Group, Label, Tag（Tag 是 Component）

**Schedule Report**:
App 构建后导出的调度记录，可以序列化：每个 Schedule 的线性顺序、Access、冲突、仅靠注册顺序定序的 ambiguity，以及结构 hash。
_Avoid_: Schedule graph, Schedule dump, Plan

**Step Profile**:
一次 Step 里每个 System Run 在哪个线程上、何时开始和结束的记录，以及由此得出的每个 Schedule 的并发度和关键路径。App 保留最近若干次 Step 的 Step Profile，按 Step Number 读取。取决于机器与负载，不参与 World Hash。
_Avoid_: Trace（Trace 指空间查询）, Timeline（那是动画 Panel）, Flame graph

**World Hash**:
对 World 中属于状态的部分所做的规范化 hash；只取决于内容（包括层级顺序），与 Entity 的编号和分配历史无关，也不包含派生数据。
_Avoid_: Checksum, State hash, Snapshot hash

**SimMath**:
引擎自己的数学函数，在每台机器上结果逐位相同。写 World 的代码用它，只用来画或听的计算不必。
_Avoid_: Fixed-point math, MathF

### 游戏内容

**Game**:
给出一个 Plugin 的 C# 代码（静态方法 `CreatePlugin()`、静态 `Default`，或可无参构造的 `IPlugin` 类），游戏的全部内容都经它注册；与具体 Host 无关，所以能在任一 Host 上原样加载。
_Avoid_: Project, App, Main, Entry

**Scene**:
一组 Entity 及其 Component 值（可附带属于状态的 Resource）的数据描述，可序列化、可 diff，本身也是一种 Asset；它覆盖的范围与 World Hash 相同。加载 Scene 与用代码生成实体走同一条生成路径。Scene Asset 加载时连带请求其 Entity 字段引用的 Asset。
_Avoid_: Level, Map, Scene graph, Prefab

**Scene Id**:
Entity 在 Scene 里的稳定字符串标识，跨运行有效；Entity 本身只在一次运行内有效。
_Avoid_: UUID, Name, Persistent id, Entity id

**Scene Transition**
由会话持有的一次整关切换。先加载并确认候选 Scene 与依赖，校验通过后才替换旧关。关卡内编号按本次加载解析，根实体保持独立，资源与常驻实体由会话管理。取消或失败保留旧关。

**Gameplay Recording**
桌面 Play 的逐 Step 记录，沿用 Run Script 格式，出错的那个 Step 也在内。记录游戏输入、时间增量、资源提交顺序与 World Hash，可在同构建、同宿主下定位首次分歧。只记按了哪个键，不记打出的字。

**Crash Recording**:
发布的桌面游戏出错时留在玩家电脑上的 Gameplay Recording，末尾带失败的 Step、异常类型和机器信息。只在本机，由同一构建的 `--replay` 重演。
_Avoid_: Crash dump, Telemetry, Error report

**Logic Graph**
以布尔值和整数为连线类型的无环游戏规则，存放于 `.logic`。按依赖顺序计算当前分数与开门状态。输入来自游戏维护的区域占用状态，实例数据由 `icicle.Logic` 组件持有。

**State Tree**:
层级状态，存放于 `.statetree`，用于角色 AI。一个状态激活时，它和外面各层状态给出的 Component 都在 Entity 上，离开时去掉；做事的是读这些 Component 的 System。Entity 用 `icicle.StateTree` 引用它，当前所处的状态也存在这个 Component 里。
_Avoid_: Behavior Tree, State Machine（动画的那种是 Animation Graph）, Blackboard（条件直接读 Component）

**State Tree Event**:
发给一个 Entity 的状态树的 Message `icicle.StateTreeEvent`，带一个名字。它最多引起一次转移；当时没有转移等它，就作废。
_Avoid_: Signal, Trigger, Animation Event（那是动画播到某处发出的）

**Cutscene**（过场动画）:
排在一条时间线上的镜头、动作、声音、字幕、事件和关键帧，存放于 `.cutscene`；Entity 用 `icicle.Cutscene` 播放它。只给人看的部分结束后还回去，事件、关键帧的最后一个值和人物的位置留下。
_Avoid_: Timeline（那是编辑它的面板）, Sequence, Cinematic

**Shot**（镜头，`icicle.Shot`）:
过场动画从哪里看世界，一个带 `icicle.Shot` 的 Entity。它不是 Camera，自己不画任何东西。放它的 Camera 留在原处，只在 `icicle.CameraShown` 里记着现在从哪里看。
_Avoid_: Virtual camera, Camera cut

**Cast**（角色表）:
过场动画里由 `icicle.Cutscene` 指定 Entity 的名字，最多 8 个。没有指定的，由 Scene Id 是这个名字的 Entity 来演。
_Avoid_: Bindings, Actors, Tracks

**Game Catalog**
游戏用的多语言词条表，存放于 `.locale`。由 GameLocale 选择语言、回退词条、替换变量并通知界面刷新，与编辑器语言独立。

### 几个人一起玩

**Net Session**:
这台机器与其他玩家的关系（`NetSession`）：独自玩、正在连接、一起玩或断线重连。它是启用 `icicle.net` 的 App 的 Step Source。
_Avoid_: Connection, Lobby, Client

**Tick**（拍）:
启用 `icicle.net` 的游戏的一个 Step，正好六十分之一秒，在所有玩家的机器上编号相同、输入相同。
_Avoid_: Frame, Network update

**Sealed**（封好）:
一个 Tick 里所有人的 Player Input 已由 Relay 定下，不会再变。只有封好的 Tick 用来比较、录制和保存。
_Avoid_: Confirmed, Final, Committed

**Player Input**:
一名玩家在一个 Tick 里做什么，由游戏用一个带 `[IcicleInput]` 的结构说明。网络上只传它。写的是“按着”，不是“刚按下”。
_Avoid_: Command, Event, RPC

**Local Player**:
坐在这台机器前的是几号玩家。它不属于 World，只有画面、声音和界面可以按它不同。
_Avoid_: Owner, Me, Authority

**Relay**（中继）:
把每个 Tick 里所有人的 Player Input 封好（Sealed）、按顺序发给大家的程序。它不懂游戏，也不运行游戏。
_Avoid_: Server, Host（那是运行环境）, Master

**Room**（房间）:
中继上的一局游戏，由玩家互相说好的一个词找到，最多八个人。
_Avoid_: Lobby, Match, Channel

**Input Delay**:
玩家的操作过几个 Tick 才生效，好让它按时到达 Relay。随线路自动变化；Ahead 够用时是 0。
_Avoid_: Lag, Ping, Latency（那是线路的）

**Ahead**（领先）:
这台机器走在 Sealed 的 Tick 前面多少拍。这些拍里别人做什么是猜的：还和刚才一样。
_Avoid_: Prediction window, Lookahead

**Correction**（改正）:
Sealed 的 Tick 和猜的不同，于是回到它之前的 Step Image，带着真正的输入重新走到现在。画面上的位置随后滑过去。
_Avoid_: Rollback（只指回到过去的那一半）, Resimulation, Desync（那是 World 真的不同）

**Build Id**:
由游戏的 C# 源码、引擎版本和资源算出的编号，桌面版和网页版相同。编号不同的玩家不能进同一个房间。
_Avoid_: Version, Build timestamp

### Agent 与工具接口

**Inspection Protocol**:
外部调用方检查和操作一个运行中 App 的 JSON-RPC 2.0 接口；它本身是 App 上的一个 Plugin，与传输方式无关。CLI、MCP 适配和 Editor 都只是它的客户端。
_Avoid_: Remote protocol, BRP, Debug API, Agent API

**Inspection Method**:
Inspection Protocol 里的一个操作，是一种 Registry Entry：由拥有相应数据的 Plugin 登记，声明参数与结果的 schema（省略某个参数时的默认值也写在里面）和效果类别（读、写、控制）；读方法可以列出带上就使一次调用成为写的参数。
_Avoid_: Tool, Endpoint, Handler, Command（Commands 是 ECS 概念）

**Change Feed**:
按游标读取的 World 变化记录序列（Entity 的生成与销毁、Component 的增删与改写），供客户端增量同步；订阅只是把它推送给客户端。
_Avoid_: Event stream, Watch, Diff, Notifications

**Endpoint File**:
Project 根目录下的 `.icicle/endpoint.json`：正在运行该 Project 的服务（Editor、`icicle desktop --http`、`icicle serve --http`）在其中写明自己的 Inspection Protocol 端点和它接着的 appId，退出时删除。客户端凭它找到端点，不必知道端口。
_Avoid_: Port file, Lock file, Discovery file

**Host Method**:
由 Host 而不是某个 App 提供的协议操作，用来列出、创建、重建和丢弃 Host 里的 App，以及操作 Host 的原生窗口与 Input Focus；与 Inspection Method 共用同一个端点。
_Avoid_: Admin API, Shell command, App manager

**Instance Id**:
App 构建时随机生成的标识，每构建一个 App（创建或重建）都换一个新的；`app.info`、`host.apps` 和 `GET /__icicle/apps` 都给出它。客户端凭它分辨同一 appId 下是不是已经换了一个 App。generation 只数一个 appId 下成功重建的次数，丢弃后重新创建又从 1 开始，不能代替它。
_Avoid_: Build id, Session id, App generation

**Run Script**:
按帧号排列的一串 Inspection Method 调用，可附带期望结果；Headless run 在两次 Step 之间按序执行它。输入、截图和断言都用它表达。
_Avoid_: Input script, Replay, Macro, Test config

**Golden Image**:
提交在仓库里的基准图；截图要在显式声明的容差内与它一致。
_Avoid_: Snapshot, Reference image, Baseline

**View Override**:
客户端设置的、替换某个 View 的相机位姿和投影的渲染侧状态；不改变 World，也不改变任何 Camera。
_Avoid_: Editor camera, Free camera, Scene camera

**View Mode**:
某个 View 改画成的调试画面（如无光照、线框、法线、深度、实例着色），按 View 设置的渲染侧状态；不改变 Render Path，不属于 World。默认是正常着色。
_Avoid_: Debug View, Draw Mode, Shading Mode, Debug Draw（那是叠加的线条形状）

**Highlight**:
渲染侧记着的一组要描边强调的 Entity；不属于 World。
_Avoid_: Selection（选择是客户端状态）, Outline（那是 Hull Outline）

**Render Hiding**:
渲染侧记着的一组不画的 Entity（或者只画的那一组）；不属于 World。
_Avoid_: Visibility（那是状态）, Solo/Isolate（那是 Editor 对它的一种用法）

**Debug Draw**:
调用方按图层设置、叠加画在画面上的线条形状，属于渲染侧状态，不属于 World。
_Avoid_: Gizmo（gizmo 是用它画出的交互件）, Overlay, Debug lines

**Screen Message**:
打在 App 的 Window 画面上的一行字，有寿命，可按 key 原位替换；System、Game 代码和协议客户端都能打，属于机器状态，不属于 World。
_Avoid_: Toast（那是 Editor 界面的提示）, Log Record（那是日志）, HUD text, Print（那是动作）, Overlay

**Dev Console**:
App 自己画面上的命令行，用 `` ` `` 开关，按名字读写 Console Variable、执行 Console Command；属于机器状态，不属于 World。
_Avoid_: Console（那是 Editor 看日志的 Panel）, Terminal, Cheat console

**Splash Screen**:
发布的游戏启动时盖住画面的引擎标志和名称；第一幅画面完整时它才淡出，游戏的时间从这时开始走。
_Avoid_: Start Screen（那是 Editor 没有打开 Project 时的画面）, Loading screen, Logo

**Console Variable**:
有名字、类型和取值范围，能在 Dev Console 里读写的一个值。它要么由 Dev Console 自己保存，要么代表别处的一项状态，要么盖在 Scene 的一项设置上面；`reset` 撤销在 Dev Console 里做的改动。
_Avoid_: CVar, Setting（那是 Scene 或 Project 里存着的）, Flag

**Console Command**:
在 Dev Console 里按名字执行的一个动作，参数全部必填。
_Avoid_: Command（那是 System 对 World 的延迟修改，或 Editor 的操作）, Cheat

**Ground Grid**:
按 Window 设置、画在某个世界平面上的参考网格，属于渲染侧状态，不属于 World。
_Avoid_: Grid（太泛，也可能指 Snap）, Floor, Debug Draw

### 编辑器

**Editor**:
只通过 Inspection Protocol 和 Host Method 操作 App 的图形化编辑客户端；它能做的每件事，agent 用同样的调用也能做。
_Avoid_: Studio, IDE, Inspector

**Editor App**:
Editor 的界面自己所在的 App，appId 为 `editor`；它的 World 只有界面状态，不装 Game、不载入 Scene，对别的 App 只发协议消息。
_Avoid_: Editor World, Shell App, Editor Plugin, in-App Editor（装进 Game App 里的 Editor 已删除）

**Project**:
Editor 和 CLI 打开游戏的单位：一个目录，包含 Project Manifest、资产目录和代码目录；这两个目录里的文件是 Asset，其余不是。
_Avoid_: Game（Game 是其中的模块）, Workspace, Solution

**Project Manifest**:
Project 根目录下固定名字的清单文件，声明资产目录、代码目录、Game 与起始 Scene（Asset Reference）、启用的 Optional Plugin 及 Plugin 的配置，和项目级设置；设置里必须有 storage ID，它是 Project 不变的身份，玩家存档只按它定位。
_Avoid_: Config, Project settings file, package.json

**Project Template**:
新建 Project 时原样复制的一个目录，只有某一类游戏的起点（如空项目、第一人称、横版跳跃），供人往上加东西；它本身就是一个能打开的 Project，随引擎一起发布。
_Avoid_: Starter, Boilerplate, Scaffold

**Example**:
演示引擎能做什么的一个完整 Project，随引擎一起发布，也可以复制成新 Project；和 Project Template 的区别是它已经做成了一件东西，而不是一个起点。
_Avoid_: Sample, Demo, Showcase

**Bundled Engine**:
Editor 随附的那份引擎程序集与源码；Editor 打开的 Project 里对 `Icicle.*` 的引用总是解析到它，与 Project 自己的依赖无关。
_Avoid_: Runtime, SDK, Embedded engine

**Edit Mode**:
App 的一种构建方式：不运行 Simulation System，Step 也不推进时间，所以 World 只会被 Inspection Method 改变；用来编辑 World。
_Avoid_: Editor world, Design time, Pause（暂停是 Driver 不再 Step）

**Play Mode**:
App 正常运行游戏逻辑的构建方式；Editor 里点"运行"时，以当前 Scene 另建一个 Play Mode 的 App，停止时丢弃它。
_Avoid_: Runtime mode, Game mode, PIE

**Simulation System**:
推进游戏逻辑、因而在 Edit Mode 下不运行的 System。
_Avoid_: Gameplay system, Logic system, Runtime system

**Selection**:
Editor 里当前选中的 Entity 的有序集合，是客户端的界面状态，不属于 World。
_Avoid_: Highlight（高亮是渲染侧状态）, Focus, Active object

**Active Entity**:
Selection 里最后选中的那个 Entity；只对单个 Entity 起作用的操作（Gizmo、聚焦、复制组件）以它为准。
_Avoid_: Primary selection, Lead, Focus（焦点是键盘的）

**Component Snippet**:
一个 Entity 上若干 Component 的值，按 Scene 编码写成的一段文本，用来粘贴到别的 Entity 上。
_Avoid_: Clipboard data, Preset, Prefab（那是 Scene）

**Undo Group**:
客户端撤销栈里的一项：一次用户手势产生的写操作，连同引擎返回的逆操作。

**World Op Batch**:
一次 `world.apply` 的有序操作序列。返回的 `inverse` 可直接重放，客户端合并多批逆操作时应保留可选的 `restores` 和 `entityFields`。前者标识一次 `spawn` 重建的旧 Entity，后者列出 Component 或 Resource 中持有 Entity 引用的字段。`WorldOpBatch.Combine` 按重放顺序重排 `~n` 临时引用，将指向已重建 Entity 的旧编号替换为对应引用，保留普通文本和数值。每条逆操作的 `expect` 是那次写入留下的值：之后有别的客户端改过，重放就以 `icicle.conflict` 失败，去掉 `expect` 则强制执行。
_Avoid_: Transaction, Undo step, Command（Commands 是 ECS 概念）

**Gizmo**:
Editor 用 Debug Draw 画在视口里、可以拖动来改 Transform 的交互件。
_Avoid_: Handle, Manipulator, Widget

**Panel**:
Editor 中可停靠的一块界面，有固定的 Panel Id，同时只有一个。
_Avoid_: Window, Tool window, Pane

**Island**:
Editor 里一个停靠的 Panel 组画成的圆角面：与相邻的岛之间留缝隙露出窗口底色，岛内不画外框，层级靠底色深浅区分。
_Avoid_: Card, Frame, Box

**Design Token**:
Editor 界面里一个有名字的外观取值（颜色、尺寸、字体、圆角、阴影、动效）；控件只引用 Token，不写字面量。
_Avoid_: Style variable, Theme color, Skin value

**Icon**:
Editor 界面里一个有语义名字的单色图形，取自随引擎附带的图标字体，按名字和尺寸档引用；Asset Kind、Component 和 Plugin 在自己的定义里说用哪一个。颜色只由所在控件的状态或它表达的状态决定，不按类型上色。
_Avoid_: Glyph（专指文字字形）, Symbol, Sprite（Sprite 是游戏里的 2D 图像）

**Theme**:
一套有 id 的 Theme Seeds 加可选的逐 Token 颜色覆盖，Editor 由它推导出全部颜色 Token；有内置的，也有用户写在配置目录里的。
_Avoid_: Skin, Color scheme, Palette

**Theme Seeds**:
一个 Theme 的五个输入：明暗模式、中性色的色相与彩度、强调色、视口高亮色、对比度。
_Avoid_: Base colors, Theme parameters

**Density**:
决定控件高度与内边距的 User Preference，分 Default 与 Compact 两档；与 Theme 无关。
_Avoid_: Compact mode, Size preset, Zoom

**Layout**:
Panel 在 Dock 中的排列；当前的按 Project 存在本机，命名的存在用户级。
_Avoid_: Workspace, Perspective

**Named Layout**:
以名字保存、在任何 Project 里都能应用的 Layout；内置的叫预设，随 Editor 版本提供，用户的存在用户配置目录。
_Avoid_: Saved workspace, Layout preset（预设只指内置的那些）

**Keymap**:
Editor Command 到组合键的绑定：命令自带默认值，用户可以按命令整条替换。
_Avoid_: Keybindings, Shortcuts config, Hotkeys

**User Preferences**:
跟着用户、不属于任何 Project 的 Editor 设置：Theme、Density、语言、Keymap、Named Layout 与用户自己的 Theme 文件。
_Avoid_: Editor settings（容易和 Project 的设置混淆）, Config

**Viewport**:
Editor 视口 Panel 里的一格，用编辑器相机显示一个 App 的一个 Window：Edit 时是 Edit App 的 Window，各有相机预设和 View Mode；Play 时只有一格，显示 Play App。视口命令作用于焦点格。
_Avoid_: View, Window, Split, Pane

**Timeline**:
Editor 中预览和编辑 Animation Clip 的 Panel：选择 Clip、拖动或播放时间、每个 Channel 一条轨道显示关键帧；移动、删除、添加 `.anim` 文件里的关键帧（每次手势一个 Undo Group）；Edit Mode 下播放头驱动 Pose Preview，Play 时播放头跟随 Play App 的 Animation Player，`.anim` 文件仍可编辑（资产是文件，不属于被 Play 的 World），写 Edit App 的 World 的操作（加 Animation Player、指定 Clip、转为可编辑）要等停止。
_Avoid_: Dopesheet（那只是其中一部分）, Sequencer, Animation window

**Linked Asset Session**:
图编辑 Panel（Animation Graph、VFX）正在编辑的那份资产及其状态：它跟随 Active Entity 打开该 Entity 关联的资产，直到用户亲手打开另一份；资产改名时跟着改名；每个 Project 各自记住最近打开的资产，以及每份资产的视图和节点位置。Timeline 也跟随 Active Entity，但只在 Animation Player 的 Clip 之间挑选，不打开关联资产。
_Avoid_: Auto-link mode, Follow mode, Linked document

**Render State Lease**:
Editor 里一个持有者（某个 Panel 或拖放）对某个 App 的一份渲染侧状态的独占持有，按范围分三种：Window lease 管一个 Window 的存在、启停、尺寸、View Override、View Mode、Ground Grid 与 Screen Message 的版面；layer lease 管一个 Highlight 或 Debug Draw 图层和它画在哪些 Window 上；App lease 管整个 App 的 Render Hiding。同一份状态只能有一个持有者；App 被替换后，持有者的状态会重新送到新的 App。
_Avoid_: Sync, Sync key, Render state cache

**Game View**:
Editor 中显示 Play App 主画面的 Panel，按所选的尺寸（自由、宽高比或固定分辨率）和缩放呈现；它不点选，焦点在它上面时按键留给游戏。几名玩家一起运行时，它分成几块，每名玩家的 Play App 一块。
_Avoid_: Game window, Game panel, Play view

**Past Step**:
暂停的 Play App 从 Step History 里重新显示的一步。画面、层级和 Inspector 都是那一步的值，这时不能修改；粒子、声音、全局光照和游戏界面仍是现在的样子。
_Avoid_: Replay（那是用录制重新运行）, Undo（撤销改的是文档）, Frame

**Step History**:
Play App 最近若干步之后的 World，由 Editor 保存，最多 256 MB。派生自运行过程，不进 World Hash；发布的游戏没有它。
_Avoid_: Snapshot list, Undo history

**World Image**:
World 在一步之后的状态。没有变化的部分与上一步的共用，World 可以换上它显示，再逐位换回来。
_Avoid_: Snapshot, Save, Copy

**Continuing**:
从头重新运行游戏直到一个 Past Step，再由新的 App 从那里往下走。途中核对 World Hash，不同就停下并保留原来的 App。
_Avoid_: Rewind（单说“倒带”只指查看）, Rollback, Load

**Asset Browser**:
Editor 中按目录浏览 Project 的资产与代码的 Panel；在其中选中的 Asset 由 Inspector 检视。
_Avoid_: Content Browser, Project panel, Asset panel

**Start Screen**:
没有打开 Project 时 Editor 窗口显示的整窗界面：从 Project Template 或 Example 新建、打开目录、列出最近的 Project。
_Avoid_: Welcome page, Launcher, Project Manager, Hub

**Profiler**:
Editor 中查看一个 App 录下的帧的 Panel：最近一段帧的 CPU 与 GPU 时间柱状图，以及所选那一帧按 Schedule 的 CPU 耗时和按 Pass 的 GPU 耗时。取决于机器，不进 World Hash。
_Avoid_: Timeline（那是动画 Panel）, Trace（Trace 指空间查询）, Performance monitor

**Editor Command**:
Editor 命令注册表里的一项操作，有固定的 id；菜单、按钮、右键菜单、快捷键和 Command Palette 都由它生成，并经同一个入口运行。它不是 ECS 的 Commands。
_Avoid_: Action, Command（Commands 是 ECS 概念）, Menu item, Shortcut

**Message Catalog**:
Editor 界面文案的类型化来源：每种界面语言一份，en-US 是源，其他语言必须逐条对应；Editor 显示给人看的每段自写文字都取自它。
_Avoid_: String table, Resource bundle, Translation file, Localization strings

**Command Palette**:
按标题、所在菜单或 id 搜索并运行可见 Editor Command 的弹出列表。
_Avoid_: Quick open, Command bar, Omnibox, Launcher

**Quick Pick**:
Editor Command 向用户要一个选项时弹出的可搜索列表，与 Command Palette 是同一个浮层，列的是选项而不是命令（主题、Layout、Scene、父项）。
_Avoid_: Picker, Chooser, Selector dialog

**When Clause**:
写在 Editor Command 上的条件表达式，按 Editor 当前的界面状态（焦点所在的 Panel、是否在编辑文本、Play 状态、选择数量）决定它的 Shortcut 是否生效、是否出现在 Command Palette；它不决定命令能否运行。
_Avoid_: Context condition, Keybinding scope, Precondition

**Scrub**:
在数值字段的标签或本体上按住横向拖动来连续改值的手势。
_Avoid_: Drag number, Slide, Ladder

**Drop Recipe**:
把某一类 Asset 拖进视口或 Hierarchy 时，Editor 据以生成 Entity 或改写被落下的 Entity 的规则。
_Avoid_: Spawn template, Prefab, Drop handler

**Status Receipt**:
命令完成后写在状态栏里、几秒后消失的一句过去时回执，用于效果在屏幕上看不见的操作。
_Avoid_: Toast, Notification, Status message

**Toast**:
Editor 右下角浮出的短消息卡片，只用于失败、必须知道的后台结果和需要用户选择的事；成功的操作不弹 Toast。
_Avoid_: Notification, Snackbar, Popup, Alert

**Field Hint**:
Component Schema 字段上给编辑客户端的显示提示，如颜色空间、滑条区间；不改变存储，也不参与校验。
_Avoid_: Attribute, Decorator, Annotation

### GPU 访问

**GPU Session**:
一个 `GPUDevice` 从创建到丢失的整段生命周期，连同创建时确定的 Capability Tier 与 Optional Feature；由 Host 提供的 GPU 入口创建，设备丢失后换一个新的 GPU Session。一个 App 的 GPU Session 按先后编号，这个序号叫 generation。
_Avoid_: RHI, GPU Context, Renderer backend, Device wrapper

**Shared Device**:
Host 自己创建并借给它所有 App 的 GPU Session 的那一个 `GPUDevice`；App 不销毁它，丢失后由 Host 换一个新的再借出。
_Avoid_: Global device, Editor device, Common GPU

**Session Setup**:
Plugin 登记的、从 GPU Session 造出渲染侧状态的一步；每个新 GPU Session 都按登记顺序把全部 Session Setup 重跑一遍，设备丢失后的整套重建就是这样完成的。它造出的状态归这个 GPU Session 所有：session 结束时（设备丢失或 App 释放）按逆序释放，先于 device。
_Avoid_: Device-lost handler, Reinit hook

**Capability Tier**:
概括当前设备能用哪些 GPU-driven 手段的粗粒度等级（T0、T1、T2），在一个 GPU Session 内不变。
_Avoid_: Quality level, Graphics preset, Feature level

**Optional Feature**:
Pass 在存在时可以利用、但不改变 Capability Tier 的 WebGPU feature，例如 subgroups、shader-f16、timestamp-query。
_Avoid_: Extension, Enhancement tier

### Render Graph

**Render Graph**:
一帧 GPU 工作的描述：要跑哪些 Pass、它们读写哪些 Graph Resource；每帧重建。
_Avoid_: Frame graph, Render node graph

**Advancing Frame**:
接着上一帧往下走的一帧：它写下的 history 由下一帧读取。每个 Step 最多一帧；Redraw 和画 World 的 Capture 重画最后一个 Advancing Frame，读它读过的 history，自己写的 history 一律丢弃。
_Avoid_: Real frame, Committed frame

**Window Frame**:
画给 Window 呈现的一帧：一个 Advancing Frame，或一次 Redraw。Graph Snapshot 与 Frame Stats 记录的都是 Window Frame。
_Avoid_: Main frame, Real frame

**Capture**:
Window Frame 之外、为读回而画的一次渲染，例如截图、拾取、反射探针的一个面和缩略图。它什么都不留下：Window Frame 的 Graph Snapshot 与 Frame Stats 都不变；它也不画、不复制任何 Image Target，所画的 View 采样到的 Image Target 就是上一个 Window Frame 留下的样子。
_Avoid_: Offscreen render, Readback frame, Snapshot（留给 Graph Snapshot）

**Pass**:
Render Graph 里的一个 GPU 工作单元，类型为 raster、compute、copy 或 external（交给宿主的原生代码，例如原生超分）之一，并声明它读写的 Graph Resource。
_Avoid_: Node, Render pass（留给 WebGPU 的同名对象）, Subpass

**Graph Resource**:
Pass 通过不透明句柄引用的纹理或 buffer；分为 transient（只活在本帧、归 Render Graph 管）、imported（归图外部管）和 history（从上一个 Advancing Frame 带过来）三种。
_Avoid_: Slot, Render target（泛指时）, Attachment

**Graph Output**:
本帧必须产出的 Graph Resource，例如要呈现的图像或 history 资源；对任何 Graph Output 都没有贡献的 Pass 会被剔除。
_Avoid_: Sink, Root, Final target

**Published Resource**:
Render Feature 以稳定名字公开的 Graph Resource，供其他 Render Feature 读写。
_Avoid_: Blackboard entry, Global texture, Shared slot

**Render Feature**:
有 id、可被替换或停用的 Pass 与资源贡献者，由 Plugin 注册；引擎自带的渲染和第三方渲染都是 Render Feature。它自己说明站在画面的哪一步（Scene Point），以及是否属于每一幅 3D 或 2D 画面。
_Avoid_: Renderer feature, Render plugin, Render module

**Scene Point**:
一幅 Scene 画面依次经过的步骤之一，例如表面画完之后、透明物体之前、超分之前、色调映射之后；Render Feature 用它说明自己何时运行，与哪条 Render Path 无关。
_Avoid_: Render stage, Render pass event, Injection point

**Render Path**:
一个 View 运行的一组 Render Feature：它写明的，加上属于这一种画面的全部；Forward+ 和 Deferred 是两条不同的 Render Path。它自己说明画的是 3D 的 Scene、2D 的 Scene 还是界面，游戏自己的也一样。
_Avoid_: Render pipeline（与 GPU pipeline 对象撞名）, Renderer, Rendering mode

**View**:
从一个相机向一个目标的一次渲染，运行一条 Render Path。
_Avoid_: Viewport, Render target, Camera（相机是 ECS 实体，View 是它的那次渲染）

**Scene View**:
玩家看 Scene 的那个 View，同一时刻最多一个：3D 的先于 2D 的，再是 Window `main` 里的，然后是别的 Window，最后才是 Image Target；界面不算。围着玩家算的东西都以它为准，例如实时全局光照、Volume 的混合和让开的草。View Override 顶替相机时它就是被顶替的那个。
_Avoid_: Main view, Primary view, Active camera

**Window**:
App 呈现画面的一个目标，按 Window Id 区分，`main` 是 App 启动时就有的那个；可以由 Host 交给页面上的 canvas、原生窗口或 Window Texture，也可以只是渲染侧自己的纹理。
_Avoid_: Viewport, Surface, Canvas, Render target

**Window Texture**:
Host 在 Shared Device 上为一个 App 的一个 Window 分配的呈现纹理，Editor App 把它当图像直接画进自己的界面，不回读、不传帧。
_Avoid_: Render texture, Viewport texture, Shared texture, Frame stream

**Graph Snapshot**:
一次编译后 Render Graph 的可序列化记录：Pass、Graph Resource、执行顺序、剔除结果与逐 Pass 统计。
_Avoid_: Frame capture, Graph dump, Debug view

**Frame Stats**:
渲染侧最近 1 秒 Window Frame 的统计，包括完成帧率、请求帧率、在途帧数和整帧 GPU 时间。取决于机器，不进 World Hash，也不进 Graph Snapshot。
_Avoid_: Perf counters（那是确定性计数）, Profile

**GPU Frame Profile**:
一个 Window Frame 的 GPU 计时：整帧 GPU 时间，开启逐 Pass 计时时还有每个 raster 和 compute Pass 的起点与耗时。按 Step Number 对应 Step Profile，比它晚到。取决于机器，不进 Graph Snapshot。
_Avoid_: Frame Stats（那是 1 秒窗口的统计）, GPU trace（Trace 指空间查询）

### GPU-driven 渲染

**Shading Model**:
材质把表面属性和各项光照分量变成颜色的光照模型，例如 PBR、Toon、Unlit；同一帧、同一 Render Path 里可以混用。由一份 Material Schema 和一组签名固定的着色函数构成，以带命名空间的注册名加版本号标识。
_Avoid_: Lighting model, Shader type, Material type

**Scene Lighting**:
App 的 Mesh、粒子和 GI 探针共用的光照：一个太阳方向光加天空与地面的半球环境光。是不属于状态的 Resource，存在于 GPU Session 之外：设备丢失后保留，不进 World Hash 和 Scene；游戏插入自己的一份来替换默认光照。
_Avoid_: Light Component, Environment, Sky

**Material**:
一个 Shading Model 加上符合其 Material Schema 的参数、纹理引用和 Render State 构成的资产数据；可序列化，不包含着色器代码。
_Avoid_: Shader, Material instance, Effect

**Material Schema**:
Shading Model 对 Material 参数的声明：每个参数的名字、类型、默认值和取值范围；是参数的 GPU 布局、着色器里的参数结构和 JSON Schema 的唯一来源。
_Avoid_: Material layout, Property block, Uniform layout, Parameter struct

**Shading Model Part**:
Shading Model 里只有用到它的 Material 才编译的一段，例如 `icicle.pbr` 的清漆或透射。它声明哪些参数属于自己；Material 把其中一个改离默认值就用到了它。
_Avoid_: Feature flag, Switch（那是 Material 显式拨的开关）, Keyword

**Clear Coat**:
盖在 PBR 表面上的一层透明漆，自己反射光，可以有自己的法线；下面的表面只得到它放过的光。Decal 在它下面。
_Avoid_: Varnish, Second specular, Lacquer

**Sheen**:
布料表面短绒的光泽，从侧面看最亮。
_Avoid_: Fuzz, Velvet, Rim light

**Transmission**:
光穿过 Material 的比例。看过去是背后的画面，按折射率和厚度弯折、按粗糙度模糊、按厚度染色；只对 `blend` 的 Material 有效。
_Avoid_: Transparency（alpha 是覆盖多少，不是透过多少）, Opacity, Refraction（那只是弯折）

**Render State**:
Material 里会改变 GPU 固定功能状态的那几项，例如 alpha 模式和是否双面；它和 Shading Model 一起决定 Material 落入哪个 Draw Bucket。
_Avoid_: Pipeline state, Material flags, Blend mode（泛指时）

**Material Table**:
GPU 上存放所有 Material 记录的共享存储；一个 Material 在生命周期里占同一个槽位。
_Avoid_: Material buffer, Uniform buffer, Material array

**Material Pass**:
按 Draw Bucket 绘制 Material 的一类 Pass，例如 prepass、阴影、不透明和描边；它给出调用 Shading Model 的入口着色器和固定功能状态，并决定哪些 Material 参加，例如只接纳实现了它所要求的可选着色函数的 Shading Model。
_Avoid_: Phase, Light mode, Shader pass, Render queue

**Geometry Pool**:
所有网格（包括形变后的网格）在 GPU 上的共享常驻存储，网格只以偏移引用其中的数据。
_Avoid_: Mega buffer, Vertex buffer, Mesh buffer

**Cluster**:
网格切出的三角形块，三角形数有固定上限，是 GPU-driven 绘制的最小单位。
_Avoid_: Meshlet, Chunk（留给 ECS）, Submesh

**Instance Pool**:
GPU 上每个可渲染实例一条记录的共享存储；一个实例在整个生命周期里占同一个槽位，并且属于一个 Entity：要么是它的网格，要么是它另外带着的东西，比如一块地上的草、一片水的水面。
_Avoid_: Instance buffer, Object buffer, Scene buffer

**Draw Bucket**:
一组共用同一 GPU pipeline 和绑定、由一次间接 draw 画完的可见 Cluster；Draw Bucket 的数量只取决于 Material Pass、Shading Model（含其 Shader Variant）和 Render State 的组合，与物体和 Material 的数量无关。
_Avoid_: Batch, Bin, Draw call, Phase item

**Texture Handle**:
Material 或 Sprite 引用一张纹理（或其中一块矩形区域）用的间接句柄，不直接指向某个 `GPUTexture`；它在不同 Capability Tier 下解析成不同的绑定方式。
_Avoid_: Texture ID, Bindless index, Texture slot

### 虚拟几何体

**Virtual Geometry**:
以多级 Cluster DAG 与屏幕空间误差自适应切面驱动的高细节网格渲染方式，让几何细节随视角距离无缝切换。
_Avoid_: Nanite（那是 UE5 的专有实现名）, Meshlet LOD, Micro-polygon

**Cluster DAG**:
同一 Section 各细节层级 Cluster 构成的有向无环图；相邻组在简化时锁定共享边界，使任意屏幕误差阈值都能切出无缝且无重画的可见 Cluster 集合。
_Avoid_: LOD tree, Meshlet hierarchy, Cluster graph

**Deferred**:
先看清每个像素上是哪个三角形、再统一着色的 Render Path（`icicle.deferred`），中文界面叫“延迟渲染”；看清的结果记在 Visibility Buffer 里。
_Avoid_: 可见性缓冲（那是它用的一张缓冲，不是这条路径）

**Visibility Buffer**:
Deferred 路径的一张整数缓冲，记着每个像素上可见的 Cluster 与三角形编号；着色时再按 Shading Model 由它重建顶点属性。
_Avoid_: VisBuffer（缩写只用于代码）, G-Buffer（那是存材质属性的）

**HZB**:
对场景深度按 2 的幂逐级保守归约得到的层级深度金字塔（Reversed-Z 下取最小值），用于 GPU 遮挡剔除与两阶段补画。
_Avoid_: Hi-Z, Depth pyramid, Occlusion mipmap

**Geometry Page**:
虚拟几何体在烘焙期按简化组原子化、粗到细切分出的按需流式几何块；Page 0 为常驻根页，Page 1..N 作为独立 chunk 存放，运行时由 GPU 切面反馈驱动按需挂载，并在超出 Residency Budget 时按 LRU 自底向上逐出非根叶页。
_Avoid_: Geometry chunk, Nanite page, Streaming tile

### 粒子与特效

**VFX Effect**:
以 `.vfx` 文件编写的复合粒子特效资产，包含一组有序的 Emitter，其中靠后的 Emitter 可由靠前 Emitter 的死亡或碰撞事件触发。
_Avoid_: Particle asset, Niagara system, Effect preset

**Emitter**:
VFX Effect 中按自身发射、形状、初始化、更新与渲染配置驱动一组 GPU 粒子的独立单元。
_Avoid_: Spawner, Particle layer, Particle channel

**Particle System**:
挂在 Entity 上、引用一份 VFX Effect 并以确定性时钟控制播放、循环、倍率与随机种子的 Component。发射多少由它的时刻决定，与画了几次无关；要当场多发一些，就发 `icicle.EmitParticles` 消息。
_Avoid_: Particle emitter（Emitter 是资产内的单元）, VFX component, Particle controller

**Particle Force Field**:
挂在场景 Entity 上、在全局或局部形状范围内对 GPU 粒子施加风、吸引、排斥、旋涡或湍流加速度的 Component。
_Avoid_: Wind zone, Force volume, Particle effector

### 实时全局光照

**Mesh SDF**:
导入或烘焙阶段为网格生成的局部空间 3D 符号距离场，体素同时记录到表面的有符号距离与最近表面 UV。
_Avoid_: Distance field mesh, Local SDF, Mesh distance volume

**Global SDF**:
围绕相机按多级联滚动合成的场景级 3D 符号距离场，供实时 GI 光线步进与 GPU 粒子世界碰撞共享。
_Avoid_: World SDF, Scene SDF, Global distance field

**Surface Voxel Cache**:
与 Global SDF 同位的 3D 级联表面属性缓存，在体素注入时采样最近表面的反照率、粗糙度与自发光，供 GI 击中点求值光照。
_Avoid_: Surface atlas（那是 2D 卡片图集）, Radiance cache, G-Buffer volume

**DDGI Probe Cascade**:
围绕相机按多级联环形滚动的动态漫反射全局光照探针网格，每个探针以八面体图集记录经滞后滤波的辐照度与可见性距离矩。
_Avoid_: Light probe, Irradiance volume, GI grid

**GI Near Field**:
像素周围一个半探针间距以内、由锥体在 Global SDF 中求得的遮挡与遮挡物反照率，补出 DDGI Probe Cascade 分辨不了的接触阴影与墙角色溢。
_Avoid_: Ambient occlusion（它还含反照率）, SSAO, Contact shadow

### 二次元（NPR）

**Hull Outline**:
把网格沿 Outline Normal 外扩、只画背面得到的外轮廓线；它是逐 Material 绘制的几何，不是后处理。
_Avoid_: Outline pass, Back-face outline, Silhouette（泛指轮廓）

**Outline Normal**:
网格为 Hull Outline 外扩另存的一套平滑法线：同一位置上的顶点共用一个方向，硬边处的外壳因此不会裂开。
_Avoid_: Smooth normal, Baked normal, Outline vector

**Face Shadow Map**:
脸部 Material 上的阈值图：每个纹素记录光从哪个水平角度起照亮这里。目前只存储和校验，还不参与着色。
_Avoid_: SDF face shadow, Face ramp, Face lightmap

### 着色器

**Shader Library**:
一组可被 import 的着色器模块，以 C# 的 `ShaderLibrary` 写在程序集里；引擎、Shading Model 和第三方 Render Feature 的着色器代码都组织成 Shader Library。
_Avoid_: Shader chunk, Shader include, Shader package

**Deform**:
Shading Model 的可选函数，在世界里移动网格的顶点，水面的浪和风里的草都靠它；`DeformReach` 说明最多移动几米。它与 Deformer 无关：那是骨骼和形态键的变形。
_Avoid_: Vertex shader, Displacement, World position offset

**Shader Variant**:
同一份着色器源码在一组编译条件下得到的一份具体着色器；条件只来自 Capability Tier、Optional Feature、Material Pass、Render State、Shading Model 声明的有限开关和 Material 用到的 Shading Model Part。
_Avoid_: Permutation, Keyword combination, Shader instance

### 空间与相机

**Terrain**（`icicle.Terrain`）:
有山有谷的地面，用视口里的笔刷画。`.terrain` 存每米一个高度；它的 Entity 可以移动，不能转也不能缩放。整块地都在，不随相机流送。
_Avoid_: Landscape, Heightmap, Terrain patch, Ground mesh

**Plants**（`icicle.Plants`）:
长在同一个 Entity 的 Terrain 上的草、花、灌木和树。`.plants` 列出种类，并存每平方米刷得多密；位置由种类的名字和格子算出。没有树干的只画在相机附近，不属于世界；有树干的（Plant Trunk）每棵是一个 Entity，能撞上。
_Avoid_: Foliage, Vegetation, Grass layer, Scatter

**Water**（`icicle.Water`）:
装满水的盒子，顶上有浪；和 `icicle.Volume` 在同一个 Entity 上。海、湖、池塘都是它。刚体在里面按密度浮沉，角色能游泳。
_Avoid_: Ocean, Fluid, Liquid

**Follow Camera**
带 `icicle.FollowCamera` 的根 Camera：绕目标旋转，按半衰期平滑跟随，在物理插值后用球形扫掠缩短受遮挡的距离。跟随到哪里了记在 `icicle.FollowCameraState` 里，随 World 回退。

**Transform**:
Entity 相对父 Entity 的平移、旋转和缩放，2D 与 3D 共用同一个；世界单位是米。
_Avoid_: Transform2D, Position, Node2D

**GlobalTransform**:
由 Transform 沿 Hierarchy 传播得到的世界空间仿射变换，属于派生数据：两次 Step 之间的改动要到下一次传播才写进来，还没传播过的 Entity 是全零，运动中的 Rigid Body 是显示用的插值位姿。要问“这个 Entity 现在在哪”，用 `TransformMath.CurrentGlobalMatrix`，不直接读这个 Component。
_Avoid_: World matrix, Model matrix, Absolute transform

**Visibility**:
Entity 的状态，可以让它和它的后代都不画；不影响模拟、物理和动画。
_Avoid_: Active, Enabled

**Inherited Visibility**:
由 Visibility 沿 Hierarchy 推出的派生值；渲染只看它。
_Avoid_: Effective visibility, Visible in hierarchy

**Camera**:
产生 View 的 Entity：决定投影、渲染目标、在同一目标上的合成次序和所跑的 Render Path。
_Avoid_: Camera2D, Camera3D, Viewport

**Image Target**:
Camera 渲染的一张离屏图像，以编号区分，尺寸由渲染它的 Camera 给出；Material 以 `icicle.image:<编号>` 把它当作 Texture 采样，Sprite 以 `source: "image"` 和 `image` 直接采样它。
_Avoid_: Render texture, Offscreen target, Image

**Pixels Per Unit**:
一张 2D 图像的多少个纹素对应一米；决定 Sprite 的默认世界尺寸，也是像素对齐的基准。
_Avoid_: PPU（缩写只用于代码）, Pixel scale, Sprite scale

### 动画

**Joint**:
用来形变网格的 Entity，它的姿态就是它的 Transform；属于唯一一个 Skeleton，并在其中有一个序号。
_Avoid_: Bone（VRM 的 humanoid bone 是 Joint 的语义名字，不是另一种东西）, Node, Armature bone

**Skeleton**:
给一组 Joint 编号的 Entity；这组 Joint 的姿态作为一个整体交给 GPU。
_Avoid_: Armature, Rig, Skin

**Skin**:
Mesh 里把顶点绑到 Joint 上的那部分数据：每个顶点受哪几个 Joint 影响、各占多少权重，以及每个 Joint 的绑定姿态。
_Avoid_: Skinning data, Rig, Bind pose（只是其中一部分）

**Morph Target**:
Mesh 携带的一组逐顶点位移（连同法线的变化），按权重叠加到网格上；一个 Mesh 的所有 Morph Target 共用一组权重。
_Avoid_: Blend shape, Shape key, Morph

**Deformer**:
在剔除之前把实例形变后的顶点写进该实例专属顶点区的 Render Feature；蒙皮加 Morph Target 是引擎自带的那一个。
_Avoid_: Skinner, GPU skinning, Vertex animation

**Exclusive Region**:
Geometry Pool 里一个形变实例独占的一段顶点，只含会随形变变化的数据流（位置、法线与切线、Outline Normal）；Deformer 把形变结果写在这里，UV 和顶点色仍从源 Mesh 读。
_Avoid_: Deformed buffer, Skinned copy

**Joint Pool**:
GPU 上每帧由 Extract 写入的全部 Joint 世界变换，一个 Skeleton 的 Joint 按序号连续存放；Deformer 用它算蒙皮矩阵。
_Avoid_: Bone buffer, Skeleton buffer, Palette

**Animation Clip**:
随时间变化的一组 Channel，是一种 Asset；它只按 Target Id 指向目标，不认识具体的 Entity。从模型导入的 Clip 只读；`.anim` 文件（TOML，与 `animation.clip_channels` 读出的形状相同）是可写的 Clip。它还可以有至多一条 Root Track。
_Avoid_: Animation, Motion, Action, Track

**Root Track**:
Animation Clip 里与姿态分开存放的路程：每个关键帧的位移、转向和可选的高度，以米和弧度计。导入时从指定的节点取出，或者写在 `.anim` 的 `[root]` 表里；没有 Root Motion 的 Player 播放时动画停在原地。
_Avoid_: Root bone, Root curve, Trajectory

**Root Motion**:
让角色按它正在播放的 Root Track 走路的 Component：移动它自己的 Transform，或者交给 Character Controller 去走，这时照样会被墙挡住。
_Avoid_: Root animation, In-place animation, Motion extraction

**Channel**:
Animation Clip 里驱动一个 Animation Target 的一个属性的关键帧曲线。
_Avoid_: Track, Curve, Sampler（glTF 的叫法）

**Property Path**:
Channel 所驱动的属性：Transform 的平移、旋转或缩放，Morph Target 权重，或者任一可动画 Component 的某个字段。
_Avoid_: Binding path, Attribute path, Animation pointer

**Animation Target**:
可以被 Animation Clip 驱动的 Entity，以 Target Id 标识；Target Id 由它在导入场景中的名字路径得出，所以同一套骨架可以共用不同来源的 Animation Clip。
_Avoid_: Animated node, Binding, Bone target

**Animation Player**:
挂在 Entity 上、同时以各自的时间、速度和权重播放少量 Animation Clip 的 Component；它驱动绑定到它的 Animation Target。
_Avoid_: Animator, Mixer, State machine（状态机由 Animation Controller 承担）

**Animation Graph**:
声明参数、状态（单个 Animation Clip 或 1D/2D 混合树）与确定性过渡条件的动画状态机 Asset。
_Avoid_: Animator controller, Blend tree asset, State machine graph

**Animation Controller**:
挂在 Entity 上、持有 Animation Graph 引用、当前状态、过渡进度与参数值的 Component；首次求值前没有设置过的参数取 Animation Graph 里的默认值，设置成 0 的参数就是 0；它按确定性规则驱动同一个 Entity 上的 Animation Player。
_Avoid_: Animator, State machine component, Animation player（那是底层的片段播放组件）

**Animation Layer**:
Animation Graph 中叠加在基础层之上的独立动画状态机与播放槽（最多 3 个叠加层），按层权重以覆盖（override）或叠加（additive，相对 `t = 0` 参考姿态）方式混合到目标属性上。
_Avoid_: Anim track, Blend layer, Sub-state machine

**Avatar Mask**:
绑定在 Animation Layer 上的目标过滤规则（include/exclude 路径通配与 Target Id 精确哈希匹配），限定该层只作用于匹配的 Animation Target。
_Avoid_: Bone mask, Joint filter, Skeleton mask

**Animation Event**:
嵌入 Animation Clip 时间轴上的确定性定时通知；当有效播放槽的时间区间跨过事件时刻时，引擎发出 `icicle.AnimationEvent` Message，不漏发也不重发。
_Avoid_: Anim notify, Keyframe callback, Timeline trigger

**Pose Preview**:
Edit Mode 里写进所选 Scene Instance 派生子树的临时姿态，分两层：Animation Clip 在某一秒的采样，以及 VRM Expression 的预览权重。每个 App 至多一个；结束时还原它写过、之后没有被改写的字段项；不经过 Animation Player，也不进 Scene 和 Undo。
_Avoid_: Scrubbing, Preview mode, Animation preview player

**Pose Modifier**:
在 Transform 传播之后、根据世界空间姿态改写 Joint 局部姿态的 System，例如 Look At、Spring Bone、IK；它改完要让受影响子树的 GlobalTransform 重新一致。
_Avoid_: Constraint, Animation post-process, IK solver（只是其中一种）

**IK**:
逆向运动学 Pose Modifier，按目标点与可选极向量反解 Joint 旋转并保持骨骼长度与子树一致；内置双节解析（Two-Bone IK）、多节链式迭代（FABRIK）与基于物理射线检测的足部贴地（Foot IK）。
_Avoid_: Inverse kinematics constraint, Bone solver, Limb rig

**Expression**:
VRM 角色一个有名字的表情（预设或自定义），它的权重映射成若干 Morph Target 权重和 Material 参数的变化。
_Avoid_: BlendShape（VRM 0.x 的叫法）, Emotion, Face preset

**Look At**:
VRM 角色的视线：按目标相对头部的方向转动眼睛 Joint，或者改为驱动对应的 Expression。
_Avoid_: Eye tracking, Gaze IK, Aim constraint

**Spring Bone**:
VRM 的二次运动：一串 Joint 按刚度、重力、阻力和自带的碰撞体做简化模拟，用于头发、裙摆和饰物；它不属于物理 Backend。
_Avoid_: Dynamic bone, Jiggle bone, Cloth, Soft body

### 2D

**Sprite**:
挂在 Entity 上、用一块 Texture Handle 区域画成的一个矩形，是 2D 内容的基本单位；瓦片和字形在绘制时也是 Sprite。
_Avoid_: Quad, Image, Billboard（Billboard 是 Sprite 的一种朝向方式）

**Sprite Pool**:
GPU 上每个要画的 Sprite 一条记录的共享存储；一个 Entity 在生命周期内占同一段槽位。
_Avoid_: Sprite batch, Sprite buffer, Instance Pool（那是 3D 网格实例的）

**Sort Key**:
决定 2D Render Path 里绘制先后的 64 位值，由 Sorting Layer、层内次序和 Sort Axis 上的投影组成；与相机无关，也不是深度。
_Avoid_: Z-order, Z-index, Depth, Render queue

**Sorting Layer**:
有名字、有先后的绘制层，是 Sort Key 里优先级最高的部分，并规定该层的 Sort Axis。
_Avoid_: Canvas layer, Z layer, Render layer（Render layer 指相机可见性掩码）

**Sort Axis**:
一个 Sorting Layer 内用来比较前后的世界方向：位置在它上面的投影决定同次序物体的先后，例如按 z、按 y（俯视）或等距斜轴。
_Avoid_: Y-sort（只是 Sort Axis 的一种取值）, Custom axis, Depth axis

**Tile Set 与 Tile Map**
`.tileset` 把正整数编号映射到图集矩形和碰撞标记。`.tilemap` 以 16×16 格为一块，分层保存正交地图。零表示空白。`icicle.TileMapInstance` 把一张地图放进 World：引擎为活动区域里的每一块生成 Sprite 和 Collider，它们是派生的，随 Step 回退。

**Sprite Frame**
引用 Tile Set 中的一格，配有持续时间和可选事件。通过 `SpriteFrames.Clip` 转换成 Animation Clip。矩形作为一个完整的值参与阶梯采样和状态切换。

### 物理

**Physics World**:
物理 Backend 根据 Rigid Body 和 Collider 建出的模拟状态，只在 App Thread 上；它是派生数据，不属于 World，不进 World Hash 和 Scene。
_Avoid_: Physics scene, Space, Simulation, PhysicsSystem（Jolt 里的同名类）

**Rigid Body**:
由物理 Backend 模拟的 Entity，种类是 static（不动）、dynamic（由模拟驱动）或 kinematic（由 gameplay 驱动，会推开别人但自己不受力）之一；2D 和 3D 各有一套组件。
_Avoid_: Physics object, Actor, Body（单独使用时）

**Collider**:
Rigid Body 用来碰撞的形状，连同它的表面属性（摩擦、弹性、密度）和 Collision Layers。尺寸跟随 Transform 的缩放：盒子逐轴，凸包逐顶点，球取最大轴，胶囊和圆柱的半径取 X 与 Z 中较大的，2D 只用 X 与 Y；运行中改缩放会重建刚体。NavMesh 用同一个形状烘焙，没有进入 Physics World 的 Collider（例如有父级，或属于关闭的 `BlockingVolume`）也不进 NavMesh。
_Avoid_: Shape（形状只是 Collider 的一部分）, Hitbox, Fixture

**Sensor**:
只报告重叠开始与结束、不产生碰撞响应的 Collider。
_Avoid_: Trigger, Area, Ghost

**Collision Layers**:
Collider 的成员位和过滤位；两个 Collider 都在对方的过滤位里时才会交互。与 Sorting Layer 无关。
_Avoid_: Collision group, Physics layer, Category

**Physics Step**:
在一次 fixed update 迭代里把 Physics World 推进一个固定步长；前后各有一次 ECS 与 Physics World 之间的同步。
_Avoid_: Physics tick, Simulate, Physics update

**Teleport**:
gameplay 或 agent 对 Rigid Body 或角色位姿所做的直接改写；它在下一次 Physics Step 之前原样生效，不经过模拟。kinematic Rigid Body 的 Transform 是移动目标，只有显式请求才算 Teleport。角色被 Teleport 时，Backend 持有的速度（下落速度与 Volume 动量）清零；dynamic Rigid Body 保留速度。
_Avoid_: Warp, Set position, Reset

**Physics Query**:
对 Physics World 的射线、形状扫掠或重叠查询；看到的是最近一次 Physics Step 之后的状态，结果顺序确定。
_Avoid_: Scene query, Raycast（只是其中一种）, Trace

**Physics Interpolation**:
在前后两次 Physics Step 的位姿之间、按 fixed update 剩余时间插出的显示用位姿；只改 GlobalTransform，不改 Transform，不影响 World Hash。
_Avoid_: Smoothing, Extrapolation, Render transform

**Ragdoll**:
由物理带动关节的人物，是放在 Animation Player 上的 Component。打开 `limp` 时瘫软，关闭后从躺着的姿态过渡回动画。
_Avoid_: Physical animation, Active ragdoll（带动力、会自己站稳的那种，引擎没有）

**Ragdoll Part**:
一个 Joint 在人物瘫软时的胶囊体、质量和转动限制，挂在上方最近的另一个 Ragdoll Part 上。
_Avoid_: Bone collider, Limb body

**Limp**:
人物的姿态由物理决定、而不是由动画决定的状态。
_Avoid_: Dead, Knocked out（那是游戏的说法）

### 资产

**Asset**:
由 Asset Id 标识的共享数据，来自作者资产文件，或从源文件导入，例如 Mesh、Texture、Material、Scene；它被实体引用，但不属于 World 的状态。
_Avoid_: Resource（Resource 是 ECS 的全局单例）, Content, File

**Asset Kind**:
Asset 的种类，以带命名空间的注册名加版本号标识，决定这种 Asset 的数据形状和驻留方式。
_Avoid_: Asset type, Resource type, Loader

**Asset Look**:
Asset Kind 或 Importer 声明的类型外观：名字、Icon Name 与一个资产类型色；Editor 用它把资产的类型显示给人看，不显示文件后缀。
_Avoid_: Asset color, Thumbnail（那是某个 Asset 自己的画面）, File icon

**Asset Name**:
Asset 给人看的名字：文件的主名（不含后缀），源文件导入出的某一个 Asset 再加上它自己的名字（`props › Box`）；它不唯一，总与类型一起出现，从不用来指向 Asset。
_Avoid_: File name, Display name, 把名字当身份

**Authored Asset**:
引擎定义格式、由人和 agent 直接编写的 Asset 文件，例如 Scene、Material；它没有 Importer，由 Asset Kind 直接读取，文件名结尾（如 `.material`）由该 Asset Kind 认领。
_Avoid_: Native asset, Engine file, Resource file, Prefab

**Script**:
Project 代码目录里的一个 C#（`.cs`）源文件，是 Asset；Game 是其中一个。组件与 System 以注册名为身份，不以它为身份。
_Avoid_: Code file, Module, Behaviour, 把挂在 Entity 上的东西叫 Script

**Shader**:
Project 代码目录里的一个 WESL 或 WGSL 文件，是 Asset。
_Avoid_: Shader Asset, Material shader, 把 Shading Model 叫 Shader

**Source File**:
由 Importer 认领的外部格式文件，例如 glTF、PNG；它连同 Import Settings 是导入产物的事实来源。
_Avoid_: Raw asset, Original, Input file

**Asset Id**:
Asset 文件的持久身份：10 位的短串，写在作者资产或 Import Settings 的第一行，或代码旁的 `.uid` 文件里；移动和改名不改变它，每个文件一个。
_Avoid_: GUID, UUID, UID, Asset GUID, Asset Key

**Asset Reference**:
指向一个 Asset 的文本 `<Asset Kind>:<Asset Id>`，可带 `#` 后的名字指向同一源文件导入出的某一个 Asset；引擎写出的文件和协议结果只用它。
_Avoid_: Asset link, Asset URL, Asset pointer

**Asset Path**:
Asset 文件的地址：从 Project 根目录算起的路径，可带 `#` 后的名字；代码和协议参数里可以代替 Asset Id 书写，随文件移动而变。内置资产（`@<Namespace>/…`）的路径固定，就是它的身份。
_Avoid_: URL, File name, 把路径当身份

**Asset Index**:
Asset Id 与 Asset Path 的双向对照，由各 Asset Source 的文件得出，不是事实来源。
_Avoid_: Asset registry, Asset database, GUID map

**Asset Handle**:
组件字段里引用 Asset 的数值，只在一次运行内有效；持久化时换回 Asset Reference。
_Avoid_: Asset Id（那是文件里的持久身份）, Asset ref, Texture Handle（那是 GPU 侧的纹理引用）

**Anonymous Asset**:
代码直接创建、没有源文件的 Asset，引用写作 `<Asset Kind>:#<名字>`；和加载一样在下一次 Step 开头生效，再次创建时新数据原地替换旧数据。例如 VRM 实例按需克隆的 Material。World Hash 按内容计入它，与名字和 Handle 无关；Scene 把它内联成对象（Asset Kind 的 `inline` 给出，Material 就是 Material JSON），加载时以内容 hash 命名为 `#inline/<hash>`；种类没有 `inline` 时保存报错并给出字段路径。
_Avoid_: Runtime asset, Dynamic asset, Generated asset

**Asset Preview**:
不写文件、临时换给一个 Authored Asset 的数据；和加载一样在下一次 Step 开头生效，之后任何重新加载都以文件内容取代它。
_Avoid_: Draft, Live edit, Override, Dirty asset

**Asset Source**:
由 Host 提供、按 Asset Path 读取源文件字节的后端，可以另外支持写入、移动和变更通知；提供 Baked Data 的 Asset Source 让加载不运行 Importer。它区分"文件不存在"与"读取失败"：不存在等于没有这个文件，读取失败是错误。
_Avoid_: File system, VFS, Storage, Loader

**Importer**:
把一个源文件连同其依赖确定性地转换成一个或多个 Asset 的 Baked Data 的部件，以注册名加版本号标识。
_Avoid_: Loader, Converter, Processor, Asset pipeline

**Import Settings**:
某个源文件交给 Importer 的参数，与它的 Asset Id 一起存放在源文件旁；缺省的项取 Importer 声明的默认值。
_Avoid_: Meta file, Import options, Preset

**Baked Data**:
Importer 的输出，引擎可以直接驻留的 Asset 数据；它是随时可从源文件重建的缓存，不是事实来源。
_Avoid_: Cooked data, Processed asset, Artifact, Binary asset

**Import Cache**:
Project 内存放 Baked Data 的缓存，按 Import Key 判定是否仍然有效；删掉只会让加载变慢。
_Avoid_: Library, DDC, Imported folder

**Import Key**:
覆盖一次导入全部输入（Importer 与 Material Mapper 的版本、Import Settings、Baked Data 布局版本、读入的每个文件）的 hash，输入相同则导入结果相同。
_Avoid_: Fingerprint, Checksum, Cache key

**Asset Extraction**:
把一个导入出的 Asset 写成 Authored Asset 文件，并让引用改指这个文件，此后由作者维护；由 Inspection Method `asset.extract` 完成。
_Avoid_: Extract（那是渲染阶段）, Export, Unpack, Convert

**Bake**:
在发行前对除代码之外的每个 Asset 文件运行 Importer 或原样收下，按内容 SHA-256 去重后打包进带 64 位整数构建时间戳的 **Content Pack**（`content/base-<timestamp>.icpak`）。
_Avoid_: Build, Cook, Export, Compile

**Content Pack**:
不可变、自描述的合并资产包文件（`.icpak`）：由 40 字节固定小端包头（魔数 `ICPAK\0\0\x02`、正 64 位 `Int64` 构建时间戳 `buildTimestamp`、`Int64 payloadLength`、`Int32 tocLength`、`flags == 0`、`UInt32 headerCrc32` 与 `UInt32 fileCrc32`）、紧随包头的前置紧凑 UTF-8 JSON 资产目录（`icicle.contentPack@3`，含 `buildTimestamp`、`entries` [相对 `PayloadOffset` 的 0 基 `offset`/`length`]、`assets`、`ids`、可选 `chunks`/`assemblies`/`gameEntry`/`deleted`，基础包还有 `release`：发布时的 `[plugins]`、引擎版本、代码是否在包里、有没有字体、程序怎样找到内容包）以及按 SHA-256 字典序去重排列的原始载荷区组成。挂载时仅读取每个 `*.icpak` 的包头与前置资产列表并校验 `headerCrc32`（Web 端经 HTTP `Range` 拉取），绝不读取实际资产文件内容；完成全部包的列表汇总（高 64 位时间戳覆盖旧包、`deleted` 墓碑移除旧条目、重复时间戳 fail-closed 报错）生成单一 `ContentPackIndex` 汇总映射表后，引擎与游戏侧 API（`AssetStore` 与只读 `IHost.Files`）才在真正需要时按 O(1) 映射按需读取对应切片；整包完整性可通过流式 `fileCrc32` 校验。
_Avoid_: Loose blobs, Mutable archive, CASC database

**Asset Manifest**:
`icicle.assetManifest@1` 内存/JSON 索引视图（由多个 `Content Pack` 的 TOC 按 `buildTimestamp` 升序合并得出），把 Asset Path、Asset Id、内容 SHA-256 以及分离发布模式下的客户程序集（`assemblies`、`gameEntry`）映射到对应载荷。
_Avoid_: Bundle, Pak, Catalog

**Split Bundle**:
桌面端 `--profile split` 产出的发行包形态：引擎宿主以自包含 ReadyToRun 预编译，客户代码编为程序集（`<Name>.Game.dll` 及非引擎 `<ProjectReference>`）随资产统一合并写入 `content/base-<timestamp>.icpak`；Web 端不支持此形态（仅允许全量 AOT）。
_Avoid_: Partial AOT, Mixed bundle

**Patch Bundle**:
由 `icicle patch` 离线产出的单个增量或选择性 **Content Pack** 文件（`patch-<timestamp>.icpak`）：既可基于 `--base` 做全工程或限定范围增量 diff（此时 64 位 `buildTimestamp` 必须严格大于基线最高时间戳），也可不带 `--base` 显式通过 `--asset <path|dir/>`、`--assembly <Name.dll>` 与 `--delete` 打包部分资产、完整编译程序集与 `deleted` 墓碑（代码严格以 `.dll` 程序集为单位，禁止按单个 `.cs` 文件打包）；有 `--base` 时按基础包的 `release` 核对，发布的游戏接受不了的改动（代码编译在程序里、插件不同、缺字体、手机版）直接拒绝；Web 端的补丁同时写出新的 `packs.json`；放入 `content/` 后由 `ContentPackStore` 仅读包头汇总映射并按时间戳高值覆盖加载（CRC/格式损坏或时间戳重复一律 fail-closed 报错，不自动降级）。
_Avoid_: Hotfix server, Auto-updater

**Material Mapper**:
Importer 用来把源格式里的材质描述（例如某个 glTF 材质扩展）翻译成某个 Shading Model 的 Material 的可注册部件。
_Avoid_: Material converter, Material importer, Shader mapping

**Mesh**:
已切成 Cluster 的三角形几何，作为一个整体被一个实体引用；由若干 Section 组成。
_Avoid_: Model, Geometry, Primitive（glTF 的叫法）

**Section**:
Mesh 中使用同一个 Material 的那部分 Cluster，带一个默认 Material。
_Avoid_: Submesh, Primitive, Material slot

**Texture**:
一张图像连同它的色彩空间和 sampler 种类，驻留在一些 Texture Page 或图集的一块区域里，经 Texture Handle 被引用。
_Avoid_: Image（图像只是像素）, Sprite（Sprite 是 Entity 上的绘制单位）

**Texture Page**:
平铺的 Texture 的一级 mip 上 128×128 纹素的一块，是它加载和让位的最小单位。最粗的几级合成一页（尾页），一直都在。
_Avoid_: Page, Tile（那是一次读取的一组页）, Layer

**Texture Streaming**:
只让画面采样到的 Texture Page 占用显存的加载方式：放得下 Residency Budget 时全部加载，放不下时按各 View 记下的采样来决定。缺的页由更粗的一级代替。超大贴图也靠它，没有另外一套“虚拟纹理”。
_Avoid_: Virtual texturing, Mip streaming, Sparse texture

**Texture Page Group**:
格式和边长都相同的一组纹理层，在绑定上作为一个整体；图集和以图像为目标的 View 用它。
_Avoid_: Texture array, Atlas group, Page set

**Texture Table**:
GPU 上以 Texture Handle 为下标的表，每项记录 Texture 的页表或它在图集里的区域，以及 sampler 种类。
_Avoid_: Descriptor table, Resource table（那是 WebGPU 的 bindless 表）, Texture index

**Release**:
显式放弃一个 Asset 的数据；与加载一样在下一次 Step 开头生效，Asset Handle 保留，仍引用它的地方表现为尚未加载。
_Avoid_: Unload, Free, Dispose, Garbage collection

**Cascade Release**:
调用方显式要求的一次 Release：连带 Release 这个 Asset 解码时加载的依赖（逐层向下），但只限除了这次一起释放的 Asset 之外没有任何引用者的那些。
_Avoid_: Garbage collection, Auto-unload, Recursive release

**Asset Residency**:
渲染侧为生效的 Asset 在 GPU 上占据的存储，例如 Geometry Pool 区段、Texture Page 或其中的区域、Material Table 记录；它只追随 Asset 的状态变化，从不反过来改变 Asset 的状态。
_Avoid_: Upload, GPU cache, Streaming

**Residency Budget**:
App 为全部 Texture Page、图集、Geometry Pool 或 GPU 粒子池设定的 GPU 字节上限；放不下时 Texture 让出久未采样的页、再让出最细一级，粒子系统暂不显示，非流式 Asset 不会被逐出，流式网格的未用非根 Geometry Page 则按 LRU 自底向上逐出并保持 Page 0 常驻。
_Avoid_: Memory limit, VRAM quota, Pool size

**Thumbnail**:
把一个就绪的 Asset 画成的小图，由该 Asset Kind 注册的 Thumbnailer 绘制。Texture 直接缩小，Mesh、Material 和 Scene 在 World 之外的展示场景里渲染。Scene 取景纳入嵌套 Scene Instance，App 有 forward+ 时优先绘制 MeshRenderer，其余可由 2D Render Path 绘制 Sprite。只有 2D Render Path 画的 Material 画在铺满图的白色 Sprite 上。缩略图按尺寸及 Asset 和它依赖的 Asset 的代数缓存，绘制不改变 World。
_Avoid_: Preview（那是截图内联返回的缩小图）, Icon, Snapshot

**Scene Instance**:
引用一个 Scene Asset 的 Entity，它的子树由该 Scene（连同可选的 Scene Overrides）确定性生成；子树本身属于派生内容，不随外层 Scene 保存。经 `world.apply` 或 Component Snippet 粘贴修改子树内 Entity 的组件值时，变更会原地生效并把最小差量记入根 Scene Instance 的 Scene Overrides，进出 Play 或重新载入时保持不变；`world.apply` 仍禁止直接销毁、复制或换父子树内的 Entity（结构增删由 Scene Overrides 显式表达），也禁止把已有子 Entity 的 Entity 变成 Scene Instance。
_Avoid_: Prefab instance, Nested scene, Model

**Scene Overrides**:
挂在 Scene Instance 根 Entity 上的不可变状态数据（`icicle.SceneOverrides`），按相对 Scene Id 路径确定性地记录对子树实体的组件改写、新增、移除以及实体的级联移除与附加子实体，支持多层嵌套折叠，折叠后的结果与由内到外逐层应用相同；清空后自动移除组件以还原精确的 World Hash。
_Avoid_: Prefab overrides, Property overrides, Instance delta

**Scene Variant**:
通过顶层 `base` 字段继承另一份 Scene Asset、并在其上叠加 `overrides`、附加实体与覆盖 Resource 的 Scene 文件；解析时确定性检测继承环与深度上限，基 Scene 热重载会自动传播到全部派生 Scene Variant 的 Scene Instance。
_Avoid_: Prefab variant, Child prefab, Inherited level

**Sub-Scene**:
挂载在带 Volume 的 Entity 上、以惰性引用（不随外层 Scene 预加载，也不持有强引用）指向一份 Scene Asset 的流式区块（`icicle.SubScene`）；根据到 Streaming Source 的带迟滞（loadRadius / unloadRadius）距离按帧预算异步加载、拓扑分帧生成子树，并在离开范围时叶子优先分帧卸载，且仅在无其他引用者时对其独享资产执行 Cascade Release。
_Avoid_: Streaming level, Map chunk, Sub-level, Prefab cell

**Streaming Source**:
为 Sub-Scene 距离评估提供世界空间观测点、通道掩码与半径倍率的 Entity 组件（`icicle.StreamingSource`）；当 World 中不存在启用的 Streaming Source 时，确定性回退到主窗口里显示 Scene 的 Camera（3D 先于 2D，再按 order）。正在放的 Shot 看着的地方总是另算一个。
_Avoid_: Streaming anchor, Loader target, World origin

### 超分、自绘 UI 与桌面宿主

**Desktop Host**:
在原生进程里带原生窗口、输入与可选原生超分能力运行 App 的 Host，用于原生桌面游戏发行与真机图形预览。
_Avoid_: Native host, Electron host, SDL host

**Upscaler**:
将低分辨率线性 HDR 场景颜色结合深度、运动矢量、亚像素抖动与反应掩码重建为目标显示分辨率的渲染部件，支持纯 WGSL 跨平台实现与宿主提供的原生后端。
_Avoid_: Super resolution, Anti-aliasing, Scaler

**Upscale Quality**:
超分器的档位预设（如 `nativeAA`、`ultraQuality`、`quality`、`balanced`、`performance`、`ultraPerformance`），决定推荐的内部渲染分辨率、负 Mip 偏移与抖动周期。
_Avoid_: Resolution preset, Scale mode

**Motion Vectors**:
与内部渲染分辨率对齐、不含相机抖动的屏幕空间像素位移场（上一帧位置减当前帧位置），供时域超分与重投影使用。
_Avoid_: Velocity buffer（除非专指粒子物理速度）, Flow map

**Reactive Mask**:
逐像素标示“当前帧内容应抑制历史帧复用程度”的单通道掩码，用于半透明粒子、动态离屏纹理与世界空间 3D UI 防止时域拖影。
_Avoid_: Alpha mask, Transparency mask

**Input Focus**:
Host 当前把原生窗口的键盘与指针交给哪个 App 的哪个 Window；默认是 Editor App，Play 时可以交给 Game View 里的 Play App。
_Avoid_: Mouse capture, Keyboard focus（那是界面控件的焦点）, Input target

**Save Slot**:
游戏命名空间内的一份版本化进度或设置，由 `SaveStore<T>` 读写。缺失返回空值，版本过高、迁移失败、损坏和并发冲突通过 `SaveSlotException.Failure` 区分。读操作不会回写迁移结果。普通写入先校验新旧内容，再按预期旧值替换，保留上一份有效内容。读取和迁移委托应当无副作用。用 `RestorePreviousAsync` 恢复快照，`ResetAsync` 显式替换不可读记录，`RemoveAsync` 显式删除主记录和恢复副本。
桌面使用同目录文件锁和原子替换，浏览器在页面同步比较并写入，支持 Web Locks 时可协调同源标签页。无 Web Locks 时只保证同一页面及其 Worker。内存的和自定义后端的默认实现需要单写入者。一个 App 里的读写按先后排队。几个进程或标签页之间，直接操作底层键值、删除与写入交错、跨键事务以及旧客户端读取之后在别处进行的同版本编辑不受保护。

**Host Input**:
由 Host 向 App 提供的规范化指针、滚轮、键盘、文本与输入法组合事件拉取接口，以及光标、输入法候选框、指针锁定的回传通道和系统剪贴板的读写；其中的焦点事件指 OS 窗口（浏览器里是页面）的焦点，App 得到或失去 Input Focus 时也发。
_Avoid_: DOM events, Window events, Raw input

**Input Action Transition**:
一个输入动作的所有绑定合并后，动作在按下和松开之间的一次变化。逐帧查询覆盖本次 Step，FixedUpdate 查询覆盖上次固定更新以来的变化，同一次更新内的所有读取者共享相同的顺序和次数。
_Avoid_: 按键事件，持续按住状态

**GPU UI**:
完全经由 WebGPU 渲染管线绘制的引擎原生界面系统，同一套布局与控件树既可按显示分辨率叠加为屏幕空间 2D HUD，也可渲染至离屏图像贴附于三维网格成为世界空间 3D UI。
_Avoid_: Web UI, DOM overlay, Canvas UI

**Text Engine**:
每个进程（浏览器里是每个 JS realm）唯一的一份文字排版与光栅化实例：桌面与无头宿主用原生库 `libicicle_text`，浏览器用同一份 C 源码编成的 `icicle-text.wasm`，所以同一段文字在哪里都得到相同的字形与度量。
_Avoid_: Font rasterizer, Glyph rasterizer, Font system

**Bundled Font**:
随引擎源码入库、由 `Icicle.Text.Fonts` 提供的字体文件（Inter、JetBrains Mono、Noto Sans SC 子集和图标字体）；发布的游戏用到界面或文字时才带上。系统字体只作为 Desktop Host 上的缺字回退。
_Avoid_: System font, Embedded font, Default font

**UI Layer**:
GPU UI 绘制次序的固定分层：基础树、浮层、Toast、Tooltip、拖拽预览，后者永远画在前者之上；浮层一层内按打开先后叠放。
_Avoid_: z-index, Z order, Stacking context

**Portal**:
逻辑上属于某个节点、却作为单独的根在更高 UI Layer 里布局与绘制的一棵 UI 子树，按锚点定位，不受祖先裁剪；菜单、弹出层、模态框、Tooltip 都是 Portal。
_Avoid_: Popup root, Overlay node, Floating element

**Build Boundary**:
UI 树里一棵按依赖复用的子树：依赖没变时重建整棵树也直接沿用上次构建的结果。
_Avoid_: Memo, Component, Dirty region

**Volume**:
由实体挂载的共享三维空间区域（盒、球或沿 Y 轴的胶囊，亦可标记为无界），携带优先级、平滑过渡半径与通道掩码；不同子系统各自把领域组件组合到同一 Volume 上，按世界空间距离与优先级协同生效，而不再重复定义几何范围。收集、按 `(priority, entity)` 排序和按权重混合只有 Core 里的一份（`VolumeMath.Collect` 与 `VolumeMath.Blend`）。
_Avoid_: Zone, Region box, Bounding area

**Trigger Volume**:
基于 Volume 的纯 ECS 重叠检测区域：当带有目标标记的实体进入、停留或离开时发出确定性消息，支持单次触发与冷却时间；谁在里面、触发过没有都随 Scene 保存；它不依赖物理引擎，与物理碰撞层的 Sensor 区分。
_Avoid_: Sensor（那是物理碰撞器的无响应模式）, Physics trigger

**Volume Visits**:
引擎写在 Volume Target 上的记录（`icicle.VolumeVisits`）：它在哪些 Trigger Volume 里、哪些暂时不再理它。随 Scene 保存。
_Avoid_: Overlap list

**Ears**:
带位置的声音按它的位置和朝向算出左右耳各听到多响。是启用的 `icicle.AudioListener` 里优先级最高的那个，没有就是窗口的 Camera；长在 Camera 上时，那台 Camera 放 Shot 就跟着去 Shot 的位置。在编辑器里试听时是视口相机。
_Avoid_: Mic, Receiver

**Room**:
设了 `echo` 或 `walls` 的 Audio Volume：给里面的声音加回声，把里外的声音隔开。它不需要物理。
_Avoid_: Reverb zone, Acoustic volume

**Sound Occlusion**:
Collider 挡在声源和 Ears 之间，让声音变轻变闷。由可选插件 `icicle.soundOcclusion` 提供；Room 的墙不算。
_Avoid_: Audio raycast

**Lightmap GI**:
面向静态几何体的预计算全局光照方案：在烘焙阶段通过确定性多弹射光线追踪算出表面漫反射辐照度图集，运行期按静态网格的第二套纹理坐标采样，并可与实时 DDGI 混合或回退。烘焙与屏幕用同一份规则读出灯光、材质与天空：屏幕上看不到或不挡光的东西，烘焙里也一样。
_Avoid_: Baked shadow map, Static lighting only

**Baked Lighting**:
一个 Scene 的光照贴图、Light Probe 和反射探针的环境贴图，一起存在 Scene 旁边的 `.lighting` 文件里。Scene 用内容的哈希称呼其中的每一部分，对不上的就不显示。
_Avoid_: Lighting data, Lightmap file

**Lightmap Importance Volume**:
用于划定 Lightmap GI 高优先级区域的 Volume：提升落入其中静态物体的光照贴图纹素密度，并界定三维 Light Probe 网格的覆盖范围与间距。
_Avoid_: Bake box, GI region

**Light Probe**:
分布于三维规则网格中的预计算漫反射辐照度采样点，供未烘焙光照贴图的动态物体按世界坐标三线性插值获取间接光照。
_Avoid_: Reflection probe, Irradiance map

**Environment Map**（`icicle.envMap`）:
由 `.hdr`（Radiance RGBE/XYZE）或 `.exr`（OpenEXR 2.0 扫描线）导入或由场景烘焙生成的预滤波八面体线性 RGBM 环境贴图资产（256×256 Mip 0..8 与 SH9 漫反射球谐），同时驱动 `SkyEnvironment` 的 HDRI 天空盒与零重烘焙绕 Y 轴旋转以及局部反射探针。
_Avoid_: Skybox texture, HDRI cubemap, IBL map

**Reflection Probe**（`icicle.ReflectionProbe`）:
挂在实体上的局部镜面反射捕获体积，支持 OBB 平滑过渡、优先级混合、盒式视差投影（Box Projection）及场景六面 HDR 立方体贴图烘焙；复用现有 `TexturePages` 256 线性页面槽位与 `@group(3) @binding(8)` Uniform Buffer，不增加任何采样纹理或存储缓冲绑定。
_Avoid_: Light probe, Cubemap actor, Specular volume

**Sun Cascades**:
太阳影子的通用做法：最多 4 个正方形，各覆盖视锥的一段，越远越粗。所有路径和设备都能用。
_Avoid_: CSM（缩写只用于代码）, Shadow split

**Virtual Shadow**:
太阳影子的另一种做法（`DirectionalLight.virtualShadows`）：一张纹素和屏幕像素一样细的大阴影图，只有画面看到的 Shadow Page 才存在，没有变化就不重画。只在 Deferred 路径上；别处用 Sun Cascades。
_Avoid_: VSM（也指方差阴影）, Ray-traced shadow, Cached shadow map

**Shadow Page**:
Virtual Shadow 里 128×128 纹素的一块，是分配和重画的最小单位；放不下时由更粗的一页代替。
_Avoid_: Shadow tile, Shadow cascade, Page

**Soft Shadow**:
边缘宽度由光源大小和遮挡物距离决定的影子。太阳的大小是 `sourceAngle`，点光和聚光的是 `sourceRadius`；0 就是硬边。
_Avoid_: PCSS, Blurred shadow, Contact shadow

**Decal**（`icicle.Decal`）:
沿 Entity 的 −Z 投到一个盒子里、盖在不透明表面上的一份 PBR Material。它是表面的一层，不是另一个物体。
_Avoid_: Sticker, Projected texture, Overlay

**Color Grading**:
曝光之后、色调映射之前对画面颜色的调整：白平衡、对比度、饱和度，以及暗部、中间调、亮部各自的着色（`PostProcess` 的 `grade*`）。
_Avoid_: Color correction, Filter, Tint

**Color LUT**（`icicle.colorLut`）:
从 `.cube` 导入的三维颜色表，在色调映射之后把显示颜色换成另一种。
_Avoid_: Palette, Ramp, Lookup texture

**Depth of Field**:
对焦距离以外的东西按光圈虚化；近处虚化的东西会盖过后面清晰的边缘。
_Avoid_: Bokeh（那是光斑的样子）, Focus blur, Background blur

**Motion Blur**:
快门打开的那段游戏时间里移动过的东西沿运动方向拉开。快门以秒计，所以与帧率无关；时间停住就没有。
_Avoid_: Trail, Ghosting, Camera blur

**Height Fog**:
密度随高度按指数下降的雾（`PostProcess` 的 `fogMode = "height"`）。它盖住天空，朝太阳更亮；不透明表面、天空、半透明物体和粒子得到同样的雾。与只看距离、不影响天空的 `linear`、`exp2` 雾只能选一种。
_Avoid_: Exponential fog, Ground fog, Atmosphere

**Volumetric Fog**:
相机附近按体素格计算的雾，格子里看得见灯光和阴影，所以光柱可见。它替换同一距离内的 Height Fog，更远处接回 Height Fog。
_Avoid_: God rays, Light shafts, Volumetric lighting

**Fog Volume**（`icicle.FogVolume`）:
挂在 Volume 上、在一个区域里加雾的组件；密度为负时去掉那里的雾。重叠的 Fog Volume 相加，不按优先级覆盖。只在 Volumetric Fog 打开时可见。
_Avoid_: Local fog, Density volume, Smoke volume

**Screen-Space Reflections**（SSR）:
不透明的光滑表面映出画面里已有的东西。它替换表面从 Reflection Probe 和天空得到的反射光，找不到时保留原来的。
_Avoid_: Mirror, Planar reflection, Ray-traced reflection

**Screen-Space Indirect Light**（SSIL）:
画面里被照亮的东西照亮它近旁的不透明表面，补充 DDGI 看不到的近处细节；大范围的间接光仍然由 DDGI 或 Lightmap GI 负责。
_Avoid_: SSGI, Color bleeding, Bounce light

**TSR**:
引擎内置的跨平台时域超分辨率后端（Temporal Super Resolution），结合抖动重建、运动矢量重投影与防闪烁历史累积将较低内部分辨率画面重建至显示分辨率；在开启超分且选择 `auto` 时，若无外部厂商硬件 SDK 可用，则作为一般情况下的默认后端。
_Avoid_: TAA（仅抗锯齿不做超分）, FSR（另一套独立后端）
