# 引擎自有资产格式与导入管线

调研日期：2026-11-24。读的版本：Bevy `v0.20.1`、Godot `4.7.2-stable` 的源码与 stable（4.7）文档；Unity 6000.6（6.6）手册与脚本 API（Unity 没有公开引擎源码）；Unreal `5.8.4-release` 源码（私有仓库，需 Epic 关联账号）与 5.8 文档；Defold `1.14.1` 源码与手册；O3DE `2610.0` 源码与 26.10 文档；three.js `r187` 手册。本仓库取 origin/main `09437e0`。导入耗时另有实测（见“实验”），脚本在 [`asset-pipeline-experiment/`](asset-pipeline-experiment/)。

## 结论

- **“引擎有自己的资产格式”在主流引擎里几乎都是两类东西。** 一类是作者直接编写的引擎资产（场景、预制体、材质、动画状态机等），格式由引擎定义，Unity、Godot、Defold、O3DE、Bevy 都用文本格式（YAML、`.tscn/.tres`、protobuf 文本、JSON、RON）。另一类是从源文件（PNG、glTF、FBX、WAV）导入出的产物（网格、纹理、动画片段），引擎把它当作可重建的缓存。六个引擎里只有 Unreal 把导入结果存成一个进版本库的引擎文件（`.uasset`），把源文件像素作为 editor-only 数据嵌进去，外部源文件只作为“重新导入”的参考。
- **“源文件是事实来源，导入产物是缓存”是主流做法，与 ADR-0024 一致。** Unity 称产物为 artifact，“可以随时从源资产重新生成”；Godot 要求提交 `.import`、不提交 `.godot/`；Bevy 的处理器把“无损：原始资产必须保留”写进设计原则，并说产物“一般不应进版本控制”；O3DE 的 Asset Cache “不要加进版本控制，可以删掉重建”；Defold 只在构建时编译源文件。新需求不必推翻 ADR-0024 的核心，要补的是它当时留空的部分：引擎自有文本资产的格式与扩展名、持久缓存、自动重新导入、`icicle bake` 与发行打包，以及“移动资产并改写引用”。
- **身份分两派，用路径的一派同样能在移动后保住引用。** 用 GUID / UID 的是 Unity（`.meta` 里的 guid）、Godot（`uid://`，引用里同时写 uid 和 path，uid 优先，失效时退回 path）、O3DE（源 UUID + subId；默认 UUID 由相对路径算出，随机 UUID 加 `.meta` 要按扩展名显式开启）。用路径的是 Unreal（对象路径 + Redirector）、Defold（项目绝对路径）、Bevy（`AssetPath`，`AssetId` 只在运行期有效）。走 GUID 的引擎，sidecar 文件必须跟着源文件一起移动，丢了就断引用；走路径的引擎靠编辑器在移动时改写引用（Defold、Godot 的文件面板、Unreal 的 Redirector + Fixup），在编辑器外移动都会断。所以两派的区别只在“编辑器外移动”，而 GUID 的代价是每个源文件多一个必须同步提交的 sidecar。
- **导入设置几乎都放在源文件旁的 sidecar 里**：Unity `.meta`、Godot `.import` 的 `[params]`、Bevy `<文件>.meta`（RON）、O3DE `<源文件>.assetinfo`（JSON）。Unreal 存在 `.uasset` 内部（`AssetImportData`）。Defold 没有逐文件设置，只有一份全项目的 `.texture_profiles`，按 glob 匹配。本引擎的 `<文件>.import.json` 属于主流做法。
- **缓存基本都放在项目内、不进版本库的目录里**：Unity `Library/`、Godot `.godot/imported/`、Bevy `imported_assets/Default`、Defold `build/`、O3DE `Cache/<平台>/`。只有 Unreal 5.4 起把本机 DDC 放在全机共享的 Zen 存储里。失效判定普遍是“源文件内容 hash + 设置 + 导入器版本 + 依赖”：Godot 先比 mtime、再比 md5，并比较 `importer_version`；Unity 把导入器版本、平台和导入时发现的依赖列为重新导入的依据；O3DE 用修改时间 + hash，外加 builder 指纹；Bevy 用 BLAKE3（`.meta` 文本 + 字节 + 依赖），但**不含处理器代码版本**；Defold 的源码里写着“TODO：builder 字节码的校验和”。
- **发行时所有引擎都打包导入产物，不打包源文件**（Godot `.pck` 放产物和精简过的 `.import` 重定向表，Unreal 是 cook 后的 `.utoc/.ucas`，Defold 是 `.arci/.arcd/.dmanifest`，O3DE 是从种子清单递归收集的 `.pak`，Unity 是 `sharedassets*.assets`）。例外是 Bevy 的默认 `Unprocessed` 模式：直接发行 `assets/` 里的源文件，例如 glTF。Defold 和 O3DE 只打包从入口可达的资产。Godot 可选在导出时把文本资源转成二进制。
- **本仓库现状**：ADR-0024 的规则大部分已经实现，但它预告的几块还不存在。`icicle bake` 命令没有实现，CLI 只有 `run / schema / serve / rpc / diff`。Asset Manifest 没有代码。没有 Baked Data 磁盘缓存：`importAsset` 已经算出覆盖 Importer id@version、Import Settings、Material Mapper 版本和全部读入文件字节的 `key`，也有测试，但没有调用方用它。Asset Source 接口只有 `read / write / list`，没有变更通知，重新导入只能由调用方显式 `asset.reload`。也没有移动、重命名、删除资产的方法。
- **实测**：在一台 i5-14490F 上用 Node 24 冷导入，52 万三角形的 glTF 要约 830 ms，2048² 的 PNG 或 JPEG 约 380–400 ms。命中缓存时 decode Baked Data 只要 1–5 ms。但如果用仓库自带的 JS FNV hasher 为缓存键哈希源文件，速度只有约 115 MB/s：14.7 MB 的 glb 要 128 ms，WebCrypto SHA-256 只要 12–14 ms。另一个发现关系到发行体积：Baked Texture 是带 mip 的未压缩 RGBA8，1.15 MB 的 2048² JPEG 烘焙后是 22.4 MB。
- **推荐**：保留 ADR-0024 的骨架（源文件为事实来源、确定性纯函数 Importer、Asset Path 身份、`#名字` 子资产、Step 开头生效），在它上面补齐以下几块。
  - **引擎自有文本资产**：Scene、Material、Project 等，用 TOML，按类型定扩展名。不新增“预制体”类型，Scene Instance 已经承担这个角色。
  - **从源文件提取成引擎资产的操作**：glTF Importer 产出的 `#material/*` 和 `#scene` 本来就是 Material JSON 和 Scene JSON，提取就是把这些字节写成文本文件。
  - **持久缓存**：放在项目内的 `.icicle/cache/`，用现成的 import key 做内容寻址，前面加一层按 mtime/size 的快速判定，哈希改用 WebCrypto SHA-256。
  - **dev server 监听文件**：由此驱动自动重新导入。
  - **`asset.move`**：改写所有引擎文本资产里的引用，只报告 Game 代码里的字符串引用。不引入 GUID / sidecar。
  - **`icicle bake`**：从起始 Scene 出发，收集可达资产并复用缓存，产出内容寻址的 Baked Data 与 Asset Manifest，把 TOML 文本资产转成运行期格式；纹理体积问题由传输压缩处理，以后用 KTX2。
  - **Unreal 式“导入后以引擎二进制为准”不采用**：它正是 ADR-0024 拒绝过的选项，理由依旧成立。

## 主流引擎对照

| | 源文件与产物 | 身份 | 导入设置 | 缓存位置与键 | 重新导入触发 | 移动 / 重命名 | 发行 |
| --- | --- | --- | --- | --- | --- | --- | --- |
| **Unity 6.6** | 源文件为准，artifact 是缓存 | `.meta` 里的 GUID；引用写 GUID + fileID | `.meta` | `Library/`（SourceAssetDB、ArtifactDB），artifact 按 hash 命名；Accelerator 共享缓存 | Refresh 发现改动；静态依赖（导入器 ID、导入器版本、目标平台）与动态依赖变化 | 编辑器内安全；编辑器外 `.meta` 要一起移动，丢了就生成新 GUID、引用断开 | `sharedassets*.assets`、`resources.assets` 等 |
| **Godot 4.7** | 源文件为准，产物进 `.godot/imported/` | `uid://`（`.import`、`.tscn/.tres` 头部、4.4 起脚本/着色器的 `.uid`）；引用同时写 uid 与 path | `.import` 的 `[params]`（进版本库） | `.godot/imported/<文件名>-<md5(路径)>.<扩展名>`；md5 另存 `.md5` 文件，以便 `.import` 进版本库 | 扫描时比 mtime，再比 md5、`importer_version`、设置、产物是否存在、`source_file` 是否变（移动） | 文件面板随文件移动 sidecar 并改写依赖者；编辑器外移动时 uid 仍能解析 | `.pck` 放产物 + 去掉 `[deps]/[params]` 的 `.import`；可选文本转二进制 |
| **Unreal 5.8** | 导入成 `.uasset`，源像素作为 editor-only 数据嵌入；外部文件只作重新导入参考 | 对象路径 `/Game/…`；移动留 Redirector | `.uasset` 内的 `AssetImportData`（源路径、时间戳、MD5；Interchange 还存 pipeline） | 平台派生数据进 DDC；5.4 起本机 DDC 是全机共享的 Zen 存储；键含格式版本 GUID、源内容 id、构建设置 | 手动重新导入或 Auto Reimport（监视目录） | Redirector + Fixup 重存引用者 | cook 后打成 `.utoc/.ucas`（IoStore） |
| **Bevy 0.20** | 默认 `Unprocessed` 直接加载源文件；`Processed` 模式由处理器写 `imported_assets/Default` | `AssetPath`（可带 `#label`）；`AssetId` 只在运行期有效 | `<文件>.meta`（RON：`meta_format_version`、`Load / Process / Ignore`） | `imported_assets/Default` + 预写日志 `imported_assets/log`；hash 是 BLAKE3（meta + 字节 + 依赖） | 文件监听；hash 与依赖都没变就跳过；不含处理器代码版本 | 只记错误日志，提示手动改依赖者的路径 | `Unprocessed` 发行源文件；`Processed` 发行处理后的目录 |
| **Defold 1.14** | 源文件被引擎文本文件直接引用，构建时编译 | 项目绝对路径 | 无逐文件设置；全项目 `.texture_profiles` 按 glob 匹配；模型等设置在引擎文本文件里 | `build/default/` + `_BobBuildState_`；签名 = SHA1(输入 SHA1 + builder 参数)；可选资源缓存键加引擎版本 | 每次构建比签名 | 编辑器内自动改写引用；编辑器外不改 | `.arci/.arcd/.dmanifest`，只含从 `game.project` 可达的资源 |
| **O3DE 26.10** | 源文件为准，Asset Processor 后台生成各平台产物 | AssetId = 源 UUID + subId；默认 UUID 由相对路径生成，`.meta` 随机 UUID 按扩展名选择开启 | `<源文件>.assetinfo`（JSON） | `Cache/<平台>/` + `assetdb.sqlite`（mtime、hash、builder 指纹） | mtime + hash、builder 指纹、源依赖 | 默认路径 UUID 随移动改变；开启 `.meta` 的类型要随文件移动 | 种子清单 → 递归依赖 → `.pak` |

各条出处：

- **Unity**：[资产数据库内容](https://docs.unity.com/en-us/engine/6000.6/manual/assets-and-media/asset-database/contents)（artifact “cached data because Unity can always regenerate them”，`Library` 不进版本库）、[资产元数据](https://docs.unity.com/en-us/engine/6000.6/manual/assets-and-media/import-assets/asset-metadata)（`.meta` 存 ID 与全部导入设置；丢失时“any reference to that asset is broken”）、[GUID + file ID](https://docs.unity.com/en-us/engine/6000.6/script-reference/unityeditor/assetdatabase/trygetguidandlocalfileidentifier)、[Refresh 与依赖](https://docs.unity.com/en-us/engine/6000.6/manual/assets-and-media/asset-database/refreshing)、[ArtifactKey](https://docs.unity.com/en-us/engine/6000.6/script-reference/unityeditor/experimental/artifactkey)（只写了 guid + importerType，artifact hash 的完整构成没有公开文档）、[发行产物](https://docs.unity.com/en-us/engine/6000.6/manual/building-and-publishing/build-content-output)、[序列化模式默认 Force Text](https://docs.unity.com/en-us/engine/6000.6/manual/unity-editor/editor-settings-reference/comp-manager-group/class-editor-manager)。
- **Godot**：[导入流程](https://docs.godotengine.org/en/stable/tutorials/assets_pipeline/import_process.html)；`.import` 的写法见 [`editor_file_system.cpp` L2944–L3035](https://github.com/godotengine/godot/blob/4.7.2-stable/editor/file_system/editor_file_system.cpp#L2944-L3035)；md5 另存，原因写在注释里：“stored separately so that the .import files can be version controlled”（[L3038–L3046](https://github.com/godotengine/godot/blob/4.7.2-stable/editor/file_system/editor_file_system.cpp#L3038-L3046)）；缓存文件名见 [`resource_importer.cpp` L541–L543](https://github.com/godotengine/godot/blob/4.7.2-stable/core/io/resource_importer.cpp#L541-L543)；重新导入判定见 [`_test_for_reimport` L590–L757](https://github.com/godotengine/godot/blob/4.7.2-stable/editor/file_system/editor_file_system.cpp#L590-L757)；引用里 uid 优先、失效退回 path，见 [`resource_format_text.cpp` L490–L506](https://github.com/godotengine/godot/blob/4.7.2-stable/scene/resources/resource_format_text.cpp#L490-L506)；4.4 的 `.uid` 文件见[官方博客](https://godotengine.org/article/uid-changes-coming-to-godot-4-4/)；文件面板的移动与改写见 [`filesystem_dock.cpp` L1565–L1574、L1676–L1706](https://github.com/godotengine/godot/blob/4.7.2-stable/editor/docks/filesystem_dock.cpp#L1676-L1706)；导出见 [`editor_export_platform.cpp` L1586–L1700](https://github.com/godotengine/godot/blob/4.7.2-stable/editor/export/editor_export_platform.cpp#L1586-L1700)。
- **Unreal**：[DDC](https://dev.epicgames.com/documentation/en-us/unreal-engine/using-derived-data-cache-in-unreal-engine?application_version=5.8)、[Redirector](https://dev.epicgames.com/documentation/en-us/unreal-engine/asset-redirectors-in-unreal-engine)、[Auto Reimport](https://dev.epicgames.com/documentation/en-us/unreal-engine/reimporting-assets-automatically-in-unreal-engine)、[Cooking](https://dev.epicgames.com/documentation/en-us/unreal-engine/cooking-content-in-unreal-engine?application_version=5.8)、[IoStore](https://dev.epicgames.com/documentation/unreal-engine/zen-loader-in-unreal-engine)；源码：`Texture.h` 中 editor-only 的 `FTextureSource`（[L1268–L1272](https://github.com/EpicGames/UnrealEngine/blob/5.8.4-release/Engine/Source/Runtime/Engine/Classes/Engine/Texture.h#L1268-L1272)）、`AssetImportData.h`（[L14–L50](https://github.com/EpicGames/UnrealEngine/blob/5.8.4-release/Engine/Source/Runtime/Engine/Classes/EditorFramework/AssetImportData.h#L14-L50)）、纹理 DDC 键（[`TextureDerivedData.cpp` L419–L470](https://github.com/EpicGames/UnrealEngine/blob/5.8.4-release/Engine/Source/Runtime/Engine/Private/TextureDerivedData.cpp#L419-L470)）。
- **Bevy**：`AssetMode` 与默认值见 [`lib.rs` L289–L350](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_asset/src/lib.rs#L289-L350)；设计原则见 [`processor/mod.rs` L1–L16](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_asset/src/processor/mod.rs#L1-L16)；`.meta` 结构见 [`meta.rs` L27–L110](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_asset/src/meta.rs#L27-L110)；BLAKE3 hash 见 [L281–L317](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_asset/src/meta.rs#L281-L317)；跳过规则见 [`processor/mod.rs` L1108–L1144](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_asset/src/processor/mod.rs#L1108-L1144)；重命名只记日志见 [L1722–L1746](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_asset/src/processor/mod.rs#L1722-L1746)；`AssetId` 只在运行期有效见 [`id.rs` L15–L46](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_asset/src/id.rs#L15-L46)；`asset_processor` 不在默认 feature 里，见 [`cargo_features.md`](https://github.com/bevyengine/bevy/blob/v0.20.1/docs/cargo_features.md)；0.12 发布说明写着 “We don't yet recommend it for most use cases” 和“还没有 asset migrations”（[Bevy 0.12](https://bevy.org/news/bevy-0-12/)）。另外，0.20.1 的文档注释说缺 `.meta` 时会自动在源目录生成，但代码只在内存里构造默认 meta，不写文件（[L1075–L1093](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_asset/src/processor/mod.rs#L1075-L1093)）。
- **Defold**：[导入模型](https://defold.com/manuals/importing-models/)、[Bob](https://defold.com/manuals/bob/)（只构建从 `game.project` 可达的资源）、[纹理 profile](https://defold.com/manuals/texture-profiles/)、[重构](https://defold.com/manuals/refactoring/)（编辑器内移动自动改引用，编辑器外不改）；任务签名见 [`Task.java` L268–L287](https://github.com/defold/defold/blob/1.14.1/com.dynamo.cr/com.dynamo.cr.bob/src/com/dynamo/bob/Task.java#L268-L287)，builder 代码没进签名见 [`Builder.java` L172–L177](https://github.com/defold/defold/blob/1.14.1/com.dynamo.cr/com.dynamo.cr.bob/src/com/dynamo/bob/Builder.java#L172-L177)；引擎文件是 protobuf 文本格式，见 [`protobuf.clj` L871–L880](https://github.com/defold/defold/blob/1.14.1/editor/src/clj/editor/protobuf.clj#L871-L880)。
- **O3DE**：[Asset Processor](https://docs.o3de.org/docs/user-guide/assets/asset-processor/)、[身份与依赖](https://docs.o3de.org/docs/user-guide/assets/pipeline/asset-dependencies-and-identifiers/)（“source asset UUID is generated based on the file name and scan directory relative path”）、[Asset Cache](https://docs.o3de.org/docs/user-guide/assets/pipeline/asset-cache/)、[asset 数据库](https://docs.o3de.org/docs/user-guide/assets/asset-processor/asset-database/)、[Asset Bundler](https://docs.o3de.org/docs/user-guide/packaging/asset-bundler/overview/)；按扩展名开启的随机 UUID 见 [`UuidManager.h` L32–L68](https://github.com/o3de/o3de/blob/2610.0/Code/Tools/AssetProcessor/native/utilities/UuidManager.h#L32-L68)；prefab 里的引用同时写 `assetId` 和 `assetHint` 路径，见 [`Basic.prefab` L66–L72](https://github.com/o3de/o3de/blob/2610.0/Assets/Editor/Prefabs/Basic.prefab#L66-L72)。默认配置下没有开启任何 `.meta` 类型，这一点是从配置文件推断的。O3DE 发行版默认从哪里加载，文档那一句没能读全，未核实。

### 直接发行 glTF

three.js 手册推荐 glTF，因为它“focused on runtime asset delivery”（[r187 手册](https://github.com/mrdoob/three.js/blob/r187/manual/pages/loading-3d-models.html#L56-L62)）。Bevy 的默认模式也是直接发行 glTF。Godot 能在运行期用 `GLTFDocument` 加载 glTF，但文档说这“less efficient”，只适合用户提供的内容（[运行期加载](https://docs.godotengine.org/en/stable/tutorials/io/runtime_file_loading_and_saving.html)）。Defold 引用 glTF，但在构建时编译。对本引擎来说，直接发行源文件就等于把 Importer 带进发行包，ADR-0024 已经拒绝了这种做法（要带上 meshoptimizer、glTF 解析和图像解码，每次加载还要重新切 Cluster）。

## 引擎自有资产通常有哪些类型

| 类别 | Unity | Godot | Defold | O3DE | Bevy | 本引擎现状 |
| --- | --- | --- | --- | --- | --- | --- |
| 场景 / 关卡 | `.unity`（YAML） | `.tscn`（文本）/ `.scn` | `.collection`（protobuf 文本） | `.prefab`（JSON） | `.scn.ron`（RON）；`.bsn` 还在路线图上 | `icicle.scene`：`*.scene.json`，作者编写；glTF 的 `#scene` 是导入产物（也是 Scene JSON） |
| 预制体 / 嵌套场景 | `.prefab`（YAML） | 同 `.tscn` | `.go`、嵌套 `.collection` | 同 `.prefab` | 同场景 | 没有单独类型：Scene Instance 引用一个 Scene，子树是派生内容（ADR-0031 拒绝了覆盖） |
| 材质 | `.mat`（YAML） | `.tres` | `.material` | `.material`（JSON，引用 `.materialtype`） | Rust 类型，没有文件格式（未核实） | `icicle.material`：`*.material.json`，作者编写；glTF 的 `#material/*` 由 Material Mapper 产出，也是 Material JSON |
| 着色器 / 材质类型 | `.shader` | `.gdshader` | `.vp/.fp` | `.materialtype`、`.azsl` | `.wgsl` | Shading Model 是代码里注册的 Registry Entry（ADR-0014），不是资产 |
| 网格 | 从模型导入 | 从 glTF/FBX 导入（`.scn`） | 构建时从 glTF 编译 | SceneAPI 产物 | glTF 子资产 | `icicle.mesh`，只由 glTF 导入产出（Baked Mesh，二进制） |
| 纹理 | 从图像导入 | `.ctex` | 构建时按 profile 处理 | `.streamingimage` 等产物 | 图像，可预压缩 | `icicle.texture`，只由 PNG/JPEG/glTF 导入产出（Baked Texture，RGBA8） |
| 动画片段 | 从模型导入，或 `.anim`（YAML） | 导入，或 `.tres`/`.res` | 从 glTF 导入 | motion 产物 | glTF 子资产 | `icicle.animationClip`，只由 glTF 导入产出 |
| 动画状态机 | `.controller`（YAML） | `AnimationTree` 资源 | 无 | 动画图 | 代码 | 没有 |
| 骨骼 | 模型的一部分 | 场景的一部分 | 模型的一部分 | actor 产物 | 场景的一部分 | Joint 是 Entity，在 `#scene` 里（ADR-0028），Skin 数据在 Baked Mesh 里；`icicle.vrm` 存 VRM 元数据 |
| 物理材质 | `.physicMaterial` | `PhysicsMaterial` `.tres` | 组件字段 | `.physxmaterial` | 代码 | 摩擦、弹性是 Collider 组件的字段，不是资产 |

共同点：作者编写的资产是文本，进版本库，由编辑器读写；导入产物是二进制，不进版本库。Unity 和 Godot 都允许把模型里的材质、动画“提取”成独立的引擎资产，提取后由作者维护，源文件重新导入时不再覆盖它。

## 本仓库现状

### ADR 定下的规则

- **ADR-0024**：
  - 事实来源是源文件（glTF、VRM、PNG、JPEG、Material JSON、Scene JSON）加上源文件旁可选的 `<文件名>.import.json`。
  - Importer 是确定性纯函数，输出 Baked Data。Baked Data“只是缓存”，格式可随引擎版本改变，不需要迁移。
  - 同一个 Importer 在三处运行：开发期加载时、`icicle bake` 离线运行、发行版只加载 Baked Data（不注册 Importer）。
  - 身份是 Asset Path，子资产用 `#名字` 区分，引用写成 `"<Asset Kind>:<Asset Path>"`。
  - 明确拒绝了：只做离线烘焙（Unity 式）、GUID 加 sidecar（Unity `.meta`、Godot `uid://`，理由是每个源文件都要多一个必须同步提交的文件，agent 写 Scene 前还得先查 GUID）、内容 hash 作身份、以 Baked Data 为事实来源（Unreal 式）。
  - 记为以后再做的：移动会断引用，以后由“移动资产并改写所有引用”的 Inspection Method 补上；Baked Data 的磁盘缓存。
- **ADR-0025**：纹理在导入时重采样到 256 / 512 / 1024 / 2048 四档方形尺寸，生成 mip，Baked Data 全是未压缩 RGBA8；压缩纹理以后经 KTX2 加入。
- **ADR-0031**：Asset 的生命周期只由显式 load / release 决定；`asset.referrers` / `asset.unreferenced` 能列出引用者（所有组件和 Resource 的 `asset` 字段，加上 decode 时用 `ctx.load` 请求的依赖）。这条与格式和导入管线无关，换格式不需要动它。

### 代码

- **`packages/core/src/importer.ts`**：
  - `Importer` 有 `id`、`version`、`extensions`、`produces`、`kindOf`、`settings`（Schema）和 `defaults`。
  - `importSettings` 读 `${path}.import.json`，只有 `NotFoundError` 才等于“没有设置”，再把它叠加到 defaults 上。
  - `importAsset` 运行 Importer，并算出 `key`：依次 hash `id@version`、设置的 JSON、每个 Material Mapper 的 `id@version`、每个读入文件的路径和字节。这个 key 有测试（`importer.test.ts`：“the import key changes with the Importer version, the Import Settings and every file read”），但**整个仓库没有代码使用它**。
  - 两个 Importer 认领同一扩展名时报 `asset/extension-claimed`。
- **`packages/core/src/asset.ts`**：
  - `AssetKind`：`decode`，可选 `encode`、`inline`、`describe`。
  - `AssetSource`：`read`、可选 `write`、`list`，**没有变更通知**。
  - `asset(kind)` 字段类型，`assetPath` / `parseAssetRef` 校验路径。
  - 每次加载都重新运行 Importer。代码里的 shortcut 注释写着，同一文件的每个子资产都会把整个文件再导入一遍。
  - 没有 Importer 认领的文件，按原字节交给 `decode`。Scene 和 Material 就是这样加载的：它们没有 Importer，Asset Kind 直接 `JSON.parse`。
- **Registry 种类**：`icicle.assetKind`、`icicle.importer`、`icicle.assetSource`、`icicle.materialMapper`，都可以 add / replace / disable（ADR-0017）。
- **已注册的 Asset Kind**：

  | Asset Kind | 定义处 | 来源 |
  | --- | --- | --- |
  | `icicle.scene` | `packages/core/src/scene-instance.ts`（`App` 默认注册） | 作者编写的 `*.scene.json`，或 glTF Importer 的 `#scene` |
  | `icicle.material` | `packages/render/src/extract/asset-kinds.ts` | 作者编写的 `*.material.json`，或 glTF Importer 的 `#material/*`（Material Mapper 产出，同样是 Material JSON）；Scene 里可以内联 |
  | `icicle.mesh` | 同上 | glTF Importer 的 `#mesh/*`（Baked Mesh，二进制） |
  | `icicle.texture` | 同上 | 图像 Importer（`.png/.jpg/.jpeg`），或 glTF Importer 的 `#texture/*`（Baked Texture，二进制） |
  | `icicle.animationClip` | `packages/core/src/animation.ts` | glTF Importer 的 `#animation/*`（二进制） |
  | `icicle.vrm` | `packages/core/src/vrm.ts` | glTF Importer 的 `#vrm`（JSON） |

- **`packages/importers`**：`icicle.image@1`（PNG/JPEG，纯 JS 解码）和 `icicle.gltf@4`（`.gltf/.glb/.vrm`，产出上表除 Scene 以外的五种，以及 `#scene`），外加 3 个 Material Mapper（glTF PBR、unlit、VRM MToon）。glTF Importer 的 `#material/*` 和 `#scene` 产物本身就是 Material JSON 和 Scene JSON 文本（`gltf-importer.ts` 的 `utf8(mapper.map(…))` 和 `JSON.stringify({ format: "icicle.scene@1", … })`）。
- **`packages/cli`**：命令只有 `run / schema / serve / rpc / diff`（`cli.ts` L42–L47）。**`icicle bake` 不存在**，Asset Manifest 也没有代码；GLOSSARY 里的 Bake、Asset Manifest 两个词条描述的是尚未实现的东西。
- **Inspection 方法**（`packages/core/src/asset-methods.ts`）：`asset.list / info / referrers / unreferenced / changes / file / importers / load / reload / release / write / configure`。
  - `asset.configure` 用 JSON Merge Patch 改写 `.import.json`。Editor 的资源面板在 configure 之后自己调 `asset.reload`（`packages/editor/src/asset-browser.ts`）。
  - **没有 move / rename / delete**。
- **项目内隐藏目录已经存在**：`.icicle/`（`endpoint.json`、`editor/layout.json`、`editor/play.scene.json`），仓库 `.gitignore` 已经忽略它。
- **项目文件**：`icicle.json`（`format: "icicle.project@1"`，`game`、`assets`、`startScene`、`settings`），见 `packages/core/src/project.ts`。

## 实验：导入耗时与缓存收益

在 `packages/importers` 里用 Node 24.20.0 直接运行（不经 Vitest）。CPU 是 Intel i5-14490F。依赖版本：`@gltf-transform/core` 4.5.1、`meshoptimizer` 1.3.0、`fast-png` 8.0.0、`jpeg-js` 0.4.4。

- **输入**：程序生成的规则网格 glb（带 POSITION、NORMAL、TEXCOORD_0，各 2·n² 个三角形）；带噪声的 PNG；质量 85 的 JPEG。
- **测法**：每项冷导入 3 次。“命中缓存”时要做两件事：用仓库的 `createHasher` 哈希源文件（算缓存键），再 decode Baked Data；这两项各取 3 次的平均。

| 输入 | 源文件 | Baked Data | 冷导入（3 次） | hash 源文件（仓库 FNV） | decode Baked Data |
| --- | --- | --- | --- | --- | --- |
| glb，32 768 三角形 | 0.93 MB | 1.06 MB | 70 / 55 / 49 ms | 8.1 ms | 0.3 ms |
| glb，131 072 三角形 | 3.69 MB | 4.23 MB | 217 / 220 / 200 ms | 32.2 ms | 1.0 ms |
| glb，524 288 三角形 | 14.71 MB | 16.95 MB | 849 / 831 / 832 ms | 128.1 ms | 4.6 ms |
| PNG 1024² | 2.93 MB | 5.59 MB | 118 / 97 / 101 ms | 25.6 ms | 0.7 ms |
| JPEG 1024² | 0.31 MB | 5.59 MB | 97 / 127 / 93 ms | 2.7 ms | 0.6 ms |
| PNG 2048² | 11.72 MB | 22.37 MB | 393 / 396 / 395 ms | 100.9 ms | 5.2 ms |
| JPEG 2048² | 1.15 MB | 22.37 MB | 373 / 378 / 371 ms | 10.2 ms | 4.9 ms |

对照：同一台机器上，WebCrypto `crypto.subtle.digest("SHA-256")` 处理 14.71 MB 要 12–14 ms。

读法：

- **缓存值得做。** 一个有几十个模型和 2048 纹理的项目，冷启动导入就是秒级；命中缓存时 decode 是毫秒级。而且导入跑在 App 自己的线程上，与 Step 抢同一个线程（ADR-0024 记下的“以后在 Worker 里运行 Importer”还没做）。
- **缓存键不能每次都全量 hash 源文件。** 仓库自带的 FNV hasher（为了每个 Host 都得到相同结果，用 16 位分段的纯 JS 实现）只有约 115 MB/s，已经占到导入耗时的 15–25%。可以在前面加一层按 mtime/size 的快速判定（Godot 先比 mtime 再比 md5），需要内容 hash 时用 WebCrypto SHA-256（快约 9 倍，Node 和浏览器都有）。缓存键只用来判断是否命中，不进 World Hash，不受 ADR-0003 约束。
- **发行包会因此变大。** Baked Texture 是带完整 mip 的 RGBA8：1.15 MB 的 2048² JPEG 烘焙后是 22.37 MB，约 19 倍。直接把 Baked Data 当发行文件，纹理多的游戏下载量会很大。`icicle bake` 至少要依赖 HTTP 传输压缩（噪声图压不了多少，真实贴图能压一些，但远回不到 JPEG 的体积），根本办法是 ADR-0025 预告的 KTX2 / Basis。
- 没有测：浏览器里的导入耗时（理论上与 Node 同量级，V8 相同）；真实贴图的 gzip / brotli 压缩率；同一文件多个子资产被重复导入（上面的 shortcut）对多网格 glTF 的放大倍数。

## 新需求与 ADR-0024：冲突还是兼容

“引擎设计自己的资产并有对应导入管线”有两种读法。

1. **Unreal 式**：导入一次，生成一个进版本库的引擎文件（可能嵌入源数据），以后以它为准，源文件只作重新导入的参考。这与 ADR-0024 直接冲突，正是它拒绝过的选项“把 Baked Data 定为事实来源”。代价是引擎格式一变就要写迁移，agent 的“放一个文件、跑起来”循环也会多一步导入。六个引擎里只有 Unreal 这样做，而它的 `.uasset` 是二进制，不可 diff，也不适合 agent 读写。
2. **Unity / Godot / Bevy / O3DE 式**：引擎定义自己的**作者资产**文本格式（场景、材质、项目文件……），给**源文件**配一条导入管线：sidecar 设置、项目内缓存、自动重新导入、发行时烘焙。这与 ADR-0024 兼容，而且正好补上它留空的部分。

逐条看：

| ADR-0024 条款 | 处理 |
| --- | --- |
| 源文件 + Import Settings 是唯一事实来源，Baked Data 是缓存 | 保留。主流引擎一致 |
| Importer 是确定性纯函数，运行期导入与离线烘焙逐字节相同 | 保留。它让持久缓存天然安全：命中缓存与重新导入的结果必然相同，唯一的风险是缓存键漏了输入 |
| 开发期加载时直接导入，不需要构建步骤 | 保留，加持久缓存。缓存是透明的，删掉 `.icicle/cache/` 只会变慢 |
| 身份是 Asset Path，`#名字` 子资产，引用 `"<Kind>:<Path>"` | 保留。用 `asset.move` 补上移动时的引用改写（见推荐） |
| Material JSON、Scene JSON | 由 TOML 决策票（#421）改成按类型命名的 TOML 文件；引用字符串的写法不变 |
| Import Settings 是 `<文件名>.import.json` | 换成 TOML，文件名随扩展名体系一起定；仍然可选 |
| `icicle bake` 产出 Baked Data 和 Asset Manifest | 保留意图，补上细节：可达性、内容寻址文件名、文本资产转运行期格式、压缩 |
| 以后加 Baked Data 磁盘缓存（Node） | 具体化：Node、浏览器开发期（经 dev server）和 Editor 都写同一个项目内缓存 |

## 推荐

1. **两类资产，分开命名。**
   - **作者资产**：引擎定义的 TOML 文本，进版本库，没有 Importer，由 Asset Kind 直接解析，就像现在的 Scene / Material JSON。现在就需要的是 Project、Scene、Material；以后按需加入（动画状态机、物理材质这类）。扩展名体系由 TOML 决策票统一定，按地图的写法是 `.iproject`、`.iscene`，同理还有 `.imaterial`。
   - **不新增预制体类型**：Scene Instance 引用一个 Scene，已经是嵌套场景，ADR-0031 有意不做覆盖。
   - **导入产物**：Mesh、Texture、AnimationClip、VRM，以及 glTF 的 `#scene`、`#material/*`，都只以 Baked Data 存在于缓存和发行包里，不进版本库。
2. **加“提取”操作，而不是“导入即转换”。** 想单独编辑 glTF 里的某个材质或场景时，用一个 Inspection Method 把 `#material/X` / `#scene` 的 Baked Data（本来就是 Material JSON / Scene JSON）写成作者资产文件，再把引用改到新文件。Unity 和 Godot 的“提取材质”就是这个意思。这样作者资产与导入产物的边界清楚，也不需要“重新导入时要不要覆盖手改内容”的规则。
3. **身份继续用 Asset Path，不引入 GUID / sidecar；靠 `asset.move` 改写引用。**
   - 引用出现的地方都是本引擎的文本格式：Scene、Material、Import Settings 里的 `"<Kind>:<Path>"` 字符串，加上 run script。所以 `asset.move` 可以精确改写：解析每个作者资产，按 Component Schema 的 `asset` 字段和 Material Schema 的 texture 字段定位引用，改写后按确定性写法重存。
   - 它同时移动 Import Settings sidecar 和子资产引用（`old.glb#mesh/A` → `new.glb#mesh/A`）。
   - Game 代码里的字符串引用改不了，只列出来，交给 agent 或用户处理。
   - 编辑器外的移动（`git mv`、文件管理器）由一个“列出断掉的引用”的只读检查兜底。这和 Defold、Unreal 编辑器外的行为相同，ADR-0024 当初接受的也是这个代价。
   - 以后如果编辑器外移动成了常见问题，再考虑 Godot 式的“uid 与 path 同存、uid 优先”。现在不做。
4. **导入设置**：仍是可选 sidecar（没有就全用默认值），改成 TOML，与其他文件统一。不像 Godot / Unity 那样为每个源文件自动生成 sidecar：本引擎的 sidecar 里不存身份，没有必须生成它的理由，agent 也不用多管一个文件。
5. **持久缓存放在项目内的 `.icicle/cache/`**（已被 `.gitignore` 忽略，与 Godot `.godot/`、Bevy `imported_assets/`、Unity `Library/` 同类），不放用户缓存目录。项目内缓存随项目删除而消失，路径确定，不同项目之间也不会冲突。只有 Unreal 用全机共享的缓存，它要靠 Zen 服务管理。
   - **键**：沿用 `importAsset` 的 key（Importer id@version、设置、Material Mapper 版本、所有读入文件的路径与内容）。Baked Data 按 key 内容寻址存放，一个源文件的全部子资产存在一起，顺带消掉“每个子资产各导入一遍整个文件”的 shortcut。
   - **索引**：每个源文件一条记录，包括 key、读入文件列表，以及每个读入文件的 size、mtime 和内容 hash。加载时先比 size/mtime，都没变就直接用 key；变了再算内容 hash；仍不同才重新导入。内容 hash 用 WebCrypto SHA-256。
   - **版本**：Importer 的 `version` 必须在产物格式或算法变化时提升（Godot 的 `importer_version`、O3DE 的 builder 指纹、Unreal 的格式 GUID 都是这个作用；Bevy 不含代码版本，是个已知缺口）。Baked Mesh / Texture 的二进制布局属于 `render`，变化时也要能让缓存失效，可以给每个 Asset Kind 加一个格式版本并计入 key。
   - **写入路径**：Node Host 直接写文件系统；浏览器开发期和 Editor 经 dev server 写（与 `asset.write` 相同的路径）；没有可写缓存的 Host（纯静态部署）不缓存，行为不变。
6. **自动重新导入**：给 Asset Source 加可选的变更通知（ADR-0024 提过“变更通知经 Relay 转给 dev server”，但接口里还没有）。dev server 监听项目文件；源文件或它的 Import Settings 一变，就按缓存索引里记录的“读入文件”反查受影响的 Asset，再 `assets.reload`。这仍然在 Step 开头生效，确定性规则不变。Headless run 不监听。
7. **`icicle bake` 与发行**：
   - 从 Project 的起始 Scene（以及 Game 声明的额外种子）出发，按 decode 时的 `ctx.load` 依赖递归收集可达资产，与 Defold、O3DE 一样只打包可达的。
   - 运行 Importer（命中缓存就复用），把 Baked Data 按内容 hash 命名写出，再写 Asset Manifest（Asset Path → 文件）。
   - 作者资产（TOML）在烘焙时转成运行期格式（JSON 或 Asset Kind 的 `encode` 二进制），发行包里就不需要 TOML 解析器。这和 Godot 导出时把文本资源转二进制是一个思路。
   - 发行 Host 用一个按 Asset Manifest 读取的 Asset Source，不注册 Importer。
   - 纹理体积先靠传输压缩，根本办法是 KTX2。
8. **ADR 处理**：写一份新 ADR 取代 ADR-0024 的格式、缓存与发行部分，保留其余条款（确定性、Step 开头生效、Asset Path 身份、拒绝 GUID 的理由）。GLOSSARY 里的 Bake、Asset Manifest 要标明实现范围，补上“作者资产 / 导入产物”和“提取”的词条。
