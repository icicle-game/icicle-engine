# 资产：源文件是唯一事实来源，Importer 是确定性纯函数；身份是 Asset Path；加载结果只在 Step 开头生效

> 已被 ADR-0041 取代。其骨架（源文件为准、确定性 Importer、Asset Path 身份、Step 开头生效）由 ADR-0041 重申；格式、缓存、重新导入、移动与发行部分以 ADR-0041 为准。

资产的事实来源是 Asset Source 里的源文件（glTF、VRM、PNG、JPEG、Material JSON、Scene JSON，以后加 KTX2 等），加上源文件旁可选的 Import Settings（`<文件名>.import.json`）。Importer 是一个纯函数：输入是源文件字节、Import Settings 和它经由上下文读到的依赖文件，输出是一个或多个 Asset 的 Baked Data；它不碰 World、不碰 GPU，同样的输入必须得到逐字节相同的输出。Baked Data 只是缓存，随时可以从源文件重建，所以它的格式可以随引擎版本自由改变，不需要迁移。同一个 Importer 在三处运行，结果相同：开发期在 App 加载资产时直接运行（浏览器和 Node 都一样，不需要构建步骤）；`icicle bake` 离线运行，产出 Baked Data 文件和 Asset Manifest；发行版只加载 Baked Data，不注册 Importer，于是 meshoptimizer、glTF 解析和图像解码都不进发行 bundle。这样选，是因为 agent 的循环是"放一个文件、改一行 JSON、跑起来截图"，中间不能夹一个容易忘、容易过期的构建步骤；而发行期又不能把导入代码和导入耗时带给玩家。

Asset Kind、Importer、Asset Source 和 Material Mapper 都是资产 Plugin 定义的 Registry 种类（ADR-0017），新增、替换、停用和冲突规则与其他 Registry Entry 相同。Importer 声明它认领的文件扩展名和它产出的 Asset Kind，替换它时产出的 Asset Kind 不能变；两个互不依赖的 Plugin 认领同一个扩展名时按平级冲突报错。Asset Source 按路径前缀挂载：Host 的文件 IO 挂在根上（Node Host 用文件系统；Browser Host 读走 `fetch`，开发期的写入和变更通知经 Relay 转给 dev server；Editor 的 Asset Source 经 Electron 主进程读写项目目录）；Plugin 自带的内置资产挂在 `@<Namespace>/` 下，例如 `@icicle/textures/white.png`。

资产的持久身份是 Asset Path：相对 Asset Source 根的路径，正斜杠，区分大小写，不允许 `..` 和 `:`；同一源文件导入出的多个 Asset 用 `#` 后的名字区分，例如 `characters/hero.vrm#mesh/Body`、`characters/hero.vrm#material/Skin`、`characters/hero.vrm#scene`。名字取源文件里唯一的名字，不唯一或没有名字时用序号。Scene、Material JSON 和 Inspection Protocol 里的资产引用按 ADR-0019 写成 `"<Asset Kind>:<Asset Path>"`，例如 `"icicle.mesh:characters/hero.vrm#mesh/Body"`；种类与字段声明的种类不符时，加载报错并给出字段路径。运行时组件字段里存的是 u32 的 Asset Handle（0 表示没有），它只在一次运行内有效，与 Entity 的数值一样不跨运行。Component Schema 为此增加一个 `asset(kind)` 字段类型：内存里是 u32，JSON 里是引用字符串，World Hash 里按引用字符串参与，所以 hash 不受 Handle 分配顺序影响。ECS 里只出现 Asset Handle；Texture Handle 等 GPU 侧的句柄只出现在 Material Table、Sprite Pool 这类 GPU 数据里，由 Extract 换算。代码里直接创建、没有 Asset Path 的 Asset（例如 `materials.create(…)`）是匿名 Asset：World Hash 按其数据的内容 hash 参与；Scene 保存时，能内联的种类（Material）内联成对象，不能内联的报错并给出字段路径。

加载是异步的，但只在 Step 的固定时刻生效。`assets.load(ref)` 立即返回 Handle（同一引用去重），读取和导入在 Step 之外进行。每次 Step 开始时（`first` Schedule 的第一个 System），已完成的加载按请求顺序生效，并写出资产事件 Message（loaded、failed、reloaded）；一次 Step 中途不会有资产突然就绪。资产状态是 loading、ready、failed 三者之一。渲染侧对还没就绪的资产照常 Step、不画：网格没就绪的实例不画；纹理没就绪时 Texture Handle 先指向白色占位纹理，失败时指向品红占位纹理。Headless run 的固定步长 Driver 默认在每次 Step 前等待 `assets.settled()`（所有加载及其传递依赖都已完成），所以同样的输入得到同样的 World Hash；实时 Driver 不等，资产到达的时刻和输入一样属于外部输入。重新加载就地替换数据：Handle 不变，Geometry Pool 区段、Texture Table 表项和 Material Table 记录随之重写，引用它们的实体不用改。

## Considered Options

- **只在运行时导入，不做离线烘焙**：拒绝。发行 bundle 要带 meshoptimizer、glTF 解析和图像解码，玩家每次加载都要重新切 Cluster、生成 mipmap。
- **只做离线烘焙，运行时只认引擎格式**（Unity、three-virtual-geometry 的 `.vgeo`）：拒绝。agent 每改一次源文件都要先跑烘焙，否则测到的是过期数据；Headless run 也多一个必需步骤。
- **在 Vite 插件里导入**（`import mesh from "./hero.vrm"`）：拒绝。违反 ADR-0009，Node Host 和 Task Pool 的 Worker 加载不了。
- **GUID 身份加 sidecar 元数据文件**（Unity `.meta`、Godot `uid://`）：拒绝。每个源文件都要多一个必须同步提交的文件，agent 写 Scene 前得先查 GUID；路径则一眼可读、可 diff。代价是移动文件会断引用，以后由一个"移动资产并改写所有引用"的 Inspection Method 来补。
- **内容 hash 作身份**：拒绝。改一个像素身份就变了。内容 hash 只用作 Baked Data 的缓存键和发行文件名。
- **把 Baked Data 定为事实来源**（导入一次后丢掉源文件）：拒绝。Baked Data 格式会随 Cluster、量化、压缩方案演进，以它为准就要写迁移；以源文件为准，升级只是重新导入。
- **用浏览器原生解码（`createImageBitmap`）**：拒绝。不同 Host 的解码结果可能不同（色彩管理、预乘），Importer 就不再确定。
- **加载完成时立刻生效**：拒绝。生效时刻取决于 IO 快慢，同样的输入会在不同的 Step 看到资产，破坏 ADR-0003。
- **在 Step 里同步等待加载**：拒绝。Step 是同步调用（ADR-0007）。

## Consequences

- Importer 不能读时钟、不能用随机数、不能依赖 Host 的原生解码器，图像解码用纯 JS 实现。"运行时导入与离线烘焙逐字节相同"是一条测试。
- 开发期的首次加载要付出导入耗时（实测 6.5 万三角形的网格切 Cluster 约 50 ms）。以后加 Baked Data 的磁盘缓存（Node）和在 Worker 里运行 Importer 来缓解，接口不变。
- 新增 `@icicle-engine/importers` 包，依赖 `core` 和 `render`，第三方运行时依赖为 `@gltf-transform/core`、`@gltf-transform/extensions`、`meshoptimizer`、`fast-png`、`jpeg-js`。`cli` 增加对它的依赖，用于 `icicle bake`；examples 可以依赖它（开发期导入），发行入口不注册它。Asset Handle、`asset(kind)` 字段类型、四个资产 Registry 种类和加载生命周期放在 `core`；Mesh、Texture、Material 三种 Asset Kind 的定义和 GPU 驻留放在 `render`；文件系统和 `fetch` 两种 Asset Source 分别放在 `host-node` 和 `host-browser`。
- 资产不属于 World 状态，不进 World Hash；进 hash 的只是组件字段里的引用字符串。gameplay 若根据加载状态分支，它的确定性就由 Driver 是否等待 `settled()` 决定。
- Editor 的 Asset Source 不经 Electron 主进程，而是与浏览器开发期相同，经 Project dev server 读写（ADR-0026）。
- Asset Source 的 `read` 必须区分"文件不存在"和"读取失败"：不存在时以 `name === "NotFoundError"` 的错误失败，其余失败用别的错误。判定只看错误名，第三方 Asset Source 不必引入 core 的 `NotFoundError` 类，抛 File System Access / OPFS 原生的 `DOMException("…", "NotFoundError")` 也算数。Import Settings 是可选文件，只有"不存在"才等于没有 Import Settings、全部取默认值；读取失败则导入以 failed 结束，`asset.configure` 报错且不写文件。这是一次有意的行为变化：以前任何读取错误都静默回退默认值，权限、网络或 dev server 的故障会被当成"没配置"，导入出与作者设定不同、却看不出错的 Baked Data。未遵守这条约定的第三方 Asset Source，读 `.import.json` 出错时从"静默用默认值"变为"导入失败"。没有给 Asset Source 加 `exists()`：错误名已经足够区分，接口更小，也省掉一次往返和检查与读取之间的竞态。
