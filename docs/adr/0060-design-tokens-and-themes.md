# Editor 的外观由 Design Token 描述：颜色由 Theme 的五个种子在 OKLCH 里推导并强制对比度底线，尺寸由 Density 决定；Theme 可运行时切换，用户可在配置目录写 TOML 主题并热重载

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

ADR-0058 定了视觉语言的结构，色值只是默认主题。用户追加的要求是"颜色不关键，增加主题切换能力，也可以自定义主题"。所以本 ADR 不调色，只定一台推导机器：一个 Theme 只写五个种子（Theme Seeds），全部颜色 Token 由公式算出，并且算出的结果一定满足对比度底线。尺寸、字号、圆角、动效不属于 Theme：它们是 ADR-0058 结构的一部分，对所有 Theme 相同，只随 Density 和 UI 缩放变化。旧的 `UiTheme`（`packages/ui/src/theme.ts`）整体删除。

本文部分取代 ADR-0048：沿用它的用户配置目录与 `settings.toml`，`theme` 的取值改为 Theme id，外观偏好改为热重载而不是重启生效。ADR-0048 里经 `editorPage()` 读写的 Solid Editor 已不存在，自绘 GPU Editor 的 Editor 进程直接经 `@icicle-engine/node-io` 读写这些文件。

## 分层

| 层 | 内容 | 谁能读 | 能否在主题文件里覆盖 |
|---|---|---|---|
| 种子（Theme Seeds） | `mode`、`base`、`accent`、`highlight`、`contrast` | 推导函数 | 就是主题文件本身 |
| 原始值 | 由种子生成的 OKLCH 值：中性色 `N(L)`、文字墨色 `ink`、强调色、高亮色、固定的状态色相与分类色相；尺寸的 `space.*` 刻度 | 只有 `tokens/` 模块内部，不导出 | 否 |
| 语义 Token | 下文 54 个颜色 Token 与尺寸、字体、圆角、描边、高程、动效 Token | 所有控件与 Panel | 只有颜色 Token 能覆盖（`[colors]`） |
| 组件 Token | 由语义 Token 组合出的按钮、输入框、标签页等配方 | 对应控件 | 否 |

控件只读语义 Token 和组件 Token，不出现颜色、圆角、字号字面量。用户覆盖只开放语义层：改一个语义 Token 会传到所有用到它的组件；组件层保持内部，控件重构不会弄坏用户的主题文件。

## 种子

| 种子 | 类型 | 默认 | 含义 |
|---|---|---|---|
| `mode` | `"dark"` \| `"light"` | 必填（有 `extends` 时继承） | 推导方向 |
| `base` | `{ hue, chroma }`，hue ∈ [0, 360)，chroma ∈ [0, 0.04] | `{ hue = 250, chroma = 0.010 }` | 所有中性色共用的色相与彩度 |
| `accent` | 颜色 | `oklch(0.70 0.14 235)` | 唯一的界面强调色 |
| `highlight` | 颜色 | `oklch(0.72 0.17 55)` | 视口里对象选中的颜色，与界面强调色区分 |
| `contrast` | 数字 ∈ [0, 1] | `0.5` | 层级步长、文字 alpha、描边与悬停叠加的强度 |

颜色写法：`#rgb`、`#rrggbb`、`#rrggbbaa`、`oklch(L C H)`、`oklch(L C H / A)`；L 可以写 0–1 或百分比。

## 颜色推导

记号：`N(L) = oklch(L, base.chroma, base.hue)`；`Δ = 0.028 + 0.024·c`（默认 0.040，c 即 `contrast`）。所有 OKLCH 值转 sRGB 时，超出色域就在 L、H 不变的前提下二分降低彩度。半透明 Token 存直通 alpha；对比度按渲染器的做法在 sRGB 编码空间合成后，用 WCAG 2 相对亮度计算。

**表面**（`surface.*`，不透明）：

| Token | 暗色 L | 亮色 L | 用途 |
|---|---|---|---|
| `surface.app` | `L0 = 0.185 − 0.04c` | `P − 1.75Δ` | 窗口底、岛间缝隙、视口标签所在的头部 |
| `surface.input` | `L0 + 0.75Δ` | `P − 0.5Δ` | 下沉的输入框、搜索框 |
| `surface.panel` | `L0 + 1.5Δ` | `P = 0.995 − 0.01c` | 岛的底色 |
| `surface.raised` | `L0 + 2.5Δ` | `P − 0.75Δ` | 卡片头、Panel 内工具条 |
| `surface.overlay` | `L0 + 2.5Δ` | `min(1, P + 0.01)` | 菜单、弹出层、命令面板、Tooltip、模态框 |
| `surface.control` | `L0 + 3.5Δ` | `P − 1.5Δ` | 按钮、下拉框、分段控件 |

**文字**（`text.*`）：墨色 `ink` 暗色取 `N(0.985)`，亮色取 `N(0.20)`；四级只差 alpha。

| Token | 暗色 alpha | 亮色 alpha | 底线 |
|---|---|---|---|
| `text.primary` | `0.88 + 0.10c` | `0.90 + 0.10c` | 在 panel 上 ≥ 7:1，在任何表面上 ≥ 4.5:1 |
| `text.secondary` | `0.58 + 0.12c` | `0.62 + 0.12c` | panel 上 ≥ 4.5:1，control 上 ≥ 3:1 |
| `text.tertiary` | `0.40 + 0.12c` | `0.46 + 0.12c` | panel 上 ≥ 3:1（占位符、单位、提示、未激活图标） |
| `text.disabled` | `0.26 + 0.08c` | `0.28 + 0.08c` | 无（WCAG 豁免禁用态） |
| `text.onAccent` | 白色 1.0 | 白色 1.0 | 在 `accent.solid` 上 ≥ 4.5:1 |

**强制底线**：算出的 alpha 不满足底线时以 0.01 为步长提高 alpha，到 1 仍不满足就把 `ink` 的 L 往远离表面的方向移。强调色类 Token 同理：L 以 0.005 为步长往 `ink` 一侧移动（暗色变亮、亮色变暗），直到满足底线。所以任何种子组合推导出的 Token 都满足底线；只有用户在 `[colors]` 里显式覆盖的值可能不满足，见"校验"。

**叠加与描边**（白色用于暗色，黑色用于亮色；半透明）：

| Token | 暗色 alpha | 亮色 alpha |
|---|---|---|
| `state.hover` | `0.05 + 0.02c` | `0.04 + 0.02c` |
| `state.press` | `0.09 + 0.04c` | `0.08 + 0.04c` |
| `border.subtle`（同层相邻区域的发丝线） | `0.05 + 0.04c` | `0.06 + 0.04c` |
| `border.default`（浮层外沿、输入框边） | `0.09 + 0.06c` | `0.10 + 0.06c` |
| `border.strong`（输入框悬停） | `0.16 + 0.10c` | `0.20 + 0.10c` |

悬停、按下一律把 `state.hover` / `state.press` 叠在当前底色上，由 `stateColor(fill, "hover" | "press", t)` 算成不透明色交给动效插值；主按钮也一样，不另设强调色的悬停色。

**强调色**：

| Token | 公式 | 底线 |
|---|---|---|
| `accent.base` | `accent` 种子，L 按上法移动 | 对 app、panel、control 都 ≥ 3:1 |
| `accent.text` | 同上 | 对 panel、raised ≥ 4.5:1（强调色文字、链接） |
| `accent.solid` | L 取 `min(L_accent, 暗 0.58 / 亮 0.55)`，再降到白字 ≥ 4.5:1 | 主按钮底色 |
| `accent.muted` | `accent.base`，alpha 暗 0.16 / 亮 0.12 | 拖放目标底、强调色徽标底 |
| `focus.ring` | 等于 `accent.base` | 2 px 外描边，与元素留 1 px 缝 |
| `selection.focused` | `accent.base`，alpha 暗 0.28 / 亮 0.18 | 其上 `text.primary` ≥ 4.5:1，不满足则降 alpha |
| `selection.unfocused` | 白色 alpha 0.10 / 黑色 alpha 0.07 | 同上 |
| `play.running` | 等于 `accent.base` | 运行中视口岛的 1 px 边 |
| `play.paused` | 等于 `status.warning` | 暂停时视口岛的 1 px 边 |

**状态色**：色相固定，不随主题变：success H 150 C 0.14、warning H 75 C 0.15、danger H 25 C 0.17、info H 245 C 0.11。`status.<name>` 的 L 从暗 0.76 / 亮 0.52 出发，按上法移到对 panel、raised ≥ 4.5:1；`status.<name>Muted` 是它的 alpha 暗 0.14 / 亮 0.12（Console 行底、徽标底）。

**视口与轴**：

| Token | 公式 | 说明 |
|---|---|---|
| `viewport.selection` | `highlight` 种子 | 选中对象描边，经 `render.set_highlight` 的 `color` 传给渲染侧（转线性） |
| `viewport.active` | `oklch(min(L_h + 0.12, 0.92), 0.85·C_h, H_h + 15)` | Active Entity 描边 |
| `viewport.hover` | `viewport.selection`，alpha 0.5 | 预选中悬停描边 |
| `viewport.chrome` | `surface.panel`，alpha 暗 0.72 / 亮 0.80 | 视口内浮动工具条的底，配背景模糊 |
| `gizmo.x` / `gizmo.y` / `gizmo.z` | `oklch(0.66 0.21 27)` / `oklch(0.78 0.20 140)` / `oklch(0.64 0.19 255)` | 画在 3D 画面上，与 mode 无关 |
| `gizmo.hover` | 等于 `viewport.active` | Gizmo 轴悬停与拖动中 |
| `axis.x` / `axis.y` / `axis.z` | H 25 C 0.19 / H 140 C 0.18 / H 255 C 0.17，L 从暗 0.70 / 亮 0.55 出发 | 界面里的轴标签（向量字段、坐标指示），对 panel、control ≥ 3:1 |

**资产类型色**：`assetType.scene` H 285、`mesh` 200、`material` 150、`texture` 330、`animation` 75、`audio` 30、`vfx` 110、`script` 245，C 0.10；L 错开，使正常、红色盲、绿色盲三种视觉下两两可辨（ADR-0069）：依上面的顺序，暗 0.66 / 0.72 / 0.84 / 0.60 / 0.78 / 0.72 / 0.60 / 0.84，亮 0.48 / 0.48 / 0.60 / 0.42 / 0.42 / 0.48 / 0.54 / 0.60。`assetType.other` 等于 `text.tertiary`。只用在两处：Asset Browser 图块与列表行的 3 px 色条，以及节点图（VFX Graph、Material）里的引脚与连线类型。**没有实体类型色**：Hierarchy 的类型图标一律单色（`text.secondary`），符合 ADR-0058 原则 2。

**阴影与遮罩**：`shadow.color` 暗色为黑，亮色为 `oklch(0.25, 2·base.chroma, base.hue)`；`scrim`（模态框背后）暗色为黑 alpha 0.50，亮色为 `N(0.20)` alpha 0.28。

### 默认主题 Glacier 的计算结果与底线核对

由 `mode = "dark"`、`base = {250, 0.010}`、`accent = oklch(0.70 0.14 235)`、`highlight = oklch(0.72 0.17 55)`、`contrast = 0.5` 算出：

| Token | Glacier | Glacier Light |
|---|---|---|
| `surface.app` | `#0B0F13` | `#E0E5EB` |
| `surface.input` | `#121519` | `#F0F6FC` |
| `surface.panel` | `#181C20` | `#F9FCFF` |
| `surface.raised` / `overlay` | `#22262A` / `#22262A` | `#EDF2F8` / `#FFFFFF` |
| `surface.control` | `#2B3034` | `#E3E8EE` |
| `text.*` alpha（primary / secondary / tertiary / disabled） | 0.93 / 0.64 / 0.46 / 0.30 | 0.95 / 0.68 / 0.52 / 0.32 |
| `accent.base`（= `focus.ring`） | `#24ABE8` | `#008BC1`（L 从 0.70 移到 0.60） |
| `accent.text` | `#24ABE8` | `#0076A5`（L 0.535） |
| `accent.solid` | `#007EB0`（L 0.56） | `#007BAB`（L 0.55） |
| `selection.focused`（合成在 panel 上） | `#1B4458` | `#CCE8F4` |
| `status.success / warning / danger / info` | `#68CA80` `#E8A127` `#FF8A82` `#72B8F2` | `#0A7E3A` `#8D5E00` `#B63132` `#266EA4` |
| `viewport.selection` / `viewport.active` | `#F3821D` / `#FFBB69` | 同左 |

岛与缝隙的亮度比：panel/app 1.13（暗）、1.23（亮）；control/panel 1.28、1.19。亮色里 control/app 只有 1.03，所以直接放在 `surface.app` 上的控件不用 `surface.control`，用组件 Token `header.controlBg`（暗 `surface.control`、亮 `surface.panel`，ADR-0061）。

对比度（实算，最差的表面在括号里）：

| 检查 | 底线 | Glacier | Glacier Light | Basalt | Glacier High Contrast |
|---|---|---|---|---|---|
| `text.primary` / panel（/ control） | 7（4.5） | 14.27（11.31） | 15.56（13.19） | 14.27（11.32） | 15.84（11.44） |
| `text.secondary` / panel（/ control） | 4.5（3） | 7.36（6.24） | 6.16（5.69） | 7.35（6.24） | 8.58（6.70） |
| `text.tertiary` / panel | 3 | 4.45 | 3.62 | 4.44 | 5.32 |
| `focus.ring` / panel、control、app | 3 | 6.55、5.13、7.38 | 3.75、3.14、3.05 | 7.79、6.11、8.78 | 8.77、6.31、10.10 |
| `accent.text` / panel | 4.5 | 6.55 | 4.92 | 7.79 | 8.77 |
| `text.onAccent` / `accent.solid` | 4.5 | 4.55 | 4.75 | 4.59 | 4.55 |
| `text.primary` / `selection.focused` | 4.5 | 8.87 | 12.67 | 8.32 | 8.68 |
| `status.*` / panel（最低一项） | 4.5 | 7.50 | 5.02 | 7.51 | 7.54 |
| `axis.*` / control（最低一项） | 3 | 4.60 | 3.70 | 4.61 | 4.25 |

亮色主题里强调色种子本身对白底只有 2.54:1，靠"强制底线"自动变深，这正是同一组种子能同时给出暗、亮两套的原因。

## 内置主题

| id | 名称 | mode | base | accent | highlight | contrast |
|---|---|---|---|---|---|---|
| `glacier` | Glacier（默认） | dark | 250 / 0.010 | `oklch(0.70 0.14 235)` | `oklch(0.72 0.17 55)` | 0.5 |
| `glacier-light` | Glacier Light | light | 250 / 0.010 | `oklch(0.70 0.14 235)` | `oklch(0.72 0.17 55)` | 0.5 |
| `basalt` | Basalt（暖灰 + 玉绿） | dark | 70 / 0.010 | `oklch(0.74 0.11 165)` | `oklch(0.72 0.17 55)` | 0.5 |
| `glacier-contrast` | Glacier High Contrast | dark | 250 / 0 | `oklch(0.78 0.15 235)` | `oklch(0.78 0.17 55)` | 1.0 |

内置主题是代码里的 `ThemeDefinition` 常量，id 保留，用户主题不能同名。

## 尺寸、字体、圆角、描边、高程、动效

这些 Token 不属于 Theme。单位是逻辑像素，乘 UI 缩放后由渲染器对齐到设备像素。

**间距**（原始刻度，所有值是 4 的倍数）：`space.0` 0、`space.1` 4、`space.2` 8、`space.3` 12、`space.4` 16、`space.5` 20、`space.6` 24、`space.8` 32、`space.10` 40、`space.12` 48。

**尺寸阶梯**（Default / Compact）：

| Token | Default | Compact | 用途 |
|---|---|---|---|
| `size.row` | 24 | 20 | 树、列表、菜单项 |
| `size.fieldRow` | 28 | 24 | Inspector 属性行 |
| `size.control` | 24 | 20 | 按钮、输入框、下拉框、分段控件 |
| `size.controlSm` | 20 | 16 | 行内图标按钮、标签 |
| `size.tab` | 32 | 28 | Panel 标签栏 |
| `size.toolbar` | 32 | 28 | Panel 工具条、视口浮动工具条 |
| `size.header` | 48 | 40 | 单行主头部 |
| `size.statusBar` | 24 | 20 | 状态栏 |
| `size.iconXs` / `size.iconSm` | 12 / 14 | 12 / 14 | 小图标：状态栏计数、复选框勾；输入框前缀、下拉与展开箭头（ADR-0065） |
| `size.icon` / `size.iconToolbar` | 16 / 20 | 16 / 16 | 图标 |
| `size.iconXl` | 32 | 32 | 无缩略图的资产格、空状态；所有图标尺寸 Token 的类型是 `IconSize` |
| `size.checkbox` | 14 | 14 | 复选框外框 |
| `size.scrollbar` | 8 | 8 | 滚动条（含命中区） |
| `size.splitterHit` | 8 | 8 | 岛缝的拖动命中区 |
| `size.indent` | 12 | 12 | 树的缩进步长 |
| `pad.panel` | 12 | 8 | 岛内边距 |
| `pad.controlX` | 8 | 8 | 控件水平内边距 |
| `gap.inline` | 8 | 4 | 图标与文字、行内元素之间 |
| `island.gap` / `island.radius` | 4 / 6 | 4 / 6 | 岛缝与岛圆角 |

**字体**（字体本身由「字体与文字渲染」决定；所有数值字段开 `tnum`；不用全大写标签，不设字距 Token）：

| Token | 字族 | 字号 / 行高 | 字重 | 用途 |
|---|---|---|---|---|
| `type.caption` | UI | 11 / 16 | 400 | 状态栏、快捷键提示、字段内单位、徽标 |
| `type.body` | UI | 12 / 16 | 400 | 默认：行、标签、字段值、菜单 |
| `type.bodyStrong` | UI | 12 / 16 | 500 | 按钮、激活标签、组件卡片标题 |
| `type.heading` | UI | 13 / 20 | 600 | 设置分区标题、空状态标题、命令面板输入 |
| `type.title` | UI | 15 / 20 | 600 | 模态框与设置页标题 |
| `type.mono` | 等宽 | 12 / 16 | 400 | Console、代码、id |

只用 400 / 500 / 600 三个字重。Compact 不改字号。

**圆角**：`radius.xs` 2（复选框、小标签）、`radius.sm` 4（控件、选中块、Tooltip）、`radius.md` 6（岛、菜单、弹出层、卡片、Toast）、`radius.lg` 8（模态框、命令面板）、`radius.full`（胶囊、开关、滚动条滑块）。分段按钮组只圆外侧两角；列表选中块左右各内缩 `space.1`。

**描边**：`stroke.hairline` 1（至少 1 设备像素）、`stroke.focus` 2（外描边，留 1 px 缝）、`stroke.indicator` 2（激活标签与模式指示线）、`stroke.playEdge` 1、`stroke.viewportSelection` 2。

**高程**（`elevation.*`，每层 `{x, y, blur, spread, alpha}`，alpha 再乘模式系数：暗 1.0、亮 0.6；颜色为 `shadow.color`）：

| Token | 层 | 用于 |
|---|---|---|
| `elevation.none` | 无 | 停靠的岛 |
| `elevation.low` | `0 1 2 0 / 0.24` + `0 2 6 0 / 0.16` | Tooltip、视口浮动工具条、拖拽预览 |
| `elevation.mid` | `0 1 2 0 / 0.20` + `0 4 12 0 / 0.20` | 菜单、下拉、弹出层、Toast |
| `elevation.high` | `0 2 4 0 / 0.20` + `0 12 32 0 / 0.28` | 命令面板、模态框（模态框另加 `scrim`） |

所有浮层另画 1 px 的内描边 `border.default`，因为暗底上的阴影几乎看不见。**背景模糊** `blur.viewportChrome` = 12 px 半径，只用于视口内的浮动工具条与视口上的 HUD；菜单、弹窗一律实色。

**动效**（`motion.*`）：

| Token | 值 | 用于 |
|---|---|---|
| `motion.hover` | t95 = 120 ms，指数阻尼 λ = 3 / t95 | 悬停颜色、透明度 |
| `motion.press` | t95 = 60 ms | 按下 |
| `motion.enter` | 160 ms，`ease.out` | 浮层出现、展开 |
| `motion.exit` | 100 ms，`ease.in` | 浮层消失、收起（退出比进入快） |
| `motion.layout` | 弹簧 duration 250 ms、bounce 0（临界阻尼） | 位置、尺寸、标签指示线、Dock 吸附 |
| `ease.out` / `ease.in` | `cubic-bezier(0.2, 0, 0, 1)` / `cubic-bezier(0.4, 0, 1, 1)` | |
| `delay.tooltip` / `delay.tooltipWarm` | 500 ms / 150 ms（上一个 Tooltip 消失后 1 s 内算"已热"） | |

`reduceMotion` 打开时所有时长取 0、弹簧直接到位，延迟不变。

## 代码形态

`packages/ui/src/tokens/`：

- `color.ts`：`oklch()`、`parseColor(text): Optional<UiColor>`、`colorText(c)`（`#rrggbbaa`）、色域映射、`composite`、`contrastRatio`。
- `theme.ts`：`ThemeMode`、`ThemeSeeds`、`ThemeDefinition { id, name, source: "builtin" | "user", seeds, overrides: Partial<Record<ColorTokenName, UiColor>> }`、`BUILTIN_THEMES`、`DEFAULT_THEME_ID = "glacier"`。
- `derive.ts`：`deriveColorTokens(seeds, overrides) → { color: ColorTokens; contrast: readonly ContrastCheck[] }`，`ContrastCheck { fg, bg, ratio, floor, pass }`。
- `scale.ts`：`Density = "default" | "compact"`、`sizeTokens(density)` 与固定的 `type`、`radius`、`stroke`、`elevation`、`motion`。
- `tokens.ts`：`DesignTokens { theme, color, size, space, type, radius, stroke, elevation, motion, component }`，`resolveDesignTokens({ theme, density, reduceMotion }): DesignTokens`（冻结对象），`stateColor()`。
- `theme-file.ts`：`parseThemeFile(id, text) → { definition?, diagnostics }`、`themeFileText(definition)`、`resolveThemeCatalog(builtins, userFiles): ThemeCatalog`（处理 `extends`）。

`ColorTokens` 是嵌套的只读对象，控件写 `t.color.surface.panel`；`ColorTokenName` 是它的点路径联合类型（`"surface.panel"` 等），主题文件、CLI 与协议用这个名字。

控件与 Panel 的构建函数都收一个 `ctx: BuildContext`，从 `ctx.t` 读 Token；没有模块级的"当前主题"。这样设置页里的主题卡片能用另一套 `DesignTokens` 画缩略预览，测试也能用任意主题构建同一棵树。主题、Density、UI 缩放或 `reduceMotion` 变化时，Editor 用 `resolveDesignTokens` 换掉 `state.tokens` 并把树标脏，下一帧整树重建；动效存储随之 `snapAll()`，切换即时完成、不做交叉淡入。画在 3D 画面上的颜色（`viewport.*`、`gizmo.*`）在切换时经现有的 `render.set_highlight` 与 Debug Draw 重新下发。

Token 推导与主题文件解析是纯函数，放在 `packages/ui`（它也跑在浏览器里）。文件读写不在这里：Editor 包（`packages/editor`，依赖只允许 `core` 与 `ui`，见 ADR-0059）定义 `UserPreferenceStore` 接口（读写 `settings.toml`、列出与读取主题文件、`watch(listener)`），`packages/node-io` 的 `user-config.ts` 提供 `userConfigDir(env)` 与 `createUserPreferenceStore(dir)`，由 `cli` 的 `icicle editor` 构建 Editor App 时注入。TOML 用 `@icicle-engine/core` 的 `parseToml` / `tomlText`。

## 切换与持久化

`<config>/icicle/editor/settings.toml`（目录规则同 ADR-0048，`ICICLE_CONFIG_DIR` 优先）：

```toml
[appearance]
theme = "glacier"        # Theme id
density = "default"      # "default" | "compact"
uiScale = 1.0
reduceMotion = false

[viewport]               # Viewport defaults
grid = true              # Show Grid; gizmos, outline and stats likewise
gizmos = true
outline = true
stats = true
viewMode = "lit"         # the View Mode every cell starts in
cameraSpeed = 4.0        # m/s the camera flies at, 0.05–200
```

- **视口默认值**：`[viewport]` 在启动时读，`settings.toml` 改动后再读；只应用与上次读到或写出的不同的键，所以别处的改动不碰各格当前的 View Mode 与速度。删掉的键回到默认值，值不合法的项不生效。`viewport.toggle-grid` / `-gizmos` / `-outline` / `-stats`、`viewport.view-mode` 与 `viewport.camera-speed { speed }`（设所有格的飞行速度，palette 外）运行时立即写回对应项；按住右键飞行时滚轮改的速度，在松开右键时写回一次。新分出的格用 `viewMode`。吸附开关与步长仍只在本次会话有效。Settings 的 Viewport 页就是这些命令的界面。

- **Editor Command**（都不绑默认快捷键，都能经 `editor.run_command` 运行）：

  | id | args | 效果 |
  |---|---|---|
  | `view.theme` | `{ theme?: string, persist?: boolean = true }` | 带 `theme`：切换并写入偏好；不带：打开 Quick Pick，列出全部主题（内置在前，用户主题在后；不可用的灰显，Tooltip 写明第一条错误），上下移动即实时预览，Enter 确认并写入偏好，Esc 还原 |
  | `view.density` | `{ density?: "default" \| "compact" }` | 不带参数时在两档间切换 |
  | `view.ui-scale` | `{ scale: number }` | 0.75–2，步长 0.25 |
  | `view.reduce-motion` | `{ enabled?: boolean }` | 不带参数时取反 |
  | `view.edit-theme` | `{ theme?: string }` | 打开主题编辑器，默认编辑当前主题 |
  | `view.new-theme` | `{ id: string, from?: string }` | 以 `from`（默认当前主题）的种子与覆盖写一个新用户主题文件，设为当前主题；交互运行时先问 id |
  | `view.save-theme` | `{ id: string, name?, mode?, base?, accent?, highlight?, contrast?, colors? }` | 写用户主题文件，未给出的字段保持文件原样；拒绝内置 id |
  | `view.delete-theme` | `{ id: string }` | 删除用户主题文件；删的是当前主题则切到 `glacier` |
  | `view.open-themes-folder` | — | 在系统文件管理器里打开 `themes/` |

- **设置界面**：设置弹窗的 Appearance 页给出主题卡片网格（每张卡片用该主题的 Token 画一个缩略的岛、强调线和文字条，点即 `view.theme`）、Density 与 UI 缩放下拉、Reduce Motion 开关（与 Inspector 同一套字段控件），以及"Edit Theme…"、"New Theme…"、"Open Themes Folder"三个按钮。
- **写入**：先重读文件，只改一个键，临时文件加 rename 写回；不保留注释。记住自己写入内容的哈希，监听到相同内容时不重复应用。
- **命令行**：`icicle editor --theme <id> --density <default|compact>` 只覆盖本次会话，不写偏好（无头截图工具用它出暗、亮两套截图）。
- **不跟随系统明暗**：GLFW 没有外观查询，`theme = "system"` 留到宿主能提供时再加。

## 自定义主题

位置：`<config>/icicle/editor/themes/<id>.toml`，id 取文件名，须匹配 `^[a-z0-9][a-z0-9-]{0,63}$`。Editor 启动时若目录不存在就建空目录。

```toml
name = "Fjord"                     # 显示名，缺省为 id
extends = "glacier"                # 可选：继承一个内置或用户主题的种子与覆盖
mode = "dark"                      # 无 extends 时必填
contrast = 0.6
base = { hue = 220, chroma = 0.014 }
accent = "oklch(0.72 0.12 200)"
highlight = "#F3821D"

[colors]                           # 可选：按语义 Token 名逐个覆盖
"surface.panel" = "#161B21"
"text.secondary" = "oklch(0.985 0.005 220 / 0.66)"
```

- **合并**：先取 `extends` 链（最多 4 层）的种子，子主题逐项替换；`[colors]` 同样逐项合并，子主题优先；最后推导并套上覆盖。
- **校验**：
  - 整份不可用（列表里灰显、不能选）：TOML 语法错误；无 `extends` 且缺 `mode`；`extends` 指向不存在的主题或成环；id 与内置主题重名；文件名不合规。
  - 单项错误（该项回退到父主题或默认值，主题照常可用，标"有错误"）：类型或范围不对、颜色无法解析。
  - 警告：未知键、未知 Token 名（忽略，便于向前兼容）；显式覆盖导致的对比度不达标（照样应用，列出不达标的配对与实算比值，用户的选择优先）。
  - 诊断带 TOML 键路径，出现在 Quick Pick 的 Tooltip、主题卡片、Console Panel 与 `icicle theme check` 的输出里。
- **出错回退**：启动时当前主题不可用，就用 `glacier` 并弹 Toast，不改写偏好，修好文件后自动切回。运行中当前主题的文件改坏，保持内存里最后一次成功的 Token 并弹 Toast；文件被删，切到 `glacier`，偏好同样不改。
- **热重载**：监听 `themes/` 目录与 `settings.toml`，100 ms 去抖；改动的是当前主题或外观偏好就立即重新推导并应用，否则只刷新主题列表。
- **CLI**：`icicle theme list [--json]` 列出内置与用户主题及其状态；`icicle theme check <id|file> [--json]` 输出诊断与完整的对比度报告。两者不需要 Editor 在运行。

## 主题编辑器

提供，做成一个可停靠的 Panel（Panel Id `theme-editor`，由 `view.edit-theme` / `view.new-theme` 打开），不做模态框：整个 Editor 就是实时预览，遮罩会挡住它。

- 内容：名称输入框与 mode 分段控件；种子区：base 色相滑条（0–360）与彩度滑条（0–0.04）、accent 与 highlight 两个颜色字段（L / C / H 滑条加 hex 或 `oklch()` 文本输入，与 Inspector 的颜色字段是同一个控件）、contrast 滑条（0–1）；覆盖区：列出 `[colors]` 覆盖，每行一个颜色字段（同一个控件）与移除按钮，"Add Override…"从 Token 名的 Quick Pick 里添加一项，初值是推导值；对比度报告：不达标的配对排在前面，显示实算比值与底线。
- 编辑即应用到整个 Editor（草稿主题，不写偏好）。Save 就是 `view.save-theme`，写回当前用户主题文件；内置主题只能 Save As（输入新 id，写新文件并设为当前主题）；Revert 与 Esc 回到文件内容；关闭 Panel 时未保存的草稿被丢弃并弹 Toast。用户主题另有 Delete（确认框后即 `view.delete-theme`）。

## agent 可达

主题是 Editor 自己的界面偏好，不是 App 的状态。ADR-0059 让 Editor App 带 `editor` Namespace：切换、新建、保存、删除主题与改 Density 都是上表的 Editor Command，agent 经 `editor.run_command` 运行，与点按钮完全同一条路径。读的一侧：

- `editor.state` 的 `theme` 扩展为 `{ active, density, uiScale, reduceMotion, available: { id, name, mode, source: "builtin" | "user", path?, status: "ok" | "warnings" | "broken", diagnostics }[] }`。
- 新增 `editor.theme { id? }` → `{ id, name, source, seeds, overrides, tokens: Record<ColorTokenName, string>, contrast: ContrastCheck[], diagnostics }`（read；`tokens` 为 `#rrggbbaa`，默认当前主题）。

没有运行中的 Editor 时，agent 照样能做：直接写 `settings.toml` 与 `themes/*.toml`（Editor 一启动或热重载就生效），用 `icicle theme list` / `check` 读出内置主题、诊断和对比度。

## Considered Options

- **每个主题手调一张完整色表**（Linear 改版前、旧 `UiTheme`）：拒绝。每加一个 Token 要改 N 份，自定义主题要写几十个值，也保证不了对比度。
- **在 HSL / sRGB 里推导**：拒绝。亮度不感知均匀，同一步长在不同色相上差异很大，换色相会破坏层级。
- **种子只给 base、accent、contrast 三个**（Linear、Godot）：没采用。视口选中色要与界面强调色可以分开配（Houdini 的 Highlight），mode 也必须显式。
- **Theme 也能改尺寸、字体、圆角**：拒绝。ADR-0058 的结构对所有主题成立；Density 与 UI 缩放是独立的人体工学偏好，不该因为换配色而改变。
- **主题文件可以覆盖组件 Token**：拒绝。语义层覆盖足以传到组件；组件层保持内部，控件重构才不会弄坏用户文件。
- **文字层级用独立的灰色 hex**：拒绝。同一墨色的 alpha 在任何底色上保持一致的对比关系（ADR-0058）。
- **对显式覆盖的对比度不达标直接拒绝**：拒绝。推导值已强制底线；用户有意的低对比选择只警告。
- **JSON 或类 CSS 变量的主题文件**：拒绝。用户配置目录已用 TOML（ADR-0048），引擎有现成的解析与发射。
- **用户主题可以与内置主题同名以覆盖它**：拒绝。理由同 ADR-0048 的布局预设：内置主题随版本演进；需要改动就 `extends`。
- **不做主题编辑器，只写文件**：拒绝。用户明确要求自定义主题；种子只有五个，编辑器很小，取色控件与 Inspector 共用。
- **主题编辑器做成模态框**：拒绝。遮罩挡住实时预览。
- **全局单例的当前主题**：拒绝。主题卡片要在同一帧里画多套 Token，测试也要并行构建不同主题。
- **切换主题时交叉淡入**：拒绝。需要给每个节点做颜色动画，而换主题是低频操作。
- **为主题单开一组 `editor.theme.apply` / `save` / `delete` 写方法**：拒绝。ADR-0059 已有 `editor.run_command`，写操作做成 Editor Command 后，按钮、命令面板、快捷键与 agent 共用一个入口；只有 Editor Command 结果装不下的结构化读取（推导出的 Token 与对比度报告）才单开 `editor.theme`。
- **Hierarchy 按实体类型给图标上色**：拒绝，违反 ADR-0058 原则 2；类型色只给资产格色条与节点图类型。
- **跟随系统明暗**：推迟，GLFW 没有外观查询。

## Consequences

- `packages/ui/src/theme.ts` 与 `UiTheme`、`darkEditorTheme`、`lightEditorTheme` 删除；现有约 20 处颜色字面量、45 处 `borderRadius` 字面量、22 处字号偏移改用 Token。
- 主题的单元测试对每个内置主题断言上表的全部底线，并对随机种子做性质测试：推导出的 Token 永远满足底线。
- `settings.toml` 的外观项改为热重载；ADR-0048 中"外部手改的偏好要重启才生效"不再适用于外观与 `[viewport]`。
- `@icicle-engine/node-io` 新增用户配置目录的解析与文件监听；Editor 只依赖注入的接口，`packages/ui` 不碰文件，仍可在浏览器里运行。
- 补充 ADR-0059：`editor.state.theme` 的字段扩展如上，新增 `editor.theme`；ADR-0059 里举例的 `view.theme {theme}` 就是本文的同名命令。
- 主题编辑器依赖颜色字段控件。
