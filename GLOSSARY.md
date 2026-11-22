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

### 线程与数据驻留

**App Thread**:
App 所在的那个线程：持有 World 的结构、执行 Step，并独占所有不能跨线程共享的状态，如 GPU Session、物理世界和非 POD 数据。一个 App 只有一个 App Thread。
_Avoid_: Main thread（浏览器页面主线程是另一回事）, Coordinator, Sim worker, Engine worker, Game thread

**Executor**:
在一次 Step 里按冻结的调度运行 System 的可替换部件。内置 Single-Thread Executor 和 Parallel Executor 两种，前者是参照实现，任何 Executor 跑出的结果都必须与它相同。
_Avoid_: Scheduler, Runner, Dispatcher, Job system

**Task Pool**:
Parallel Executor 为一个 App 预先启动的一组 Worker，只在 Page 里的组件数据上运行 System，从不改变 World 的结构。
_Avoid_: Worker pool, Thread pool, Job system

**Pinned System**:
只能在 App Thread 上运行的 System，因为它要访问不能跨线程共享的状态。
_Avoid_: Main-thread system, Local system, Exclusive system（独占是另一回事：指运行时不与其他 System 并发）

**Page**:
存放组件数据的固定大小内存块；有共享内存时所有线程共享同一份，没有时只在 App Thread 上，布局相同。
_Avoid_: Arena, Heap, Block, Chunk（chunk 是 ECS 存储里的概念）

**Extract**:
Step 末尾在 App Thread 上的阶段：渲染侧只在这里读取 World，把本帧需要的数据上传到 GPU 或复制成自己的对象。
_Avoid_: Snapshot, Render sync, Render prep, Frame copy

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

### GPU-driven 渲染

**Shading Model**:
材质把表面属性和各项光照分量变成颜色的光照模型，例如 PBR、Toon、Unlit；同一帧、同一 Render Path 里可以混用。
_Avoid_: Lighting model, Shader type, Material type

**Material**:
一个 Shading Model 加上它的参数和纹理引用构成的数据；可序列化，不包含着色器代码。
_Avoid_: Shader, Material instance, Effect

**Geometry Pool**:
所有网格（包括形变后的网格）在 GPU 上的共享常驻存储，网格只以偏移引用其中的数据。
_Avoid_: Mega buffer, Vertex buffer, Mesh buffer

**Cluster**:
网格切出的三角形块，三角形数有固定上限，是 GPU-driven 绘制的最小单位。
_Avoid_: Meshlet, Chunk（留给 ECS）, Submesh

**Instance Pool**:
GPU 上每个可渲染实例一条记录的共享存储；一个实例在整个生命周期里占同一个槽位。
_Avoid_: Instance buffer, Object buffer, Scene buffer

**Draw Bucket**:
一组共用同一 GPU pipeline 和绑定、由一次间接 draw 画完的可见 Cluster；Draw Bucket 的数量只取决于 Shading Model 和渲染状态的组合，与物体数量无关。
_Avoid_: Batch, Bin, Draw call, Phase item

**Texture Handle**:
Material 引用纹理用的间接句柄，不直接指向某个 `GPUTexture`；它在不同 Capability Tier 下解析成不同的绑定方式。
_Avoid_: Texture ID, Bindless index, Texture slot
