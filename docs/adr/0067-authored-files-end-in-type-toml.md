# 作者文件一律叫 `<名字>.<类型>.toml`，Project Manifest 是固定名字 `icicle.toml`，Plugin 的 Asset Kind 用 `.<命名空间>.<类型>.toml`

本 ADR 取代 ADR-0041 与 ADR-0046 里"扩展名按 `.i<类型>` 命名"以及从旧文件名迁移的部分；两者的其余内容仍然有效，其中的文件名已改成下表。

| 文件 | 名字 |
|---|---|
| Scene | `<名字>.scene.toml` |
| Material | `<名字>.material.toml` |
| VFX | `<名字>.vfx.toml` |
| Animation Clip | `<名字>.anim.toml` |
| Run Script | `<名字>.run.toml` |
| Project Manifest | Project 根目录下固定名字 `icicle.toml` |
| Import Settings 与源文件的 Asset Id（ADR-0068） | `<源文件全名>.import.toml` |
| Plugin 的 Asset Kind | `<名字>.<命名空间>.<类型>.toml` |

**是 TOML 这件事写在文件名里。** GitHub、ripgrep、Neovim、任何装了 TOML 扩展的编辑器都不用配置就认出这些文件；没见过引擎的人和 agent 也知道怎么读。类型放在倒数第二段，`**/*.material.toml` 按类型 glob，`**/*.toml` 拿到全部，`git status` 里一眼看出改的是什么。同名不同类型可以并存（`hero.material.toml` 与 `hero.vfx.toml`），所以主名里不写类型前缀。

**认领只看最长的结尾。** `hero.v2.material.toml` 是名为 `hero.v2` 的 Material。结尾不区分大小写。主名为空的文件（`.scene.toml`）、没有类型段的 `foo.toml`、Import Settings 都不是 Asset。把路径分成主名与结尾（编号副本、从系统拖入、取 Scene Id）也用同一条规则：副本是 `floor-2.material.toml`。

**Asset Kind 注册时核对结尾。** 引擎的种类（`icicle.*`）必须是 `.<类型>.toml`，其他必须是 `.<命名空间>.<类型>.toml`，命名空间取注册名的第一段，类型只用小写字母、数字与连字符，`import` 保留给 Import Settings；不符合的 App 建不起来（AppBuildError）。命名空间本来就唯一，所以两个 Plugin 不会撞名，也不需要保留字表。

**作者文件只按 TOML 读。** Scene、Material、VFX、Animation Clip、Run Script、组件片段都不再看首字符是不是 `{`。JSON 只出现在两处：Importer 产出的 Baked Data（导入的 Scene 和 Material、Scene 里内联的 Asset），以及 Inspection Protocol 的参数与结果。一个 Asset 走哪一种，由它的路径是不是该种类认领的文件决定，不猜内容。写到 `.toml` 路径的 JSON 参数一律写成 TOML。`asset.preview` 的数据先变成规范文件再解码，所以预览与写盘得到的数据相同。

**不兼容旧名字。** `icicle migrate`、旧的 Project Manifest 格式与所有双读删除。引擎没有发布，一次性改完全仓库。

## Considered Options

- **`.i<类型>`**（`.iscene`、`.imaterial`、`.ivfx`、`.ianim`、`.irun`、`.iproject`、`.iimport`，原来的做法）：拒绝。每个后缀都要在每个工具里单独配高亮；`.iscene`、`.imaterial`、`.iproject` 已有别的引擎在用；`.ivfx`、`.iimport` 难读；两个 Plugin 都会要同一个 `.idialogue`。
- **品牌后缀 `.ice`、`.icicle`，或 `.<类型>.icicle`**：拒绝。`.ice` 是 ZeroC Slice 与 iCE40 的文件，`.icicle` 是 Icicle 语言的源码；唯一的好处是 Windows 双击能进 Editor，代价是每个文件都不再被认作 TOML。
- **单一后缀，类型写在文件里**（Unreal 的 `.uasset`）：拒绝。引擎之外看不出类型，不能按类型 glob，同目录不同类型不能同名。
- **`.mat`、`.scene`、`.anim` 这样的短后缀**：拒绝。与 MATLAB、Unity、Godot 等大量撞名，GitHub 会按别的语言高亮。
- **Project Manifest 也带后缀（`game.project.toml`）**：拒绝。浏览器和 core 必须不列目录就能找到它。`project.toml` 与 Cloud Native Buildpacks 同名，`icicle.toml` 没有人用。
- **Plugin 的种类直接用 `.<类型>.toml`**：拒绝。两个 Plugin 会撞，Plugin 也会撞上引擎以后新增的类型。
- **按首字符同时读 TOML 与 JSON**：拒绝。文件名已经说它是 TOML，多一种写法只会让工具和人猜错。

## Consequences

- Windows 双击 `.scene.toml` 不会进 Editor，因为系统只看最后一段后缀。打开的单位本来就是 Project：用最近的工程或打开目录。
- 只看最后一段后缀的工具（如 `path.extname`）把所有作者文件当成一类。引擎和 Editor 里一律用按认领切分的函数。
- 通用 TOML 格式化器保存后会改变排版；读取不受影响，Editor 下次写出恢复规范写法。
- Editor 的恢复文件是机器写、机器读的协议数据，不是作者文件，所以是 `.icicle/editor/recovery.json`。
