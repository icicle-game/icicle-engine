# Editor 里不显示文件后缀：资产的类型由类型名、图标与色条一起表达，外观由 Asset Kind 与 Importer 声明

作者文件的后缀是类型词（ADR-0067），源文件的后缀却是文件格式，列在图块上还会挤掉名字。Editor 因此不显示后缀；同名不同类型的文件（`floor` 材质、`floor` 场景）允许并存，类型必须一眼可辨。

## 外观的单一来源

- `AssetKind` 与 `Importer` 可选声明 `look: { label?, icon?, hue? }`（`AssetLook`），经 `asset.kinds`、`asset.importers` 给出。`label` 是英文名；`icon` 是 Icon Name（ADR-0065）；`hue` 是八个语义色之一（`scene`、`mesh`、`material`、`texture`、`animation`、`audio`、`vfx`、`script`）。core 不依赖 ui，所以三者都是普通字符串，由 Editor 核对：不认识的图标退回 `file`，不认识的颜色退回 `other`。
- 产出一种 Asset Kind 的 Importer，源文件按那个 Asset Kind 显示（`.png` 是 Texture）；产出多种的按 Importer 自己的外观（`.glb` 是 Model）。
- 引擎自带种类的名字在 Editor 的消息目录里按 id 翻译（`assetTypes`）；Plugin 的种类显示它声明的 `label`，没有就由 id 最后一段得出（`game.lootTable` → Loot Table），不翻译。没有人认领的文件是 File。
- Component 和 Plugin 的图标同样写在自己的定义里：`[IcicleComponent(…, Icon, IconRank)]` 随 `registry.schema` 的 `x-icicle` 给出，`PluginDefinition` 的 `icon` 随 `host.plugins` 给出。一个 Entity 用它的 Component 里 `IconRank` 最大的那个图标，同样大时按 id，0 从不代表 Entity。不认识的图标退回 `component`。引擎里作者能添加的 Component 和能启用的 Plugin 都有图标，由测试保证；引擎推导出来的 Component 没有。Editor 里不再有它们的表。
- Plugin 只能从八色里选，不能自带颜色：自带颜色会撞色，也过不了主题的对比度底线。

## Asset Browser

- 图块第一行是不含后缀的主名（源文件也是），第二行是类型名；有缩略图时左下角叠类型图标，没有时图标就是主体；底边 3 px 类型色条。文件夹不变。根是 Project（面包屑写它的名字），下面是资产目录与代码目录（ADR-0071），它们不能移动、改名、删除；存 Asset Id 的文件与 Import Settings 不显示。在根上新建、导入的进资产目录，New Script 进代码目录。双击 Script、Shader 用代码编辑器打开。颜色从不单独承担含义（WCAG 1.4.1）。
- 列表视图行首竖色条、图标、主名、类型列；列头即排序。排序按名称（再按类型）或按类型（再按名称），随 Project 保存。
- 同一文件夹里主名与类型都相同（`a.png`、`a.jpg`）时，这些文件补显示后缀。
- 类型过滤 chip 只列当前文件夹之下实际有的类型，可多选（OR）；`t:` 匹配类型的名字（当前语言与英文）或 id。
- 提示里有完整路径（含后缀）；读屏与 UI 树里的名字是 `floor, Material`。
- 改名只编辑主名，后缀不变；`assets.rename` 的 `name` 同样是主名，重复写出的后缀会去掉。

## 其余界面

- 一切指名资产的文字都只写主名：Scene 按钮、Inspector 头、引用字段、选择器、Command Palette、Timeline、VFX Graph、面包屑、拖拽标签、状态栏回执、确认框。源文件里的一个 Asset 写 `props › Box`。名字、类型、外观、id 都由 Editor 的资产目录（`AssetCatalogue`）给出，它是唯一来源；引用的选取、粘贴与新建文件也只走它，新文件的名字被占时依次改用 `-2`、`-3`，从不覆盖，哪怕占名的文件它还没列到；打开着的 Scene、Clip、Effect 按 id 认，文件改名或移动后界面与保存都跟着它。
- **同名**：选择器与 Palette 里有同名项时补次级文字 `类型 · 父文件夹`；一览里混有多种类型时写类型。引用字段的类型已由图标与色条说明，同类型另有同名时只补父文件夹，放不下整个不显示。
- **引用字段**：左缘 3 px 竖色条（字段 kind 的颜色，空值时也在）、类型图标、主名；Tooltip 给完整路径、类型与 id。指不到文件时是危险色的 id，放得下时后面写 `Missing`，引用原样保留。
- **无障碍名**总带类型：`Material: floor, Material`、`main, Scene`、`floor, Material · materials`。
- **Inspector 的资产头**：色条、图标、主名、`类型 · 父文件夹`、Asset Id 与复制按钮。
- **复制**：`assets.copy-id`、`assets.copy-reference`、`assets.copy-path` 作用于 Asset Browser 的选择，或参数 `{ ref }`；Asset Browser 与引用字段的右键菜单和 Palette 里都有。界面不显示后缀，所以要写进代码、命令行、别人的聊天里的东西必须复制得到。
- **凭 id、引用、路径找**：引用字段粘贴、选择器、Palette、Asset Browser 的过滤都认；列出的项里没有时，粘贴与选择器再问 `asset.resolve`。
- **删除确认**列出要删的资产名与引用会断开的资产名，不列 id。
- **仍会出现后缀的地方**：操作系统的文件对话框、代码与命令、Tooltip 里的完整路径、Console 里的日志与错误原文，以及用户配置文件本身的名字（`settings.toml`、`keymap.toml`、`layouts.toml`）。

## 颜色

八色的色相不变，明度错开（ADR-0060）：等明度时 mesh/texture、animation/vfx 在绿色盲下的 OKLab 距离只有 0.004–0.008。测试按 Machado 2009（强度 1）对每个内置主题核对正常、红色盲、绿色盲三种视觉下两两距离 > 0.055，且对 `surface.panel` 与 `surface.raised` ≥ 3:1。图标仍不染色（ADR-0065）。

## Considered Options

- **显示后缀，或给一个"显示后缀"开关**：拒绝。后缀在提示与复制路径里可见；少一个状态。
- **只用颜色或只用图标**：拒绝。缩略图盖住图标，几种视觉下颜色难辨；Unity 藏后缀又不写类型名，用户反复要求把后缀加回来。
- **Editor 里的硬编码表**：删除。Plugin 的 Asset Kind 进不去。
- **类型图标染色**：拒绝，沿用 ADR-0065。
- **Plugin 自带颜色、自带图标图形**：拒绝，见上。
- **源文件显示 `Texture · PNG`**：拒绝。类型名保持单一；真正同名同类型时后缀已经补出来。
