# GPU UI 的渲染、树与交互：128 B 统一实例在设备像素里解析着色，`rgba8unorm` 编码空间混合；树每次变脏整棵重建但按 Build Boundary 复用，状态按键控 id 留存；浮层是分层的 Portal

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

ADR-0058 要求每角圆角、设备像素对齐、多层软阴影与只在视口上的背景模糊；ADR-0059 要求界面能画别的 App 的 Window Texture；ADR-0060 给出了高程、动效、Density 与 UI 缩放的 Token。盘点（`docs/research/gpu-editor-inventory.md`）的结论是：渲染器保留实例化骨架、预乘混合、SDF 辅助函数、Render Graph 接线与背景模糊管线，其余重写；`layout.ts` 保留并扩展；`ui-tree.ts`、`interaction.ts`、`widgets.ts` 重写。本 ADR 定下 `packages/ui` 里除字形与图标以外的整条界面栈：图元、着色、对齐、混合、绘制顺序、裁剪、图像、树模型、布局扩展、动效与交互。

**边界。** 字体、shaping、换行断点、字形图集与字形覆盖率校正归「字体与文字渲染」；图标集与图标的光栅化归「图标体系」，图标按字形画。本 ADR 只规定它们接入的位置：文字布局经测量钩子进布局（见"布局"），字形以 glyph 实例进渲染器（见"实例"），字形片元的覆盖率函数与它的参数槽由字体决定。

## 目标格式与混合空间

- **所有 UI 都在 sRGB 编码空间里做预乘 over 混合。** 颜色 `UiColor` 仍是 sRGB 编码的直通 alpha `[r, g, b, a]`；着色器先乘 alpha 再输出，不解码。这与 ADR-0060"对比度按渲染器的做法在 sRGB 编码空间合成后计算"一致，也让设计稿与 CSS 里的半透明叠加、阴影 alpha 原样成立。
- **UI 只画进 8 bit unorm 的非 sRGB 视图。** Editor App 的 `main` 与无头自建目标、原生交换链都是 `rgba8unorm`（现状，ADR-0059）；世界空间 UI 的 `rgba8unorm-srgb` 图像目标在创建时带 `viewFormats: ["rgba8unorm"]`，UI 经 `rgba8unorm` 视图写，材质仍经 sRGB 视图采样得到线性值。UI 不支持 `rgba16float` 目标：屏幕空间 HUD 本来就挂在 tonemap 之后（ADR-0056）。管线的 `decode_srgb` override 与线性混合分支删除，只剩一条路径，同一段文字在窗口 HUD 与世界空间 UI 里粗细一致。
- **Window Texture 原样采样。** 它是 `rgba8unorm`，内容是 Game App 的 composite 已经做完 tonemap 并编码成 sRGB 的显示值（`composite.ts` 对非 sRGB 目标做 `encode_srgb`），所以图像节点直接取纹素、不做色彩转换，alpha 强制为 1。HDR 显示不在本次范围；将来若要 HDR 输出，Window Texture 与 Editor 目标一起换格式，届时另立决定。
- 渐变在 Oklab 里插值，结果转回 sRGB 编码后再混合；动效的颜色插值同样在 Oklab 里做（见"动效"）。

## 设备像素对齐

- 布局一律用逻辑像素浮点，布局阶段不取整。设备缩放 `s = max(1, PresentationTarget.scaleFactor) × uiScale`（`uiScale` 0.75–2，步长 0.25，ADR-0060；`scaleFactor` 是 Window 像素与系统逻辑像素之比，浏览器里是 canvas 像素与 CSS 像素之比，不是 `devicePixelRatio`；canvas 被页面放大显示时不把界面缩到 1× 以下）；逻辑视口尺寸 `= 设备尺寸 / s`，不取整，从而消除现在 `vw / round(vw / s)` 与 `s` 不一致的问题。世界空间 UI 的 `s` 是图像像素与逻辑像素之比。
- **对齐只在绘制阶段的一处做**（`paint.ts` 的 `snapRect` / `snapStroke`），着色器收到的已是设备像素：
  - 盒子的四条边各自四舍五入：`X0 = round(x·s)`、`X1 = round((x + w)·s)`，`Y` 同理；尺寸由取整后的边相减得出，所以相邻盒子共用的边永远落在同一像素上。逻辑尺寸大于 0 而取整后为 0 的，补成 1 设备像素。
  - 描边、边框与线宽：`snapStroke(w) = w === 0 ? 0 : max(1, ceil(w·s − 0.5))`（半值向零取，至少 1 设备像素）。所以 1 px 发丝线在 1.25×、1.5× 下都是一整行像素，2 px 焦点环在 1.25× 下是 2 像素。
  - 奇数设备像素宽、轴对齐的线段，中心线放在像素中心（`+0.5`）。
  - 阴影的 x/y 偏移与 spread 取整到设备像素，blur 不取整；圆角半径不取整，只乘 `s`。
  - 文字的基线 y 取整到设备像素；x 方向的亚像素档位由字体决定。
  - 裁剪矩形按盒子同样的规则对齐。
- 命中测试用对齐后的几何（换回逻辑像素），看到的边就是能点到的边。

## 实例

保留"无顶点缓冲、存储缓冲里的实例、顶点着色器展开四边形"的骨架。实例从 28 float 扩到 **32 float = 8 个 `vec4f` = 128 B**，WGSL 里声明为 `array<vec4f, 8>` 的结构，整数字段用 `bitcast<u32>`。所有坐标是设备像素。

| 槽 | `rect` 0 | `glyph` 1 | `image` 2 | `shadow` 3 | `segment` 4 | `bezier` 5 | `backdrop` 6 |
|---|---|---|---|---|---|---|---|
| `a` | 盒子 x, y, w, h | 字形四边形 x, y, w, h | 盒子 x, y, w, h | 投影：阴影形状（已偏移、已 spread）；内阴影：元素 | p0.xy, p1.xy | p0.xy, p2.xy | 盒子 x, y, w, h |
| `b` | 四角半径 tl, tr, br, bl | — | 四角半径 | `a` 的四角半径 | — | 控制点 p1.xy | 四角半径 |
| `c` | 填充色（纯色时） | 文字色 | 着色（乘） | 阴影色 | 颜色 | 颜色 | — |
| `d` | 边框色 | — | — | 阴影四边形的绘制范围 x, y, w, h（CPU 侧算出） | — | — | — |
| `e` | 四边边框宽 t, r, b, l | — | 九宫格内边距 t, r, b, l（纹素） | 投影：元素矩形（挖空用）；内阴影：洞矩形 | — | — | — |
| `f`（u32） | kind \| flags<<8、clip、渐变首个色标、色标数 | kind \| flags<<8、clip、图集页、— | kind \| flags<<8、clip、—、— | kind \| flags<<8、clip、—、— | 同左 | 同左 | 同左 |
| `g` | 渐变几何：线性 p0, p1；径向 圆心, 半径 | 图集 uv | uv | `e` 的四角半径 | 线宽, 0, 0, 0 | 线宽, 0, 0, 0 | — |
| `h` | — | — | 纹理宽高（九宫格用） | σ, 0, 0, 0 | — | — | — |

flags：`rect` 的 bit 0–1 为填充方式（0 纯色、1 线性渐变、2 径向渐变），bit 2 为 sRGB 插值（默认 Oklab），bit 3 抖动；`image` 的 bit 0 nearest、bit 1 opaque、bit 2 九宫格；`shadow` 的 bit 0 为内阴影；`segment` 的 bit 0 为圆头（否则平头）；`glyph` 的 flags 由字体使用（例如彩色字形页）。不透明度在 CPU 侧乘进各颜色的 alpha。

另有三块每帧数据：`clips: array<UiClip>`（每项 `rect: vec4f, radii: vec4f`，下标 0 表示无裁剪）、`stops: array<vec4f>`（每个色标占两个 `vec4f`：颜色、`offset` 在 x；一个渐变至多 16 个色标）、uniform `UiUniforms { viewport: vec4f /* 设备宽, 设备高, s, 0 */, text: vec4f /* 字形校正参数，归字体 */ }`。绑定：group 0 是 uniform、实例、clips、stops、字形图集（形状由字体定，默认 `texture_2d_array<f32>`）、linear 与 nearest 两个采样器、背景模糊结果；group 1 只有当前批次的图像纹理。

实例、clips、stops 都写进按 2 的幂增长、帧间复用的 GPU 缓冲，CPU 侧是复用的 `ArrayBuffer` 上的 `Float32Array` / `Uint32Array` 视图；bind group 按（缓冲代次、纹理）缓存。实例流没变的帧不上传，只重新录制绘制。

## 着色器特性

1. **每角半径圆角矩形 SDF，1 设备像素过渡**：覆盖率 `clamp(0.5 − d, 0, 1)`，d 是设备像素距离；离边足够远的像素走内部快速路径。半径先按 CSS 的相邻角重叠规则等比缩小（`f = min(边长 / 相邻两半径之和)`，`f < 1` 时全部乘 `f`），再限制到 `min(w, h) / 2`。
2. **只画内描边，四边可不同宽**：内轮廓的圆角是以 `(r − 左右边宽, r − 上下边宽)` 为半轴的四分之一椭圆。外描边与居中描边不进着色器：`outline {width, offset, color}` 在 CPU 侧把矩形外扩 `offset + width`、非零半径加同样的量，画一个只有边框的 `rect`。焦点环就是 `outline`：`stroke.focus` 2、`offset` 1（ADR-0060）。
3. **纯色、线性与径向渐变填充**：色标在 CPU 侧预先转成 Oklab（或保留 sRGB），片元里插值、转回 sRGB 编码；渐变与阴影加三角分布抖动（两个均匀随机数相加减 1，幅度 ±1 LSB，在最终 8 bit 编码值上加；噪声只取像素坐标的哈希，不随帧变，截图可复现），纯色不抖。
4. **Levien 闭式模糊圆角矩形阴影**：σ = blur / 2（CSS 语义），实例外扩 `3σ + spread + |offset|`。投影乘 `1 − coverage(元素)` 挖掉元素下方，所以半透明的视口工具条（`viewport.chrome`）下面不会发暗；内阴影 `alpha = (1 − blurred(洞)) · coverage(元素)`，洞是元素内缩 spread、再按偏移平移的矩形，洞半径 `max(0, r − spread)`。
5. **字形**：采样字形图集页，覆盖率经字体提供的校正函数后乘文字色。
6. **图像**：按 uv 采样当前批次纹理，套圆角遮罩、乘着色，可选 nearest、强制不透明、九宫格映射。
7. **线段与二次贝塞尔描边**：解析距离，线宽按 `snapStroke`；折线是首尾相接的线段，半透明折线的接头会重叠混合一次，这是已知且接受的代价（编辑器里的连线都是不透明的）。
8. **背景模糊采样**：在圆角遮罩内采样模糊结果。
9. **逐实例圆角裁剪**：顶点着色器把四边形与裁剪矩形求交后再展开（被裁掉的部分不进光栅），片元只在裁剪有非零半径时乘裁剪 SDF 的覆盖率。

删除：三角形 kind、材质球 kind、`topHighlight` 顶部高光、渲染器里按交互状态换色、`decode_srgb` 分支、硬件 scissor。

## 绘制顺序、UI Layer 与合批

- **一个 Surface 有若干根**：基础树一个根，再加每个打开的 Portal 一个根。绘制顺序是 UI Layer 的固定次序 `base` → `overlay` → `toast` → `tooltip` → `drag`；同一 Layer 内按打开先后；每个根内按树的先序遍历。`zIndex` 删除，没有别的排序。
- **`overlay` 一层装下所有会打开、会被关掉的浮层**：菜单、下拉、右键菜单、弹出层、Quick Pick、命令面板、模态框（含 `scrim`）。它们共用一个按打开先后的栈：模态框里打开的下拉自然在模态框上面；Esc 与外部点击按栈从顶往下关。Toast、Tooltip、拖拽预览各占一层，永远在浮层之上。
- **单个节点的绘制次序**：投影（自下而上逐层）→ 背景模糊 → 填充 → 内阴影 → 边框 → 内容（文字、图像、描边路径）→ 子节点。`outline`（焦点环）推迟到所在 Layer 的最后统一画，仍受该节点的裁剪，所以后画的兄弟不会盖住它。
- **合批**：整个 Surface 一条实例流。断批只有两种原因：图像纹理变化（不用图像的实例可以并入任何批）、背景模糊的分割点。编辑器一帧预期 5–10 次 draw。

## 裁剪

- `overflow: "clip" | "scroll"` 的节点建立裁剪，形状是它的 padding box，圆角取它的内半径（`max(0, r − 边宽)`）。岛的 `overflow: "clip"` 让里面的视口图像、列表选中块和滚动内容在圆角处被正确裁掉。
- 嵌套裁剪：矩形部分精确求交；每个角的半径取那些"对应角与结果角重合（误差 0.5 设备像素内）"的祖先裁剪里最大的半径，其余为 0。岛套滚动区、滚动区套行这类常见情形都是精确的。
- Portal 的根不继承基础树的裁剪，从窗口重新开始；它的位置由锚点算（见"UI 树"）。

## 图像节点与 Window Texture

```ts
type UiImageSource =
  | { readonly texture: GPUTexture }
  | { readonly windowTexture: { readonly app: string; readonly window: string } }
  | { readonly pixels: RgbaImage; readonly cacheKey: string };

interface UiImage {
  readonly source: UiImageSource;
  readonly fit?: Optional<"fill" | "contain" | "cover" | "none">;   // 默认 "fill"
  readonly sampling?: Optional<"auto" | "linear" | "nearest">;      // 默认 "auto"
  readonly opaque?: Optional<boolean>;                              // windowTexture 恒为 true
  readonly tint?: Optional<UiColor>;
  readonly nineSlice?: Optional<UiNineSlice>;
}
```

- `windowTexture` 由 Surface 的 `UiImageResolver` 每帧按键解析：Editor App 的 resolver 包装 ADR-0059 的 `Host.windowTextures.get(appId, window)`，游戏里不提供 `windowTexture` 解析（取不到就只画节点自己的背景色）。`pixels` 上传后按 `cacheKey` 缓存（Content Browser 缩略图），连续 120 帧没被画就释放。
- `sampling: "auto"`：纹理尺寸与对齐后的设备矩形完全相等时用 nearest，否则用 linear。Editor 布局算出视口格子后，以**对齐后的设备像素尺寸**调 `render.set_window_size`，所以稳定状态下视口画面与屏幕像素 1:1、逐字节不变；尺寸刚变的那一帧拉伸旧纹理（linear），下一帧对齐（ADR-0059）。
- `fit` 在 CPU 侧换算成 uv 与绘制矩形；圆角与裁剪对图像照常生效。

## 阴影、背景模糊与渐变的样式

```ts
interface UiShadow { readonly x: number; readonly y: number; readonly blur: number; readonly spread: number; readonly color: UiColor; readonly inset?: Optional<boolean> }

type UiGradient =
  | { readonly kind: "linear"; readonly angle: number /* 度，CSS 约定：0 朝上、90 朝右 */; readonly stops: readonly UiColorStop[]; readonly space?: Optional<"oklab" | "srgb"> }
  | { readonly kind: "radial"; readonly center: readonly [number, number] /* 盒子比例 */; readonly radius: readonly [number, number] /* 盒子比例 */; readonly stops: readonly UiColorStop[]; readonly space?: Optional<"oklab" | "srgb"> };
```

- `shadows` 按数组顺序自下而上画，语义同 CSS `box-shadow`；`elevation.*` Token 解析为 `UiShadow[]`（层的 alpha 乘模式系数、颜色取 `shadow.color`，ADR-0060）。
- **背景模糊** `backdropBlur: number`（逻辑像素半径，编辑器只有 `blur.viewportChrome` = 12）：每个 Surface 每帧至多一张模糊快照，在绘制顺序里第一个 `backdrop` 实例之前截取；之后的模糊都复用它。截取区域是本帧所有模糊盒子的并集外扩 3σ，裁到目标内；用 dual-filter 金字塔，级数 `clamp(ceil(log2(半径设备像素 / 2)), 1, 6)`（12 px 在 1× 下是 3 级）。目标纹理没有 `COPY_SRC`（例如游戏的原生交换链）时背景模糊不生效，只画填充。编辑器只在视口上的浮动工具组与视口 HUD 用它（ADR-0058、ADR-0061）。
- 现在的 `shadowBlur` / `shadowOffsetY` / `shadowColor` / `topHighlight` / `materialSphere` 字段删除；材质预览改用 `render.thumbnail` 的图像。

## UI 树与重建模型

**不做虚拟 DOM 式的差分，也不引入响应式运行时；树每次变脏整棵重建，但按 Build Boundary 复用子树，跨帧状态按键控 id 留存。** 编辑器的数据来自协议缓存的 JSON，构建一棵描述树很便宜（5k 个普通对象约 1 ms）；以前慢的是 3,470 行的单个闭包、每 15 帧无条件重建和不带缓存的每帧重排，不是"重建"本身。

```ts
interface UiNode {
  readonly key?: Optional<string | number>;   // 同级唯一；缺省用序号
  readonly role?: Optional<UiRole>;           // "button" | "checkbox" | "radio" | "switch" | "slider" | "textbox" | "list" | "listitem" | "tree" | "treeitem" | "grid" | "gridcell" | "menu" | "menuitem" | "tablist" | "tab" | "toolbar" | "dialog" | "tooltip" | "separator" | "image" | "group"
  readonly name?: Optional<string>;           // 可访问名称，缺省取文字
  readonly style?: Optional<UiStyle>;         // LayoutStyle & UiPaintStyle
  readonly variants?: Optional<{ readonly hover?: UiPaintStyle; readonly press?: UiPaintStyle; readonly focusVisible?: UiPaintStyle }>;
  readonly states?: Optional<{ readonly selected?: boolean; readonly checked?: boolean | "mixed"; readonly expanded?: boolean; readonly disabled?: boolean }>;
  readonly text?: Optional<UiText>;           // 文字内容与文字样式（字体票定字段）
  readonly textInput?: Optional<UiTextInput>; // 值、占位、onChange、onSubmit
  readonly image?: Optional<UiImage>;
  readonly icon?: Optional<UiIcon>;           // { name: IconName; size: IconSize }，固有尺寸 size × size，用继承的 color（ADR-0065）
  readonly paths?: Optional<readonly UiPath[]>; // 线段与二次贝塞尔
  readonly portal?: Optional<UiPortal>;
  readonly transition?: Optional<"auto" | "none">;
  readonly layoutTransition?: Optional<boolean>;
  readonly presence?: Optional<"fade" | "fade-slide" | "collapse">;
  readonly children?: Optional<readonly UiNode[]>;
  // 交互：见"交互"
}

interface UiPaintStyle {
  readonly background?: Optional<UiColor | UiGradient>;
  readonly border?: Optional<{ readonly width: number | readonly [number, number, number, number]; readonly color: UiColor }>;
  readonly radius?: Optional<number | readonly [number, number, number, number]>; // tl, tr, br, bl
  readonly outline?: Optional<{ readonly width: number; readonly offset: number; readonly color: UiColor }>;
  readonly shadows?: Optional<readonly UiShadow[]>;
  readonly backdropBlur?: Optional<number>;
  readonly opacity?: Optional<number>;
  readonly color?: Optional<UiColor>; // 文字与图标色，向子节点继承
}
```

- **id 是键的路径**：挂树时由父 id 加 `/` 加键算出（`root/dock/hierarchy/row:7f3a`）。同级键重复立即抛错。列表行用 SceneId、资产路径等稳定数据做键；动效、焦点、滚动、文本编辑状态都靠 id 跨重建存活。节点 kind 字段删除，行为由 `role`、内容与处理器决定。
- **状态变体在绘制时解析**：悬停、按下、焦点可见只改绘制属性，由绘制阶段按交互状态套 `variants`，所以悬停不触发重建与重排。`variants` 只能写 `UiPaintStyle`，布局属性在类型上就进不去。
- **Build Boundary**：`ctx.memo(key, deps, build)`，`key` 全局唯一（如 `"panel:hierarchy"`），`deps` 与上次逐项 `Object.is` 相等就返回上次的子树对象。编辑器里每个 Panel 的内容是一个 Boundary，在 Dock 装配 Panel 处统一包上，Panel 自己不写 deps：`ctx.t`（Token 对象）、共享版本（Selection、Entity 索引、语言、Shortcut 等凡是多个 Panel 读的东西变了就加一）、Panel 自己的版本、Play 状态、Panel 是否有焦点、拖动的目标、所在岛的尺寸。`rebuild` 因此分三种：所有 Panel、某个 Panel、只有 Panel 之外的外壳与浮层。浮层不设 Boundary：关着时不花钱，开着时只有它在变，而它显示的命令可用性什么都读。Component 的值变了不动共享版本：Panel 自己读值，读到新值才重建自己。**漏掉依赖由检查兜底**：`UiTree.checkBoundaries`（环境变量 `ICICLE_CHECK_BOUNDARIES`，单元与 gpu-node 测试常开）在复用一个 Boundary 时另建一份逐项比对（处理器除外，虚拟列表比已建的行），不同就抛错。构建函数不得靠副作用推进状态，因为不变时它不跑。换主题时 Token 对象换掉，所有 Boundary 失效，整树重建（ADR-0060 的行为不变）。
- **`UiStateStore`**（每个 Surface 一份）：按 id 存滚动位置、文本编辑状态、动效状态与 presence；连续 2 帧没出现在树里的 id 被回收。正在退出的节点由拥有者留在构建里（见“动效”的 `presence`），所以它的状态到退出完才可能被回收，Store 不另设例外。
- **Portal**：

  ```ts
  interface UiPortal {
    readonly layer: "overlay" | "toast" | "tooltip" | "drag";
    readonly anchor?: Optional<{
      readonly to: string | readonly [number, number];   // 节点 id 或窗口逻辑坐标
      readonly placement: "bottom-start" | "bottom" | "bottom-end" | "top-start" | "top" | "top-end" | "right-start" | "right" | "left-start" | "left";
      readonly offset?: Optional<number>;                // 默认 4
      readonly flip?: Optional<boolean>;                 // 默认 true：放不下就翻到对侧
      readonly shift?: Optional<number>;                 // 默认 8：沿边平移，保持距窗口边至少这么多
      readonly matchAnchorWidth?: Optional<boolean>;     // 下拉框
    }>;
    readonly modal?: Optional<boolean>;                   // 焦点困在里面，下面的层不接收指针
    readonly onDismiss?: Optional<() => void>;           // Esc、外部按下、锚点消失
  }
  ```

  Portal 节点写在逻辑上的拥有者下面（菜单写在菜单按钮下面），但作为单独的根布局与绘制：先排基础树，再按 Layer 次序排各 Portal；Portal 以 max-content 测量，限制在窗口内缩 8 的范围。锚点节点消失时 Portal 收到 `onDismiss`。
- **每帧流程**：分发输入（用上一帧的布局与命中结果）→ 处理器修改 Editor 状态并使相关 Boundary 失效 → 有失效才构建（Boundary 复用；一帧里多次失效合成一次，只有下一个输入事件分发前会先构建，因为处理器读构建算出的东西）→ 有新树才布局（缓存命中跳过）→ 交互状态、动效或树有变才绘制 → 实例流变了才上传 → 录制绘制。什么都没变的帧只重放上一帧的绘制（视口纹理每帧在变，Editor 帧仍要合成）。没有周期性的无条件重建。

## 布局扩展

`layout.ts` 的 flex 求解器保留，增加：

- **测量钩子**：`measure(availableWidth: Optional<number>, mode: "exact" | "at-most" | "min-content" | "max-content") → readonly [width, height]`。文字节点的 `measure` 由字体的文字布局实现，样式有 `wrap: "none" | "word" | "anywhere"`（默认 `"none"`）、`overflow: "clip" | "ellipsis"`（默认 `"ellipsis"`）、`maxLines?: number`；断行规则（含 CJK）与省略号的生成归字体。测试用确定性的等宽桩测量器。
- **固有尺寸**：`DimensionValue` 增加 `"min-content" | "max-content" | "fit-content"`，用于 width / height / min / max / flexBasis。flex 子项的默认最小尺寸仍是 0（编辑器里的标签要能压缩到省略号），需要时显式写 `minWidth: "min-content"`。
- **换行**：`flexWrap: "nowrap" | "wrap"` 与 `alignContent: "start" | "center" | "end" | "stretch" | "space-between"`（主题卡片、标签胶囊）。
- **内容尺寸**：`ComputedLayout` 增加 `scrollWidth` / `scrollHeight`（内容外沿加 padding）。
- **滚动容器**：`overflow: "scroll"` 加 `scrollAxis: "x" | "y" | "both"`（默认 `"y"`）。滚动位置存在 `UiStateStore`，不在样式里；偏移作用于全部子节点，包括绝对定位的子节点（修掉现在的缺陷）。不做惯性与回弹：触控板的小数增量直接生效；整数增量视为鼠标滚轮刻度，一格 = 3 × `size.row`，以 t95 = 120 ms 的指数阻尼平滑滚到目标（`reduceMotion` 时立即到位）。滚轮先给能沿该方向继续滚动的最近祖先滚动容器（滚动链），Shift+滚轮转为横向，Ctrl+滚轮不滚动、交给 `onWheel`（节点图缩放）。滚动条叠在内容上不占布局：命中区 `size.scrollbar` 8，滑块平时 4 宽、悬停 6 宽、`radius.full`；指针在容器上或滚动后 1 s 内可见，之后按 `motion.exit` 淡出；点轨道翻一页，拖滑块。`scrollIntoView(id, "nearest" | "center")` 供键盘导航用。
- **虚拟化**：只支持定高。`virtualList({ key, count, rowHeight, overscan = 6, row: (index) => UiNode })` 与 `virtualGrid({ key, count, cellWidth, cellHeight, gap, cell: (index) => UiNode })`：内容高度 `count × rowHeight`，只构建可见区间外扩 `overscan` 的行，行绝对定位。可见区间变了才让它的 Boundary 失效，区间内的滚动只改布局偏移。键盘焦点与选中按下标/数据键保存，不依赖行节点存在。Hierarchy、Console、Content Browser 用它；Inspector 不虚拟化。
- **缓存**：布局结果以 `WeakMap<UiNode, …>` 按节点对象与约束（可用宽高与测量模式）缓存，复用的 Boundary 子树直接命中；文字测量的缓存归字体。布局仍是纯 TypeScript 浮点运算，满足确定性契约（ADR-0056）。

## 动效

`packages/ui/src/animation.ts` 的 `UiAnimationStore` 属于 `UiStateStore`，按 `id:属性` 存状态。三种驱动：

- **阻尼**（颜色、透明度）：`x += (目标 − x)·(1 − exp(−λ·dt))`，`λ = 3 / t95`；颜色在 Oklab 里做；颜色差小于 0.5/255、数值差小于 0.01 设备像素时到位。
- **弹簧**（位置、尺寸）：Zed 式解析状态转移，参数 `duration + bounce` 按 SwiftUI / Flutter 公式换算；改目标时保留速度。
- **补间**（出现、消失）：`duration + cubic-bezier`；进入中途改成退出时从当前进度反向。

声明方式（不需要在构建函数里手动推进）：

- `transition: "auto"`（交互节点默认，其余默认 `"none"`）：绘制属性（背景、边框色、文字色、透明度、outline）每次变化都用阻尼过渡；进入按下用 `motion.press`，其余用 `motion.hover`。
- `layoutTransition: true`：节点的绘制矩形从上次布局位置以 `motion.layout` 弹簧移到新位置（FLIP），子树随之平移，不逐帧重排。用于标签指示线、Dock 落位、拖动排序。
- `presence`：拥有者用 `tree.motion.presence(id, open)` 开始进入或退出，并把节点留在构建里到退出时长过完。`"fade"` 只改透明度；`"fade-slide"` 加 4 px 平移（方向取 Portal 的 placement），用于菜单、Tooltip、弹出层；`"collapse"` 对高度做弹簧并裁剪，用于折叠区。进入用 `motion.enter`，退出用 `motion.exit`。
- 组透明度直接乘进各颜色，不开离屏层；淡入淡出时重叠的子元素会各自半透明，这是接受的代价。

dt 取帧时钟并钳到 ≤ 1/15 s；游戏 UI 用 App 的 Step dt，保持确定。`store.active` 为真时 Surface 请求下一帧（ADR-0040 的 Redraw），全部到位后停止，空闲时不重绘。`reduceMotion` 时所有时长取 0、弹簧直接到位；换主题、Density、UI 缩放时 `snapAll()`（ADR-0060）。

## 交互

`interaction.ts` 重写，保留捕获与点击状态机、IME 状态机骨架与组合键格式化。

- **命中测试**：按绘制顺序倒序，点必须落在节点对齐后的圆角形状内（SDF ≤ 0，可用 `hitSlop` 外扩，例如分隔条在 4 px 缝上的 8 px 命中区），并在它的有效裁剪内。`pointerEvents: "none"` 让节点及其子树对指针透明。打开的模态 Portal 之下的层不参与命中。
- **事件**：指针、滚轮、键盘事件从目标节点向根冒泡，处理器调用 `e.stop()` 停止。悬停是一条路径（目标及其全部祖先都算悬停），节点有 `onPointerEnter` / `onPointerLeave`。
- **按下与点击**：按下时目标的最近交互祖先进入 pressed 并隐式捕获指针；松开时仍在其形状内才算点击。按下后移动超过 4 逻辑像素（与 ADR-0059 的拾取阈值相同）进入拖动，点击作废。400 ms 内、4 px 内的连续点击累加 `clickCount`。显式捕获 `ctx.capture(id)` 供滑条、数值拖改用；`buttons === 0` 或 `cancel` 时释放。
- **拖放**：

  ```ts
  interface UiDragPayload { readonly kind: string; readonly data: JsonValue; readonly label: string }
  drag?: { readonly payload: () => UiDragPayload; readonly preview?: Optional<() => UiNode> };
  drop?: { readonly accept: (p: UiDragPayload) => Optional<"move" | "copy" | "link">; readonly onDrop: (p: UiDragPayload, at: readonly [number, number]) => void };
  ```

  越过阈值后开始拖动，预览画在 `drag` 层（缺省是图标加 label 的胶囊，`elevation.low`）；悬停的接受方得到 `over` 状态（`accent.muted` 底加 1 px `accent.base` 边由控件画）；Esc 取消。负载是 JSON，因为落点的效果最终是协议调用（例如把资产拖进视口）。操作系统拖进来的文件变成 `{ kind: "files", data: { paths }, label }`，在落点上分发。
- **焦点**：可聚焦节点按树序（不是绘制序）排 Tab 次序。`modal` Portal 把焦点困在里面；非模态浮层里 Tab 离开即关闭。复合控件（list、tree、grid、menu、tablist、toolbar、radio 组）只占一个 Tab 位，内部用方向键移动（roving），Home / End / PageUp / PageDown 生效，列表、树与网格支持首字母键入跳转（500 ms 内的连续键入拼成前缀）。虚拟列表与虚拟网格的列数、翻页、把某一项滚进视野都由同一个 module（`VirtualGeometry`）算，键盘与首字母在**全部项**里走，不管那一行建出来没有；列表只给项数与每一项的 `Label`，没给 `Label` 的不接首字母，焦点被键盘移动后用 `OnMove` 告诉列表，选择由此跟随。F6 / Shift+F6 在岛之间循环（`UiSurface.cyclePanels`，键由 Editor 的 Keymap 绑定，见 ADR-0066）。Portal 关闭后焦点回到打开它的节点（还在的话）。
- **焦点可见**：记录输入方式。Tab、方向键、F6、首字母跳转和由快捷键触发的焦点移动记为键盘；任何指针按下记为指针。只有键盘方式下才画焦点环（`variants.focusVisible` 与 `outline`）；文本框聚焦时不论方式都画，与浏览器的 `:focus-visible` 一致。
- **键盘路由**：焦点节点起冒泡 `onKeyDown` → 焦点所在 Panel 的快捷键作用域 → 全局 Editor Command 键位。文本框先消费可打印字符和编辑组合键（文本框里的 Ctrl+Z 是文本撤销，不是场景撤销）。键位表本身归 Editor Command。
- **Tooltip**：悬停带 `tooltip` 的节点 `delay.tooltip` 后出现，"已热"时 `delay.tooltipWarm`（ADR-0060）；键盘焦点可见地停留同样时长也出现；指针按下、离开或滚动即消失；放在 `tooltip` 层，默认 `bottom`、翻转与平移规则同 Portal。
- **文本编辑模型**：选区、按字素簇（`Intl.Segmenter`）移动与删除、Ctrl/Alt 按词移动、双击选词、三击全选、剪贴板（`HostInput.readClipboard` / `writeClipboard`）、每个文本框自己的撤销栈（连续键入 1 s 内合并）；IME 候选窗按光标矩形上报，预编辑文字计入光标位置。给了 `OnCommit` 的文本框是**行内编辑**：键入的是草稿，Enter、Tab、点别处或节点消失时交给最后一次布局时的 `OnCommit`，Esc（包括关掉所在的浮层）丢弃它；没给的文本框每次键入都经 `OnChange` 归调用者。原生 GLFW 下的 IME 预编辑另由「文本输入与 IME」决定。
- **光标形状**：取悬停路径上最近的 `cursor`，拖动或捕获期间取捕获节点的。

## 游戏 UI

同一个包，全部开放：图元、阴影、渐变、模糊、圆角裁剪、像素对齐、Portal 与 UI Layer、布局扩展、虚拟化、动效与交互都是 `@icicle-engine/ui` 的公开 API，游戏 HUD 与世界空间 UI 用的是同一个渲染器。只给 Editor 的只有两样：`windowTexture` 图像源（只有 Editor App 的 Host 提供解析），以及 Editor 的控件、Dock 与 Panel——它们放在 `packages/editor`（ADR-0059），连同 `dock.ts` 的数据模型一起从 `packages/ui` 移过去。Design Token 留在 `packages/ui`（ADR-0060），游戏可以用也可以不用。

## 新增协议能力

按 ADR-0020，界面上能摆出的状态 agent 也要能摆出、能读到。Editor App 的 `editor` Namespace 新增：

- `editor.ui_tree { root?: string, depth?: number }` → `{ scale, nodes: UiNodeInfo[] }`（read），`UiNodeInfo { id, role, name?, rect: { x, y, width, height }, states: ("hovered" | "pressed" | "focused" | "focusVisible" | "selected" | "checked" | "expanded" | "disabled")[], layer, children? }`，坐标是 Editor `main` Window 的逻辑像素。截图工具和 agent 用它找到节点、核对状态。
- `editor.input { events: HostInputEvent[] }` → `{ queued: number }`（control）：把指针、滚轮、键盘、文本事件排进 Editor App 的输入队列，下一帧与原生事件走同一条分发路径。`icicle editor-shot` 的悬停、焦点、拖放状态用它摆。

不是协议、是 Host 接口的补充：`HostInputEvent` 增加 `{ kind: "drop", window, x, y, paths: string[] }`（GLFW 的拖放回调已经产出路径，浏览器 Host 用 `DataTransfer`）；`packages/ui` 读取 `PresentationTarget.scaleFactor`；世界空间 UI 的图像目标带 `viewFormats: ["rgba8unorm"]`。

## 验收

三层，各自在对应切片里落地：

- **单元测试（`*.test.ts`）**：对齐（1×、1.25×、1.5×、2× 下各边取整、共享边一致、`snapStroke` 取值表、补 1 像素）；圆角重叠缩放；`outline` 外扩；嵌套裁剪的矩形与逐角半径；阴影包围盒外扩；色标的 Oklab 换算对照 Ottosson 的参考值；实例打包的字节偏移；给定绘制列表的 draw 次数；Portal 锚定的翻转与平移；圆角处的命中（落在圆角外的点不命中）；测量模式、换行、固有尺寸、`scrollHeight`；虚拟列表的可见区间；阻尼的 t95 误差 < 1%、弹簧解析解对照数值积分、60 Hz 与 144 Hz 在同一时刻的值相同；拖动阈值、点击计数、Tab 次序、焦点可见、捕获、拖放接受与落下、冒泡与 `stop()`、Build Boundary 命中与失效、重复键抛错。
- **GPU 测试（`test/ui-*.gpu.test.ts`，lavapipe，Golden Image 放 `test/golden/`，比较用 `host-node` 的 `compareImages`，默认容差）**：每项一张"图元样张"，各在 1× 与 1.5× 下出图——每角半径与四边边框、发丝线、`elevation.low/mid/high` 在暗色与亮色底上、内阴影、线性与径向与色相条渐变、圆角裁剪、背景模糊、线段与贝塞尔、图像的圆角遮罩与九宫格。另加不依赖 Golden 的解析断言：1.5× 下 1 px 发丝线恰好是一整行满覆盖像素；圆角矩形边缘像素的覆盖率与 CPU 参考值差 ≤ 2/255；阴影剖面与 CPU 的 erf 参考差 ≤ 2/255；1:1 的图像节点（及 Window Texture）输出与源纹理逐字节相等；渐变 8 bit 输出没有长度超过 4 像素的同值色带。
- **整张编辑器截图**：每个切片合入前用 `icicle editor-shot` 出暗/亮两套（UI 缩放 1 与 1.5），对照 ADR-0058 的五条原则检查，贴在实施票上；状态需要悬停或焦点时经 `editor.input` 摆出。

## 实施顺序

1. **渲染器内核**：128 B 实例、`rect` / `glyph` / `image` / `segment` / `bezier`、每角半径、四边边框、1 设备像素 AA、对齐、圆角裁剪、去掉 scissor 的合批、复用缓冲、单一 `rgba8unorm` 混合路径；暂时由现有树发射实例。观感提升最大、改动最集中，先做。
2. **阴影与背景模糊**、3. **渐变与抖动**、4. **图像节点与 Window Texture**：都只依赖 1，可以并行。
5. **UI 树**：键控 id、Build Boundary、`UiStateStore`、Portal 与 UI Layer、状态变体、每帧流程。依赖 1。
6. **布局扩展与虚拟化**、7. **动效**、8. **交互**（含 `editor.ui_tree`、`editor.input`）：依赖 5；8 的 Tooltip 与浮层出现用到 7。
9. **Dock 岛视图**（ADR-0061 的岛、标签条、分隔条、拖标签重新停靠）：依赖 2、5–8。

## Considered Options

- **差分 + 键控协调（React 式）**：拒绝。实例发射本来就便宜，差分的收益只在跳过构建，Build Boundary 已经拿到；协调器还要处理移动、键冲突与生命周期，复杂度远超所得。
- **细粒度响应式（Solid 式 signal 驱动的保留树）**：拒绝。数据是协议缓存的 JSON，要把它包成 signal 才能获益；`packages/ui` 也要在游戏里跑，不想引入响应式运行时。
- **每帧都重建（egui / Dear ImGui 式）**：拒绝。布局与文字测量每帧做一遍，在长列表和深树上浪费；空闲时也无法停止重绘。
- **保留 `zIndex` 并全树拍平排序**：拒绝。继承的 z 值让浮层必须手动挂到根上，也挡不住祖先裁剪；固定的 UI Layer 加 Portal 更简单，而且浮层的次序本来就是打开先后。
- **模态框单独一层、在菜单之上**：拒绝。模态框里打开的下拉会被模态框盖住；按打开先后的单一浮层栈天然正确。
- **只用 scissor 裁剪**：拒绝。岛的圆角处会露出里面的直角内容；而且 scissor 每变一次就断批。
- **模板缓冲做圆角裁剪**：拒绝。要多一个附件与多次 pass，嵌套时还要计数；逐实例裁剪 SDF 便宜且不断批。
- **在线性空间混合（`-srgb` 目标）**：拒绝。设计稿与 ADR-0060 的对比度计算都在编码空间；线性混合下浅色字发粗、半透明叠加与阴影都要重新调。
- **着色器里实现外描边与居中描边**：拒绝。CPU 侧外扩矩形与半径就能得到同样的结果，着色器保持一条路径。
- **阴影用 Evan Wallace 的数值积分或 WebRender 的遮罩缓存**：拒绝。前者每像素约 8 次 erf；后者要额外的 pass 与缓存；Levien 版每像素一次 `pow` 加两次 erf，Zed 与 Impeller 都在用。
- **背景模糊用于所有浮层（毛玻璃菜单）**：拒绝。ADR-0058 只允许在视口上用；模糊下层 UI 需要分层渲染。
- **每个模糊盒子各截一次快照**：拒绝。编辑器里所有模糊都在同一层的视口工具组上，一次快照足够；多次快照让一帧多出若干拷贝与金字塔。
- **对 Window Texture 做色彩管理**：拒绝。它已是 tonemap 后的 sRGB 编码显示值，与 Editor 目标同格式，任何转换都只会引入误差。
- **滚动惯性与回弹**：拒绝。桌面编辑器里没有用处；系统触控板已自带平滑的小数增量。
- **变高虚拟列表**：推迟。目前所有长列表都是定高行；Inspector 不虚拟化。
- **离屏层实现组透明度**：拒绝。只在 100–160 ms 的淡入淡出里看得出差别，不值得一帧多几次 pass。
- **保留实体型的三角形、材质球与顶部高光图元**：拒绝。三角形由图标字形替代，材质球用 `render.thumbnail`，顶部高光违反 ADR-0058 的安静原则；它们都不该写死在通用着色器里。
- **只把这些能力给 Editor**：拒绝。同一个包、同一个渲染器，分成两套反而要维护开关；游戏 HUD 同样需要像素对齐与阴影。

## Consequences

- 修订 ADR-0056：`zIndex`、单一圆角、硬件 scissor 栈、按目标格式切换的线性混合与节点的 `kind` 字段不再存在，`separateOutput` / `publishOverlay` 保留；布局仍是确定性 flexbox，新增测量模式、固有尺寸、换行与滚动内容尺寸。
- 补充 ADR-0059：图像节点的形状就是本文的 `UiImage`，`windowTexture` 由 Editor App Host 的 resolver 解析；视口格子以对齐后的设备像素尺寸调 `render.set_window_size`。
- 补充 ADR-0060："整树重建"改为"所有 Build Boundary 失效后重建"，可观察的行为不变；`elevation.*` 解析为 `UiShadow[]`；`motion.*` 由 `UiAnimationStore` 消费。
- 删除：`ui-tree.ts`、`interaction.ts`、`widgets.ts`（控件在 `packages/editor` 重写）、渲染器的材质球与三角形图元、`topHighlight`、`shadowBlur` 一族样式字段；`dock.ts` 移到 `packages/editor`；现有锁死结构的 UI 测试随之重写。
- `packages/render` 的图像目标加 `viewFormats`；`packages/ui` 开始读取 `PresentationTarget.scaleFactor`，HiDPI 下 HUD 不再按 1× 画。
- 新增协议能力 `editor.ui_tree`、`editor.input`；Host 输入事件增加 `drop`；`icicle editor-shot` 的状态表可以加入悬停与焦点状态。
- 字体与图标的切片接入本文的两个接口：文字布局实现 `measure` 钩子并向渲染器发 `glyph` 实例；字形片元的校正参数放在 `UiUniforms.text`。
