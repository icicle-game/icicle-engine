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

### GPU 访问

**GPU Session**:
一个 `GPUDevice` 从创建到丢失的整段生命周期，连同创建时确定的 Capability Tier 与 Optional Feature；由 Host 提供的 GPU 入口创建，设备丢失后换一个新的 GPU Session。
_Avoid_: RHI, GPU Context, Renderer backend, Device wrapper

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

**Pass**:
Render Graph 里的一个 GPU 工作单元，类型为 raster、compute 或 copy 之一，并声明它读写的 Graph Resource。
_Avoid_: Node, Render pass（留给 WebGPU 的同名对象）, Subpass

**Graph Resource**:
Pass 通过不透明句柄引用的纹理或 buffer；分为 transient（只活在本帧、归 Render Graph 管）、imported（归图外部管）和 history（从上一帧带过来）三种。
_Avoid_: Slot, Render target（泛指时）, Attachment

**Graph Output**:
本帧必须产出的 Graph Resource，例如要呈现的图像或 history 资源；对任何 Graph Output 都没有贡献的 Pass 会被剔除。
_Avoid_: Sink, Root, Final target

**Published Resource**:
Render Feature 以稳定名字公开的 Graph Resource，供其他 Render Feature 读写。
_Avoid_: Blackboard entry, Global texture, Shared slot

**Render Feature**:
有 id、可被替换或停用的 Pass 与资源贡献者，由 Plugin 注册；引擎自带的渲染和第三方渲染都是 Render Feature。
_Avoid_: Renderer feature, Render plugin, Render module

**Render Path**:
一个 View 按顺序运行的一组 Render Feature；forward+ 和 visibility buffer 是两条不同的 Render Path。
_Avoid_: Render pipeline（与 GPU pipeline 对象撞名）, Renderer, Rendering mode

**View**:
从一个相机向一个目标的一次渲染，运行一条 Render Path。
_Avoid_: Viewport, Render target, Camera（相机是 ECS 实体，View 是它的那次渲染）

**Graph Snapshot**:
一次编译后 Render Graph 的可序列化记录：Pass、Graph Resource、执行顺序、剔除结果与逐 Pass 统计。
_Avoid_: Frame capture, Graph dump, Debug view
