# icicle-engine

基于 WebGPU 的 TypeScript 游戏引擎，面向 AI agent 操作与开发；ECS 承载 gameplay，同时支持 2D 与 3D。

## Language

### App 与运行

**App**:
一个独立的引擎实例，持有 World、已注册的 Plugin 和构建后冻结的调度；只能由 Step 推进。同一进程里可以同时存在多个 App。
_Avoid_: Engine instance, Game instance, Runtime, Context

**Plugin**:
向 App 注册内容（组件、资源、System 及其他扩展）的最小单元。引擎自带的子系统和 Game 本身都是 Plugin。
_Avoid_: Module, Addon, Extension, Mod

**Step**:
把 App 推进一帧的唯一原语；本帧的 `dt` 由调用方作为输入给出。
_Avoid_: Tick, Update

**Driver**:
决定何时调用 Step、每次给多大 `dt` 的外部推进者，例如跟随浏览器刷新的实时 Driver、无头运行用的固定步长 Driver。
_Avoid_: Game loop, Ticker, Runner, Scheduler

**Host**:
App 所在运行环境的适配层，向 App 提供 GPU 入口、线程、呈现目标、输入与文件 IO。目前有 Browser Host 和 Node Host 两种。
_Avoid_: Platform, Environment, Target, Backend

**Browser Host**:
在支持 WebGPU 的浏览器里运行 App 的 Host，是游戏发行的形态。
_Avoid_: Web build, Client

**Node Host**:
在 Node 进程里运行 App 的 Host，用于测试、CLI、CI 和 agent 驱动；没有窗口，渲染只输出到纹理与截图。
_Avoid_: Server, Native, Desktop

**Headless run**:
在 Node Host 上由固定步长 Driver 推进 App 的一次运行，不需要浏览器或显示器。
_Avoid_: Offline run, CI mode, Batch mode

### 游戏内容

**Game**:
默认导出一个 Plugin 的模块，游戏的全部内容都经它注册；与具体 Host 无关，所以能在任一 Host 上原样加载。
_Avoid_: Project, App, Main, Entry

**Scene**:
一组实体及其组件初始值的数据描述，可序列化、可 diff；加载 Scene 与用代码生成实体走同一条生成路径。
_Avoid_: Level, Map, Scene graph, Prefab
