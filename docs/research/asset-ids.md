# 固定资产 id：现有引擎的做法、坑与建议

> 调研日期 2026-11-30。一手来源为主（官方文档、引擎源码、引擎自己的 issue 区）。源码链接固定到 commit：Godot 4.7.2-stable `ed1daf0bf`、Flax `46a5f25cd`、Stride `1ed56ea06`、O3DE `7181a2633`、Cocos 3.8.9 `f9a211f49`、Bevy `ce95f3ce5`。标 **[推断]** 的是本文的推断，标 **[实测]** 的是本文跑出来的结果。Unity issue tracker 的旧链接大多已迁移失效，只引用仍能打开的页面；Unity、Unreal 的实现不开源或未核对源码，只写文档说了的部分。

## 1. 结论

1. **格式**：10 个字符，Crockford base32 小写（`0123456789abcdefghjkmnpqrstvwxyz`，没有 i l o u），首字符必须是字母，其余 9 位至少有一位数字，例如 `k7m2qx9rtv`。约 49.4 bit；1 万资产碰撞概率 6.7×10⁻⁸，10 万资产 6.7×10⁻⁶。8 位不够（10 万资产 0.66%），12 位的好处用不上。
2. **引用**：持久化文件里只有 `"<Asset Kind>:<id>[#<name>]"`，例如 `"icicle.mesh:k7m2qx9rtv#mesh/Box"`。不加 `uid://`：Kind 前缀已经说明这是引用。id 不含 `.`、`/`，而有 Kind 或 Importer 认领的资产路径必含 `.`，两者按字形就能分开。
3. **存放**：作者资产写在文件第一行 `id = "…"`；源文件写在 `<文件名>` 的 Import Settings sidecar 里（由可选变成必有，通常只有 `id` 一行）。没有集中表；`id → 路径` 的 Asset Index 是可删的缓存。
4. **子资产**：文件 id + `#name`，不给子资产发独立 id。名字的稳定性是 Importer 的契约。
5. **缺 id**：新建、复制由命令当场发**随机** id；扫描到没有 id 的文件发**确定性** id（路径 + 归一化内容的 hash）。只有 Editor 和显式命令写盘，`run`、`bake`、`--check` 永不写。
6. **重复 id**：报错，不静默挑一个、不静默改写。只有能证明哪个是副本时（原路径文件仍在、新文件刚出现）才自动给副本换 id，并报告。
7. **可读性**：引用行尾由规范写法生成 TOML 注释 `# models/props.glb`，从不参与解析；`asset.move` 顺带刷新。工具的输入接受路径，写出时换成 id；加载器只认 id，遇到路径时报错并给出正确写法。
8. 最意外的坑 **[实测]**：git 的改名检测会把两份内容相近的 sidecar 当成改名，合并时把**别的资产的 id** 或设置写进你的 sidecar。sidecar 只有一行 id 时不会误配，这是保持 sidecar 最小的最强理由。

## 2. 对比

| 引擎 | id 与文本 | 存放 | 子资产 | 重复 id | 缺 id | 引用文本 | 发行版解析 |
|---|---|---|---|---|---|---|---|
| Godot 4.7 | 63 bit，`uid://` + 最多 13 位 base34（`a-y0-8`） | `.tscn/.tres` 头、`.import`、`.uid` | `路径::局部 id` 或另存文件；无独立 uid | 首扫只警告，后者覆盖前者；运行中新出现的副本自动换 | Editor 扫描时补 | uid + path 并存，uid 优先、path 回退 | 导出包带裁剪过的 `uid_cache.bin` |
| Unity | 128 bit，32 位 hex | 每个文件与目录的 `.meta` | GUID + `fileID`（名字等算出的局部 id） | 可写处自动换一个，引用静默断；只读包报错并忽略 | 导入时生成新 GUID | `{fileID, guid, type}`，无路径 | 只打包可达对象，指针映射到运行时实例 |
| Unreal | 路径即身份，无 id | 路径；移动留 Redirector | `Package.Object:Sub` | 不适用 | 不适用 | 完整对象路径；`FPrimaryAssetId = Type:Name` | 路径 |
| Flax | 128 bit，32 位 hex | JSON 资产 `"ID"`；二进制资产头 | 存储容器内各条目各有 id | 二进制：给后注册者换 id；JSON：后者覆盖路径 | 必有 | 纯 Guid | `AssetsCache.dat`（id→条目，路径→id） |
| Stride | Guid 带连字符，36 字符 | YAML 首部 `Id:` | 资产内部件各有 Guid | 加载清理时换新 Guid 并改写引用 | 必有 | `<guid>:<url>` | 按 URL → ObjectId 索引，不用 Guid |
| O3DE | 源 UUID + u32 subId | 默认由路径 hash 得出；可选 `.meta` | subId（Builder 定） | 作业失败并报错 | AP 启动时补（批处理不补） | UUID + subId + 路径 hint | Asset Catalog |
| Cocos 3.8 | UUID，构建时压到 22 字符 | 每个文件与目录的 `.meta` | `<uuid>@<5 位 hex>` | 资源树加载不全、报错，人工修 | 打开工程或刷新时补 | uuid | Bundle 配置里的 uuids 与 paths 表 |
| Bevy | 持久身份是路径；`AssetId` 运行时索引 | 无 | `路径#Label`，glTF 用序号 | 不适用 | 不适用 | 路径 | 路径 |

## 3. Godot

### 3.1 编码

- id 是 63 bit 随机数，文本为 `uid://` 加 base34。常量差一，`z` 和 `9` 从不使用，因为兼容性无法修复，注释里直说了（[resource_uid.cpp#L42-L53](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/core/io/resource_uid.cpp#L42-L53)，[#83843](https://github.com/godotengine/godot/issues/83843)）。最长 13 字符，不定长，无首字符规则。
- 解码宽松：`z` 会解成 25，与 `0` 同值；溢出按位截断（[L92-L111](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/core/io/resource_uid.cpp#L92-L111)）。于是两段不同文本可能是同一个 id，文本搜索和程序比较结果不一致 **[推断]**。0 曾编码成空串 `uid://`（[PR 100976](https://github.com/godotengine/godot/pull/100976)）。
- 生成：`create_id()` 用加密随机数；`create_id_for_path()` 用「工程名 × 小写路径 × 文件 MD5」作种子（[L134](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/core/io/resource_uid.cpp#L134)）。改成确定性的原因是两个人各自打开同一个新文件会生成不同 uid 而冲突（[PR 99543](https://github.com/godotengine/godot/pull/99543)）；路径转小写是为 Windows 大小写不一致（[PR 111858](https://github.com/godotengine/godot/pull/111858)）。

### 3.2 存放与 4.4 变更

- 场景与文本资源：`[gd_scene … uid="uid://…"]` / `[gd_resource …]` 头；导入资源：`.import` 的 `[remap] uid=`；脚本、着色器等没处放的：同名 `.uid` sidecar，一行。
- 4.4 的改动是补齐 `.uid`（[官方公告](https://godotengine.org/article/uid-changes-coming-to-godot-4-4/)）。公告说明：`.uid` 必须进版本库；编辑器外移动要一起移；升级后要一次性重存全部场景；否决内容 checksum（相同文件无法区分、改内容就断）、集中数据库（外部移动不更新、分支合并频繁冲突、插件带不走 id）、写进注释或注解（每种语言都要支持；测试者反感）。
- 抱怨：能否关掉（[proposals#11571](https://github.com/godotengine/godot-proposals/issues/11571)，+91）、改集中文件（[#11223](https://github.com/godotengine/godot-proposals/issues/11223)，+69；维护者答复是集中文件[合并冲突更多](https://github.com/godotengine/godot-proposals/issues/11223#issuecomment-2525970859)、gitignore 掉会[断引用](https://github.com/godotengine/godot-proposals/issues/11223#issuecomment-2526585622)）、外部编辑器移动（[#11565](https://github.com/godotengine/godot-proposals/issues/11565)）、给用不着的 C# 文件也生成（[godot#103461](https://github.com/godotengine/godot/issues/103461)）。

### 3.3 引用与回退

- `[ext_resource type="…" uid="uid://…" path="res://…" id="1_abcde"]`。能解析 uid 就用 uid 的路径，否则用 `path` 并警告 "invalid UID … using text path instead"（[resource_format_text.cpp#L491-L506](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/scene/resources/resource_format_text.cpp#L491-L506)）。公告承认这种回退不可靠：两个文件可以互换位置而路径字符串不变。
- `load("uid://…")`、`preload`、工程设置都可以写 uid（[resource_loader.cpp#L689-L698](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/core/io/resource_loader.cpp#L689-L698)）。抱怨是不可读：要别名（[proposals#5026](https://github.com/godotengine/godot-proposals/issues/5026)）、要在脚本里显示路径（[#11580](https://github.com/godotengine/godot-proposals/issues/11580)、[#12039](https://github.com/godotengine/godot-proposals/issues/12039)）、要写成 `res://path#uid`（[#14369](https://github.com/godotengine/godot-proposals/issues/14369)）。核心组对最后一条的讨论：认可两者并存对 diff 的价值，但路径会过期，看起来像「随机改动」；一个选项是[把路径只当注释](https://github.com/godotengine/godot-proposals/issues/14369#issuecomment-3998909875)：`run/main_scene="uid://…" ; res://path`。本文的建议 7 就是这个选项。
- 局部 id（`ext_resource` 的 `1_abcde`、子资源 `Type_xxxxx`）是 5 位随机串，也出现过「谁保存谁就换一遍 id」（[godot#74001](https://github.com/godotengine/godot/issues/74001)，+30，未关）。

### 3.4 缓存、重复与恢复

- `.godot/uid_cache.bin`：`[u64 id][u32 len][utf8]` 列表，启动时载入，有变化时追加（[L305](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/core/io/resource_uid.cpp#L305)）。它不进版本库，于是刚克隆、没导入过时，早于扫描读取的 uid 全部失败：启动场景报 "Main scene's path could not be resolved from UID. Make sure the project is imported first"（[main.cpp#L4337-L4343](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/main/main.cpp#L4337-L4343)），工程设置里的 uid 报 "Unrecognized UID"（[#117362](https://github.com/godotengine/godot/issues/117362)）。后来补了缓存缺失时同步扫描（[L207](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/core/io/resource_uid.cpp#L207)）。缓存与磁盘不一致造成的怪现象常靠删 `.godot` 解决（[#102490 评论](https://github.com/godotengine/godot/issues/102490#issuecomment-4014920695)）。
- 重复：首次扫描只打印 "UID duplicate detected"，然后 `set_id` 让**后扫描者**得到该 id（[editor_file_system.cpp#L1398-L1411](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/editor/file_system/editor_file_system.cpp#L1398-L1411)）；Editor 运行中新增且原文件仍在时给新文件换 id 并写回（[L921-L943](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/editor/file_system/editor_file_system.cpp#L921-L943)）。后果：悄悄加载了错误的场景（[#54774](https://github.com/godotengine/godot/issues/54774)、[#102490](https://github.com/godotengine/godot/issues/102490)），没有一键修复，用户要手删 `uid=` 再重存。
- 复制一个文件时 Editor 换 id（[L3125](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/editor/file_system/editor_file_system.cpp#L3125)），但**复制目录**曾漏掉（[#68456](https://github.com/godotengine/godot/issues/68456)、[#101433](https://github.com/godotengine/godot/issues/101433)），且副本内部互相引用仍指向原件。
- 移动覆盖目标：A 移到 B 的位置，引用 A 的文件被写成 B 的 uid（[#114493](https://github.com/godotengine/godot/issues/114493)）。
- `.uid` 丢了：曾不会重建（[#99779](https://github.com/godotengine/godot/issues/99779)），现在从缓存重建并警告（[L1384-L1394](https://github.com/godotengine/godot/blob/ed1daf0bf001b61586d9930840f2f1394092c079/editor/file_system/editor_file_system.cpp#L1384-L1394)）。源文件在外部删除后 sidecar 留下孤儿（[#99447](https://github.com/godotengine/godot/issues/99447)）。
- 同一文件每次启动都换 uid（[#62258](https://github.com/godotengine/godot/issues/62258)，+36）；引用里的 `uid=` 时有时无（[#106102](https://github.com/godotengine/godot/issues/106102)）。共同原因是「索引没准备好就保存」**[推断]**：查不到 id 就不写，或当没有而新发一个。
- 发行：导出时只写入导出文件的 uid 表；以前整个带出，泄漏了未导出资产的路径（[PR 111294](https://github.com/godotengine/godot/pull/111294)）。运行时另建路径 → id 反查表（[PR 110464](https://github.com/godotengine/godot/pull/110464)）。

## 4. 其他引擎

### 4.1 Unity

- 每个文件与目录一份 `.meta`，含唯一 id 和导入设置；编辑器外移动必须一起移；丢了 `.meta`，引用全断；空目录的 `.meta` 与 git 不存空目录相互打架（[Manual: Asset metadata](https://docs.unity3d.com/6000.2/Documentation/Manual/AssetMetadata.html)）。
- 引用 `{fileID, guid, type}`，`guid` 指文件、`fileID` 指文件内对象（[Unity 博客](https://unity.com/blog/engine-platform/understanding-unitys-serialization-language-yaml)；[TryGetGUIDAndLocalFileIdentifier](https://docs.unity3d.com/6000.2/Documentation/ScriptReference/AssetDatabase.TryGetGUIDAndLocalFileIdentifier.html)）。没有路径提示，diff 不可读。
- 子资产：Importer 给 `AddObjectToAsset` 一个只需文件内唯一、且每次导入都相同的 identifier（[文档](https://docs.unity3d.com/6000.2/Documentation/ScriptReference/AssetImporters.AssetImportContext.AddObjectToAsset.html)）。但根 GameObject 的 fileID 还用了名字，改文件名引用就断，Unity 员工的建议是导入时固定根名（[讨论](https://discussions.unity.com/t/issue-with-retaining-fileids-in-unitys-scripted-importer/925024)）。把「名字 ↔ 局部 id」存进 `.meta` 的旧方案，有团队遇到表无限增长、每台机器不同、合并冲突（[讨论](https://discussions.unity.com/t/infinitely-growing-fileidtorecyclename-in-modelimporter-meta-files-when-will-the-madness-end/726067)）。
- 重复：可写处给其中一个换 GUID，指向它的引用**静默**断；两个都在只读包里时报 "conflicts with … We can't assign a new GUID because the asset is in an immutable folder. The asset will be ignored."（[讨论](https://discussions.unity.com/t/how-to-prevent-duplicate-guids-from-packages/765430)，[官方包自己也踩过](https://issuetracker.unity.com/issues/5047/guid-conflict-errors-are-thrown-when-using-polyspatial-and-xr-hands-packages)，原因通常是复制了文件而不是随机碰撞）。
- 合并：git 把「删一个 `.meta`、加一个 `.meta`」当成改名，`.meta` 里出现两个 guid 的冲突标记；社区做法是 `merge.renames false`（[讨论](https://discussions.unity.com/t/git-conflict-markers-in-meta-files-usually-guid-conflicts-sourcetree/1496722)）。本文第 6 节复现了更糟的一种。
- 代码：直接引用由 Inspector 填，序列化为 GUID + fileID；构建沿直接引用的依赖图打包（[Manual](https://docs.unity3d.com/6000.2/Documentation/Manual/assets-direct-reference.html)）。

### 4.2 Unreal

- 没有 id。移动或改名在旧位置留 Redirector；它与资产不能同名，改名后在旧名处新建会报错；要靠 Fixup（重存所有引用者）或 `ResavePackages -fixupredirects` 清理（[文档](https://dev.epicgames.com/documentation/en-us/unreal-engine/asset-redirectors-in-unreal-engine)）。
- 软引用 `FSoftObjectPath` 是「装着资产全名的字符串」（[文档](https://dev.epicgames.com/documentation/en-us/unreal-engine/asynchronous-asset-loading-in-unreal-engine)）。`FPrimaryAssetId` 是「类型 + 名字」，名字默认是 Content Browser 里的资产名（[文档](https://dev.epicgames.com/documentation/en-us/unreal-engine/asset-management-in-unreal-engine)），即给少量需要代码点名的资产一个可读的逻辑名。
- 教训：路径身份 + 墓碑的长期代价是清理墓碑；可读的逻辑名只用于代码要点名的少数资产。

### 4.3 Flax

- `Guid` 默认写成 32 位 hex。JSON 资产 `{"ID","TypeName",…}`，扫描只读这两个键（[JsonStorageProxy.cpp](https://github.com/FlaxEngine/FlaxEngine/blob/46a5f25cd59d63a23728ebe12b70258c44569e3b/Source/Engine/Content/Storage/JsonStorageProxy.cpp#L34)）。引用是裸 hex，无路径。
- 复制走 `ChangeId`：文件里所有名为 `ID` 的 32 位 hex 都换新并整体改写，保证内部互引跟着走（[L142](https://github.com/FlaxEngine/FlaxEngine/blob/46a5f25cd59d63a23728ebe12b70258c44569e3b/Source/Engine/Content/Storage/JsonStorageProxy.cpp#L142)）。值得学的是「内部引用一起换」，不可学的是「按形状猜哪串是 id」。
- 重复：二进制资产给后注册者换 id，并且为 Windows 盘符大小写不同的同一文件特判（[AssetsCache.cpp#L378](https://github.com/FlaxEngine/FlaxEngine/blob/46a5f25cd59d63a23728ebe12b70258c44569e3b/Source/Engine/Content/Cache/AssetsCache.cpp#L378)）；JSON 资产同 id 直接把登记的路径改成后来者，无提示（[L482](https://github.com/FlaxEngine/FlaxEngine/blob/46a5f25cd59d63a23728ebe12b70258c44569e3b/Source/Engine/Content/Cache/AssetsCache.cpp#L482)）。
- 发行：Cooker 写 `AssetsCache.dat`，含 id 表与「路径 → id」映射。只有能被静态看到的引用才打包，经动画事件引用的资产漏过（[#3013](https://github.com/FlaxEngine/FlaxEngine/issues/3013)）。

### 4.4 Stride

- YAML 首部 `Id: <guid>`，引用 `Texture: f16ed18b-…:BG_00 Texture`（[示例](https://github.com/stride3d/stride/blob/1ed56ea067b3152a0af9dda3a2d8cd44086777fe/samples/Games/SpaceEscape/Assets/Shared/BG00.sdmat)，[AssetReference.cs](https://github.com/stride3d/stride/blob/1ed56ea067b3152a0af9dda3a2d8cd44086777fe/sources/assets/Stride.Core.Assets/AssetReference.cs)）。可读性在几家里最好，代价是路径过期要随目标移动改写所有引用者。
- 重复：`AssetCollision.Clean` 给后者换 Guid、改写这批资产里的引用并置脏（[AssetCollision.cs](https://github.com/stride3d/stride/blob/1ed56ea067b3152a0af9dda3a2d8cd44086777fe/sources/assets/Stride.Core.Assets/Analysis/AssetCollision.cs)，[AssetResolver.cs#L94](https://github.com/stride3d/stride/blob/1ed56ea067b3152a0af9dda3a2d8cd44086777fe/sources/assets/Stride.Core.Assets/Analysis/AssetResolver.cs#L94)）。
- 发行版只按 URL 索引（[ContentIndexMap.cs](https://github.com/stride3d/stride/blob/1ed56ea067b3152a0af9dda3a2d8cd44086777fe/sources/core/Stride.Core.Serialization/Serialization/Contents/ContentIndexMap.cs)），编辑期与运行期用两种身份，于是 Editor 里更新了、构建里还是旧 URL（[#2709](https://github.com/stride3d/stride/issues/2709)，未关）。教训：**运行时、World Hash、Manifest 用同一个身份**。

### 4.5 O3DE

- 源 UUID 默认由文件名与扫描目录相对路径 hash 得出；产物 id = 源 UUID + Builder 给的 subId，必须确定、唯一；subId 解析不到或指向别的产物就是断引用（[文档](https://github.com/o3de/o3de.org/blob/main/content/docs/user-guide/assets/pipeline/asset-dependencies-and-identifiers.md)）。
- 后来加了可选的 `.meta`：UUID、`legacyUuids`、`originalPath`、创建时间。已知代价都写在[用户文档](https://docs.o3de.org/docs/user-guide/assets/pipeline/metadata/)里：运行中在外部改名会抢先生成新 meta，所以有 `MetaCreationDelayMs`；git LFS 分批落盘会让 meta 晚到，建议先关 AP；批处理不生成 meta；路径 hint 过期会产生意外改动；代码里的路径引用照样断；很多类型的 subId 由文件名得出，改名即变，不能支持。
- 重复：报错并让作业失败，文案点名两个文件（[UuidManager.cpp#L405](https://github.com/o3de/o3de/blob/7181a2633c77fffb63123c47752bef110b2bb01a/Code/Tools/AssetProcessor/native/utilities/UuidManager.cpp#L405)，[PR 14605](https://github.com/o3de/o3de/pull/14605)）。这是几家里唯一不猜的。

### 4.6 Cocos Creator

- 每个文件与目录一份 `.meta`。子资产 `<uuid>@<5 位 hex>`，`subMetas` 里存局部 id、名字与设置（[示例](https://github.com/cocos/cocos-engine/blob/f9a211f499130344768022d30b60850cf3b4f58a/editor/assets/Default-Particle.png.meta)）。构建时 UUID 压成 22 字符（2 位 hex + 20 位 base64），大小写敏感（[decode-uuid.ts](https://github.com/cocos/cocos-engine/blob/f9a211f499130344768022d30b60850cf3b4f58a/cocos/core/utils/decode-uuid.ts)）。
- [meta 文档](https://docs.cocos.com/creator/3.8/manual/en/asset/meta.html)列出的团队事故：复制文件带走 meta 造成重复，资源树加载不全；**一人忘提交 meta，其他人打开时各自生成不同 UUID**，后提交者冲突，强行解决就丢引用。确定性补发（见 3.1 节，Godot PR 99543）正是它的解药。
- 代码按路径加载 `resources` 目录：`resources.load("test_assets/image/spriteFrame", …)`，不带扩展名，同名不同类型要传类型参数（[文档](https://docs.cocos.com/creator/3.8/manual/en/asset/dynamic-load-resources.html)）。

### 4.7 Bevy

- 持久身份是 `source://path#Label`；`AssetId` 分运行时 `Index` 与少数常量资产的 `Uuid`（[id.rs#L23](https://github.com/bevyengine/bevy/blob/ce95f3ce555058954f0f2c031ab3fbe117971010/crates/bevy_asset/src/id.rs#L23)）。
- glTF 标签是序号 `Mesh0/Primitive0`（[label.rs](https://github.com/bevyengine/bevy/blob/ce95f3ce555058954f0f2c031ab3fbe117971010/crates/bevy_gltf/src/label.rs#L68)），不可读，重新导出顺序一变就**静默**指向别的网格；要求按名字的 issue（[#5807](https://github.com/bevyengine/bevy/issues/5807)）。

## 5. 碰撞概率

生日近似 `p = 1 − exp(−n(n−1)/2N)`。「首字母」列的 N = 22 × 32^(L−1)。

| 长度 | N | 1k | 10k | 100k | 50% 时的 n |
|---|---|---|---|---|---|
| 8 | 2⁴⁰ | 4.5×10⁻⁷ | 4.5×10⁻⁵ | 0.45% | 1.2×10⁶ |
| 8，首字母 | 2³⁹·⁵ | 6.6×10⁻⁷ | 6.6×10⁻⁵ | 0.66% | 1.0×10⁶ |
| 10 | 2⁵⁰ | 4.4×10⁻¹⁰ | 4.4×10⁻⁸ | 4.4×10⁻⁶ | 4.0×10⁷ |
| **10，首字母** | **2⁴⁹·⁵** | **6.5×10⁻¹⁰** | **6.5×10⁻⁸** | **6.5×10⁻⁶** | **3.3×10⁷** |
| 12 | 2⁶⁰ | 4.3×10⁻¹³ | 4.3×10⁻¹¹ | 4.3×10⁻⁹ | 1.3×10⁹ |
| 12，首字母 | 2⁵⁹·⁵ | 6.3×10⁻¹³ | 6.3×10⁻¹¹ | 6.3×10⁻⁹ | 1.1×10⁹ |
| Godot | 2⁶³ | 5.4×10⁻¹⁴ | 5.4×10⁻¹² | 5.4×10⁻¹⁰ | 3.6×10⁹ |
| UUIDv4 | 2¹²² | 9.4×10⁻³² | 9.4×10⁻³⁰ | 9.4×10⁻²⁸ | 2.7×10¹⁸ |

- 「其余 9 位至少一位数字」会拒绝 3.4% 的候选（(22/32)⁹），相当于少 0.05 bit，表中数字乘 1.035。
- 表是上界：发 id 时先查 Asset Index，同一棵树里碰撞概率是 0。真实风险只剩合并与装包。10 万资产的主干合入带 1000 个新资产的分支：8 位 1.3×10⁻⁴，10 位 1.3×10⁻⁷，12 位 1.3×10⁻¹⁰。
- 十万个各有 1 万资产的工程里，期望有碰撞的工程数：8 位 6.6 个，10 位 0.006 个。而各家事故里的重复 id 几乎全部来自**复制**，重复检测无论多长都得有，所以没有理由为 12 位多付 2 个字符。
- **[实测]** 8 位、10 万个、300 次模拟：发生率 0.33%（期望 0.66%，样本期望仅 2 次，一致）。

## 6. 合并实测（git 2.53.0）

场景：基线有 `a.iimport`；分支 b 把它移走或改设置；主干删掉 `a.iimport`，新增无关的 `c.iimport`。

| sidecar | 分支 b | 结果 |
|---|---|---|
| 只有 `id` 一行 | 移动 | git 不认作改名（相似度低于 50% 阈值），正确报 rename/delete 冲突，两边 id 都对 |
| `id` + 5 行设置 | 移动 | 相似度 80%，`a→c` 被当成改名，rename/rename 冲突；工作区里 **`moved.iimport` 的 id 变成了 `c` 的 id**，`git add` 后就是重复 id |
| `id` + 5 行设置 | 改一个设置 | **无冲突，静默成功，b 的设置写进了无关的 `c.iimport`** |
| 仿 Unity `.meta`（11 行样板） | 移动 | 同第 2 行 |
| 第 3 行 + `.gitattributes`：`*.iimport -merge` | 改一个设置 | 变成内容冲突，不再静默 |
| 第 2 行 + `*.iimport -merge` | 移动 | 仍冲突，工作区 id 仍错 |
| 第 2、3 行 + `merge.renames=false` | | 都正确（第 2 行干净合并，第 3 行报 modify/delete）；但这是本地配置，不能随仓库提交 |

另外两边给同一文件补 id：**id 不同 → 冲突；id 相同 → 自动合并**，即使一边还改了别的行。这是补发要确定性的直接理由。

结论：sidecar 只写 `id` 与非默认设置；模板带 `.gitattributes`；检查器必须在合并后能抓到重复 id 与「引用解析到的 Kind 不符」。

## 7. 建议

### 7.1 字形

```
id  = 首字符 [a-hj-km-np-tv-z] + 9 位 [0-9a-hj-km-np-tv-z]，后 9 位至少一位数字
ref = <Asset Kind> ":" id [ "#" name ]        # 匿名资产仍是 <Asset Kind> ":#" name
```

- **Crockford base32 小写**（[规范](https://www.crockford.com/base32.html)去掉 i l o u，因形近与脏话）。不用 base64/base58/base62：大小写敏感，Windows 与 macOS 的文件名、缓存文件名、口述与搜索都会出事。不用 hex：同熵多 25% 字符。无连字符，双击能整段选中。
- **严格解析**：定长，大写、`i l o u`、多余字符一律报错，不做 Crockford 的宽容解码。一个 id 只有一种文本，文本搜索等于语义搜索（Godot 的 `z`/`0` 同值是反例）。id 在内存里就是字符串，不转整数。
- **首字符是字母**：能直接当 TS 标识符、TOML 裸键、CSS/XML 名，不会被表格或 YAML 读成 `1e10`。
- **至少一位数字**：不会和英文单词撞形，全文搜索与日志里一眼可辨。
- **与路径的区分**：id 永远不含 `. / : # @ %`；而有 Kind 或 Importer 认领的文件路径必含 `.`。同时收两者的接口（`asset.info`、CLI 参数、Editor 搜索框）按「完整匹配 id 正则 → id；否则路径」判定，再无歧义；没有扩展名的文件本来就不是资产，不发 id。
- 不做校验位：打错的 id 在 Index 里查不到，报错时按编辑距离 1 或行尾路径注释给候选即可。

### 7.2 存放

- 作者资产：TOML 根键 `id`，规范写法里排第一行。扫描器只需读文件头；外部移动、`git mv`、拖拽都自带 id。
- 源文件：Import Settings sidecar，`id` 加可选设置。「只有文件不存在才等于没有设置」改为「没有设置键就全取默认」。不写进 PNG/GLB 内部：DCC 重新导出会丢，也违反源文件不改写。
- `asset.*` 的移动、复制、删除、改名必须把文件和 sidecar 当一个单位；移动覆盖已有目标要拒绝（#114493）。
- 内置与 Plugin 资产（`@<Namespace>/`）：id 手工固定在源码里，测试断言全仓库（含模板、示例）唯一。
- 从模板 `new` 出来的工程保留模板 id：模板内互引有效，工程之间不合并就无害。把一个目录并进已有工程要走「整体换 id」。
- **Asset Index** 放 `.icicle/`，键含 mtime 与 size；缺失、损坏、版本不符时同步全扫；索引就绪前不解析引用、不保存文件。

### 7.3 子资产

文件 id + `#name`。理由：独立 id 需要在 sidecar 里维护「名字 ↔ id」表，Unity、Cocos 都因此得到大 sidecar、无限增长和合并冲突，也正好落进第 6 节的误配区。契约：

- 名字只由源文件内容决定，不含文件名、不含遍历序。
- 现状缺口：`packages/importers/src/gltf-importer.ts` 的 `names()` 在**重名时把所有同名项都改成序号**。给模型加第二个 `Box`，原来的 `#mesh/Box` 就断；序号项在重排后静默指向别的网格。应改为首个保留原名、其余 `Box.1`…，无名项才用序号，并对序号名给导入警告。
- 断了的 `#name` 由 `asset.broken_refs` 报出并列出该文件现有名字；源文件改名的批量修正是一次引用改写，不需要常驻的重映射表。

### 7.4 发 id 与补 id

| 情形 | id |
|---|---|
| Editor、协议、CLI 新建；`asset.copy`；`asset.extract` | 随机（CSPRNG），查 Index 去重 |
| 扫描到没有 id 的文件 | `sha256(小写路径, 归一化字节, salt)` 截取；撞 Index 时 salt+1；文本按 LF 归一化 |
| `asset.move`、`asset.write` 覆盖、重新导入 | 不变 |

- 新建必须随机：两个分支都新建 `New Material` 再改名，只按路径得到的 id 会相同。补发必须确定：两个人、两个 worktree 各自补同一文件要得到同一 id。归一化换行：否则 autocrlf 让 Windows 与 Linux 补出不同 id。Git LFS 指针文件（首行 `version https://git-lfs`）不补。
- **谁写盘**：可写的 Editor 会话与显式命令（`icicle ids --fix` 之类，名字由 #776 定）。`run`、`bake`、`--serve --read-only`、CI 只检查：有文件缺 id、id 重复、sidecar 成孤儿就退出码 1 并列出。
- **时机**：启动全扫后一次；监听事件后等文件静默（数百 ms，且 sidecar 与源文件都稳定、没有 `.git/index.lock`）再补。先尝试把「消失的 id + 新出现的无 id 同内容文件」配成外部移动，配上就把 sidecar 跟过去，配不上才发新 id。

### 7.5 重复

1. 全扫发现两个文件同 id：两者都列出，指向它的引用处于 `ambiguous`，加载报错；`bake` 失败。绝不按扫描顺序挑一个。
2. 运行中新出现、Index 记的原路径文件仍在：新文件是副本，自动换随机 id，写日志与通知。
3. 冷启动无法判定时，`--fix` 要求点名保留哪个（Index 缓存或 `git log --diff-filter=A` 可给建议）。
4. 复制目录：全部换 id，目录**内部**互引改指新 id，指向目录外的不变。
5. 同一物理文件的大小写或盘符差异不算重复。
6. 只读来源（Plugin、包）之间重复：报错点名两个来源，不忽略、不改写。

### 7.6 可读性与 agent

```toml
[entities.components."icicle.MeshRenderer"]
mesh = "icicle.mesh:k7m2qx9rtv#mesh/Box"       # models/props.glb
material = "icicle.material:d3wz8n0fch"        # materials/wood.imaterial
```

- 注释由规范写法从 Index 生成，解析器忽略它，World Hash 与引用比较不看它，所以过期只影响观感。比较过的方案：`id:path`（Stride）要么解析两份真相、要么每次移动改全部语义内容；头部映射表（Godot `ext_resource`）多一层局部 id；什么都不写（Unity、Flax）diff 不可读。
- `asset.move` 顺带刷新引用者的注释（与今天改写引用同一段代码，失败也不影响正确性）；普通保存只在本来就要改写该行时更新，避免「随机改动」。
- agent 直接编辑文本：工具的输入（协议、`asset.write`、CLI）接受 `kind:path#name` 并换成 id；提供 `路径 ↔ id` 的单次查询；`--fix` 把文件里残留的路径引用换成 id。加载器严格：`refers by path; write "icicle.mesh:k7m2qx9rtv#mesh/Box"`。路径若能长期留在文件里，就会出现 Godot 的混合状态。
- agent 新写的作者资产不必编 id：缺 `id` 由补发处理；禁止自己编造（检查器能抓重复，抓不到「编得合法」）。复制文件后必须删掉 `id` 行，忘了由 7.5 兜底。
- Game 代码：写 id 引用加行尾注释；引用字形精确，`asset.broken_refs` 因此能**检查**代码里的引用字符串，而不只是今天的「列出提到旧路径的行」。是否生成带名字的常量模块由 #776 裁定；不做运行时按路径加载的后门，否则 Bake 与移动又回到路径身份（O3DE、Stride 的教训）。
- 日志、错误、Editor 一律显示「路径（id）」，从不只显示 id。

### 7.7 运行时与发行

- Handle 的规范引用、World Hash、Asset Manifest 的键都用 `kind:id#name`。Manifest 另带 `id → 路径` 仅供诊断，可裁掉（Godot PR 111294 的泄漏）。
- 移动文件因此不再改变 World Hash，比现状更好。
- Import Key 不含 id：id 不影响导入输出。

## 8. 实现必须通过的检查清单

每条都对应上文的真实事故，应各有测试。

**字形与解析**
- [ ] 编码、解码对全部合法串往返；大写、`i l o u`、9 或 11 位、数字开头、无数字一律拒绝；一个 id 只有一种文本（Godot #83843、PR 100976）
- [ ] id 与路径不可能互相误认：对仓库内全部资产路径做性质测试
- [ ] 生成对 Index 去重；注入固定随机源时能走到重试

**复制与重复**
- [ ] `cp` 作者资产、`cp` 源文件 + sidecar、复制整个目录：原件 id 不变、副本换新、目录内互引跟着副本走（#54774、#68456、#101433；Cocos meta 文档）
- [ ] 冷启动遇到重复：报错点名两个路径，不加载任何一个，`bake` 失败；结果与文件系统遍历顺序无关（#102490）
- [ ] 两个副本在同一批事件里出现也能检出
- [ ] 两个只读来源重复报错（Unity XR Hands）；大小写或盘符不同的同一文件不误报（Flax）
- [ ] 重复修好后无需重启或删缓存（#102490 评论）

**移动、删除、覆盖**
- [ ] Editor 内移动、改名、目录移动：引用文件零语义改动，World Hash 不变，Handle 不变
- [ ] 外部移动（文件 + sidecar；只移文件；先后到达；运行中；关闭时）都不换 id 或明确报告（O3DE MetaCreationDelay、#11565）
- [ ] 互换两个文件的名字后，引用仍指向各自原资产（Godot 公告的回退缺陷）
- [ ] 移到已存在目标被拒绝（#114493）；外部删除源文件后孤儿 sidecar 被报告并可清理，子目录同样（#99447）
- [ ] undo/redo 移动、删除、复制后 id 与操作前一致

**缺失与补发**
- [ ] 两台机器、两个 worktree、Windows 与 Linux（CRLF、路径大小写）给同一文件补出同一 id（PR 99543、PR 111858、Cocos 团队事故）
- [ ] 两个分支各自「新建 → 改名」得到不同 id
- [ ] sidecar 或 `id` 行被删：有 Index 时恢复原 id 并提示（#99779），没有时报断引用，不静默换新
- [ ] 打开、保存、重新导入 N 次，id 与文件字节不变（#62258、#74001、#106102）
- [ ] 索引未就绪时保存被推迟，不会漏写或改写引用（#106102）
- [ ] 只读会话、`run`、`bake`、CI 不写任何文件；LFS 指针文件不补

**版本控制**
- [ ] 重放第 6 节的合并场景：检查器报出被写错的 id；sidecar 默认只有一行；模板带 `.gitattributes`
- [ ] 带冲突标记的 sidecar 或作者资产报清楚的错，不被当成「没有 id」而重发
- [ ] 注释过期不影响加载、hash、比较；无关保存不产生注释改动（proposals#14369、O3DE hint）

**缓存与发行**
- [ ] 新克隆、无 `.icicle/`、headless 直接 `run` 与 `bake` 能解析起始 Scene（#117362，main.cpp 报错）
- [ ] Index 截断、过期、来自别的分支，结果与全扫相同
- [ ] 发行包不含未打包资产的 id 与路径（PR 111294）；Editor 与发行版用同一身份解析（Stride #2709）
- [ ] 1 万文件冷扫与热启动有时间预算

**子资产**
- [ ] 重新导出：重排、增加同名项、增加无名项，已有名字不变，绝不静默指向别的子资产（Bevy 序号、`names()`）
- [ ] 源文件改名不改变任何 `#name`（Unity ScriptedImporter）
- [ ] 断了的 `#name` 列出现有名字

**可读与 agent**
- [ ] 文件里出现路径引用时，错误给出可直接粘贴的 id 写法
- [ ] 协议与 CLI 接受路径、写出 id；错误、日志同时显示路径与 id（proposals#5026、#11580）
- [ ] `asset.broken_refs` 覆盖作者资产、sidecar、Project Manifest 与 Game 代码里的引用字符串

## 9. 留给 #776 的选择

- Game 代码要不要生成可读常量模块。
- 行尾注释还是接受纯 id：前提是 TOML 规范写法能写出注释（`packages/core/src/toml.ts` 目前没有注释支持）。
- 命令与 Inspection Method 的名字。
