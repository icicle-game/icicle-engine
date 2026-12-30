# 着色器：WESL 源码放在 TS 模块里、运行时链接；GPU pipeline 一律异步创建，未就绪的 Draw Bucket 本帧不画

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

着色器源码用 WESL 写（WGSL 加 `import` 和 `@if/@elif/@else` 条件编译），以字符串形式放在 `.ts` 模块里，每个包导出一个 `WeslBundle` 对象（`{ name, edition, modules }`），这就是 Shader Library。`render` 在运行时用 `wesl` 链接器（精确锁版本，0.7.31，没有运行时依赖）把它们链接成 WGSL。之所以必须在运行时链接，有两个原因：一是 ADR-0009 禁止 `?static` 这类只有打包器才认识的 import；二是 Shading Model 可以由第三方 Plugin 或 agent 注册，Material 也是运行时的数据，所以需要的 Shader Variant 在构建期无法枚举。所有链接都经过 `render` 里唯一 import `wesl` 的那个文件，它对外只提供"Shader Library 集合 + 根模块 + 条件 → WGSL 与源码映射"这一个接口。引擎只用 WESL 的一个子集：`import`、`@if/@elif/@else`、`constants::` 和由宿主生成的虚拟模块（用来放由 Material Schema 生成的参数结构体）。这个子集足够小，真到需要的时候可以自己写一个链接器来替换，而不用改动任何着色器。

链接条件只有五个来源：Capability Tier、Optional Feature、Material Pass、Render State，以及 Shading Model 声明的有限开关。条件名都带命名空间前缀，引擎自己的用 `icicle_`。只改数值、不改代码结构的东西（工作组大小、级联数）用 WGSL `override`，同一个 shader module 可以生成多个 pipeline。各个 Shader Variant 共用同一份已解析的模块注册表（`linkRegistry`），每个模块只解析一次。

GPU pipeline 由 GPU Session 持有的 Pipeline Cache 管理。键由 Shader Variant 的输入（各 Shader Library 的内容 hash、根模块、条件）加 pipeline 描述符（附件格式、深度、剔除面、混合）组成；shader module 另按 WGSL 文本的 hash 缓存。键不同、但链接出的 WGSL 和描述符（标签除外）都相同的 render pipeline 共用一个 `GPURenderPipeline`：Shading Model 的开关或 Render State 不影响某个 Material Pass 的代码时，这些 Draw Bucket 在该 Pass 里落到同一个 pipeline 上。cull 每帧按 pipeline 给 Draw Bucket 排序，把 indirect 参数按这个顺序写，同一 pipeline 的 Draw Bucket 因而相邻，不管编号是否相邻，T2 都能把它们合成一次 multi-draw。pipeline 一律用 `createRenderPipelineAsync` / `createComputePipelineAsync` 创建，而且在 Material 出现时就提交创建请求，不等到第一次绘制。pipeline 还没就绪的 Draw Bucket 在这一帧直接不画，并在 Graph Snapshot 里记为 pending。创建失败的，改用引擎自带的纯色报错 pipeline（只读位置），编译信息通过源码映射对回 WESL 的模块和行号，经检查协议给出。两次 Step 之间可以 await 渲染侧的"全部就绪"；Headless run 截图和黄金图像测试默认先等它。

## Considered Options

- **wesl-plugin 的 `?static`，构建期链接**：拒绝。只在 Vite 里能用，违反 ADR-0009。
- **把代码生成的 WGSL 提交进仓库**：拒绝。第三方或 agent 写的 Shading Model 没法在运行时和引擎模块链接；Shader Variant 的集合要提前穷举；生成物和源码会不同步。
- **从一开始就自己写链接器**：暂不采用。名字解析和跨模块重名改写（mangling）要自己重写一遍，还得到一种 agent 不认识的方言。`wesl` 实测可用，自写链接器只作为退路。
- **用 TS 模板字符串拼接 WGSL**：拒绝。没有命名空间，两个第三方模块里的同名函数会冲突；条件编译也只能靠字符串操作。
- **同步的 `createRenderPipeline`**：拒绝。第一次用到某个 pipeline 时会卡住这一帧。
- **在 Step 里等 pipeline 就绪**：拒绝。Step 是同步调用，异步的 GPU 操作只能在 Step 之外完成（ADR-0007）。
- **未就绪时换用每个 Shading Model 自带的简化 pipeline**：拒绝。每个 Shading Model 都得多写一份；而直接不画同样不影响 gameplay（ADR-0003）。

## Consequences

- `render` 多了一个第三方运行时依赖 `wesl`。它的发布产物大约 324 KB（未压缩、未 minify），gzip 后约 87 KB，会进浏览器 bundle。以后可以在发布构建里预先链接已知的 Shader Variant，不影响 API。
- WESL 规范还处在 `2026_pre` edition。这个风险由上面的子集规则兜底：引擎只依赖子集里的语法。
- 着色器错误要到创建 pipeline 时才会暴露。所以 gpu-node 层提供一个测试辅助函数，把每个已注册 Shading Model 在每个 Material Pass、每个 Capability Tier 下都编译一遍，并检查 `getCompilationInfo()`；第三方可以对自己的 Shading Model 调用同一个函数。
- 设备丢失时，Pipeline Cache 随 GPU Session 一起丢弃。新的 GPU Session 上由重建出的 Render Feature 和 Material Table 重新提交同一组键的创建请求（旧请求的描述符引用旧 device 的对象，不能原样重放，见 ADR-0029），期间各帧照常 Step，只是不出图。
