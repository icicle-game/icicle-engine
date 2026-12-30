# 扩展模型：一张由 Plugin 填写、构建时冻结的 Registry；Override 按依赖关系定优先级，平级冲突报错

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

引擎所有可扩展的东西都进同一张 Registry：Component、Resource、Message、System、System Set、Schedule、Render Feature、Render Path、Published Resource、Shading Model、资产加载器、协议方法等等。每一项是一个 Registry Entry，由种类和 id 标识。种类本身也由 Plugin 通过公开 API 定义：`core` 定义 ECS 和协议方法的种类，`render` 定义 Render Feature、Shading Model 等种类，第三方 Plugin 也可以定义自己的种类（比如行为树节点），用的是同一个 API。所以引擎子系统没有特权入口，ADR-0008 的包方向（`core` 不认识 `render`）也自然成立。不管哪个种类，Plugin 能做的只有四件事：**新增**、**替换**、**停用**、**排序**（加 `before` / `after` 约束）。每个种类声明自己允许其中哪几件，以及替换时必须保持的契约，例如替换 Render Feature 必须发布同一组 Published Resource，替换 Shading Model 必须兼容原来的 Material Schema；Component、Resource、Message 这类数据契约不能替换或停用，只能由它的主人升版本并提供迁移。

id 的形式是 `<namespace>.<段>…`，例如 `icicle.Transform`、`icicle.transform.propagate`、`acme.outline`。第一段就是 Namespace，也是 Plugin 名字的第一段。Plugin 只能在自己的 Namespace 下新增，但可以对任何 Namespace 里的 Registry Entry 做 Override。Override 不改 id，所以别人对它的锚点和引用继续有效。`icicle`，以及检查协议里引擎自有的方法组名（`rpc`、`app`、`world`、`registry`、`render` 等，具体清单归 agent 接口的决策），都是引擎保留的 Namespace。

同一个 Registry Entry 被多个 Plugin Override 时，按依赖关系决定谁说了算：**外层优先，平级冲突报错**。如果 Plugin A 直接或间接地依赖（`requires`）Plugin B，A 就在 B 的外层，A 的 Override 生效。两个互不依赖的 Plugin 对同一项做了不同的 Override，App 构建失败，报错里点出两个 Plugin，并说明解法：在依赖它们俩的外层（通常就是 Game）再声明一次，或者让其中一个依赖另一个。同一个 Plugin 出现在依赖树的多处、配置不同时，用的也是这条规则。App 选项（`createApp` 的参数）在所有 Plugin 的外层。新增同一个 id 两次总是报错，要改别人的东西只能 Override。所有 Override 都先记下来，等全部 Plugin 的 `build` 跑完后统一解析，所以结果与调用先后无关，只由依赖关系决定。

Plugin 构建时先按顺序执行所有 `build(app, config)`，再按同一顺序执行可选的 `finish(app, config)`，最后解析 Override、冻结 Registry。两段同步执行，只能登记 Registry Entry，没有 World 或副作用。Task Pool 的每个 Worker 都重跑这两段（ADR-0007）。`finish` 可以通过 `app.added(kind)` 读取各 Plugin 已登记的条目，例如为每个含可动画字段的 Component 登记一个 System。`start(ctx)` 是异步的，只在 App Thread 上、Registry 冻结之后按 Plugin 顺序逐个等待执行一次，用来拿外部资源（GPU 设备、Jolt 的 Wasm 模块），并读取解析后的 Registry 搭建自己的运行时结构。`dispose(ctx)` 按相反顺序释放。Plugin 的配置必须是 JSON 数据（不能有函数、类实例、typed array），构建时检查。这比 ADR-0007 要求的「可结构化克隆」更严：配置还要原样出现在 Registry Report 里，也要能从 CLI 传进来。要改行为，就替换一个 Registry Entry，而不是往配置里塞回调。

Host 和 Driver 在 Plugin 体系之外：它们持有 App，而不是 App 的内容，所以 Plugin 既不能替换它们，它们也不登记 Registry Entry。Host 只在 `start` 里以能力的形式出现在 `ctx` 上。Executor 是 App 选项，在 Plugin 解析之前就要确定。

之所以这样定：灵活性要求任何子系统都能在不改引擎源码的情况下替换，而 agent 需要在一个地方看清「谁登记了什么、谁换掉了什么」；同时 ADR-0001 要求构建后冻结，ADR-0003 要求结果确定，ADR-0007 要求 Worker 能重建出同一套注册。一张统一的、按依赖关系解析的 Registry 同时满足这几条，而且每个子系统不必各自发明一套扩展 API。

## Considered Options

- **后注册的赢（Bevy 式按添加顺序覆盖）**：拒绝。添加顺序往往是偶然的（菱形依赖里两个兄弟谁先谁后），两个第三方 Plugin 碰在一起时结果悄悄取决于顺序，agent 不看 Report 就不知道哪个生效。
- **数字优先级（Unity Render Feature 顺序、WordPress hook priority）**：拒绝。数字之间没有语义，第三方会互相抬价，冲突仍然是静默的。
- **任何对同一项的第二次 Override 都报错**：拒绝。Game 覆盖一个已经被第三方 Plugin 替换过的引擎 System 是正常需求；外层本来就知道内层的存在。
- **每个子系统各有一套扩展 API**（`replaceSystem`、`addRenderFeature`、`registerShadingModel` 各管各的）：拒绝作为底层。命名、冲突规则和错误信息会各不相同，agent 要学 N 套。保留它们作为同一 Registry 之上的薄语法糖。
- **运行中热插拔 Plugin**：拒绝，ADR-0001 已定构建后冻结。替代办法是用另一组 Plugin 重建 App，再用 Scene 把状态带过去（World Hash 在存读档后不变，ADR-0012）。
- **只在 `start` 读取其他 Plugin 的登记**：`start` 读到的是冻结后的 Registry。按其他 Plugin 登记的内容生成 System，需要在冻结前的 `finish` 完成。
- **配置里允许回调**：拒绝。Worker 拿不到闭包，Report 也展示不了；行为一律走可替换的 Registry Entry。

## Consequences

- 在锚点、`replace`、`disable` 里引用一个不存在的 id 会让构建失败，报错带最接近的已注册 id 作为建议。暂不提供「对方存在才生效」的软锚点。
- App 构建一次性收集全部问题，抛出一个带结构化条目（稳定的错误码、种类、id、涉及的 Plugin）的构建错误，agent 可以一次改完。
- Registry Report 带结构 hash。Task Pool 的 Worker 重跑 `build` 和 `finish` 后，除了核对调度结构 hash（ADR-0012），也核对这个 hash。
- 要用 Parallel Executor，App 的根 Plugin 必须以「模块说明符 + 导出名 + JSON 配置」给出；Worker 从根模块的 import 里拿到其余 Plugin，所以只有根需要可寻址。
- 停用一个 System 时，它在线性顺序里留一个空位，经过它的先后约束仍然传递。停用一个 Render Feature 后，如果还有启用的 Render Feature 读它发布的 Published Resource，构建 Render Graph 时报错，点出双方。
- Plugin 的声明式编写与 `register` 清单语法由 ADR-0051 补充；底层 `AppBuilder` 原语与两段构建/解析模型保持不变。
