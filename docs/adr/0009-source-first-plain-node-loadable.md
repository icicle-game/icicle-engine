# 源码直出：引擎包和 Game 模块不经构建、不依赖打包器插件即可加载

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

workspace 内各包的 `exports` 直接指向 `src/*.ts`，开发期没有构建步骤，TDD 循环里也没有 watch build，agent 改完源码就能直接测。约束还不止于此：任何引擎包和任何 Game 模块，都必须能被裸 Node 24（type stripping）、Vite 和 Vitest 原样加载。原因是 CLI 和 Node Host 要直接 import Game 模块（ADR-0001、ADR-0002），而 Task Pool 的每个 Worker 也要 import 同一组 Plugin 模块来重复注册（ADR-0007）。如果某条 import 只有打包器能理解，Headless run 和 Worker 里就加载不了它。已在本机验证：Node 24.20 能穿过 pnpm 的 workspace 符号链接，直接加载源码直出的包，在 `worker_threads` 里也一样。

由此得出的硬性规则：

- TypeScript 只用可擦除语法（`erasableSyntaxOnly`）：不用 enum、namespace 和参数属性。
- 相对 import 写 `.ts` 后缀。
- 引擎包和 Game 模块里不能出现只有打包器才理解的 import：`?raw`、`?url`、`.wesl?static`、CSS 等。着色器和资产只能以 TS 模块的形式进入代码，或者经由 Host IO 加载。

发布到 npm 不在骨架范围内。到需要发布时，再用 tsdown 产出 ESM 和 d.ts，通过 `publishConfig.exports` 切换到 dist。`isolatedDeclarations` 现在就开着，所以那时 d.ts 可以由 Oxc 生成，不依赖 TypeScript 7 尚未稳定的编程 API。

## Considered Options

- **每个包构建到 dist，开发时 watch**：拒绝。产物会过期，循环变慢，agent 也分不清自己测的是源码还是旧产物。
- **tsconfig `paths` 别名**：拒绝。这是第三套解析规则，Node 不认识。
- **CLI 通过 Vite 的 module runner 加载 Game**，从而允许插件式 import：拒绝。冷启动更慢；同时存在两套加载器，同一个 Game 在 Vite 和 Node 里的语义会不一样；Task Pool 的 Worker 也得各起一份 runner。
- **引擎着色器用 wesl-plugin（Vite 插件）组织**：拒绝，因为它只在 Vite 里可用。WESL 本身并没有被排除：运行时用 `wesl` 链接字符串源码，或者提交代码生成的结果，都符合上面的规则。具体怎么选，由着色器模块化的 ticket 决定。

## Consequences

- 外部项目从 `node_modules` 里消费 `.ts` 源码时，Node 会拒绝做 type stripping，所以从 npm 消费必须等发布构建；这是"外部使用必须等发布构建"仅剩的情形。Editor 打开的外部 Project 经自带引擎和解析器使用源码直出的包（ADR-0045）。仓库内的 examples 不受影响。
- 只依赖 TypeScript JS API 的工具（例如 TypeDoc 0.28）在 TS 7 下用不了，不引入。
- 唯一的例外是 `packages/editor`：它的 TSX 由 Solid 编译器编译，并可以 import Vite 原生处理的 `.css`，因为没有 Headless run 或 Task Pool Worker 会加载它（ADR-0034）。
