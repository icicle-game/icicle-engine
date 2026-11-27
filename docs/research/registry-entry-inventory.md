# 全仓 Registry Entry 与编写痛点盘点：18 种 Kind 的注册模式与样板分析

调研日期：2026-11-27。一手源码基线：`main` 提交 `3298aa83`。统计范围覆盖全仓非测试生产代码（`packages/*/src`，排除 `*.test.*`、`src/test/**`、`src/fixtures/**`、`*.fixture.ts`）以及 `templates/` 与 `examples/`；测试辅助/夹具 Plugin 单独注明，不混入生产计数。全部 Kind 注册数量均通过静态源码盘点与运行 `createApp(...)` 导出 `RegistryReport` 双向核验一致。

## 核心结论

- **全仓内置 Registry Entry 种类严格为 18 种，无隐藏特权入口**：`packages/core` 定义 12 种，`packages/render` 定义 6 种；其他包与模板/示例均未调用 `defineKind`。生产代码（含 `templates/`、`examples/`）共登记 **268** 个 Registry Entry（引擎静态 **258** + `AnimationPlugin.finish` 全量引擎下动态生成 **4** + 模板/示例静态 **6**），分布在 **31** 个 `definePlugin` 与 **1** 个 `pluginGroup`（`RenderPlugins`）中。
- **高频与长尾呈显著二八分布**：`InspectionMethodKind`（91）、`ComponentKind`（47）、`SystemKind`（38，含 4 动态）、`ResourceKind`（23）、`RenderFeatureKind`（17）五类占全部条目的 **80.6%（216/268）**；其余 13 种 Kind 共 52 个条目，形态高度异构（数据契约、工厂闭包、导入器、着色模型、渲染通道、缩略图器等）。
- **`isolatedDeclarations: true` + `erasableSyntaxOnly: true` 是当前 ECS 数据声明的最大样板源**：46 个导出的 Component（47 中仅 `icicle.StepPoses` 未导出）、5 个 POD Resource、4 个 Message 全部被迫手写完整的泛型字段类型注解，仅导出 Component 的字段类型注解就重复了 **150** 行，且 `Camera`、`Projection` 等高频类型还需额外追加 `export type X = ComponentValue<typeof X>` 同名类型别名。
- **System 存在“声明-解构-调度三处割裂”与两类动态工厂边界**：33 个带参数解构的 `system(...)` 调用共重复书写 **128** 次参数键名；`system(...)` 定义与 `app.addSystems(schedule, [...], placement)` 分离在文件两头；`AnimationPlugin.finish` 依 `app.added(ComponentKind)` 动态生成 `icicle.animation.apply.<C>`，以及 `PhysicsPlugin` 的 `slot(name)` 占位工厂，属于无法被纯静态类声明替代的逃生口场景。
- **Inspection Method 面临“三处同步”样板**：91 个方法分散在 15 个文件中，每个方法同时维护运行时 `Schema`（`params`/`result`）、TS 类型与 `declare module "@icicle-engine/core/protocol-client"` 模块增强（9 处），且存在工厂批量生成（`world-methods.ts` 的 `single(...)` 生成 6 个写方法）与闭包配对（`debugDraw`/`highlight` 返回 `{ feature, method }`）两类特殊形态。
- **多 App 隔离与配置闭包构成新模型的硬边界**：`RenderPlugin.build` 中 `debugDraw`/`highlight` 按次创建 per-App 闭包状态，`AssetDirectoryPlugin` 等 4 个 `AssetSource` Plugin、`AssetResidencyPlugin`、`ForwardPlusPlugin`/`Path2dPlugin` 的 11 个延迟取 Resource 的 `RenderFeatureFactory` 均依赖 `build(app, config)` 或 `create({ session, world })` 的实例上下文——声明式元模型必须确保“零模块级可变状态”，并为配置驱动、延迟工厂和 `finish` 动态条目保留函数式逃生口。

---

## 一、18 种内置 Registry Entry 逐 Kind 清单

底层原语 `defineKind<T>(id, options)` 定义于 [`packages/core/src/registry.ts:25-27`](../../packages/core/src/registry.ts#L25-L27)，所有种类统一支持四个操作动词的子集：`add`、`replace`、`disable`、`order`。

### 1.1 总览表（`packages/core` 12 种 + `packages/render` 6 种）

| # | Kind 导出名与 id | 定义位置 | `verbs` | `anchorKinds` | `check` / `checkReplace` 契约 | 生产条目数（引擎+模板/示例） | 典型形态 |
| :-: | :--- | :--- | :--- | :--- | :--- | :-: | :--- |
| 1 | `ComponentKind`<br>`icicle.component` | [`packages/core/src/component.ts:391`](../../packages/core/src/component.ts#L391) | `add` | — | `check`: `version` 为正整数 | **47** (44+3) | `component()` 44 / `tag()` 2 / `objectComponent()` 1 |
| 2 | `ResourceKind`<br>`icicle.resource` | [`packages/core/src/resource.ts:66`](../../packages/core/src/resource.ts#L66) | `add` | — | `check`: `version` 为正整数 | **23** (23+0) | `resource()` 5 / `objectResource()` 18 |
| 3 | `MessageKind`<br>`icicle.message` | [`packages/core/src/message.ts:28`](../../packages/core/src/message.ts#L28) | `add` | — | — | **4** (4+0) | `message(id, fields)`（另 10 个 `track` 组件隐式生成 20 个 Lifecycle Message） |
| 4 | `SystemKind`<br>`icicle.system` | [`packages/core/src/system.ts:448`](../../packages/core/src/system.ts#L448) | `add`, `replace`, `disable`, `order` | `[SystemSetKind]` | — | **38** (31静+4动+3) | `system(id, params, run, opts?)` + `addSystems()`（另 3 个 Jolt `replace`） |
| 5 | `SystemSetKind`<br>`icicle.systemSet` | [`packages/core/src/system.ts:443`](../../packages/core/src/system.ts#L443) | `add`, `disable`, `order` | — | — | **4** (4+0) | `{ id }` 纯标识对象（1 处 `order`） |
| 6 | `ScheduleKind`<br>`icicle.schedule` | [`packages/core/src/schedule.ts:33`](../../packages/core/src/schedule.ts#L33) | `add`, `order` | — | — | **8** (8+0) | `{ id, edit? }`，在 `AppPlugin` 循环登记并链式 `order` |
| 7 | `AssetKindKind`<br>`icicle.assetKind` | [`packages/core/src/asset.ts:101`](../../packages/core/src/asset.ts#L101) | `add`, `replace`, `disable` | — | 构建期另由 `claimedExtensions` 查扩展名互斥 | **6** (6+0) | 对象字面量（`decode`, `encode?`, `inline?`, `author?`, `describe?`） |
| 8 | `AssetSourceKind`<br>`icicle.assetSource` | [`packages/core/src/asset.ts:181`](../../packages/core/src/asset.ts#L181) | `add`, `replace`, `disable` | — | `check`: `prefix` 为 `""` 或以 `"/"` 结尾 | **4** (4+0) | 均由 `build(app, config)` 闭包工厂按 `root`/`dir` 构造 |
| 9 | `ImporterKind`<br>`icicle.importer` | [`packages/core/src/importer.ts:72`](../../packages/core/src/importer.ts#L72) | `add`, `replace`, `disable` | — | `checkReplace`: `produces` 列表须完全一致 | **2** (2+0) | 对象字面量（含 `Schema<S>` + `defaults` + `import()` + 可选 `remap`/`kindOf`） |
| 10 | `MaterialMapperKind`<br>`icicle.materialMapper` | [`packages/core/src/importer.ts:43`](../../packages/core/src/importer.ts#L43) | `add`, `replace`, `disable` | — | — | **3** (3+0) | 对象字面量（`id`, `version`, `extension`, `map(m, ctx)`） |
| 11 | `InspectionMethodKind`<br>`icicle.inspection_method` | [`packages/core/src/inspection-method.ts:32`](../../packages/core/src/inspection-method.ts#L32) | `add`, `replace` | — | `check`: `<ns>.<snake_case>` 且 `params` 为 object<br>`checkReplace`: `effect`/`params.json`/`result.json` 不变 | **91** (91+0) | `inspectionMethod()` 23 / 显式类型字面量 62 / `single()` 工厂 6（另 2 处 Jolt `replace`） |
| 12 | `PerfCounterKind`<br>`icicle.perf_counter` | [`packages/core/src/perf.ts:25`](../../packages/core/src/perf.ts#L25) | `add`, `replace`, `disable` | — | — | **5** (5+0) | `{ id, read: (app) => number }`（4 个在 `build` 内联） |
| 13 | `RenderFeatureKind`<br>`icicle.renderFeature` | [`packages/render/src/extract/render-plugin.ts:94`](../../packages/render/src/extract/render-plugin.ts#L94) | `add`, `replace`, `disable`, `order` | — | Published Resource 契约在 `createRenderGraph` 校验 | **17** (17+0) | 全为 `RenderFeatureFactory`（`{ id, create(ctx) }`），其中 11 个从 Resource 懒查 |
| 14 | `RenderPathKind`<br>`icicle.renderPath` | [`packages/render/src/extract/render-plugin.ts:99`](../../packages/render/src/extract/render-plugin.ts#L99) | `add`, `replace` | — | — | **2** (2+0) | 纯数据对象 `{ id, features: [...] }` |
| 15 | `ShadingModelKind`<br>`icicle.shadingModel` | [`packages/render/src/materials/shading-model.ts:121`](../../packages/render/src/materials/shading-model.ts#L121) | `add`, `replace` | — | `check`: `version >= 1`<br>`checkReplace`: 校验版本、参数 WGSL 类型/enum、`switches`/`functions`/`migrate` 兼容 | **4** (4+0) | `defineShadingModel({ id, version, shader, schema, ... })` |
| 16 | `MaterialPassKind`<br>`icicle.materialPass` | [`packages/render/src/materials/material-pass.ts:15`](../../packages/render/src/materials/material-pass.ts#L15) | `add` | — | — | **5** (5+0) | 极简数据对象 `{ id, requires?, positionOnly? }` |
| 17 | `AssetResidencyKind`<br>`icicle.assetResidency` | [`packages/render/src/extract/asset-residency.ts:371`](../../packages/render/src/extract/asset-residency.ts#L371) | `add`, `replace` | — | — | **1** (1+0) | `AssetResidencyFactory`（`build` 内联闭包捕获 `config.budgets`） |
| 18 | `ThumbnailerKind`<br>`icicle.thumbnailer` | [`packages/render/src/extract/thumbnails.ts:34`](../../packages/render/src/extract/thumbnails.ts#L34) | `add`, `replace`, `disable` | — | — | **4** (4+0) | `{ id, draw(app, asset, size): Promise<Rgba> }` |
| **合计** | **18 种 Kind** | `core` 12 + `render` 6 | — | — | — | **268** | 引擎静态 258 + 动态 4 + 模板/示例 6 |

> 注：除上表 18 种 Kind 外，`packages/core/src/host-method.ts` 另有 7 个 `HostMethod`（`host.*`），但按 `GLOSSARY.md` 与 ADR-0017，Host Method 归属 Host 而不进 Registry。`packages/render/src/extract/render-plugin.ts:1345` 中的 `pickFeature(() => renderer)` 是唯一未进入 `RenderFeatureKind` 而在 `buildGraph()` 末尾直接追加的内部 Render Feature。

### 1.2 各类条目的关键形态与选项使用统计

1. **Component（47 个）**：
   - 接口形状：`Component<F>`（`fields`, `layout`, `object: false`）与 `ObjectComponent<T>`（`serialize?`, `object: true`），共享 `ComponentTraits`（`id`, `version`, `derived`, `sceneInstance`, `requires`, `track`, `migrate`）。
   - 选项真实使用频次：`derived: true` **8** 次、`requires: [...]` **10** 次、`track: true` **10** 次、`sceneInstance: true` **1** 次（[`packages/core/src/scene-instance.ts:69`](../../packages/core/src/scene-instance.ts#L69)）、`migrate` **1** 次（`SpawnedScene` v2，[`packages/core/src/scene-instance.ts:83`](../../packages/core/src/scene-instance.ts#L83)）、`serialize` **1** 次（`SceneId`，[`packages/core/src/scene.ts:429`](../../packages/core/src/scene.ts#L429)）。
   - 字段组合子频次（含 ShadingModel Schema 复用）：`array(...)` 94、`zeroReadsAs(...)` 37、`asset(...)` 20、`enumOf(...)` 17、`bounds(...)` 15、`color(...)` 14、`animatable(...)` 7、`slider(...)` 4、`fixedString(...)` 1（`Camera.path`）。
   - 仅 1 个未导出内部 Component：`icicle.StepPoses`（[`packages/physics/src/index.ts:124`](../../packages/physics/src/index.ts#L124)）。

2. **Resource（23 个）**：
   - 5 个 POD Resource（`Time`, `FixedTime`, `Rng`, `Gravity`, `PhysicsSettings`）全部为 `state: true`（默认）。
   - 18 个 Object Resource 中，17 个显式设 `{ state: false }`（纯运行时句柄/派生缓存），仅 1 个 `SortingLayers`（[`packages/render/src/extract/sprites.ts:103-116`](../../packages/render/src/extract/sprites.ts#L103-L116)）为 `state: true` 且提供自定义 `serialize`。
   - 3 个未导出内部 Object Resource：`icicle.jolt.Jolt`、`icicle.ViewMode`、`icicle.ViewOverride`。

3. **Message（4 个）**：
   - 全部导出且均为 POD：`AssetEvent`、`AnimationFinished`、`CollisionStarted`、`CollisionEnded`。

4. **System（36 处 `system()` 定义；全量运行态 35 + 模板/示例 3 = 38）**：
   - 选项真实使用频次：`edit: "skip"` **6** 次（`advance`、`lookAt`、`springBone`、`expressions`、`interpolate`、`vrmMaterials`）、`edit: "run"` **1** 次（`vrmMaterialsPreview`）、`parallel` **1** 次（`icicle.transform.propagate`，`{ parallel: "candidates", slicePartitions: 8 }`，[`packages/core/src/transform.ts:270`](../../packages/core/src/transform.ts#L270)）、显式 `pinned: true` **0** 次（所有 Pinned System 均通过 `world()` 或 Object Resource/Component 访问自动推断）。
   - 参数类型分布：36 个定义中，使用 `world()` 的 Exclusive System 达 **13** 个（主要集中在 Extract、Render、Jolt 同步与 `applyAssetLoads`），使用 `query(...)` 的 **22** 个，`res`/`resMut` **19** 个，`readMessages`/`writeMessages` **11** 个，`commands()` **3** 个，`hierarchy()` **5** 个，`logger()` **3** 个，`assetData(...)` **3** 个。

5. **RenderFeature（17 个）**：
   - 全部 17 个生产条目均为 `RenderFeatureFactory`（带 `create({ session, world })`），无一直接注册静态 `RenderFeature` 对象。
   - 按构造方式可分为三类：
     - **从 Resource 懒取子特征（11 个）**：`ForwardPlusPlugin` 循环注册 6 个 ViewFeature + 2 个 FrameFeature（[`packages/render/src/extract/forward-plus-plugin.ts:71-90`](../../packages/render/src/extract/forward-plus-plugin.ts#L71-L90)），`Path2dPlugin` 循环注册 3 个特征（[`packages/render/src/extract/path-2d-plugin.ts:46-52`](../../packages/render/src/extract/path-2d-plugin.ts#L46-L52)）。
     - **与 InspectionMethod 共享 per-App 闭包的配对工厂（2 个）**：`debugDraw(rendererOf)` 与 `highlight(rendererOf)` 在 `RenderPlugin.build` 中构造 `{ feature, method }`（[`packages/render/src/extract/render-plugin.ts:1261-1268`](../../packages/render/src/extract/render-plugin.ts#L1261-L1268)）。
     - **独立无状态工厂（4 个）**：`viewModeFeature`、`gridFeature`、内联 `icicle.image` 与 `icicle.tonemap`（[`packages/render/src/extract/render-plugin.ts:1269-1291`](../../packages/render/src/extract/render-plugin.ts#L1269-L1291)）。

6. **其余 13 种 Kind**：
   - `AssetKindKind`（6）：3 个 Authored Asset（`.iscene`、`.imaterial` 带 `extensions` + `author`，`.imaterial` 还带 `inline`）+ 3 个导入产物（`icicle.animationClip` 带 `encode` 供 `assetData` 跨线程读取，`icicle.vrm` 带 `encode`，`icicle.mesh` 带 `describe`）。
   - `ImporterKind`（2）与 `MaterialMapperKind`（3）：全部集中在 `packages/importers`，`Importer` 内嵌 `Schema<S>` 与 `defaults: S`。
   - `ShadingModelKind`（4）：通过 `defineShadingModel` 生成 WGSL `params` ShaderLibrary 与 `layout`；3 个 v2 模型共用 `migrateFrom1`（[`packages/render/src/forward-plus/shading-models.ts:343-474`](../../packages/render/src/forward-plus/shading-models.ts#L343-L474)），`toonShadingModel` 使用了可选钩子 `participates` 与 `outlineReach`。

---

## 二、Plugin 与 PluginGroup 组合模式盘点

### 2.1 全仓生产 Plugin 清单（共 31 个）

| 所属包 | Plugin 名 (`name`) | 源码位置 | 生命周期与元信息 | 关键特性 |
| :--- | :--- | :--- | :--- | :--- |
| `core` | `AppPlugin` (`icicle.app`) | [`packages/core/src/app.ts:153`](../../packages/core/src/app.ts#L153) | `defaults`, `build` | 自动注入根 Plugin；循环注册 8 个 Schedule 并链式 `order` |
| `core` | `InspectionPlugin` (`icicle.inspection`) | [`packages/core/src/inspection.ts:43`](../../packages/core/src/inspection.ts#L43) | `build` | 批量循环注册 52 个 InspectionMethod + 1 个 PerfCounter；导出了 `AddressedPlugin` |
| `core` | `DriverPlugin` (`icicle.driver`) | [`packages/core/src/driver.ts:129`](../../packages/core/src/driver.ts#L129) | `build` | 内联注册 3 个 `app.*` 控制方法；导出了 `AddressedPlugin` |
| `core` | `TransformPlugin` (`icicle.transform`) | [`packages/core/src/transform.ts:280`](../../packages/core/src/transform.ts#L280) | `build` | 注册 2 个 Component、2 个 SystemSet、1 个切片并行 System |
| `core` | `AnimationPlugin` (`icicle.animation`) | [`packages/core/src/animation.ts:914`](../../packages/core/src/animation.ts#L914) | `requires`, `build`, **`finish`** | **全仓唯一使用 `finish` 与 `app.added(ComponentKind)`** 动态生成 System |
| `core` | `VrmPlugin` (`icicle.vrm`) | [`packages/core/src/vrm.ts:826`](../../packages/core/src/vrm.ts#L826) | `requires`, `build` | 注册 8 个 Component、1 个 AssetKind、2 个方法、5 个带链式 `after` 的 System |
| `host-browser` | `ProjectAssetsPlugin` (`icicle.project`) | [`packages/host-browser/src/files.ts:96`](../../packages/host-browser/src/files.ts#L96) | `defaults`, `build` | 依赖 `config` `{ root, dir }` 构造 AssetSource；提供 `AddressedPlugin` 工厂 |
| `host-browser` | `BakedAssetsPlugin` (`icicle.baked`) | [`packages/host-browser/src/files.ts:139`](../../packages/host-browser/src/files.ts#L139) | `defaults`, `build` | 依赖 `config` `{ root }` 构造只读 baked AssetSource；提供 `AddressedPlugin` 工厂 |
| `host-node` | `AssetDirectoryPlugin` (`icicle.files`) | [`packages/host-node/src/file-asset-source.ts:16`](../../packages/host-node/src/file-asset-source.ts#L16) | `defaults`, `build` | 依赖 `config` `{ root }` 构造本地文件 AssetSource；提供 `AddressedPlugin` 工厂 |
| `host-node` | `BakedDirectoryPlugin` (`icicle.baked`) | [`packages/host-node/src/file-asset-source.ts:31`](../../packages/host-node/src/file-asset-source.ts#L31) | `defaults`, `build` | 依赖 `config` `{ root }` 构造本地 baked AssetSource；提供 `AddressedPlugin` 工厂 |
| `importers` | `ImportersPlugin` (`icicle.importers`) | [`packages/importers/src/importers-plugin.ts:7`](../../packages/importers/src/importers-plugin.ts#L7) | `build` | 注册 2 个 Importer + 3 个 MaterialMapper |
| `physics` | `PhysicsPlugin` (`icicle.physics`) | [`packages/physics/src/index.ts:359`](../../packages/physics/src/index.ts#L359) | `requires`（含契约 `"icicle.physics"`）, `build` | 后端中立契约：注册 3 个 `slot` 占位 System、2 个占位方法、12 个 Component |
| `physics-jolt` | `JoltPhysicsPlugin` (`icicle.jolt`) | [`packages/physics-jolt/src/index.ts:220`](../../packages/physics-jolt/src/index.ts#L220) | `defaults`, **`provides`**, `requires`, `build`, **`async start`**, **`dispose`** | **唯一 Backend 提供者**；5 处 `replace` + 条件 `disable` + Wasm 异步初始化与清理 |
| `render` | `RenderAssetsPlugin` (`icicle.renderAssets`) | [`packages/render/src/extract/asset-kinds.ts:97`](../../packages/render/src/extract/asset-kinds.ts#L97) | `build` | 注册 3 个 AssetKind、2 个 ShadingModel、1 个 Thumbnailer |
| `render` | `AssetResidencyPlugin` (`icicle.assetResidency`) | [`packages/render/src/extract/asset-residency.ts:562`](../../packages/render/src/extract/asset-residency.ts#L562) | `defaults`, `requires`, `build`, `async start` | `build` 中校验 `configSchema` 并闭包捕获 `config.budgets`；`start` 注册 Session Setup |
| `render` | `CameraPlugin` (`icicle.camera`) | [`packages/render/src/extract/camera.ts:119`](../../packages/render/src/extract/camera.ts#L119) | `requires`, `build` | 注册 `Projection`、`Camera` |
| `render` | `RenderViewsPlugin` (`icicle.renderViews`) | [`packages/render/src/extract/views.ts:125`](../../packages/render/src/extract/views.ts#L125) | `requires`, `build` | 注册 `RenderViews` Resource 与 Extract System |
| `render` | `ViewOverridePlugin` (`icicle.viewOverride`) | [`packages/render/src/extract/view-override.ts:378`](../../packages/render/src/extract/view-override.ts#L378) | `requires`, `build`, `start` | `start` 插入初始 ObjectResource |
| `render` | `ViewModePlugin` (`icicle.viewMode`) | [`packages/render/src/extract/view-mode.ts:129`](../../packages/render/src/extract/view-mode.ts#L129) | `requires`, `build`, `start` | `start` 插入初始 ObjectResource |
| `render` | `VisibilityPlugin` (`icicle.visibility`) | [`packages/render/src/extract/visibility.ts:157`](../../packages/render/src/extract/visibility.ts#L157) | `requires`, `build`, `start` | `start` 插入 `RenderHidden` 初始值 |
| `render` | `MeshRendererPlugin` (`icicle.meshRenderer`) | [`packages/render/src/extract/mesh-renderer.ts:251`](../../packages/render/src/extract/mesh-renderer.ts#L251) | `requires`, `build` | 注册 3 个 Component、1 个 Resource、1 个 PerfCounter、1 个 Extract System |
| `render` | `VrmMaterialsPlugin` (`icicle.vrm.materials`) | [`packages/render/src/extract/vrm-materials.ts:212`](../../packages/render/src/extract/vrm-materials.ts#L212) | `requires`, `build` | 仅注册 2 个 PostUpdate System（Play / Edit 双系统） |
| `render` | `SpritePlugin` (`icicle.sprite`) | [`packages/render/src/extract/sprites.ts:362`](../../packages/render/src/extract/sprites.ts#L362) | `requires`, `build`, `start` | `start` 插入 `SortingLayers` 与 `SpritePool` |
| `render` | `StudioThumbnailersPlugin` (`icicle.studioThumbnailers`) | [`packages/render/src/extract/thumbnail-studio.ts:560`](../../packages/render/src/extract/thumbnail-studio.ts#L560) | `build` | 注册 `material`、`scene` 两个 Thumbnailer |
| `render` | `RenderPlugin` (`icicle.render`) | [`packages/render/src/extract/render-plugin.ts:1256`](../../packages/render/src/extract/render-plugin.ts#L1256) | `defaults`, `requires`, `build`, **`async start`**, **`dispose`** | 核心渲染宿主：`build` 内建 per-App 闭包配对；`start` 管理 GPU Session 与设备丢失重建 |
| `render` | `ForwardPlusPlugin` (`icicle.forwardPlus`) | [`packages/render/src/extract/forward-plus-plugin.ts:57`](../../packages/render/src/extract/forward-plus-plugin.ts#L57) | `requires`, `build`, `async start` | 循环注册 8 个 RenderFeatureFactory；2 处跨 Plugin `order`；`start` 读 `ShadingModelKind` 建 Session Setup |
| `render` | `Path2dPlugin` (`icicle.2d`) | [`packages/render/src/extract/path-2d-plugin.ts:38`](../../packages/render/src/extract/path-2d-plugin.ts#L38) | `requires`, `build`, `async start` | 循环注册 3 个 RenderFeatureFactory；2 处跨 Plugin `order`；`start` 建 Session Setup |
| `render` | `ToonPlugin` (`icicle.toon`) | [`packages/render/src/extract/toon-plugin.ts:49`](../../packages/render/src/extract/toon-plugin.ts#L49) | `requires`, `build` | 注册 `toonShadingModel` + 2 个 Component |
| `templates/2d` | `game` (`game`) | [`templates/2d/src/game.ts:40`](../../templates/2d/src/game.ts#L40) | `requires`, `build` | 默认导出 Game；依赖 `[RenderPlugin, RenderPlugins, ImportersPlugin]` |
| `templates/3d` | `game` (`game`) | [`templates/3d/src/game.ts:40`](../../templates/3d/src/game.ts#L40) | `requires`, `build` | 默认导出 Game；依赖 `[RenderPlugin, RenderPlugins, ImportersPlugin]` |
| `examples/showcase` | `showcase` (`showcase`) | [`examples/showcase/src/game.ts:45`](../../examples/showcase/src/game.ts#L45) | `requires`, `build`, `start` | 唯一使用带配置元组 `[RenderPlugin, {...}]`、`[JoltPhysicsPlugin, {...}]` 的生产 Plugin；`start` 写灯光 |

> 另：测试辅助/夹具目录中还有 **17** 个 `definePlugin`（`packages/host-node/src/fixtures/` 12 个、`packages/cli/src/test/` 4 个、`packages/mcp/src/test/` 2 个、`packages/host-node/src/test/` 1 个、`packages/editor/src/test/` 1 个、`packages/physics-jolt/src/box-rain.fixture.ts` 1 个——共 17 个文件内 21 个实例，其中 `game-counter.ts` 和 `faults.ts` 各含 2 个），不计入上述 31 个生产 Plugin。

### 2.2 生命周期、配置、PluginGroup 与 Override 使用画像

- **`finish(app, config)`（1/31）**：仅 [`AnimationPlugin`](../../packages/core/src/animation.ts#L938-L945) 使用。它调用 `app.added(ComponentKind)` 筛选出含 `animatable` 字段的非 Object Component，并为每个组件生成 `icicle.animation.apply.<ComponentId>` System 挂进 `PostUpdate` 的 `icicle.animation` System Set。这验证了“按已登记元数据动态生成条目”是真实需求。
- **`defaults` 配置（8/31）**：全部为扁平或浅层 JSON 对象。存在三种消费方式：
  1. `build` 期驱动条目构造（4 个 `AssetSource` Plugin、`AssetResidencyPlugin` 捕获 `config.budgets`、`JoltPhysicsPlugin` 据 `config.interpolate` 条件 `disable`）。
  2. `build` 期手工校验（`AssetResidencyPlugin` 用 `schema.check` 抛 `AppBuildError("plugin/config-invalid")`）。
  3. `start` 期驱动外部资源或初始化（`RenderPlugin` 的 `width`/`height`、`JoltPhysicsPlugin` 的线程与容量参数；`AppPlugin` 则由 `createApp` 读取已解析的 `config` 初始化 `FixedTime`/`Rng`）。
- **`start`（10/31）与 `dispose`（2/31）**：
  - 同步 `start`（5 个）几乎只做一件事：`world.insertResource(...)` 初始化 Object Resource 或调整其属性。
  - 异步 `start`（5 个）处理 Wasm 加载（`JoltPhysicsPlugin`）、GPU Session 创建与设备丢失重建（`RenderPlugin`），以及通过 `renderer.onSession(...)` 注册跨设备重建的 Session Setup（`AssetResidencyPlugin`、`ForwardPlusPlugin`、`Path2dPlugin`）。
  - `dispose`（2 个）仅用于释放 Wasm/C++ 堆内存与销毁 `GPUDevice`。
- **`PluginGroup`（1 个生产定义）**：
  - 全仓仅 [`packages/render/src/extract/render-plugins.ts:7-11`](../../packages/render/src/extract/render-plugins.ts#L7-L11) 定义了 `RenderPlugins = pluginGroup("RenderPlugins", [RenderPlugin, ForwardPlusPlugin, Path2dPlugin])`。
  - **关键发现**：生产代码（含 `templates/` 与 `examples/`）中对 `PluginGroup` 的 `without` / `configure` / `replace` / `add` 链式操作调用次数均为 **0**（仅在 [`packages/core/src/plugin.test.ts:267-299`](../../packages/core/src/plugin.test.ts#L267-L299) 单元测试中被覆盖）。在实际业务中，`examples/showcase/src/game.ts:48-49` 采取在 `requires` 中并列写入 `[RenderPlugin, { width: 320, height: 180 }]` 与 `RenderPlugins` 的方式传参，依赖外层配置优先规则生效。
- **跨 Plugin `Override`（`replace` / `disable` / `order`）**：
  - `replace`（5 处）与 `disable`（1 处循环停用 2 项）：全部集中在 Backend 插件 [`JoltPhysicsPlugin`](../../packages/physics-jolt/src/index.ts#L236-L243)——将 `PhysicsPlugin` 的 3 个空槽 System 替换为真实实现、替换 2 个 `InspectionMethod` 的 `handle`（保持 `params`/`result` Schema 不变），并在 `!config.interpolate` 时停用 2 个插值 System。
  - 跨 Plugin `order`（4 处）：[`ForwardPlusPlugin`](../../packages/render/src/extract/forward-plus-plugin.ts#L93-L94) 与 [`Path2dPlugin`](../../packages/render/src/extract/path-2d-plugin.ts#L54-L55) 分别对 `RenderPlugin` 的 `icicle.tonemap`（`RenderFeatureKind`）和各自 Extract System（`SystemKind`）追加 `after` 锚点。
  - 同 Plugin 内显式 `order`（2 处）：`AppPlugin` 对 `ScheduleKind` 建主序链；`AnimationPlugin` 对自身 `SystemSetKind` `icicle.animation` 声明 `{ before: ["icicle.transform"] }`。

---

## 三、编写痛点与重复样板分类

结合 [`tsconfig.base.json`](../../tsconfig.base.json) 中启用的 `strict: true`、`exactOptionalPropertyTypes: true`、`erasableSyntaxOnly: true`、`isolatedDeclarations: true`，全仓生产代码暴露出六类结构性痛点：

### 3.1 `isolatedDeclarations` 强制的类型与 Schema 双写（最突出）

- **现象**：在函数式 API `component(id, version, fields, opts)`、`resource(...)`、`message(...)` 下，导出常量无法由编译器自动推导字面量键到 `Field<V>` 的映射类型（违反 `isolatedDeclarations`）。作者被迫为 **100% 的导出 POD Component（43/43）、导出 Tag（2/2）、导出 POD Resource（5/5）和导出 Message（4/4）** 手写完整的泛型参数：
  - 典型案例 [`packages/render/src/extract/camera.ts:35-96`](../../packages/render/src/extract/camera.ts#L35-L96)：`Projection`（8 字段）与 `Camera`（10 字段）每个字段的名字和类型在 `: Component<{ ... }>` 中写一遍、在运行时对象字面量里再写一遍，紧接着还要补一行 `export type Camera = ComponentValue<typeof Camera>`（同文件重复出现 3 次字段/类型定义）。
  - 典型案例 [`packages/physics/src/index.ts:147-220`](../../packages/physics/src/index.ts#L147-L220)：`Collider` 和 `Collider2D` 为避免双写爆炸，不得不额外抽离 `type RigidBodyFields` / `type SurfaceFields` 和工厂函数 `rigidBodyFields()` / `surfaceFields()`，把类型和值拆成平行的两套复用机制。
  - 典型案例 [`packages/core/src/time.ts:4-21`](../../packages/core/src/time.ts#L4-L21)：为 3 个 POD Resource 专门定义了辅助类型 `type Numbers<K extends string> = { readonly [P in K]: Field<number> }`，依然把每个字段名在类型字面量联合和对象字面量里各写一遍。
- **量化**：仅 46 个导出 Component 的显式类型注解就占用 **150 行** 纯重复代码；若用 `class` 声明字段（每个字段自带 TS 类型注解与装饰器/初始化器），`class` 本身天然满足 `isolatedDeclarations: true` 且同时充当值标识与 TS 类型，可直接消除这三处重复中的两处。

### 3.2 System 参数声明、回调解构与调度位置的三处割裂

- **参数键名双写**：`system(id, { q: query(...), time: res(Time) }, ({ q, time }) => ...)` 中，每个参数键在 `params` 对象和回调函数解构参数里必然写两遍。全仓 33 个带解构的 `system(...)` 累计重复写了 **128 个** 参数键名（平均每个 System 3.9 个参数）。
- **逻辑与调度分离**：System 的 `Schedule`（如 `PostUpdate`、`Extract`）、所属 `SystemSet`（`in`）以及 `before`/`after` 锚点并不在 `system(...)` 上声明，而写在文件末尾数百行外的 `Plugin.build` 的 `app.addSystems(...)` 里（如 [`packages/core/src/vrm.ts:453-578`](../../packages/core/src/vrm.ts#L453-L578) 与 [`L842-847`](../../packages/core/src/vrm.ts#L842-L847) 相距近 400 行）。阅读单个 System 时无法直接看出它在哪个 Schedule 运行、依赖谁先跑；修改锚点或复制模板时也容易漏改两处之一。
- **System 选项与 `addSystems` 选项语义相近却拆在两处**：`edit: "skip" | "run"`、`parallel`、`slicePartitions` 在 `system(..., options)` 第 4 参，而 `schedule`、`in`、`before`、`after` 在 `addSystems(schedule, [sys], placement)`，作者必须记住哪个选项归哪边。

### 3.3 Inspection Method 的三处同步与 Schema 样板

- **91 个方法**存在显著的样板放大：
  1. **运行时 `Schema` 与 TS 类型双写**：因 `isolatedDeclarations` 与公开协议类型分离，大量方法（62/91）放弃了能做类型推导的 `inspectionMethod(...)` 包装器，改写为 `const foo: InspectionMethod<FooParams, FooResult> = { id, summary, effect, params: schema.object(...), result: schema.object(...), handle(...) {} }`（如 [`packages/core/src/perf.ts:62-120`](../../packages/core/src/perf.ts#L62-L120)、[`packages/core/src/world-methods.ts:981-1008`](../../packages/core/src/world-methods.ts#L981-L1008)）。
  2. **手动 `declare module` 增强**：9 个文件（`protocol-client.ts` 本身及 `packages/render` 中 8 个模块）还需在文件末尾手写 `declare module "@icicle-engine/core/protocol-client" { interface InspectionMethods { ... } }`，保证客户端强类型调用，导致方法签名在 Schema、本地 type、协议表里出现第三份拷贝。
  3. **多方法注册重复**：`InspectionPlugin` 与 `RenderPlugin` 分别要手动列举 52 个与 18 个方法加入 `app.add(InspectionMethodKind, ...)`。

### 3.4 RenderFeature 的工厂套壳与 `PublishedResources` 声明割裂

- 全部 17 个生产 RenderFeature 都必须包一层 `{ id, create: ({ session, world }) => ... }` 工厂。尤其在 `ForwardPlusPlugin`（8 个）与 `Path2dPlugin`（3 个）中，11 个特征实际由 `start` 阶段 `createForwardPlus`/`createPath2d` 统一创建在单一实例上，却不得不在 `build` 中写 `for (const id of [...]) app.add(RenderFeatureKind, { id, create: ({ world }) => world.resource(ForwardPlus)?.features.find((f) => f.id === id) })` 这样的“按名反查胶水”。
- `PublishedResources` 类型同样靠 4 处手写 `declare module "@icicle-engine/gpu"` 维护，与特征运行时的 `publishes: [...]` 字符串列表彼此独立，缺乏单一事实来源。

### 3.5 非 ECS 资产与材质条目的结构异构性

- **`AssetKind`（6 个）**：每个种类实现的可选能力组合差异很大（`decode` 必选；`encode`/`inline`/`author`/`describe`/`extensions`/`bakedVersion` 按需组合），且逻辑重、条目少。
- **`Importer`（2 个）**：同时包含版本、扩展名、`produces` 契约、`Schema<S>` + `defaults: S`（又一处 `ImageSettings` TS 接口与 `schema.object` 双写，见 [`packages/importers/src/image-importer.ts:26-67`](../../packages/importers/src/image-importer.ts#L26-L67)）以及异步 `import(ctx)`。
- **`ShadingModel`（4 个）**：核心是 `schema` 字典 + WGSL 模块引用 + 少量可选方法（`participates`/`outlineReach`）。因 `defineShadingModel` 内部已返回 `ShadingModel<Fields>`，出口处写 `: ShadingModel` 即可满足 `isolatedDeclarations`，并未触发 Component 式的字段类型双写，但 `param(...)` 仍大量手写 `{ default, min, max, doc, evaluated }` 重复碎片（见 [`packages/render/src/forward-plus/shading-models.ts:351-455`](../../packages/render/src/forward-plus/shading-models.ts#L351-L455)）。

### 3.6 必须保留函数式逃生口的动态/闭包边界

新声明式模型**不应强行硬塞**以下 5 类真实模式，而应确保它们能与声明式条目在同一个 Plugin 内自然混用：

1. **`finish` 动态批量生成**：[`AnimationPlugin.finish`](../../packages/core/src/animation.ts#L938-L945) 依赖 `app.added(ComponentKind)` 在运行时枚举所有可动画 Component 并生成 N 个 `applySystem(c)`。
2. **模板化工厂批量生成条目**：[`world-methods.ts:745-749,1015-1027`](../../packages/core/src/world-methods.ts#L1015-L1027) 的 `single(op, id, summary)` 一次派生 6 个 CRUD `InspectionMethod`；[`packages/physics/src/index.ts:275,386-394`](../../packages/physics/src/index.ts#L386-L394) 的 `slot(name)` 派生 3 个后端占位 System；[`AppPlugin`](../../packages/core/src/app.ts#L157-L162) 循环注册 8 个 `Schedule` 并链式 `order`。
3. **跨条目共享 per-App 闭包状态**：[`debugDraw(rendererOf)`](../../packages/render/src/extract/debug-draw.ts#L303-L326) 与 [`highlight(rendererOf)`](../../packages/render/src/extract/highlight.ts#L281-L310) 在 `RenderPlugin.build` 内调用，每次 `createApp` 都生成独立闭包 `layers`/`entities` 并返回成对的 `{ feature, method }`（也可重构为挂载在私有 `ObjectResource` 上，但需显式评估是否值得动其运行时状态归属）。
4. **依赖 Plugin `config` 的条件/参数化注册**：4 个 `AssetSource` Plugin 依据 `config.{root,dir}` 生成 `AssetSource`；`AssetResidencyPlugin` 校验并捕获 `config.budgets`；`JoltPhysicsPlugin` 依据 `config.interpolate` 条件 `disable` System。
5. **共享 GPU 子系统内部拆出的多 RenderFeature**：`ForwardPlusPlugin`（8 个）与 `Path2dPlugin`（3 个）从 `createForwardPlus`/`createDeformer`/`createPath2d` 共享对象中按 id 暴露多个 `RenderFeatureFactory`。

---

## 四、全仓迁移足迹汇总（按包统计）

下表列出所有包的非测试生产文件数及需要参与声明式模型迁移的 Plugin 与 Registry Entry 精确分布，供后续按包拆解 `wayfinder:task` 切片使用：

| 包 / 目录 | 生产 TS/TSX 文件数 | 需迁移文件数（含定义/注册） | `Plugin` | `PluginGroup` | `Component` | `Resource` | `Message` | `System`（静+动/替） | `InspectionMethod` | 其余 Kind 条目 | 小计条目 |
| :--- | :-: | :-: | :-: | :-: | :-: | :-: | :-: | :-: | :-: | :-: | :-: |
| `packages/core` | 46 | 18 | 6 | 0 | 20 | 7 | 2 | 11 + 4动 | 62 | 15 (`8 Sch, 3 Set, 3 AssetKind, 1 Perf`) | **121** |
| `packages/render` | 48 | 25 | 15 | 1 | 12 | 12 | 0 | 14 | 24 | 40 (`17 RF, 2 RP, 4 SM, 5 MP, 1 AR, 4 Thumb, 3 AssetKind, 4 Perf`) | **102** |
| `packages/physics` | 3 | 3 | 1 | 0 | 12 | 3 | 2 | 5 | 5 | 1 (`1 Set`) | **28** |
| `packages/physics-jolt` | 3 | 1 | 1 | 0 | 0 | 1 | 0 | 1（+3替/2停） | 0（+2替） | 0 | **2**（+5覆写） |
| `packages/importers` | 7 | 4 | 1 | 0 | 0 | 0 | 0 | 0 | 0 | 5 (`2 Imp, 3 MatMap`) | **5** |
| `packages/host-browser` | 9 | 1 | 2 | 0 | 0 | 0 | 0 | 0 | 0 | 2 (`2 AssetSource`) | **2** |
| `packages/host-node` | 12 | 1 | 2 | 0 | 0 | 0 | 0 | 0 | 0 | 2 (`2 AssetSource`) | **2** |
| `templates/2d` | 1 | 1 | 1 | 0 | 1 | 0 | 0 | 1 | 0 | 0 | **2** |
| `templates/3d` | 1 | 1 | 1 | 0 | 1 | 0 | 0 | 1 | 0 | 0 | **2** |
| `examples/showcase` | 4 | 1 | 1 | 0 | 1 | 0 | 0 | 1 | 0 | 0 | **2** |
| 其余无注册包（`types`, `gpu`, `cli`, `mcp`, `vite`, `editor`, `editor-electron`, `examples/hello`） | 141 | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0 | **0** |
| **总计** | **275** | **56** | **31** | **1** | **47** | **23** | **4** | **38** | **91** | **65** | **268** |

> 说明：
> - 全部需要迁移的声明式注册代码严格集中在 **7 个引擎包 + 2 个模板 + 1 个示例，合计 56 个文件**；`packages/editor`（112 文件）、`packages/editor-electron`（15 文件）、`packages/gpu`（6 文件）、`cli`/`mcp`/`vite`/`types` 与 `examples/hello` 均不注册任何 Registry Entry（仅消费类型或运行 App）。
> - `packages/core` 与 `packages/render` 合计占总条目数的 **83.2%（223/268）**，后续落地切片宜按：`core`（基础元模型 + 核心插件）→ `physics` + `physics-jolt`（验证 Backend `provides`/`replace`/`disable`）→ `importers` + `host-node` + `host-browser`（验证资产/配置闭包）→ `render`（验证 6 种渲染 Kind 与多 Plugin 协作）→ `templates/` + `examples/showcase` 分批推进。

## 参考来源

- Registry 与 Plugin 解析实现：[`packages/core/src/registry.ts`](../../packages/core/src/registry.ts)、[`packages/core/src/plugin.ts`](../../packages/core/src/plugin.ts)、[`packages/core/src/app.ts`](../../packages/core/src/app.ts)
- 12 种 core Kind 定义：[`component.ts`](../../packages/core/src/component.ts)、[`resource.ts`](../../packages/core/src/resource.ts)、[`message.ts`](../../packages/core/src/message.ts)、[`system.ts`](../../packages/core/src/system.ts)、[`schedule.ts`](../../packages/core/src/schedule.ts)、[`asset.ts`](../../packages/core/src/asset.ts)、[`importer.ts`](../../packages/core/src/importer.ts)、[`inspection-method.ts`](../../packages/core/src/inspection-method.ts)、[`perf.ts`](../../packages/core/src/perf.ts)
- 6 种 render Kind 定义：[`render-plugin.ts`](../../packages/render/src/extract/render-plugin.ts)、[`asset-residency.ts`](../../packages/render/src/extract/asset-residency.ts)、[`thumbnails.ts`](../../packages/render/src/extract/thumbnails.ts)、[`shading-model.ts`](../../packages/render/src/materials/shading-model.ts)、[`material-pass.ts`](../../packages/render/src/materials/material-pass.ts)
- 相关 ADR 与术语表：[`GLOSSARY.md`](../../GLOSSARY.md)、[`ADR-0011`](../adr/0011-ecs-storage-and-component-model.md)、[`ADR-0012`](../adr/0012-schedule-order-commands-and-world-hash.md)、[`ADR-0017`](../adr/0017-registry-and-plugin-resolution.md)、[`tsconfig.base.json`](../../tsconfig.base.json)
