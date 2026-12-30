# 作者文件以类型词结尾：`.scene`、`.material`、`.vfx`、`.anim`、`.run`，Project Manifest 是 `project.icicle`，Plugin 的 Asset Kind 用一个词

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

本 ADR 取代 ADR-0041 与 ADR-0046 里"扩展名按 `.i<类型>` 命名"以及从旧文件名迁移的部分；两者的其余内容仍然有效，其中的文件名已改成下表。

| 文件 | 名字 |
|---|---|
| Scene | `<名字>.scene` |
| Material | `<名字>.material` |
| VFX | `<名字>.vfx` |
| Animation Clip | `<名字>.anim` |
| Run Script | `<名字>.run` |
| Project Manifest | Project 根目录下固定名字 `project.icicle` |
| Import Settings 与源文件的 Asset Id（ADR-0068） | `<源文件全名>.import` |
| 代码的 Asset Id（ADR-0071） | `<代码文件全名>.uid` |
| Plugin 的 Asset Kind | `<名字>.<词>` |

**后缀是类型，内容是 TOML。** 一个 Project 里列出来的就是 `main.scene`、`floor.material`、`hero.glb.import`，与 Godot 的工程观感一致。这些文件只有本引擎用，所以别的软件有没有同名后缀不是取舍标准，取短而顺口的写法。`**/*.material` 按类型 glob；同名不同类型可以并存（`hero.material` 与 `hero.vfx`），所以主名里不写类型前缀。`.import`、`.uid` 写在源文件全名之后，所以与源文件排在一起。

**TOML 高亮由工程自带。** 模板与从示例新建的 Project 带 `.gitattributes`（`*.scene linguist-language=TOML` 等，并让这些文件在任何系统上都是 LF 换行）和 `.vscode/settings.json` 的 `files.associations`；仓库根有同一份 `.gitattributes`。Plugin 的种类由使用者自己加一行。

**认领只看最长的结尾。** `hero.v2.material` 是名为 `hero.v2` 的 Material。结尾不区分大小写。主名为空的文件（`.scene`）和 Import Settings 都不是 Asset。把路径分成主名与结尾（编号副本、从系统拖入、取 Scene Id）也用同一条规则：副本是 `floor-2.material`。

**Asset Kind 注册时核对结尾。** 作者文件的结尾是一个小写词 `.<词>`（字母开头，只有小写字母与数字），不能与引擎内已认领的结尾相同；`import`、`uid`、`icicle` 保留。不符合的 App 建不起来（AppBuildError）。代码的种类（ADR-0071）不受此限。

**是不是 TOML 由认领决定，不由后缀的写法决定。** 没有一处代码看文件名是不是以 `.toml` 结尾来判断它是引擎的文件：作者文件的结尾来自注册的 Asset Kind，加上 `.import` 与 `.uid`。找 Asset Id 时只打开这些结尾的文件的开头，所以不会去读大的二进制；Asset Source 的 `ids` 因此收到 App 的作者文件结尾，浏览器里的 App 建好之后、启动之前才向 dev server 要 id。打开 Project 时还没有 App，只需要 Game 与起始 Scene，只看 `.uid` 与 `.scene`。`asset.write` 的 JSON 写到有种类认领的文件、`.import`、`.uid` 时写成 TOML，`.toml` 文件也是，其余写成 JSON。

**作者文件只按 TOML 读。** Scene、Material、VFX、Animation Clip、Run Script、组件片段都不看首字符是不是 `{`。JSON 只出现在两处：Importer 产出的 Baked Data（导入的 Scene 和 Material、Scene 里内联的 Asset），以及 Inspection Protocol 的参数与结果。一个 Asset 走哪一种，由它的路径是不是该种类认领的文件决定，不猜内容。`asset.preview` 的数据先变成规范文件再解码，所以预览与写盘得到的数据相同。

**用户配置仍叫 `.toml`。** `settings.toml`、`keymap.toml`、`layouts.toml`、用户主题不是 Project 的资产，由人直接在配置目录里打开，名字不变。

**不兼容旧名字。** `icicle migrate`、旧的 Project Manifest 格式与所有双读删除。引擎没有发布，一次性改完全仓库。

## Considered Options

- **`<名字>.<类型>.toml`（`.scene.toml`、`.material.toml`、`icicle.toml`、`<源文件>.import.toml`，上一版做法）**：拒绝。GitHub 与编辑器零配置认出 TOML，但每个资产都拖一截 `.toml`，看着像配置文件而不像资产；高亮用模板里的两个小文件就能补上。
- **`.i<类型>`**（`.iscene`、`.imaterial`、`.ivfx`、`.ianim`、`.irun`、`.iproject`、`.iimport`，最早的做法）：拒绝。前缀不读音、`.ivfx`、`.iimport` 难认，写全了类型词更清楚。
- **避开撞名的长词（`.animation`、`.runscript`）**：拒绝。只有本引擎用这些文件，撞名没有代价，长词每天都要看。
- **品牌后缀 `.ice`，或 `.<类型>.icicle`**：拒绝。类型才是要看的东西。`.icicle` 只给 Project Manifest，它是 Windows 上可以关联双击的那一个文件（同 `project.godot`）。
- **单一后缀，类型写在文件里**（Unreal 的 `.uasset`）：拒绝。引擎之外看不出类型，不能按类型 glob，同目录不同类型不能同名。
- **Project Manifest 用任意名字加后缀（`game.icicle`）**：拒绝。浏览器和 core 必须不列目录就能找到它。
- **Plugin 的种类带命名空间（`.<命名空间>.<类型>`）**：拒绝。后缀长而没人读；两个 Plugin 真撞上时 App 建不起来并说清是哪两个，换一个词或替换其中一个即可。
- **扫 id 时打开每一个文件**：拒绝。资产目录里大多是模型和贴图，而它们的 id 在旁边的 `.import` 里。
- **按首字符同时读 TOML 与 JSON**：拒绝。文件名已经说它是什么，多一种写法只会让工具和人猜错。

## Consequences

- 没有模板那两个文件的工程里，GitHub 与编辑器按纯文本显示作者文件，`*.anim` 会被 Linguist 当成 Unity YAML。
- 没有启用的 Plugin 的作者文件不在 Asset Id 表里，直到它的 Asset Kind 注册。
- 引擎以后新增的类型词可能与已有 Plugin 的相同，那时由 Plugin 改名。
- 通用 TOML 格式化器保存后会改变排版；读取不受影响，Editor 下次写出恢复规范写法。
- Editor 的恢复文件是机器写、机器读的协议数据，不是作者文件，所以是 `.icicle/editor/recovery.json`。
