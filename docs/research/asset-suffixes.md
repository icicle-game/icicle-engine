# 调研：资产后缀命名与编辑器内的类型区分

对应 issue #773。核对日期 2026-11-30。"推断"表示由来源推出、来源没有直接写明；"未验证"表示没有拿到一手来源。

## 结论

1. **后缀用 `.<type>.toml`**（`hero.material.toml`）。TOML 是事实，让每个外部工具都看得出来；类型放在倒数第二段，`git status`、代码审查、glob 一眼可辨。名字里不带品牌：复合后缀的组合本身没有人占用，前缀字母换不来任何东西。
2. **Project Manifest 是固定名字 `icicle.toml`**，Project 的单位仍是目录。代价：Windows 上不能双击它打开 Editor（Windows 只按最后一段后缀关联），改为目录右键"用 Icicle 打开"；Linux 能按文件名关联。
3. **Import Settings 是 `<源文件全名>.import.toml`**。
4. **Plugin 的 Asset Kind 用 `.<namespace>.<kind>.toml`**，由注册名推出，Namespace 本来就唯一，所以不需要保留字表，也不会撞。
5. **Editor 里类型靠三样东西同时表达：文字类型名、类型图标、色条**，颜色永远是第三位。现状不够：Assets Panel 的图标视图已经藏了后缀，但有缩略图的格子只剩一条 2 px 色条；而 7 个类型色亮度相同，红绿色盲眼里 mesh 与 texture 的色差是 0.005（OKLab），等于同一个颜色（计算见第 2 部分）。
6. **同名不同类型必须允许**（`hero.material.toml` 与 `hero.vfx.toml` 并存），靠第二行的类型名区分。Unreal 不允许同名，所以用户才用 `SM_`、`M_`、`T_` 前缀；我们按文件名（含类型段）唯一，不需要前缀。

### 推荐后缀表

| 文件 | 现在 | 推荐 | 例子 | 归属 |
|---|---|---|---|---|
| Scene | `.iscene` | `.scene.toml` | `assets/scenes/main.scene.toml` | `icicle.scene` |
| Material | `.imaterial` | `.material.toml` | `assets/materials/floor.material.toml` | `icicle.material` |
| VFX | `.ivfx` | `.vfx.toml` | `assets/vfx/campfire.vfx.toml` | `icicle.vfx` |
| Animation Clip | `.ianim` | `.anim.toml` | `assets/anim/idle.anim.toml` | `icicle.animationClip` |
| Run Script | `.irun` | `.run.toml` | `checks.run.toml` | 不是 Asset |
| Project Manifest | `project.iproject` | 固定名字 `icicle.toml` | `<project>/icicle.toml` | 不是 Asset |
| Import Settings | `<全名>.iimport` | `<源文件全名>.import.toml` | `hero.glb.import.toml` | 不是 Asset |
| Plugin 的 Asset Kind | `.i<类型>` | `.<namespace>.<kind>.toml` | `intro.acme.dialogue.toml`（id `acme.dialogue`） | 该 Plugin |

规则：

- 类型段只用小写 ASCII 与连字符（`animation-set` 而不是 `animationSet`）；引擎自己的 Namespace `icicle` 省略不写。
- 按**最长后缀**认领，不取"第一个点之后"，所以 `hero.v2.material.toml` 的名字是 `hero.v2`。引擎现在的 `longestClaim`（`packages/core/src/asset.ts`）就是这么做的，不用改算法；同一后缀被两方认领已经按平级冲突报错。
- 裸 `.toml`、空主名（`material.toml`、`.material.toml`）不是 Asset。后者会被 `endsWith` 认成主名为空的 Material，要加一条拒绝。
- 主名不写类型：`floor.material.toml`，不写 `floor_mat.material.toml`。

## 第 1 部分：后缀

### 各引擎怎么做

| 引擎 | 作者资产 | 工程文件 | sidecar | 形态 | 已知抱怨 |
|---|---|---|---|---|---|
| Unreal 5.8 | 一律 `.uasset`（二进制），关卡 `.umap` [U1] | `.uproject` | 无 | 单后缀 | 文件系统里看不出类型；同目录资产名不分类型地唯一，官方推荐类型前缀以"定位文件、避免冲突或歧义" [U2][U3] |
| Unity 6 | `.unity` `.prefab` `.mat` `.anim` `.controller` `.asset`（YAML） | 目录 | `<全名>.meta` | 短类型名；自定义数据全挤在 `.asset` | Project 窗口藏后缀，用户要求显示被定为 By Design [N1]；同名不同类型排序错乱，搜索摘要记为 Won't Fix [N2]；`.mat` 与 MATLAB 相同 |
| Godot 4 | 文本只有 `.tscn` / `.tres`；二进制按类型 `.material` `.anim` `.mesh` `.theme` `.phymat` [G1][G2] | 固定名 `project.godot` | `<全名>.import`、`.uid` | 文本单后缀 + 二进制类型后缀 | `.tres` 看不出类型；用户自己做自定义后缀的 saver 后，FileSystem 里图标丢失 [G3][G4] |
| Flax | 二进制一律 `.flax`；文本 `.scene` `.prefab` `.json` [F1] | `.flaxproj` | 无 | 混合 | 未找到 |
| Stride | `.sdscene` `.sdmat` `.sdtex` `.sdprefab`（YAML），官方规则"`.sd` 前缀加短缩写，全局唯一" [S1] | `.sdpkg` | 无 | **品牌前缀 + 类型，即现在的 `.i<类型>`** | 未找到；后果见下（每个后缀都要外部工具单独配置） |
| O3DE | `.prefab` `.material` `.materialtype` `.azasset`（JSON） | 固定名 `project.json` | `myCharacter.fbx.assetinfo` [O1] | 类型名 + 通用 `.azasset` | 未找到 |
| Cocos Creator 3.8 | `.scene` `.prefab` `.mtl` `.anim` `.effect` | 目录 | 同名 `.meta` [C1] | 短类型名 | `.mtl` 与 Wavefront 材质相同 |
| Defold | `.collection` `.go` `.material` `.particlefx` `.atlas`（protobuf 文本）[D1] | 固定名 `game.project` | 无 | 长类型名 | `.go` 与 Go 语言、`.script` 与多种工具相同 |
| Bevy | `.scn.ron`；任意 Loader 可认领多段后缀 [B1] | 无 | `<全名>.meta` | **复合** | 起初只看最后一段；用户要 `dude1.character.yml`、`weapon2.weapon.yml` 按类型加载而不是写成 `character-yml`，于是 #1276/#1277 加了多段支持 [B2] |
| Rojo（Roblox） | `*.model.json`、`*.meta.json`、`*.project.json`、`*.server.lua` [R1] | `default.project.json` | `*.meta.json` | **复合** | 未找到 |
| Unigine | `.world` `.node` `.mat` 等 | — | `.meta` | 类型名 | 官方文档页是 JS 渲染，未验证 |

Bevy 的查找顺序是先试全部后缀，再逐段去掉左边的（`a.b.c` → `b.c` → `c`），所以"文件名里有点"不会失败 [B1]；这与我们的 `longestClaim` 等价。Bevy #1276 的诉求正是方案 (b)。

### 方案比较

| 标准 | (a) `.i<type>` | (b) `.<type>.toml` | (c) `.<type>.icicle` / `.<type>.ice` | (d) 单后缀 | (e) `.mat` `.scene` |
|---|---|---|---|---|---|
| 编辑器外认得出类型 | 是，但要知道 `i` 的意思 | 是，且整词 | 是 | 否 | 是 |
| agent glob | `**/*.imaterial` | `**/*.material.toml`；全部：`**/*.toml` | `**/*.material.icicle` | 做不到按类型 | `**/*.mat` |
| agent / 新人知道它是 TOML | 否 | **是** | 否 | 否 | 否 |
| GitHub 高亮，零配置 | 否 | **是** | 否 | 否 | 错（`.mat` `.anim` 被当 Unity YAML） |
| VS Code | 每个后缀写 `files.associations` | 装一个 TOML 扩展 | 一条 `files.associations` | 一条 | 每个后缀一条，或被别的扩展抢走 |
| Neovim / ripgrep `-t toml`，零配置 | 否 | **是** | 否 | 否 | 错（Neovim 把 `.mat` 当 radiance） |
| JSON Schema（Even Better TOML / Tombi 的文件名模式） | 能，逐个 | **能**，`*.material.toml` | 语言都不是 TOML，先要关联 | 不能按文件名区分 | 能，逐个 |
| Windows 双击打开 Editor | 能，7 个后缀 | 不能（只看 `.toml`） | 能，1 个后缀 | 能 | 能，但抢别人的 |
| Linux 双击（freedesktop glob） | 能 | **能**：最长 glob 优先 | 能 | 能 | 能 |
| 撞名 | 已撞，见下 | 组合不撞 | `.ice` 撞 ZeroC Slice；`.icicle` 撞 Icicle 语言（32 个文件） | 看名字 | 大量 |
| Plugin 自定义种类 | 没有防撞办法：两个 Plugin 都叫 `dialogue` 就都要 `.idialogue` | `.<namespace>.<kind>.toml` | 同理可做 | 写在文件里 | 没有防撞办法 |
| sidecar | `.iimport` | `.import.toml` | `.import.icicle` | 另起 | `.meta` 撞 Unity |

**为什么不是 (c)**：它唯一的优势是 Windows 双击与品牌图标。作者资产被双击打开，实际想要的常常是文本编辑器；打开 Editor 是 Project 级动作。为了 1 个动作，让每个文件在 GitHub、ripgrep、agent 的先验里都失去"这是 TOML"，不值。而且 Linguist 不会收：新后缀要求过去一年在公开仓库至少 2000 个文件、分布合理，且"不接受很新的或爱好语言" [L2]。可以用每仓库一份 `.gitattributes`（`*.icicle linguist-language=TOML`）补 GitHub 高亮 [L3]，但补不了别的工具。

**为什么不是 (a)**：同样的 Linguist 门槛要过 7 遍，每加一种资产再过一遍。"加一个字母避免冲突"也没做到：GitHub 代码搜索（2026-11-30）里 `.iscene` 16 个文件，来自 IL-engine、Ivory-Engine 等别的引擎；`.imaterial` 5 个（Iris 引擎）；`.iproject` 7 个；`.irun` 3 个。首字母 `i` 正是自制引擎最常用的做法。

**VS Code 的事实**：`microsoft/vscode@cf7a09b1` 的 96 个内置扩展（有 `package.json` 的）里**没有任何一个贡献 TOML 语言** [V1]，所以"零配置高亮"在 VS Code 里对任何方案都做不到；区别是 (b) 只需要装通用的 Even Better TOML（语言贡献 `.toml`，按最后一段匹配，所以自动覆盖全部复合后缀）[V2]，别的方案还要再写关联。Project Template 可以带 `.vscode/extensions.json` 推荐它。

### 逐个候选的冲突检查

方法：Linguist `languages.yml@ff0c0ea3`（按扩展名）、shared-mime-info `freedesktop.org.xml.in` 主线（按 glob）、VS Code 内置扩展 `package.json`（按 extensions）、SchemaStore catalog（1622 个 schema 的 `fileMatch`）、GitHub 代码搜索、Neovim `filetype.lua`。

| 候选 | Linguist | freedesktop | VS Code 内置 | 其他 | 判断 |
|---|---|---|---|---|---|
| `.scene.toml` | 命中 `.toml` → TOML | `application/toml` | 无 | SchemaStore 无专有规则 | 可用 |
| `.material.toml` | 同上 | 同上 | 无 | 同上 | 可用 |
| `.vfx.toml` | 同上 | 同上 | 无 | 同上 | 可用 |
| `.anim.toml` | 同上 | 同上 | 无 | 同上 | 可用 |
| `.run.toml` | 同上 | 同上 | 无 | 同上 | 可用 |
| `.import.toml` | 同上 | 同上 | 无 | 同上 | 可用 |
| `icicle.toml` | TOML | `application/toml` | 无 | SchemaStore 无；GitHub 搜文件名 0 个结果 | 可用 |
| `project.toml` | TOML | `application/toml` | 无 | Cloud Native Buildpacks 的工程描述文件同名（既有知识，未再核对） | 不用 |
| `project.icicle` | 无 | 无 | 无 | `.icicle` 是 Icicle 语言（icicle-lang）的源码，32 个文件 | 备选 |
| `.ice` | JSON、Slice | 无 | 无 | Neovim 当 slice；22432 个文件（ZeroC Ice、iCE40 FPGA） | 不用 |
| `.mat` | Unity3D Asset | 无 | 无 | MATLAB 数据文件；Neovim 当 radiance | 不用 |
| `.anim` `.prefab` `.asset` `.meta` | Unity3D Asset | 无 | 无 | Unity / Cocos | 不用 |
| `.scn` `.tscn` `.tres` | Godot Resource（`.scn` 除外） | `x-godot-scene` / `x-godot-resource` | 无 | Godot | 不用 |
| `.project` | XML | 无 | 无 | Eclipse、Defold | 不用 |
| `.scene` `.material` `.vfx` `.run` `.import` `.clip` | 无 | 无 | 无 | Flax、Cocos（`.scene`）；Godot、O3DE、Defold（`.material`）；自解压安装包（`.run`）；Godot（`.import`）；Clip Studio（`.clip`，既有知识） | 不用 |
| `.iscene` `.imaterial` `.ivfx` `.ianim` `.irun` `.iproject` `.iimport` | 无 | 无 | 无 | 见上，`.iscene`、`.imaterial`、`.iproject` 已有别的引擎在用 | 不用 |

SchemaStore 里会命中我们文件的只有按**目录**写的通配（`.mise/conf.d/*.toml`、`.moon/tasks/**/*.toml`、`build-changelog/*.toml`），资产目录不会叫这些名字。SchemaStore 已有 `*.cv.toml`、`*.omp.toml`、`*.content.toml`、`*.goff.toml` 等按复合 TOML 后缀登记的先例，我们将来可以同样登记 `*.scene.toml` 的 schema [V3]。

### 操作系统关联

- **Linux**：规范要求多段扩展名"MUST match the longest sequence of extensions"，同权重取最长模式，字面文件名最先匹配 [X1]。所以 `*.scene.toml`、`icicle.toml` 都能有自己的 MIME；Godot 就把 `project.godot` 字面名登记成 `application/x-godot-project` 并写进 `.desktop` [G5]。
- **Windows**：关联是 `HKEY_CLASSES_ROOT\.ext` → ProgID，一个点开头的子键一个类型 [W1]；取扩展名从最后一个字符往前找第一个点 [W2]（这是 .NET 的说明；Shell 的同样行为是推断）。`.scene.toml` 因此等于 `.toml`，引擎不能去抢 `.toml`。
- **macOS**：未验证。
- 引擎现在没有登记任何文件关联（便携包没有安装器），Start Screen 打开的是目录，所以没有既有能力丢失。将来要 Windows 入口，登记目录 verb（`Directory\shell\...`）即可，和 VS Code 的"用 Code 打开"一样。**若必须双击工程文件**，只改这一个：`project.icicle`（内容仍是 TOML，模板带 `.gitattributes`），其余不变。

### 选 (b) 的代价与处理

1. 只看最后一段的工具（`path.extname`、GitHub PR 的文件类型过滤）把所有作者资产当一类。按类型筛选用 glob。仓库里要改的：`packages/editor/src/assets/assets.ts` 的 `split`（用 `lastIndexOf(".")`，会把显示名变成 `floor.material`，新建副本会变成 `floor.material-2.toml`），改为按认领的后缀切；`packages/host-node/src/import-files.ts` 的 `extname` 只处理源文件，核对即可。
2. 通用 TOML 格式化器保存时会改写成别的风格。读取本来就宽（ADR-0046），Editor 下次写出恢复规范形；只是多一次 diff，模板不要开 TOML 的 format on save。
3. `assets/` 里的 TOML 配置文件（例如第三方工具的）不会被误认，因为裸 `.toml` 无人认领。
4. 文件名长 5 个字符。Editor 不显示后缀，代码里的引用改用 Asset Id（#774、#776），所以只影响文件系统里的长度。
5. Importer 输出的 Scene / Material 是 JSON 文本，不落成作者文件，不受影响；ADR-0046 "首字符是 `{` 就按 JSON 读作者资产"与 `.toml` 后缀矛盾，建议只保留给导入产物。

## 第 2 部分：隐藏后缀时怎么区分类型

### Unreal（源码 `EpicGames/UnrealEngine@f45729c0`，5.8.4）

类型色由 `UAssetDefinition::GetAssetColor()` 声明，类型名由 `GetAssetDisplayName()` 声明，同一处注册：

| 类型 | 显示名 | RGB（0–255） | 声明处 |
|---|---|---|---|
| Static Mesh | Static Mesh | 0, 255, 255 | `AssetDefinition_StaticMesh.h:18` |
| Skeletal Mesh | Skeletal Mesh | 241, 163, 241 | `AssetDefinition_SkeletalMesh.h:22` |
| Skeleton | Skeleton | 105, 181, 205 | `AssetDefinition_Skeleton.h:18` |
| Material | Material | 64, 192, 64 | 继承 `AssetDefinition_MaterialInterface.h:18` |
| Material Instance | Material Instance | 0, 128, 0 | `AssetDefinition_MaterialInstanceConstant.h:23` |
| Material Function | Material Function | 0, 175, 175 | `AssetDefinition_MaterialFunction.h:19` |
| Texture | Texture（Texture 2D 继承） | 192, 64, 64 | `AssetDefinition_Texture.h:18` |
| Texture Cube | Texture Cube | 192, 64, 128 | `AssetDefinition_TextureCube.h:18` |
| Anim Sequence | Animation Sequence | 80, 123, 72 | 继承 `AssetDefinition_AnimationAsset.h:18` |
| Anim Montage | Animation Montage | 100, 100, 255 | `AssetDefinition_AnimMontage.h:20` |
| Level（UWorld） | Level | 255, 156, 0 | `AssetDefinition_World.h:27` → `StarshipStyle.cpp:5179` |
| Niagara System | Niagara System | 1, 202, 252 | `NiagaraEditorStyle.cpp:472` |
| Niagara Emitter | Niagara Emitter | 241, 99, 6 | `NiagaraEditorStyle.cpp:473` |
| Sound Wave / Sound 基类 | Sound Wave | 97, 85, 212 | `AssetDefinition_SoundWave.cpp:57`、`SoundBase.cpp:285` |
| Sound Cue | Sound Cue | 0, 175, 255 | `AssetDefinition_SoundCue.h:18` |
| Blueprint | Blueprint Class | 63, 126, 255 | `AssetDefinition_Blueprint.h:25` |
| Widget Blueprint | Widget Blueprint | 44, 89, 180 | `AssetDefinition_WidgetBlueprint.cpp:24` |
| Data Asset | Data Asset | 201, 29, 85 | `AssetDefinition_DataAsset.h:25` |
| Curve | Curve | 78, 40, 165 | `AssetDefinition_Curve.h:22` |

（除另注外都在 `Engine/Plugins/Editor/EngineAssetDefinitions/Source/`。）几十种类型下颜色并不唯一：Static Mesh、Niagara System、Sound Cue 都是青蓝色。所以 Unreal 从不只靠颜色：

- **色条**：缩略图底边（可配成右边），默认厚 2 px，颜色就是上表（`UnrealEd/Private/AssetThumbnail.cpp:114,344,1344`）。
- **类型名**：图块名字下面单独一行，来自 `GetAssetClassText`，高 14，次要文字色，装不下省略；可按视图关掉（`ContentBrowser/Private/AssetViewWidgets.cpp:2733-2748,3013`）。List / Column 视图同样有类型列。
- **悬停提示**：标题是"名字 (类型)"，下面是路径、Asset Registry 标签、源文件（同上 `:868-998`）；新样式里加类型图标并染类型色（`AssetThumbnail.cpp:755-768`）。
- **过滤器**：类型过滤器的颜色取自类型（`EditorWidgets/Public/Filters/SAssetFilterBar.h:583`）。
- **引用字段**：缩略图 + 色条 + 下拉 + 名字。色条取**字段要求的类型**，不随当前值变（`PropertyEditor/.../SPropertyEditorAsset.cpp:699-708`）；悬停是完整包路径（`:1294-1411`）。拾取器按字段类型过滤。
- **同名**：不允许。同目录已有同名地图时拒绝，已有同名对象时问是否替换（`AssetTools/Private/AssetTools.cpp:4849-4900`），因为包路径里没有类型。
- **前缀**：官方推荐 `[前缀]_[名字]_[描述]_[变体]`：`SM_` `SK_` `M_` `MI_` `T_` `BP_` `FXS_` `AS_`，理由是"make it easier … to locate files and prevent potential conflicts or ambiguity" [U2]。原因（推断）：名字不分类型地唯一，加上任何只显示名字的地方（日志、引用字段、磁盘）看不出类型。类型成为文件名一部分、名字可以按类型重复之后，这个理由就不存在了。

### 其他

| 引擎 | 名字显示 | 类型靠什么 | 来源 |
|---|---|---|---|
| Unity | 藏后缀；单列布局当年看不到，2022.3 起状态栏显示所选项完整路径 | 类型图标、预览图、`t:` 过滤、按类型搜索菜单 | [N1][N3][N4] |
| Godot | **显示后缀** | 类型图标（按 Resource 类名取主题图标，没有就用 File）、缩略图、提示里的 `Type: X`；引用字段显示类型图标，提示 `路径 + Type: X` | `filesystem_dock.cpp:224-240`、`editor_resource_tooltip_plugins.cpp:95`、`editor_resource_picker.cpp:106-125`，`@7c97c297` |
| Flax | 默认藏后缀，`View` 里有 Show File Extensions 开关 | `ContentProxy.AccentColor` 画成图块底边 2 px 条；提示第一行 `Type: …`；拾取框显示缩略图 + 名字 | `ContentItem.cs:386-396,743-758`、`ContentWindow.cs:398`，`@46a5f25c` |
| Blender Asset Browser | 没有后缀 | 有预览图时在左下角**叠一个类型图标**，没有预览图时图标就是主体 | `space_file/file_draw.cc:1640-1660`（main） |
| Defold | 显示后缀 | 每种资源一个图标 | `editor/*.clj` 的 `:ext` / `:icon` |

Flax 的 AccentColor（`Editor/Content/Proxy/*.cs`）：Model `#E67E22`、Skinned Model `#B30031`、Material `#16A085`、Material Instance `#BB37EF`、Texture `#25B84C`、Animation `#B37200`、Audio Clip `#B3452B`、Particle System `#790200`、Particle Emitter `#79D2B0`、Prefab `#3ECB4C`；Scene 没有覆盖（透明，无色条）。Texture 与 Prefab 几乎同色。

两个教训：Unity 藏后缀又没有在图块上写类型名，于是用户反复要求把后缀显示回来，还有一批第三方补丁脚本 [N1][N3]；Blender 的"预览图上叠类型图标"解决了缩略图盖掉类型图标的问题。

### 无障碍

- WCAG 2.2 SC 1.4.1（A 级）：颜色不能是传达信息或区分元素的唯一视觉手段 [A1]。因此色条永远配文字或图标。
- 现有 `assetType.*`（ADR-0060：C 0.10，L 暗 0.72 / 亮 0.56，七个色相）对 `surface.panel` 最低 6.60:1（暗）/ 4.29:1（亮），过 3:1。但**等亮度**在色盲下互相撞。按 Machado 2009（强度 1）模拟，OKLab 距离最小的几对：

| | 正常 | 红色盲 | 绿色盲 | 蓝色盲 |
|---|---|---|---|---|
| 暗 | animation/vfx 0.060 | animation/vfx 0.025 | **mesh/texture 0.005**、animation/vfx 0.008、material/audio 0.015 | texture/animation 0.033 |
| 亮 | animation/vfx 0.060 | animation/vfx 0.025 | **mesh/texture 0.004**、animation/vfx 0.007 | mesh/material 0.031 |

- 色相不变、只让亮度错开，穷举 L（对 panel ≥ 3:1）后，"正常、红、绿"三种视觉下的最小距离能从 0.005 提到 **0.074（暗）/ 0.060（亮）**：

| | scene | mesh | material | texture | animation | audio | vfx |
|---|---|---|---|---|---|---|---|
| 色相 | 285 | 200 | 150 | 330 | 75 | 30 | 110 |
| 暗 L | 0.66 | 0.72 | 0.84 | 0.60 | 0.78 | 0.72 | 0.60 |
| 亮 L | 0.48 | 0.48 | 0.60 | 0.42 | 0.42 | 0.48 | 0.54 |

  这是免费的改进，但不替代文字与图标：2 px 的条本来就难辨色。

### 建议

**单一来源**：类型的显示名、图标、色相由 Asset Kind 的注册声明（类似 `UAssetDefinition`、Flax 的 Proxy），经 Inspection Protocol 的 Asset Kind 列表带给 Editor；`packages/editor/src/icons.ts` 的硬编码表删掉。Plugin 没声明的：名字用 kind 的名字，图标 `file`，颜色 `other`。Plugin 的种类只能从七个语义色里选，不能自带任意颜色（否则像 Unreal 一样撞色，也过不了主题的对比度底线）。

| 位置 | 做法 |
|---|---|
| 图块（Assets Panel grid） | 第一行：主名（不含 `.<type>.toml` 或源文件后缀），中间省略。第二行：类型名（本地化，`type.caption`、`text.tertiary`），如"材质""场景""纹理 · PNG"。有缩略图时左下角叠 16 px 类型图标（底 `surface.raised` + 1 px 描边，保证任何图像上 ≥ 3:1）；没缩略图时居中大图标，不再叠。底边色条 2 px → 3 px，满宽 |
| 列表行 | 类型图标 + 主名 + 右侧类型名列（现在显示的是内部 id `icicle.material`，改为显示名）；行首 3 px 竖色条 |
| 源文件 | 类型名后附格式：`模型 · GLB`、`纹理 · PNG`。`icon.png` 与 `icon.jpg` 靠它区分 |
| 子资产 | 展开在源文件下，同样两行；提示写 `hero.glb # Body` |
| 同名不同类型 | 允许；排序先主名后类型名（Unity 的教训），类型名那一行就是区分。同名同类型在搜索结果里附父目录 |
| 悬停提示 | `floor — 材质`；完整路径**含后缀**；Asset Id；源文件大小 / 尺寸。后缀在 Editor 里唯一可见处是提示、复制路径、"在文件夹中显示"、错误信息 |
| 引用字段（Inspector） | 缩略图（没有则图标）+ 主名；左侧 3 px 色条取**字段要求的种类**（Unreal 做法）。字段接受多个种类时才显示类型名。空值写"无（材质）"；断引用写"缺失（材质）"并带 id，不只变红 |
| 拾取器 / 命令面板 / 最近文件 | 一律 图标 + 主名 + 次要文字"类型名 · 父目录"；按字段种类预过滤；搜索同时匹配主名、类型名与后缀；`t:` 过滤词同时接受显示名与 kind |
| 拖拽 | 拖拽影像：图标 + 主名 + 类型名；多选时按类型计数 |
| 过滤器 | 类型过滤 chip = 图标 + 文字 + 小色点，OR 组合 |
| 改名 | 只编辑主名，后缀由引擎补；重名判断按完整文件名，所以不同类型可同名 |
| 读屏 / 自动化 | 节点 `name` 为 `floor, Material`（现在只有文件名），这样 agent 的 UI 树也能分清类型 |
| 偏好 | 不做"显示后缀"开关：提示与复制路径已够；少一个状态 |

图标不染色（ADR-0065 "没有类型色"保留），颜色只在色条与色点。首选改动顺序：图块类型名 → 缩略图叠图标 → 读屏名 → 亮度错开 → 色条加粗。

## 来源

- [U1] UnrealEngine `CoreUObject/Private/Misc/PackagePath.cpp:102-104`（`.uasset` / `.umap`）。
- [U2] Epic, Recommended Asset Naming Conventions: https://dev.epicgames.com/documentation/unreal-engine/recommended-asset-naming-conventions-in-unreal-engine-projects （Level 与 Sound 不在该页的表里）
- [U3] UnrealEngine `AssetTools.cpp`，`UAssetToolsImpl::CanCreateAsset`。UnrealEngine 仓库需要 Epic 账号关联才能看，本文只引事实与行号。
- [N1] https://issuetracker.unity3d.com/issues/display-file-extensions-in-the-project-window-when-single-column-layout-is-used （UUM-19808，By Design；状态来自搜索摘要，正文页未能抓取）
- [N2] https://issuetracker.unity3d.com/issues/assets-in-the-project-window-are-incorrectly-sorted-when-different-asset-types-have-the-same-name （UUM-71575，Won't Fix；同上）
- [N3] https://discussions.unity.com/t/showing-file-extension-on-project-tab/193526
- [N4] Unity Manual, Project window: https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-windows-views-reference/project-view
- [G1] https://github.com/godotengine/godot/blob/7c97c297793ce4711679491d34693a5719a79ebe/scene/resources/resource_format_text.cpp （2267 行起：PackedScene → `tscn`，其余一律 `tres`）
- [G2] 同 commit `scene/resources/material.h:40`、`animation.h:42`、`mesh.h:303`（`RES_BASE_EXTENSION`），`core/io/resource_format_binary.cpp:2462`
- [G3] https://github.com/godotengine/godot/issues/93379
- [G4] https://github.com/godotengine/godot/issues/94964
- [G5] 同 commit `misc/dist/linux/org.godotengine.Godot.xml`、`.desktop`
- [F1] https://github.com/FlaxEngine/FlaxEngine/tree/46a5f25cd59d63a23728ebe12b70258c44569e3b/Source/Editor/Content/Proxy
- [S1] https://github.com/stride3d/stride/blob/master/docs/asset-system/asset-class.md （"File Extension Naming"）
- [O1] https://github.com/o3de/o3de.org/blob/main/content/docs/user-guide/assets/scene-settings/_index.md
- [C1] https://docs.cocos.com/creator/3.8/manual/en/asset/meta.html （作者资产后缀为既有知识）
- [D1] https://github.com/defold/defold/blob/dev/editor/src/clj/editor/material.clj 、`collection.clj`、`particlefx.clj`
- [B1] https://github.com/bevyengine/bevy/blob/ce95f3ce555058954f0f2c031ab3fbe117971010/crates/bevy_asset/src/server/loaders.rs （204–213 行）；`.scn.ron`：v0.16.0 `bevy_scene/src/scene_loader.rs:73`
- [B2] https://github.com/bevyengine/bevy/issues/1276 、 https://github.com/bevyengine/bevy/pull/1277
- [R1] https://rojo.space/docs/v7/sync-details/
- [L1] https://github.com/github-linguist/linguist/blob/ff0c0ea3acd178135999ea8a8185317416d35d09/lib/linguist/languages.yml ；复合后缀从最长段开始逐段匹配：`lib/linguist/blob.rb` `extensions`、`language.rb` `find_by_extension`
- [L2] https://github.com/github-linguist/linguist/blob/main/CONTRIBUTING.md
- [L3] https://github.com/github-linguist/linguist/blob/main/docs/overrides.md
- [V1] https://github.com/microsoft/vscode/tree/cf7a09b1dd5353824ac4f91cb44247f364aaec34/extensions
- [V2] https://github.com/tamasfe/taplo/blob/master/editors/vscode/package.json
- [V3] https://www.schemastore.org/api/json/catalog.json
- Neovim: https://github.com/neovim/neovim/blob/master/runtime/lua/vim/filetype.lua （`toml`、`mat = 'radiance'`、`ice = 'slice'`）；ripgrep: `crates/ignore/src/default_types.rs`（`toml` → `*.toml`）
- [X1] https://specifications.freedesktop.org/shared-mime-info/latest/ar01s02.html ；数据：https://gitlab.freedesktop.org/xdg/shared-mime-info/-/blob/master/data/freedesktop.org.xml.in
- [W1] https://learn.microsoft.com/en-us/windows/win32/shell/fa-file-types
- [W2] https://learn.microsoft.com/en-us/dotnet/api/system.io.path.getextension
- [A1] https://www.w3.org/WAI/WCAG22/Understanding/use-of-color.html
- 色差计算：OKLCH → 线性 sRGB → Machado et al. 2009 矩阵（强度 1.0）→ OKLab 欧氏距离；GitHub 代码搜索的数量为 2026-11-30 的 `total_count`（GitHub 的索引不是全量）。
