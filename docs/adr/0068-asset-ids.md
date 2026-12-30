# 资产的身份是写在文件里的 Asset Id，Asset Path 只是地址

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

本 ADR 取代 ADR-0041 里"身份是 Asset Path、由 `asset.move` 改写引用"的部分，并给 ADR-0046 的规范写法加一条（`id` 是首行）；两者的其余内容仍然有效。

**Asset Id 是 10 位小写 Crockford base32**（没有 i l o u），首字符是字母，其余至少有一位数字，如 `k7m2qx9rtv`。定长、严格、只有一种写法，所以一眼能认出来，`rg k7m2qx9rtv` 找得到定义和全部引用，与任何含 `.` 的文件名都不会混。新建、复制、导入、提取的文件随机生成并查重。

**它写在文件的第一行：`id = "…"`。** 作者资产写在自己里面；源文件写在 `<源文件全名>.import` 里，没有设置时这个文件只有这一行；代码写在 `<文件全名>.uid` 里，它只有这一行（ADR-0071）。AssetStore 统一加和剥这一行：读给 Asset Kind 与 Importer 的文本里它是空行，所以行号不变；覆盖写入时保留文件原有的 id。Import Key 与导入结果都不含它。没有集中登记表。`.icicle/cache/asset-ids.json` 只是"每个 id 上次在哪"的缓存，删掉只会少认一次原主。

**引用是 `<Asset Kind>:<Asset Id>`，同一源文件里的某一个 Asset 加 `#<名字>`。** 子资产没有自己的 id：改名时对应关系只能按名字找，独立的 id 换不来稳定性。因此 glTF 里重名的项改为第一个保留原名，之后的加 `.1`、`.2`。`@<Namespace>/…` 的内置资产的路径本身固定，就是它的身份；匿名资产 `<Asset Kind>:#<名字>` 不变。

**路径是地址。** Game 代码与 Inspection Protocol 的入参仍可以写 `<Asset Kind>:<Asset Path>`，进来时同步换成 id 引用，所以同一个 Asset 只有一个 Handle。引擎写出的一切（作者文件、Project Manifest、World Hash、协议结果）都用 id。文件还没有 id 时（只读会话、内存里的 Asset Source）规范引用退回路径，得到 id 后就地改名，Handle 不变。作者文件里手写的路径引用照常能加载，但 `asset.broken_refs` 报 `path_ref`，bake 因此失败，`icicle ids` 或 `asset.assign_ids` 把它改成 id。

**索引同步可得。** Asset Source 的 `ids(authored)` 当场给出"路径 → id"，`authored` 是 App 的作者文件结尾（ADR-0067）：Node 扫描这些文件与 `.import`、`.uid` 的开头（按时间与大小缓存），浏览器在 App 建好之后、启动之前向 dev server 要一次，Baked Data 用 Asset Manifest 的 `ids`，内存源看内容。起始 Scene 因此在打开 Project 时就能按 id 找到，不需要缓存，也不需要先启动 App。写入、移动、删除和文件监听更新索引。没有文件有这个 id 时加载失败，错误里同时给出 id 与它上次的路径。

**只有编辑会话补 id。** Editor、`icicle serve` 的 Edit Mode、Vite dev server 里的 App，以及 `icicle ids`，会给没有 id 的文件补上并写盘；run、bake、`--check`、只读连接不写任何文件。外部放进来的文件用由路径与内容算出的 id，两台机器补出同一个。Git LFS 指针和带冲突标记的文件不补。

**一个 id 有多份时**：会话中后出现的那份是副本，换成自己的新 id，同批副本之间的引用跟着改；冷启动时按缓存认原主；认不出就把全部路径列出来，谁都不按这个 id 加载，由 `icicle ids --fix` 让路径最短的一份保留。绝不按扫描顺序挑一份。

**方法**：`asset.move` 移动文件和紧挨它的文件，或整个目录，引用与 World Hash 都不变，按路径写的引用（含 Project Manifest 里的）改成 id；`asset.move` 与 `asset.extract` 先算出全部改写再写，一步失败就把写过、移动过的都恢复；`asset.copy`、`asset.extract`、`asset.write {create}` 给新 id；`asset.delete` 按 id 报断引用，删到一半失败时说明已经删了哪些；`asset.resolve` 把任意写法换成引用、id、路径与种类。

## Considered Options

- **保持 Asset Path 为身份**（ADR-0041）：拒绝。在编辑器外移动、改名、或在另一个分支移动，引用就断了；`asset.move` 要改写全部引用者，合并时与别的改动冲突。
- **UUID**：拒绝。36 个字符在 Scene 里读不下去，也不能一眼比较。8 位 base32 在十万个资产时有 0.66% 的碰撞概率，所以是 10 位。
- **集中登记表**：拒绝。两个分支各加一个资产就冲突；表与文件会各走各的。
- **全部用 sidecar**（Unity `.meta`、Godot `.uid`）：拒绝。作者文件本来就是文本，多一个文件只多一种丢失的方式。
- **`uid://` 前缀**：拒绝。Asset Kind 前缀已经说明这是引用，id 的形状已经与路径分开。
- **子资产也有 id**：拒绝，理由如上。
- **加载器拒收路径**：拒绝。Game 代码和 agent 直接写路径很方便，换成 id 又是同步的。
- **引用行末自动写 `# 路径` 注释**：拒绝。移动后会过期，写出器还要为它带一份索引。

## Consequences

- 每个源文件旁多一个 `.import`。模板的 `.gitattributes`（ADR-0067）让 `*.import` 不做行合并：两个分支都加了 id 时是内容冲突，而不是静默合出两行。
- Scene 文件里看不到资产的名字；要看用 Editor、`asset.resolve` 或 `icicle ids --list`。
- `AssetManifest` 多了必需的 `ids`，`bakedAssetSource` 多了同步给出 manifest 的参数，`AssetSource` 多了可选的 `ids`。
- `asset.list` 返回 `files: { path, id?, kind? }[]`；`host.project` 的结果多了 `startScene`。
- 全仓库的 Project（例子、模板、测试）由一条测试用 `icicle ids --check` 保证干净。
