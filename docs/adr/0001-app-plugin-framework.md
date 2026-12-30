# 引擎形态：可像库一样持有的 App + Plugin 框架

> **Note:** Game 现在是 C#：入口是静态 `CreatePlugin()`、静态 `Default`，或可无参构造的 `IPlugin` 类，见 [ADR-0077](0077-idiomatic-dotnet11-modernization.md)。

icicle-engine 是 Bevy 式的 App + Plugin 框架：引擎子系统和游戏本身都是 Plugin，App 在构建时一次性冻结 Plugin 集合与调度。但 App 又像库一样可以被直接持有：没有隐藏的主循环，也没有模块级全局状态，只能由调用方 Step，同一进程里可以并存多个 App。运行时检查协议是 App 上的一个 Plugin，不是引擎的外壳。选这个形态，是因为多 Worker 调度、引擎掌控时间与随机、整帧结构可被 agent 反射，都要求引擎掌握 System 与资源的注册；而测试、CLI 和 agent 又需要在一个进程里随手构造、推进、丢弃 App。

## Considered Options

- **纯库（three.js / Babylon 式）**：调用方拥有循环和对象图。引擎看不到 System 的读写集，无法安排并行与确定性顺序；three.js 的 e2e 测试只能靠猴补丁冻结时钟。
- **运行时 + 外部检查协议为主**：agent 从外部逐个调用工具来驱动。token 成本高；而且协议本来就要建在一层类型化 API 上，不如让这层 API 本身成为第一入口。
- **框架但持有主循环（Unity / Godot 式）**：难以无头单步，单进程多实例也做不到。

## Consequences

- Game 是一个默认导出 Plugin 的模块。CLI 和各 Host 的启动代码都靠这一个约定来加载任意 Game。
- Game 模块在顶层不能访问 DOM 或 `window`，因为它可能在 Worker 或 Node 里被 import。
- App 构建之后不再增删 Plugin；要换一组 Plugin，就重新构建一个 App。这样 Step 的热路径上没有动态注册的开销，调度也保持确定。
