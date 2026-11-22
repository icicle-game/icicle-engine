# 研究：JoltPhysics.js 现状与 ECS 集成

> Ticket: icicle-game/icicle-engine#19 · 调研日期 2026-11-22
> 一手来源快照：`jrouwe/JoltPhysics.js` `main` @ `9d1d7aa`（= npm `jolt-physics@1.1.2`，2026-11-21 发布），它通过 `FetchContent` 钉住 `jrouwe/JoltPhysics` @ `1a14e5e`（v5.7.0 之后的 main）；Godot `master` 的 `modules/jolt_physics/`；Emscripten 文档（pthreads、WebIDL Binder）。
> 来源标记：`[JS]` = JoltPhysics.js 仓库（路径相对仓库根），`[J]` = JoltPhysics C++ 仓库，`[JSI#n]` = JoltPhysics.js issue/discussion，`[npm]` = `npm view` / `npm pack jolt-physics@1.1.2`，`[EM]` = Emscripten 文档，`[GD]` = Godot 源码/文档，`[实测]` = 本次在 Node v24.20.0、Intel i5-14490F（16 逻辑核）上跑的冒烟测试。
> 标 **（推断）** 的是工程推论，标 **（未验证）** 的是没有一手来源或实测确认的说法。

## TL;DR

1. **构建变体**：骨架阶段用官方 npm 包 `jolt-physics@1.1.x` 的 **`jolt-physics/wasm-multithread`**（独立 `.wasm` 文件，pthreads + SIMD）。原因：引擎本身已经要求 cross-origin isolation（ECS 用 SharedArrayBuffer），所以 MT 构建不带来额外部署成本；而 npm 上的单线程构建**没有开 SIMD**，实测同一场景慢约 4 倍（4000 个活跃盒子：单线程 28.7 ms/step；MT 构建 0 个 worker 时 7.0 ms，3 个 worker 2.4 ms，15 个 worker 1.65 ms）[实测]。线上不要用 `*-compat` 变体（base64 内嵌，3.2 MB），用独立 `.wasm`（gzip 约 0.72 MB）[npm]。
2. **放在哪个线程**：放进一个**专用的 physics worker**，不放主线程。Emscripten 明确说主线程不该阻塞等待 [EM pthreads]，而 MT 版的 `Step()` 要等 job 完成。这个 worker 独占 `JoltInterface`，按**固定步长**（60 Hz、1 个 collision step）推进。Jolt 文档说这个配置稳定，v5.7 的 release notes 也再次建议固定步长 [J Architecture.md, ReleaseNotes v5.7.0]。用 `JoltSettings.mMaxWorkerThreads` 限制 Jolt 内部线程数，给 ECS worker 留出核心（推断）。
3. **怎么和 ECS 同步**：physics worker 是 Jolt 状态的唯一写者。ECS → 物理走**命令缓冲**（创建/销毁 body、`MoveKinematic`、力/冲量、角色输入），在 step 之前统一应用。物理 → ECS 走**快照**：step 之后遍历 active bodies，把 `pos + rot` 写进与 ECS 共享的 SAB 区，按实体槽位索引，渲染侧在前后两个快照之间插值（推断）。映射关系：`Body.userData`（32 位，0.39.0 起）存 ECS entity index，ECS 组件里存 `BodyID`（32 位 index+sequence）[JS releases 0.39.0, J Architecture.md]。接触事件在回调里只做收集，step 之后排序再回放给 ECS，这和 Godot Jolt 模块的做法一致 [GD]。
4. **2D 也用 Jolt**：使用 `EAllowedDOFs_Plane2D`（只允许 X、Y 平移和绕 Z 旋转），形状用薄的 3D 形状。实测 200 个 Plane2D 盒子在斜坡上跑 600 步后，Z 和非 Z 轴旋转都严格为 0 [实测]。代价：没有原生 2D 形状，碰撞仍然按 3D 算，也不是 Box2D 那样的 2D 专用求解器。用户已经锁定"只用官方 Jolt、不自研物理"，所以 2D 的物理组件 API 要做成后端无关（推断）。
5. **自编译**：短期不需要。中期如果要做"批量导出 transform"、"C++ 侧收集接触事件（避开 MT 下 JS 回调的复杂度）"、"内存可增长"、"跨平台确定性"，就要用官方源码自建，成本是 emsdk 6.0.13 + CMake + Linux CI，只改官方 `JoltJS.idl/JoltJS.h` 和 CMake 选项 [JS CMakeLists.txt, ci/install-emsdk.sh]。
6. **二次元头发/裙摆**：软体（含 skinned 约束、LRA、弯曲约束、Cosserat rod）**已经暴露给 JS**，可以做 CPU 侧裙摆和披风。Jolt v5.6 新加的 **GPU 发丝模拟没有暴露**，因为"compute is not JS compatible yet"[JS release 1.1.0]，它的着色器是 HLSL，后端只有 DX12/VK/MTL/CPU [J]。头发需要另做 WebGPU 方案（推断）。

---

## 1. 版本与维护

| 事实 | 来源 |
|---|---|
| npm 最新 `1.1.2`（2026-11-21）。近一年发布：0.39.0（2025-11）、1.0.0（2025-12-28，Jolt 5.5.0）、1.0.1/1.1.0（2026-07，1.1.0 = Jolt 5.6.0）、1.1.1（2026-10）、1.1.2（2026-11） | [npm] `npm view jolt-physics time` |
| 维护者就是 Jolt 作者 jrouwe。CI 在 push main 时用 Node 24 构建，同时自动发布 npm 和 demos 页 | [JS] `.github/workflows/build-and-deploy.yml`, `ci/npm-publish.sh` |
| 仓库约 591 star，open issue 只有 2 个，最后 push 2026-11-21。issue 通常当天得到作者回复并修复（例：#301 跨平台确定性构建 bug 被确认，主干 CMake 已加上 `-DJPH_CROSS_PLATFORM_DETERMINISTIC` 转发） | `gh api repos/jrouwe/JoltPhysics.js`；[JSI#301]；[JS] `CMakeLists.txt` |
| 跟进 Jolt C++ 很快：1.1.2 钉的是 Jolt main @ `1a14e5e`（2026-11-21，v5.7.0 之后） | [JS] `CMakeLists.txt` `GIT_TAG` |
| License：MIT | [npm] |
| 已知用户：Babylon.js 插件、GDevelop（3D 物理）、react-three-jolt、Autodesk Synthesis | [JS] README |

结论：维护活跃，是官方一手绑定，和 C++ 版本基本同步。用户要求的"官方 Jolt"满足。

## 2. 构建变体、线程、隔离、Node

### 2.1 npm 包的 7 个入口

| 入口 | 文件 | 线程 | SIMD | 大小（raw / gzip） |
|---|---|---|---|---|
| `jolt-physics`（= `wasm-compat`） | `jolt-physics.wasm-compat.js`（wasm 以 base64 内嵌） | 单 | 否 | 3.24 MB / 0.92 MB |
| `jolt-physics/wasm` | `jolt-physics.wasm.js` + `.wasm.wasm` | 单 | 否 | 0.97 MB / 0.14 MB（JS）+ 2.03 MB / 0.75 MB（wasm） |
| `jolt-physics/asm` | asm.js | 单 | 否 | 5.5 MB |
| `wasm-compat-multithread` | 内嵌 | 多 | 是 | 3.82 MB / 0.89 MB |
| `wasm-multithread` | `jolt-physics.multithread.wasm.js` + `.wasm` | 多 | 是 | 0.98 MB（JS）+ 2.47 MB / 0.72 MB（wasm） |
| `debug-wasm-compat[-multithread]` | 带断言和 DebugRenderer | 单/多 | 单否/多是 | 12–15 MB |

来源：[JS] README "This library comes in 7 flavours"；[npm] `package.json exports`；大小是 `npm pack jolt-physics@1.1.2` 后 `ls`/`gzip -c | wc -c` 实测。SIMD：`build.sh` 只给 MT 构建传 `-DENABLE_SIMD=ON`，单线程发布版不开 [JS `build.sh`, `CMakeLists.txt`]。README 写的是"Safari 16.4 was the last major browser to support this"，意思是 Safari 16.4 是最后一个补上 WASM SIMD 支持的主流浏览器。

整包 unpacked 46.8 MB（27 个文件），但运行时只加载其中一个变体 [npm]。

### 2.2 编译期固定的关键参数（npm 版，全部变体）

- `INITIAL_MEMORY = 128 MB`，**`ALLOW_MEMORY_GROWTH` 关闭**，所以堆固定 128 MB [JS `CMakeLists.txt`]。实测 `HEAPF32.buffer.byteLength === 134217728` [实测]。`JoltSettings` 默认 `mMaxBodies = 10240`、`mMaxBodyPairs = 65536`、`mMaxContactConstraints = 10240`、`mTempAllocatorSize = 10 MB` [JS `JoltJS.h:380-392`]。要更大的世界只能调高这些值（受 128 MB 限制），或者自编译时开 growth。Emscripten 说 pthreads + memory growth 会让 JS 访问 wasm 内存变慢 [EM pthreads]。
- `-s ENVIRONMENT=web,node,worker`：单线程和多线程版都能在 Worker 里跑（0.38.1 起，[JSI#278]）。
- MT 版：`-pthread -s SHARED_MEMORY -s PTHREAD_POOL_SIZE=16`。**初始化时预先创建 16 个 pthread Worker**，与实际使用的线程数无关 [JS `CMakeLists.txt`; EM pthreads：pool 在 `preRun` 时填充]。Jolt 实际使用的 worker 数是 `min(hardware_concurrency-1, mMaxWorkerThreads, 16)` [JS `JoltJS.h:430`]。
- MT 版的 wasm 堆本身就是 SharedArrayBuffer，实测 `HEAPF32.buffer instanceof SharedArrayBuffer === true` [实测]。
- `OBJECT_LAYER_BITS=32`，`DISABLE_CUSTOM_ALLOCATOR`，`-fno-rtti -fno-exceptions`，Closure 压缩 [JS `CMakeLists.txt`]。
- Emscripten 版本 6.0.13 [JS `ci/install-emsdk.sh`]。

### 2.3 多线程的前提和坑

- **cross-origin isolation**：pthreads 需要 SharedArrayBuffer，部署时必须设置 COOP/COEP，否则不能用 [EM pthreads]。官方 threaded 示例用 `coi-serviceworker` 绕过 [JS `Examples/conveyor_belt_threaded.html`]。引擎的 ECS 研究本来就要用 SAB，所以这个成本已经付过了（推断，见 `research/ecs-core` 分支）。
- **主线程不应阻塞**：Emscripten 说主线程等待其他线程"is bad"，可能卡死页面或者经由 proxying 死锁 [EM pthreads]。MT 版的 `JoltInterface.Step` 会同步等待 job 完成，所以 **MT Jolt 应该放在 Worker 里调用**（推断）。
- **JS 回调跑在 pthread worker 上**：`ContactListenerJS` 这类 JSImplementation 会在 Jolt 的工作线程里被调用。那些线程是独立的 JS realm，看不到主 realm 里的闭包。官方方案是 `Jolt.configureWorkerScripts(url, params)`：每个 pthread 启动前 `import(url)`，再用 `Jolt.wrapPointer(ptr, Jolt.ContactListenerJS)` 在该线程上给回调赋值 [JS `multi-threaded.js`, `Examples/conveyor_belt_threaded.html:22-103`]。必须在创建 `JoltInterface` **之前**调用，否则报 "a JSImplementation must implement all functions" [JSI#223]。CMake 选项注释仍然写着 "doesn't work in Safari nor with any JS callbacks currently"，这句已经过时：callbacks 现在可以通过上面的机制注册 [JS `CMakeLists.txt`]。
- **Safari**：社区成员报告 Safari 17.2/iOS 17.3 下多线程碰撞失效，iOS 17.4 修复后可用 [JSI discussion #110, 2024-03-05]。**（未验证：2026 年的 Safari 没有一手确认。CMake 注释仍写不支持 Safari。）**
- **作者本人的态度**：jrouwe 认为"JS support for multithreading is very poor"，服务器上跑多个世界时建议每个世界单线程、多个世界并行 [JSI#232]。

### 2.4 Node / Worker 实测 [实测]

脚本：init → 两层 filter → `JoltInterface` → 地板 + N 个动态盒 → `OptimizeBroadPhase` → step → `CastRay`。全部变体在 **Node v24.20.0 下 import 即可运行，不需要任何 flag**。

| 变体 | init | 1000 盒 × 300 步 | 4000 盒（全活跃）× 120 步 |
|---|---|---|---|
| `wasm-compat`（单，无 SIMD） | 64–69 ms | 3.12 ms/step | 28.7 ms/step |
| `wasm`（单，独立 wasm） | 50 ms | 3.21 ms/step | — |
| `wasm-compat-multithread`，15 worker | 230–260 ms | 0.42 ms/step | 1.65 ms/step |
| 同上，`mMaxWorkerThreads=7` | — | — | 1.92 ms/step |
| 同上，`mMaxWorkerThreads=3` | — | — | 2.38 ms/step |
| 同上，`mMaxWorkerThreads=0`（只用调用线程） | — | — | 6.99 ms/step |

- 在 Node `worker_threads` 里初始化 MT 版（嵌套创建 16 个 pthread worker）同样成功，结果一致。**浏览器里嵌套 Worker + pthreads 没有实测（未验证）**。
- 单线程无 SIMD 和 MT 0-worker 差 4 倍。差距主要来自 SIMD（推断：两者都只用一个线程，区别只有 SIMD 和 pthread 编译）。所以**如果以后选单线程，必须自编译 `-DENABLE_SIMD=ON` 的单线程版**。
- 性能量级：4000 个活跃盒子在 4 线程下约 2.4 ms/step，在 60 Hz 预算内。实际游戏里大部分 body 处于睡眠状态（1000 盒场景 5 秒后只剩 180 个活跃）[实测]。社区报告 2000 个活跃 body 在 7 年前的 ThinkPad 上能稳定 60 fps [JSI#215]。

## 3. API 形态与内存管理

- 用的是 **Emscripten WebIDL Binder**，不是 Embind（`webidl_binder.py` + `JoltJS.idl`，4086 行）。TS 类型由 `webidl-dts-gen` 生成（`types.d.ts`，207 KB）[JS `CMakeLists.txt`]。接口与 C++ 一一对应，可以直接查 C++ 文档；缺的接口可以给 `JoltJS.idl`/`JoltJS.h` 提 PR [JS README]。
- **手动释放**：`new Jolt.X` 出来的对象都要 `Jolt.destroy(x)`。继承 `RefTarget` 的类（Shape、ShapeSettings、Constraint、SoftBodySharedSettings、CharacterBase、Ragdoll 等）是引用计数，初始为 0，自己持有时要 `AddRef()/Release()`。交给别的对象（比如 Shape 交给 Body）之后不用管。Body 要用 `BodyInterface.DestroyBody(id)` 销毁 [JS README "Memory Management"]。JS 侧 wrapper 会被 GC，但 C++ 析构必须显式调用 [EM WebIDL]。
- **`[Value]` 返回值是静态单例**："allocate a static (singleton) instance … use it immediately, and drop any references" [EM WebIDL]。`GetPosition()` 这类调用的返回值必须立刻读出来或者 `Clone()`，不能缓存。
- **userData 只有 32 位**：0.39.0 把 `unsigned long long` 改成了 `unsigned long`，因为 WebIDL 处理 64 位整数有问题，会导致 `BodyActivationListener` 卡死 [JS release 0.39.0]。ECS 的 entity id 要能装进 32 位，或者 userData 只存 entity index（推断）。
- **批量 API 已暴露**：`AddBodiesPrepare/AddBodiesFinalize/RemoveBodies`（`BodyIDMemRef`）、`GetActiveBodies(EBodyType, BodyIDVector)`、`CreateBodyWithID` [JS `JoltJS.idl:1933-1952, 2672-2673`；JSI#215]。**没有批量导出 transform 的 API**。
- 漏内存的典型来源：每帧 `new Jolt.Vec3(...)` 不 destroy。实测带 CharacterVirtual 的 600 帧循环里，wasm 空闲堆持续减少 [实测，数值包含 contact cache 增长，只作定性参考]。引擎封装层应该预分配可复用的 Vec3/Quat 临时对象（推断）。

### 3.1 transform 同步成本 [实测]

4000 个 body，每帧把 `pos(3) + rot(4)` 拷进一个 `Float32Array`：

| 方式 | 单线程版 | MT 版 |
|---|---|---|
| `BodyInterface.GetPosition/GetRotation(id)` + `GetX()…` | 0.78 ms | 0.98 ms |
| 缓存 `Body` 指针，`body.GetPosition()` + `GetX()…` | 0.81 ms | 1.10 ms |
| `Jolt.getPointer(body.GetPosition())` 后直接读 `HEAPF32` | 0.65 ms | 0.96 ms |
| `GetActiveBodies` + `GetUserData` 反查实体 + 写入 | 1.00 ms | 1.33 ms（只写 pos） |

大约 0.2 µs/body，瓶颈在 JS↔wasm 调用次数。上万 body 时会到 2–3 ms/帧，这时要考虑自编译加一个 C++ 函数，一次性把 active bodies 的 transform 写进连续 buffer（推断）。

## 4. 确定性

- Jolt 的保证：API 调用顺序相同、二进制相同，结果就确定。要跨平台确定，需要编译时开 `CROSS_PLATFORM_DETERMINISTIC`（约慢 8%）。官方测试矩阵包含 "WASM32 emscripten running in nodejs" [J Architecture.md "Deterministic Simulation"]。npm 发布版**没有**开这个选项 [JS `build.sh`]。
- 不确定的部分：broadphase query 的结果、narrowphase query 结果的**顺序**、各种 listener 的回调顺序、`GetActiveBodies` 的顺序 [J Architecture.md]。所以 ECS 侧消费接触事件之前要排序，`GetActiveBodies` 只能当作"哪些 body 需要同步"的集合使用。
- rollback：`PhysicsSystem.SaveState/RestoreState`（`StateRecorderImpl`）和 `CreateBodyWithID` 都已暴露 [JS `JoltJS.idl:2689-2690, 1933`；J Architecture.md "Rolling Back"]。
- [实测]：同一场景（4000 盒、120 步）中，单线程无 SIMD 版、MT SIMD 版的 0/3/7/15 个 worker，所有 body 位置的 hash **完全一致**（`2970cb1f53d69a34`）。说明线程数不影响结果；这个场景下 SIMD 与非 SIMD 也一致。后者不是一般性保证（推断）。
- 浏览器之间：同一个 `.wasm` 在不同引擎上是否逐位一致，Jolt 只测了 Node。WASM 浮点语义除 NaN 位模式外是确定的，而 Jolt 没用 relaxed-simd，所以**大概率一致（未验证）**。要做锁步联机时，用 `CROSS_PLATFORM_DETERMINISTIC` 自编译 [JSI#301 报告者称修复后 Node 与 Chromium Worker 逐位一致]。

## 5. 2D：`EAllowedDOFs_Plane2D`

- `Plane2D = TranslationX | TranslationY | RotationZ`，"Useful for 2D simulations"。`EAllowedDOFs::None` 非法 [J Architecture.md "Degrees of Freedom"]。JS 已暴露，官方有 `Examples/2d_funnel.html` [JS]。
- [实测]：200 个 Plane2D 盒子从绕 (1,1,0) 轴倾斜的静态斜坡上滚落 600 步后，`max|z| = 0`，`max(|q.x|,|q.y|) = 0`，**严格**约束在平面内。
- 限制和代价：
  - 没有原生 2D 形状：圆用 `SphereShape`，矩形用 Z 方向有厚度的 `BoxShape`，多边形用挤出的 `ConvexHullShape`，地形用 `MeshShape` 或静态盒。碰撞检测按 3D 算，比 2D 专用引擎贵（推断，**没有和 Box2D v3 的基准，未验证**）。
  - 静态几何也要放在同一个 Z 平面上（或者给足厚度），否则投影关系不对（推断）。
  - v5.7 修过 "restricting rotation using EAllowedDOFs … overflow to INF" 的问题，说明这个功能仍在打磨 [J ReleaseNotes v5.7.0]。
  - `CharacterVirtual` 没有 AllowedDOFs。2D 平台跳跃的角色每帧要把速度的 Z 分量清零，必要时还要纠正 Z（推断，**未验证**）。
- 对照：Godot 的 Jolt 只用于 3D [GD docs "Using Jolt Physics"]；GDevelop 2D 用 Box2D，3D 用 Jolt（2D 部分来自 GDevelop wiki；"3D 用 Jolt" 由 JoltPhysics.js README 把 GDevelop 列为用户佐证）。
- **决定建议**：用户已锁定官方 Jolt，所以 2D 也用 Jolt + Plane2D。ECS 层的 2D 物理组件（`Collider2D`、`RigidBody2D`）只暴露 2D 语义，由适配层翻译成 Jolt 3D 形状 + Plane2D。这样以后真要换 2D 后端时，gameplay 代码不用改（推断）。

## 6. 角色控制器、查询、事件

- **CharacterVirtual**（以及 `ExtendedUpdate`、`CharacterContactListenerJS`、`CharacterVsCharacterCollisionSimple`、`mInnerBodyShape`）已暴露 [JS `JoltJS.idl:3119-3390`]。它只用 narrowphase query 实现，不在世界里；在 `CharacterVirtual::Update` 时与刚体交互，多个角色可以并发更新。它提供沿墙滑动、移动平台、上楼梯、贴地 [J Architecture.md "Character Controllers"]。注意：普通 `CastRay` **打不到** CharacterVirtual，需要再对 `GetTransformedShape()` 做一次查询；想被 sensor 检测到，可以用 `mInnerBodyShape` [同上]。
  - [实测]：胶囊角色以 1 m/s 用 `ExtendedUpdate` 走 600 帧（10 s），位置从 x=20 到 30，`GetGroundState() = OnGround`。
- **查询**：`NarrowPhaseQuery` 的 `CastRay/CollidePoint/CollideShape/CastShape` 都有 AllHit/ClosestHit/AnyHit collector，以及可以在 JS 里继承的 `*CollectorJS` [JS `JoltJS.idl:2247-2613`]。[实测] `CastRayClosestHitCollisionCollector` 正常命中。
- **事件**：`ContactListenerJS`（Validate/Added/Persisted/Removed）、`SoftBodyContactListenerJS`、`BodyActivationListenerJS`、`PhysicsStepListenerJS` [JS `JoltJS.idl:2198-2647`]。它们都在 `Update` 内部从**多个线程**调用，只能读 body；StepListener 可以读写 body，但不能增删 [J Architecture.md "Single Threaded Access"]。
- `JoltInterface.sEstimateCollisionResponse`（1.1.1 起）可以估算冲量，用于受击和音效 [JS release 1.1.1]。
- 其他已暴露的功能：载具（轮式/履带/摩托）、Ragdoll（`DriveToPoseUsingMotors/Kinematics`）、HeightField、MutableCompoundShape、各种约束和电机、浮力、传送带示例 [JS `Examples/`]。

## 7. 软体 / 布料 / 头发（二次元用途）

- 软体已暴露，包括 `SoftBodySharedSettings` 的 Vertex/Face/Edge/DihedralBend/Volume/**InvBind/SkinWeight/Skinned**/LRA/**RodStretchShear/RodBendTwist**，以及 `SoftBodyMotionProperties.SkinVertices(...)` 和 `GetVertices()` [JS `JoltJS.idl:2755-3070`]。
- 官方文档里的蒙皮软体用法：顶点放在角色中性姿势里，每步传入动画关节矩阵，被蒙皮的顶点只能在 `MaxDistance` 球内运动，`BackStop` 防止穿进身体。文档原话的用途就是"partially drive cloth with a character animation" [J Architecture.md "Skinning Soft Bodies"]。这正好对应**裙摆、披风、飘带**。
- Cosserat rod（v5.4）：带朝向的杆约束，可以挂几何体，官方举的例子是廉价的植被模拟 [J ReleaseNotes v5.4.0]。理论上也能做**粗发束或马尾**（推断，**未验证效果**）。
- 限制：软体之间没有碰撞；约束不能作用于软体；`AddImpulse` 等对软体无效 [J Architecture.md "Soft Body Work In Progress"]。软体在 CPU（WASM）上跑，结果要每帧回读顶点、上传 GPU（推断：每个角色几百个顶点的规模可以接受）。
- **GPU 发丝（v5.6 Hair）**：基于 Cosserat rod，有 guide/follow 发丝、网格速度做发丝间碰撞、根部蒙皮到头皮，但仍是 WIP [J ReleaseNotes v5.6.0]。**JS 没有暴露**："New hair system is not exposed as compute is not JS compatible yet" [JS release 1.1.0]。着色器是 HLSL（`Jolt/Shaders/Hair*.hlsl`），ComputeSystem 后端只有 DX12/VK/MTL/CPU [J `Jolt/Compute/`]。要在 WebGPU 上用，需要把 HLSL 移植成 WGSL，再写一个 `ComputeSystem` 的 WebGPU 实现，这是大工程（推断）。二次元头发建议另开 ticket，评估自研 WebGPU spring-bone / 发丝方案（不属于"自研物理引擎"，属于渲染/动画次级运动，推断）。

## 8. 与 ECS 集成：已有实践

### 8.1 Godot 的 Jolt 模块（官方内置，4.4 起）[GD `modules/jolt_physics/spaces/`]

- `JoltSpace3D::step`：`_pre_step` → `physics_system->Update(p_step, 1, temp_allocator, job_system)` → `_post_step`（`jolt_space_3d.cpp:187-216`）。
- `_pre_step`：先 `flush_pending_objects()`，把待加入的 body 批量加入；处理形状变更；通过 `GetActiveBodiesUnsafe` 遍历 active rigid/soft body，每个 body 用 `GetUserData()` 反查引擎对象并执行 `pre_step`；**只在 step 期间**挂 `BodyActivationListener`（注释说在 flush 时触发会出问题，GH-115322）（`jolt_space_3d.cpp:66-110`）。
- 接触：`JoltContactListener3D` 在回调里把 manifold 追加到**线程局部**缓冲（`_get_thread_locals().manifolds`），`post_step` 时统一合并、分发（`jolt_contact_listener_3d.cpp:176-196`）。
- 查询回调（`call_queries`）在 step 之后单线程执行（`jolt_space_3d.cpp:221-232`）。
- Godot 文档把"Run On Separate Thread"标为 experimental [GD docs]。

### 8.2 Bevy

没有找到维护中的 Bevy×Jolt 插件。Bevy 生态主要用 Avian（ECS 原生）和 Rapier；Rust 侧只有底层绑定（`jolt-sys`、`oxijolt`）（WebSearch，**未逐一核实**）。所以没有现成的 Bevy 同步模式可以照搬。

### 8.3 推荐的同步设计（推断，综合以上）

```
主线程 ── 输入 ──▶ ECS coordinator worker ──(cmd SAB)──▶ physics worker (Jolt MT, 自带 pthread pool)
                         ▲                                    │ fixed 60 Hz:
                         └──────(snapshot SAB, 双缓冲)◀───────┘ apply cmds → Step → write active transforms + sorted events
```

1. **所有权**：Jolt 世界只在 physics worker 里被写。ECS 不直接调用 Jolt。
2. **ECS → Jolt（step 之前）**：命令流 `CreateBody(entity, desc) / DestroyBody / SetMotionType / MoveKinematic(target) / AddImpulse / SetCharacterInput`。命令按 entity 排序后应用，保证确定性 [J "Deterministic Simulation" 要求 API 调用顺序一致]。新增 body 用 `AddBodiesPrepare/Finalize` 批量加入 [J `BodyInterface.h:121-123`]，不要每帧 `OptimizeBroadPhase` [J `PhysicsSystem.h:142-148`]。
3. **Jolt → ECS（step 之后）**：遍历 `GetActiveBodies` 和 CharacterVirtual，写 `{entity, pos, rot, linVel}` 到快照 SAB（双缓冲 + 帧号）。ECS 在下一个 sync point 把它们拷进 `Transform`，或者渲染侧在两个快照之间插值（Jolt 没有内置插值，推断）。睡眠的 body 不写，靠 `BodyActivationListener` 标记状态变化（推断）。
4. **组件建议**：`RigidBody{bodyId:u32, motionType}`、`Collider{shapeRef}`、`PhysicsTransformSource`（物理驱动）和 `KinematicTarget`（ECS 驱动，转成 `MoveKinematic`，它会"Set velocity … such that it will be positioned at target in inDeltaTime" [J `BodyInterface.h:199-200`]）。Transform 的权威方必须二选一，避免双向覆盖（推断）。
5. **事件**：MT 版里，ContactListener 跑在 Jolt 的 pthread worker 上（`configureWorkerScripts`），只把 `(bodyA, bodyB, subShape, normal, depth, kind)` 写进 Jolt 堆里的 ring buffer（MT 版堆本身就是 SAB）或者单独的 SAB；step 之后由 physics worker 排序，再作为 ECS 事件发布 [J：回调顺序不确定；GD：线程局部收集再 flush]。自编译时可以把收集逻辑写成 C++ listener，完全不用 JS 回调（推断）。
6. **线程预算**：physics worker 本身算 1 个线程，`mMaxWorkerThreads ≈ 2–3` 时内部还有 2–3 个线程；剩下的核心给 ECS system worker（推断，需要在目标机器上调参）。

## 9. 自编译评估

- 步骤：装 emsdk 6.0.13 和 CMake，运行 `./build.sh`。可选项包括 `-DENABLE_SIMD=ON`、`-DENABLE_MULTI_THREADING=ON`、`-DDOUBLE_PRECISION=ON`、`-DCROSS_PLATFORM_DETERMINISTIC=ON`、`-DALLOW_MEMORY_GROWTH=ON`、`-DBUILD_WASM_COMPAT_ONLY=ON`（加速构建）、`-DENABLE_MEMORY_PROFILER=ON`（查泄漏）[JS README "Building", `CMakeLists.txt`]。"This project has only been compiled under Linux" [JS README]。
- 扩展方式：修改 `JoltJS.idl` + `JoltJS.h`。源码仍是官方 Jolt，只是多了 glue，符合"官方 Jolt"的约束（推断）。
- 有价值的自编译场景：(a) 单线程 + SIMD（不需要 COI 的部署或测试环境）；(b) C++ 批量 transform 导出和接触收集；(c) 内存增长或更大的初始堆；(d) 跨平台确定性；(e) 调整 `PTHREAD_POOL_SIZE`，避免预建 16 个 Worker。
- 已知坑：MT 与 asm.js 不兼容；SIMD 与 asm.js 不兼容 [JS `CMakeLists.txt`]；跨平台确定性构建在 1.1.1 之前会在 init 时 abort（#301，主干已修）。
- 成本估计：CI 里加一个 emsdk job，完整构建（Debug + Distribution × ST/MT）耗时**未测（未验证）**。

## Open uncertainties

1. **浏览器里的 MT 行为没有实测**：嵌套 Worker 里创建 pthread pool、Safari 当前版本的稳定性、`coi-serviceworker` 之外的正式 COOP/COEP 部署，都需要后续 ticket 在 Chromium、Firefox、Safari 上冒烟验证。
2. **`PTHREAD_POOL_SIZE=16` 的内存和启动成本**：init 约 230–260 ms（Node），16 个 Worker 的内存占用没有测。如果浏览器端过重，就要自编译降低 pool 大小。
3. **SIMD 与非 SIMD 结果是否总是逐位一致**：只有一个场景的证据，不能作为保证。锁步联机必须用 `CROSS_PLATFORM_DETERMINISTIC` 构建，并在多浏览器上对照验证。
4. **2D 性能**：Plane2D 的正确性已经验证，但和 Box2D v3 的性能对比没有数据；1 万级 2D 刚体场景需要基准。
5. **大规模同步**：每个 body 约 0.2 µs 是 Node 下的数据，浏览器和 MT 下可能不同。超过约 1 万 body 时是否必须自编译批量导出，要等实测。
6. **软体做裙摆的实际效果和成本**（每角色顶点数、回读与 GPU 上传开销）、**Cosserat rod 能否做头发**，都需要原型验证。GPU 发丝依赖 Jolt 官方是否推出 WebGPU compute 后端（目前没有迹象）。
7. **固定 128 MB 堆的上限**：开放世界级 body/mesh 数量能否放下，需要按目标场景估算。
8. Bevy 和其他 ECS 引擎的 Jolt 集成没有逐个核实。本文同步模式的依据主要是 Godot 源码和 Jolt 官方文档。
