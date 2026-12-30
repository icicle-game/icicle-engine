# 包布局：只沿依赖边界拆包，依赖方向由工具强制

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).
>
> **Note:** 现行的工程与允许的依赖以 `IcicleEngine/Tests/Icicle.Architecture.Tests/PackageGraphTests.cs` 的 `AllowedEdges` 为准。按依赖边界拆分的规则仍然有效；[ADR-0087](0087-modules-a-game-can-leave-out.md) 补充了可选子系统什么时候单独成工程。

引擎在 pnpm workspace 里拆成 `@icicle-engine/*` 包。是否拆包只看依赖边界，不看子系统的名字。一块代码只有在以下情况才单独成包：它的依赖集合或运行环境约束不同（用到 Host 专属的全局对象、dawn.node 这类原生模块、jolt-physics 这类体积大且可选的第三方库，或者是可执行的 CLI）；或者某条依赖方向必须被强制。其余代码都只是包内的目录。之所以这样定，是因为包边界是唯一一种不靠自觉、由解析器和类型检查直接强制的边界，而包与包之间的重构比包内重构贵得多。ECS 内核（#11）的内部结构还没定，按子系统细拆就等于提前替它做了决定。

骨架期的包，以及每个包允许的运行时依赖：

| 包 | 内容 | 允许依赖 |
|---|---|---|
| `core` | App、Plugin、Step、World 与 ECS、Executor 与调度、Time/Rng、Scene、Host 与 Driver 的接口、检查协议的方法注册 | 无 |
| `gpu` | GPU Session、Capability Tier、Render Graph、Graph Snapshot | 无 |
| `render` | Extract、Geometry Pool / Instance Pool、Render Path 与 Render Feature（PBR、toon、描边、2D 精灵）、着色器 | `core`、`gpu`；动态加载 `text`（ADR-0070） |
| `physics-jolt` | Jolt 物理 Plugin | `core` |
| `host-browser` | Browser Host、实时 Driver、页面侧把 Game 挂到 canvas 的 bootstrap，以及浏览器下各 Worker 的入口文件 | `core` |
| `host-node` | Node Host（dawn.node、`worker_threads`）、固定步长 Driver、Headless run、截图编码与黄金图像比对，以及 Node 下各 Worker 的入口文件 | `core` |
| `cli` | `icicle` 命令 | `core`、`host-node` |

`examples/*` 是 Game 模块加上浏览器侧的启动页，运行时可以依赖除 `host-node`、`cli` 以外的任何包。

规则：

- **Host 无关的包**（除 `host-*` 和 `cli` 以外的所有包，以及 Game 模块）永远不依赖 `host-*`。`webgpu`（dawn.node）只能是 `host-node` 的运行时依赖，所以它不可能进入浏览器 bundle。
- `gpu` 不依赖 `core`，于是"Render Graph 不认识 ECS"由包边界直接保证。`render` 里只有 Extract 和 Plugin 入口可以 import `core` 的 World 相关部分；其余文件只能 import `core` 的数据契约原语（字段类型、`layoutOf`、Registry 种类定义），因为 Material Schema 复用 Component Schema 的字段与布局。Render Feature 只消费 Extract 的产物，不引用 World。
- Worker 入口文件放在 Host 包里，因为生成线程是 Host 的职责；入口文件只 import Host 无关包导出的 Worker 主函数。这样 Vite 和 Node 都只需要处理包内的相对 `new URL("./x.ts", import.meta.url)`。
- 每个包只通过 `package.json` 的 `exports` 暴露显式列出的入口：`.`，以及确实需要的子路径。深层 import 在解析阶段就会失败。
- 命名：`<子系统>` 是引擎自己定义的契约；`<子系统>-<后端>` 是绑定某个第三方库的实现，例如 `physics-jolt`；`host-<环境>` 是 Host。第三方的 Plugin 包在它们自己的 scope 下沿用同样的命名。
- scope 用 `@icicle-engine`，因为 npm 上的 `@icicle` 已属于另一个组织（ICICLE-ai）。

依赖方向由四层机制强制，任何一层都能单独拦住违规：pnpm 的隔离式 `node_modules`（没声明的依赖解析不到）；各包 `tsconfig.json` 的 `references` 与依赖一致（`tsc -b` 会报错）；Biome（`noUndeclaredDependencies`，devDependencies 只允许在测试和配置文件里 import；Host 无关代码启用 `noNodejsModules` 和 `noRestrictedGlobals`）；仓库根目录的一个单元测试，里面写着上表那张允许边的表，并逐个核对每个包的 `package.json` 和 `tsconfig.json`。

## Considered Options

- **一个包，靠子路径导出区分**：拒绝。dawn.node 不进浏览器 bundle、Render Graph 不认识 ECS，这些都只能靠约定来守。
- **按子系统细拆**（`ecs`、`app`、`scheduler`、`render-graph`、`materials`、`sprites`、`npr`……）：拒绝。它会预设 #10、#11 还没决定的内部结构；要同步维护的 `package.json` 和 `tsconfig.json` 成倍增加；跨包重构也更慢。不承载依赖约束的边界什么也换不来。
- **把 ECS 从 App 里拆成单独的包**：暂不拆。App 在构建时把 World 和调度一起冻结；等出现"只要 ECS、不要 App"的真实使用方时再拆。
- **GPU 测试夹具作为 `host-node` 的 devDependency 给各包使用**：拒绝。`core` 一旦需要 GPU 测试就会形成环。真实 GPU 的入口统一由根目录的测试 setup 从 Node Host 注入。

## Consequences

- 新增一个包，必须先在允许边的表里加一行，否则根目录的测试会失败，失败信息里写明哪条边不被允许。
- 将来会出现的包按同样的规则落位：后端无关的物理组件放 `physics`，再由 `physics-jolt` 依赖它（如果 #20 需要）；依赖较重的渲染适配（Spine、Live2D）放 `render-<名字>`；MCP 适配放 `mcp`（只在 Node 上）；给游戏工程用的 Vite 插件放 `vite`。
