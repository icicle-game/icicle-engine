# 零转译声明式编写与注册：用自描述 Registry Entry 与 Plugin.register 替代装饰器与命令式样板

> **Note:** 已由 [ADR-0077](0077-idiomatic-dotnet11-modernization.md) 取代：引擎与 Game 用 C# 编写，Component 用 `[IcicleComponent]` 加源生成器声明。

所有 Registry Entry 和 Plugin 都用可擦除的纯 TypeScript 函数工厂声明，不引入 `@decorator` 语法、编译期代码生成或额外运行时依赖，保持与源码直出（ADR-0009）完全一致：任何引擎包与 Game 模块仍可被裸 Node 24、Task Pool 的 Worker、Vite 与 Vitest 原样加载。

声明式编写建立在统一的 `Registrable` / `DefinedEntry<T, V>` 协议之上。每个 `Kind<T, V>` 都在类型上携带它允许的动词子集 `V`（`add` / `replace` / `disable` / `order`），并提供通用的 `Kind.define(value, anchors?)` 方法。`Kind.define` 与全部 `define*` 工厂在对象上附加不可枚举的 `Symbol.for("icicle.register")` 与 `Symbol.for("icicle.kind")` 元数据：它们不污染 `Object.keys`、`JSON.stringify` 或对象展开，同时在跨引擎副本混用时继续触发既有双份引擎诊断。任意第三方 Plugin 定义的自定义 `Kind` 无需另写工厂，即可直接通过 `MyKind.define(...)` 融入同一套声明式注册。

Plugin 通过声明式 `register` 接收 `RegisterItem` 数组（或 `(config) => RegisterItem[]` 函数，支持嵌套数组拍平与 falsy 跳过），与底层的 `AppBuilder.register(...)`、`add`/`replace`/`disable`/`order`/`addSystems` 原语以及 `build`/`finish` 钩子共存。日常编写全部走 `definePlugin({ name, register })` 与 `define*` 统一命名：

- **数据与字段**：`defineComponent`、`defineTag`、`defineObjectComponent`、`defineResource`、`defineObjectResource`、`defineMessage`（版本号移入可选参数且默认 `1`），字段修饰符收敛为不可变链式方法（`.default()`、`.animatable()`、`.bounds()`、`.slider()`、`.color()`）；需要 `isolatedDeclarations` 兼容导出标注时使用伴生接口加 `ComponentOf<T>` / `ResourceOf<T>` / `MessageOf<T>`。
- **调度与覆盖**：`defineSystem` 带 `on` 时返回可直接放进 `register` 的 `PlacedSystem`，不带 `on` 时返回独立 `System` 供 `replace` 使用；`parallelQuery` 取代查询上的布尔开关；`defineSystemSet`、`defineSchedule` 与顶层 `replace` / `disable` / `order` 支持直接传入已定义条目或 `(kind, id)`，并在编译期按 `Kind` 的动词子集校验是否允许该操作；`definePluginGroup` 统一命名。
- **协议与子系统**：`defineMethod` 与 `replaceMethod` 直接对接 `declare module "@icicle-engine/core/protocol-client"` 的 `InspectionMethods` 映射，自动约束 Schema 与处理器签名，消除参数接口、类型映射与方法实现的三处重复；`defineAssetKind`、`defineAssetSource`、`defineImporter`、`defineRenderFeature`、`defineRenderFeaturesFrom`、`defineShadingModel` 遵循同一协议，无特权路径，不破坏 ADR-0008 的包依赖方向。

之所以这样定：TypeScript 与 Node 24 的原生 type stripping 不支持运行装饰器，引入装饰器就必须为 CLI、Node Host、Vitest 和 Worker 全部引入额外转译层，直接违背 ADR-0009；同时 JavaScript 装饰器无法修饰顶层函数和纯数据对象，会迫使 System、Component Schema 和 Inspection Method 强行包装成类。纯函数描述符在注册阶段完成一次性组装，不改变 ECS 内存存储、Schedule 执行路径与确定性（ADR-0011、ADR-0012、ADR-0032），热路径零额外开销。

## Considered Options

- **Stage 3 / Legacy `@decorator` 语法**：拒绝。Node 24 type stripping 明确不支持装饰器执行，任何转译方案都会破坏 ADR-0009 的源码直出与零构建开发循环；且装饰器只能贴在类及其成员上，无法直接修饰函数式 System 与数据型 Component Schema。
- **同时保留旧工厂（`component` / `system` / `inspectionMethod` / 前缀字段包装等）作为别名**：拒绝。引擎仍在开发阶段，双轨命名会让 agent 与用户反复在两套写法之间犹豫；全仓统一到单一 `define*` 词汇表，只保留 `AppBuilder` 与 `Plugin.build` / `finish` 作为动态注册和跨 Plugin 派生（`app.added(kind)`）的底层原语。
- **把 `Symbol()` 作为注册协议键或用可枚举字段挂标记**：拒绝。局部 `Symbol()` 在双份引擎场景下无法识别；可枚举字段会污染序列化、快照和对象展开。不可枚举的 `Symbol.for` 兼顾透明性与跨副本诊断。
- **为 `Field` 的链式修饰符在每个字段实例上创建闭包**：拒绝。字段对象共享静态不可变方法函数，既保持 `{ ...field }` 展开兼容（如材质纹理和参数包装），又避免构造期多余闭包分配。
- **让 `core` 集中维护所有子系统的协议方法类型**：拒绝。违背 ADR-0008 的依赖方向。各子系统在自身 leaf 模块（如 `render/src/protocol.ts`、`physics/src/protocol.ts`）中集中做一次 `declare module` 扩充，`defineMethod` 自动读取该唯一类型来源。

## Consequences

- `Field` 上原有的只读动画模式属性改名为 `animate`，避免与链式修饰符方法 `.animatable()` 重名；JSON Schema 导出的 `"x-icicle": { animatable }` 字段名保持不变。
- `isolatedDeclarations: true` 下，包对外导出的 Component / Resource / Message / Method / AssetKind / Importer 需写轻量类型别名（`ComponentOf<T>`、`ResourceOf<T>`、`MessageOf<T>`、`MethodOf<K>` 等）；未启用 `isolatedDeclarations` 的普通 Game 项目和模板可直接零标注编写。
- 仍需读取其他 Plugin 已登记条目的动态派生逻辑继续使用 `Plugin.finish(app, config)` 与 `app.added(kind)`（ADR-0017）；`register` 仅处理声明式清单与基于配置的条件拼装。
- 全部 18 种内置 Registry Entry 种类均已具备类型安全的声明式入口，第三方扩展自定义 `Kind` 可零样板复用 `Kind.define`、`replace`、`disable`、`order` 与 `Plugin.register`。
