# 现有 GPU UI 与 Editor Workbench 能力盘点

> 问题：现有自绘 GPU UI（`packages/ui`）和 Editor Workbench 到底有什么、缺什么？重设计要从哪里起步？
>
> 调研日期：2026-11-29。基线提交 `f213950f`（`main`）。一手来源全部是本仓库的源码、测试和 ADR，行号按这个提交算，以后可能漂移。

## 0. 结论先行

- **渲染器内核可留，表现层要重写。** 实例化 + 存储缓冲 + 预乘混合的骨架是对的。毛病在边缘、文字和清晰度：AA 斜坡宽 2 个物理像素，盒子不做像素对齐，单一圆角，边框只能画在内侧，阴影是近似的，折线由胶囊拼成，裁剪只有 scissor，字形没有字距也没有亚像素定位，图集固定 2048² 且不淘汰。
- **布局可留，树和交互要重写。** Flexbox 求解器正确且有测试。但它没有换行、省略号和内容尺寸；整棵树每帧重建、每帧重排；没有弹层或 portal；文本编辑只有一个光标，没有选区、剪贴板和文本撤销；原生 GLFW 下没有 IME 预编辑。
- **Panel 一半真、一半假。** Hierarchy、Scene 视口、Transform 编辑、拾取、gizmo、PIE、超分和 View Mode 设置都接真实数据。Project 资产列表、VFX Graph、Material 面板，以及 Inspector 里的 Mesh、Material、Tag、Layer 行都是硬编码。不能存场景，不能开场景，所有设置都不持久化。
- **ADR-0020 几乎全线被绕开。** Editor 不是协议客户端：它以 Plugin 身份装进被编辑的 App，自己作为 PostUpdate System 运行，直接持有 `World` 读写组件、往 World 里生成实体、直接调用 `RenderViews` 方法。共 **约 41 处、10 组**（§6）。其中约 33 处已有对应的 Inspection Method，可以直接换。真正缺的协议能力只有 5 项：视口矩形、窗口控制、请求态超分读取、呈现目标重绑、不占实体的编辑器叠加层。
- **无头截图不可信。** `nodeHost` 不注入光栅器，只能走 5×7 位图字体和"豆腐块"。桌面插件的 FreeType 能注入，但字体来自写死的系统路径：本机只命中 Noto Sans、DejaVu Sans Mono 和 Noto CJK，没有 Inter（调研票 #640 选定的字体）。字体文件必须随仓库入库。
- **测试面：** 11 个测试（约 2,800 行）锁死了现有结构，重设计时会整片失效，其中一半在 `test/gpu-editor.gpu.test.ts` 的第 1 个用例里。约 33 个机制测试可以保留。仓库里没有任何编辑器截图 golden。

---

## 1. 渲染器 `ui-renderer.ts`：图元、效果与质量问题

### 1.1 结构

- **实例布局：** 每个实例 7×vec4f，即 28 float、112 B（`ui-renderer.ts:56-57`），放在只读存储缓冲里（`:78`，`:829-833`）。WGSL 结构见 `:67-75`，字段为 `rect`、`uv_rect`、`color`、`border_color`、`params`（半径、边框宽、kind、topHighlight）、`nine_slice`、`tex_size`（含 blur 和 shadowOffsetY）。JS 写入端是 `pushInstance`（`:469-521`）。
- **绘制方式：** 没有顶点或索引缓冲，每个实例调用一次 `draw(6, count, 0, first)`，由顶点着色器展开成四边形（`:92-139`，`:1149`）。只有一个 uber 片元着色器 `fs`，按 kind 分支（`:203-336`）。
- **合批：** 纹理或 scissor 变化时断批（`:484-489`）。文字和形状共用 `texture=null`，所以主要的断批来源是裁剪变化。
- **z 序：** 按 `(zIndex, 树序)` 全局排序后依次绘制，不用深度缓冲（`ui-tree.ts:302`）。

### 1.2 图元与效果

| kind | 图元 | 现状 |
|---|---|---|
| 0 | 圆角矩形 + 边框 | `sd_rounded_box` 只接受一个标量半径（`:150-154`，`ui-tree.ts:50`），不能逐角设置。边框只有一个宽度和一个颜色，画在内侧（`:318`），不能逐边设置，没有虚线。悬停、按下、焦点的颜色在渲染器里切换（`:545-556`）。唯一的"渐变"是写死的顶部高光带 `topHighlight`（`:296-302`），没有通用的线性或径向渐变。 |
| 1 | 字形 | r8 图集采样值 × 颜色（`:211-216`），使用双线性采样器（`:799-805`）。 |
| 2/3 | 图片 / 九宫格 | 经圆角遮罩采样，支持圆角图片（`:286-294`，`map_nine_slice` `:189-201`）。按直通 alpha 处理。 |
| 4 | 线段 | 胶囊 SDF，圆头（`:217-224`）。折线拆成 N 段独立胶囊（`:647-670`），没有接合、虚线、圆弧或贝塞尔。VFX 连线在 CPU 上切成 14 段（`editor-vfx-graph.ts:112-133`）。 |
| 5 | 阴影 | 近似实现（`:233-240`）：smoothstep 覆盖，不是 Gaussian 也不是 erf。只有 Y 偏移（默认 `round(blur·0.25)`，`:579`），没有 X 偏移、spread 和 inset。阴影四边形连盒子下方一起画，半透明面板内部会发暗。 |
| 6 | 解析光照"材质球" | `:241-279`。这是编辑器专用功能，却写死在通用 UI 着色器里。 |
| 7 | 实心三角形 | `sd_triangle`（`:164-187`，`:225-232`）。 |
| — | 背景模糊 | 整张目标纹理复制一份，在 ¼ 分辨率上做两遍可分离模糊（`:339-369`，`:976-1017`）。`backdropBlur` 的数值只当开关用（`> 0.001`），不控制半径。开启 `separateOutput` 或 `publishOverlay` 时，或目标纹理没有 `COPY_SRC` 时，背景模糊被禁用（`:925-930`）。 |
| — | 图标 | 不是位图也不是字形，而是 `icons.ts` 里 38 个手写的 14×14 网格折线（`icons.ts:3-41`，`:47-63`），以 kind 4 胶囊绘制。圆形是多边形近似（`sun` 是八边形，`:394-403`）。 |
| — | 裁剪 | 只有硬件 scissor，按批设置（`:1125-1147`）。嵌套裁剪在布局阶段用矩形求交（`layout.ts:243`）。没有圆角裁剪，也没有遮罩。 |
| — | 透明度 | 不透明度乘进每个颜色的 alpha，并按层级相乘继承（`:437-439`，`ui-tree.ts:273`）。没有组透明度，也没有离屏层。 |

### 1.3 实际质量问题（重设计要解决的"糊"和"不精致"）

1. **边缘发糊。** AA 计算为 `aa = max(fwidth(box_d), 0.5/uiScale)`，再用 `smoothstep(-aa, aa, d)`（`:208`，`:281`），斜坡约 2 个物理像素。1px 边框会被抹到约 3px（`:318`）。盒子、边框、线段和图片的矩形都不做像素对齐，只有文字基线和光标做了（`snapPx` `:456`，`:727-743`，`:769-773`），flex 算出的小数坐标会让模糊更严重。
2. **字形纹素与像素不是 1:1。** 字形按 `s` 对齐，但视口映射用的是 `vw/round(vw/s)`（`:918-921`），两者在小数缩放下不一致。再加上双线性采样，文字会被轻微重采样。
3. **没有字距，没有亚像素定位，没有 shaping。** 笔位逐字取整（`:742`）。FreeType 的 advance 取整到整像素（`font_rasterizer.cpp:114`）。没有调用 `FT_Get_Kerning`，HarfBuzz 被关闭（`native/CMakeLists.txt:36`）。按码点迭代（`:733`）。
4. **折线接头重复混合。** 相邻胶囊各自合成，接头处覆盖率叠加两次（`:655-669`），半透明图标和连线的顶点处会出现暗点。
5. **图标笔画细且软。** 线宽约 1.0–1.2 逻辑 px（`icons.ts:56`，`:60`），AA 斜坡固定 1.3px（`ui-renderer.ts:219`），也没有细线补偿，在 uiScale=1 下发灰。
6. **阴影是假阴影**（见 §1.2），而且裁剪容器自己的阴影会被自己的 scissor 剪掉（`:569`）。
7. **背景模糊采样错位。** `screen_uv` 相对视图计算（`:132-135`），背景却是整张目标纹理的拷贝（`:980`，`:1004`），视口不是全屏时两者错位。
8. **gamma 不一致。** 只有 `*-srgb` 和 `rgba16float` 目标会先解码再混合（`:859`，`:869`）。窗口交换链配置成 `rgba8unorm`（`packages/render/src/extract/render-plugin.ts:236`），所以窗口 HUD 在 gamma 空间混合，世界空间 UI 在线性空间混合，同一段文字在两处粗细不同。
9. **HiDPI 未接入。** OS 窗口的 `scaleFactor`（`host-desktop/src/desktop-host.ts:143`，`:331`）和 `PresentationTarget.scaleFactor`（`core/src/plugin.ts:31`）在 `packages/ui` 里从未被读取。uiScale 只是用户选项，默认 1.0，范围 0.75–1.75（`editor-workbench.ts:4833-4836`）。
10. **每帧分配和整帧重做：**
    - 每帧重新布局（`:457-460`）。
    - 实例数据先写进 `number[]`，再复制成新的 `Float32Array`（`:464`，`:784`）。
    - 每帧重新创建 bind group、纹理视图和恰好等大的实例缓冲（`:933-935`，`:1038-1123`）。
    - 斜线按包围盒整块光栅化（`:107-112`）。
11. **文字度量不一致。** 布局按写死的 `ceil(fontSize·1.35)` 行高测量（`glyph-atlas.ts:430`），渲染却遵守 `style.lineHeight`（`ui-renderer.ts:703`）。基线只取主字体 'H' 的度量（`:711-713`），CJK 和拉丁文混排会错位。
12. **写死的上限：**
    - 图集 2048²。
    - 缩放范围 0.5–2.5（`:917`）。
    - 字号下限 6px，FreeType 侧限 6–128px（`font_rasterizer.cpp:57`）。
    - 图集和图片都没有 mipmap（`glyph-atlas.ts:450-455`），世界空间 UI 缩小时会走样。

### 1.4 可复用度

保留以下部分：存储缓冲实例化与顶点拉取、预乘输出、SDF 辅助函数（`:150-201`）、overlay、composite 与背景模糊在 Render Graph 里的接线（`:947-1228`），以及按格式缓存管线（`:858-903`）。

必须重写以下部分：

- `buildUiInstances`（`:442-785`）把布局、交互态、文字排版和绘制混在一起。
- AA 宽度和像素对齐。
- 逐角圆角，内、外、居中三种边框。
- 真实的阴影。
- 折线（接合、贝塞尔）。
- 圆角裁剪。
- 材质球和 topHighlight 移出核心着色器。
- 复用缓冲，消除每帧分配。
- 接入 DPI。

---

## 2. 布局与树：`layout.ts`、`ui-tree.ts`

| 能力 | 现状 |
|---|---|
| 节点模型 | `UiNode` 的 kind 为 `box`、`text`、`image`、`button`、`input`（`ui-tree.ts:13`，`:113-142`）。字符串 `id` 由调用方保证唯一，不校验，重复时 `#byId` 直接覆盖（`:292`）。没有 pointer enter/leave，节点上也没有键盘回调。 |
| 样式 | `UiStyle`（`:43-75`）把布局、颜色、边框、阴影、`backdropBlur`、`materialSphere`、字体和光标放在同一层。颜色是 sRGB 0..1 元组（`:11`）。 |
| Flex | 单行 flexbox（`layout.ts:228-547`）：row 或 column，grow 和 shrink 带 min/max 冻结迭代（`:354-392`），justify、align、alignSelf，支持百分比，支持 gap、padding、margin。没有 wrap、align-content、baseline、auto margin、aspect-ratio、order 和 grid，也没有 min-content 自动下限（子项可以被压到 0）。 |
| 文字测量 | 叶子节点挂 `measure` 回调（`ui-tree.ts:242-250`），但**忽略可用宽度**，所以无法换行。测量器是 `GlyphAtlas.measureText`（`glyph-atlas.ts:421-444`），只累加 advance。回退测量器 `defaultMeasureText` 用 0.6em 或 1.0em 估算（`ui-tree.ts:169-181`），和图集测量结果不一致。 |
| 换行 / 省略号 | **都没有**，只认显式 `\n`（`ui-renderer.ts:714`）。Workbench 自己按字符数估算宽度来折行（`wrapTooltipLines` `editor-workbench.ts:811-838`，`wrapToastMessage` `:769`）。 |
| 滚动 | `scrollOffset` 只平移 flow 子节点，不平移绝对定位子节点（`layout.ts:466-470`）。布局**不输出内容尺寸**（`ComputedLayout` `:68-80`），调用方只能猜。例如 Inspector 的内容高度按 `120 + sections×105` 估算（`editor-workbench.ts:3923-3926`）。滚动条只在 widgets 里实现：只有竖向，没有惯性，点击轨道无效（`widgets.ts:232-322`）。 |
| 绝对定位 | 相对父节点 border box 定位，左右或上下成对设置时拉伸（`layout.ts:480-532`）。 |
| z 序 / 弹层 | `zIndex` 向子节点继承，全树拍平后排序（`ui-tree.ts:274`，`:302`），没有 stacking context。**没有 portal 或弹层层**：菜单、命令面板、设置弹窗、错误条和 tooltip 都是手动挂到根节点上的（`editor-workbench.ts:4637-4647`）。 |
| 裁剪 | 矩形求交（`layout.ts:117-129`，`:243`）。clipRect 会继承，所以嵌在裁剪容器里的弹层也会被剪掉。 |
| 重建方式 | 名义上是保留式树，实际上整树重建：`state.dirty` 置位时重建，另外**每 15 帧无条件重建一次**（`editor-workbench.ts:4812`）。`rebuildEditorUi` 是一个约 3,470 行的闭包（`:1180-4652`），代码里有 104 处 `dirty = true`。每帧都重新布局，且固有尺寸测量不做缓存（`layout.ts:132-213`），深树开销按层数放大。 |

**复用判断：** `layout.ts` 的求解核心保留，在此基础上扩展：测量回调接收可用宽度、输出内容尺寸、wrap、auto margin、min-content，并加缓存和增量布局。`ui-tree.ts` 重写，只保留 z 排序的思路、带裁剪的 `hitTest`（`:330-339`）和 tooltip 命中逻辑。

---

## 3. 交互 `interaction.ts`

| 能力 | 现状 |
|---|---|
| 悬停 | 只有一个 `hoveredId`，每个指针事件都重新计算（`:270-279`）。没有过渡动画，也没有 enter/leave 事件。 |
| 按下 | 只有挂了 onClick、onRightClick、onDrag 或 onPointerUp 的节点才进入 active（`:289-294`）。 |
| 光标形状 | 取 `style.cursor`，否则用默认值（`:39-45`），经 `hostInput.setCursor` 下发（`:165-169`）。GLFW 把 grab 和 grabbing 都映射成 resize-all（`window_glfw.cpp:602-615`）。 |
| 焦点 | input 和 button 默认可聚焦（`ui-tree.ts:198-202`）。Tab 按**绘制顺序**而不是文档顺序循环（`:374-387`）。**焦点环从来不可见**：`focusBorderColor` 只在 `ui-renderer.ts:554` 被读取，没有任何控件设置它。 |
| 键盘导航 | 除输入框内的光标移动外没有方向键导航。Enter 或 Space 在按钮上合成一次点击（`:427-437`）。 |
| 快捷键 | 全局只有一张 `Map<combo, handler>`（`:71`，`:78-83`），重复注册会静默覆盖。组合键按 `event.key` 格式化，所以必须同时注册 `Ctrl+=` 和 `Ctrl++`（`editor-workbench.ts:5016-5017`）。没有作用域，没有和弦，没有 Mac Cmd 映射。输入框聚焦时按 Ctrl+Z，触发的是场景撤销。 |
| 拖拽 | 按下时隐式捕获（`:308-315`）。**没有阈值**，第一次移动就触发 onDrag（`:209-227`）。没有拖放负载、落点或预览。GLFW 的文件拖放回调已经产出 `droppedFiles`（`window_glfw.cpp:589-600`），但 UI 收不到。忽略 `pointerId`。 |
| 指针捕获 | 有：松开时仍在被捕获节点上才算点击（`:243-264`）。`buttons===0` 时释放捕获（`:202-205`）。 |
| 文本输入 | 只有一个光标，聚焦时放到末尾，点击不能定位光标（`:187`）。支持 Backspace、Delete、←、→、Home、End，Enter 提交（`:443-482`）。按 UTF-16 码元切片，会切断代理对（`:446`）。**没有选区，没有剪贴板，没有文本撤销，不能多行**。`HostInput.readClipboard` 和 `writeClipboard` 已经存在（`core/src/input.ts:101-104`），桌面端也实现了（`desktop-host.ts:445-451`），但 UI 从未调用。 |
| IME | 控制器有 start、update、commit、cancel 状态机，预编辑文本内联显示（`:103-110`，`:504-535`）。`syncIme` 上报的是**整个输入框的矩形**，不是光标位置（`:113-132`），绘制光标时也忽略预编辑宽度（`ui-renderer.ts:760-781`）。浏览器宿主能产出完整的 composition 事件（`host-browser/src/input-bridge.ts:197-208`）。**原生 GLFW 只注册了 `glfwSetCharCallback`**（`window_glfw.cpp:765`），只能收到已提交的字符。X11 下自建 XIC，样式为 `XIMPreeditNothing`，只能定位候选窗（`:1070-1107`）。Wayland、Win32、Cocoa 下没有 IME 代码。 |
| 滚轮 / 双击 | 滚轮只交给最上层挂了 onWheel 的节点，不冒泡（`:359-372`）。控制器没有双击，Workbench 自己用 340ms 窗口检测标题栏双击（`editor-workbench.ts:1708-1717`）。 |

**复用判断：** 重写。保留捕获和点击状态机、IME 状态机骨架和组合键格式化。新增：

- 文本编辑模型：选区、字素簇、剪贴板、撤销，IME 按光标矩形上报。
- 拖拽阈值和拖放负载。
- 事件冒泡。
- 焦点作用域，按树序做 Tab 导航，焦点环可见。
- 点击计数。
- 带作用域的快捷键。

> 文档漂移：ADR-0057 写的是 SDL3，还专门否决了 GLFW，理由正是"缺乏中文 IME 组合事件"，但实际代码用的是 GLFW（`host-desktop/native/src/window_glfw.cpp`）。重设计如果要原生 IME 预编辑，要么换回 SDL3，要么自己实现平台 IME。

---

## 4. Dock、控件、图标、主题、字形图集

| 文件 | 现状 | 复用 |
|---|---|---|
| `dock.ts` | 二叉 split 树加 tabs 叶子（`:18-35`），全部不可变操作：`setDockSplitRatio`、`setDockActiveTab`、`closeDockTab`、`moveDockTab`，后者支持 5 个落区（`:50-142`）。**Workbench 只用了 `buildDockUi` 和 `setDockActiveTab`**（`editor-workbench.ts:33`），所以没有拖 tab 重新停靠，没有浮动窗口，没有可关闭的 tab。布局靠手算矩形加绝对定位（`:162-232`）。比例限制在 0.1–0.9，没有像素下限。分隔条命中区只有 2px（`theme.ts:98`）。tab 溢出直接裁掉。**不持久化。** | 模型保留，视图重写 |
| `widgets.ts` | 全是无状态构建函数，状态都在 `GpuEditorState` 里：`buildMenuBar`（`:25-229`，下拉框的 x 坐标按 `label.length×6+16` 估算）、`buildScrollView`、`buildTreeView`（定高虚拟化；展开要点已选中的行，`:477-479`）、`buildCollapsibleSection`、`buildDragNumber`（**只能拖动，不能点进去输入**，`:660-805`）、`buildVec3Field`、`buildCheckbox`、`buildProfilerBar`。**缺：** 文本框、下拉框、滑条、颜色选择器、单选、开关、右键菜单、对话框、toast、表格、资产网格。 | 重写，视觉可作参考 |
| `icons.ts` | 1025 行，用 `switch` 手写 38 个折线图标（见 §1.2），没有填充。 | 换掉机制，改用 SVG→SDF/MSDF 或图标字体。坐标数据可机械转换，但不值得 |
| `theme.ts` | 32 个颜色 token，4 档字号（10、11、12、14），3 档圆角（3、4、6），`rowHeight` 19，`headerHeight` 23，`splitterSize` 2（`:8-99`）。亮色主题是对暗色主题的展开覆盖，状态色和轴色沿用暗色（`:102-130`）。**缺：** 间距、行高、字重、阴影层级、动效 token。主题靠 `theme.name === "icicle-dark"` 判断（`editor-workbench.ts:2376`）。各文件里还有大量硬编码：editor-workbench 约 20 个颜色字面量，`borderRadius:` 字面量 45 处，`fontSizeSm - 0.5` 这类偏移 22 处。 | 结构保留并扩展；数值按 #640 的 OKLCH 方案重算 |
| `glyph-atlas.ts` | `r8unorm`，固定 2048²，单游标 shelf 打包（`:327-394`），不增长，不淘汰。**图集满了以后字形不入缓存，每次调用都重新光栅化，并且渲染成不可见**（`:415-417`，`ui-renderer.ts:213`）。任何改动都整张上传 4 MiB（`:459-466`）。缓存键为 `family:weight:codePoint:px`，family 只有 sans 和 mono，weight 只有 normal、semibold、bold（`core/src/input.ts:18-19`），原生端还把 semibold 并入 bold（`font_rasterizer.cpp:59`）。度量全是整数，没有字距、line gap、x-height。光栅器顺序：注入的原生光栅器 → OffscreenCanvas → ASCII 5×7 → 哈希豆腐块（`:477-500`）。没有 emoji（单通道）。CJK 一律用 SC 字形（`font_rasterizer.cpp:313`）。 | 重写：skyline 打包、多页、LRU、脏矩形上传、亚像素、字体级度量。保留注入接口和 5×7 测试回退 |
| `raycast-ui.ts` | 射线到 UI 面板 UV 的纯数学，有测试。 | 保留 |
| `editor-undo.ts` | 命令栈，上限 128，按 `mergeKey` 合并（`:44-58`）。**缺陷：** 合并没有拖拽结束边界，键又按实体和轴固定（`gizmo-move-${e}-${axis}`，`editor-workbench.ts:2295`），同一轴上前后两次独立拖拽会合并成一条撤销记录。 | ADR-0020 要求撤销 = 客户端保存 `world.apply` 的逆操作，所以要改成存逆操作，并加 begin/end 事务边界 |

---

## 5. Panel 与功能清单（真实 vs 占位）

### 5.1 外壳

- 默认 Dock 由 `createDefaultEditorDock` 构建（`editor-workbench.ts:482-613`）：
  - 根节点横向分割，比例 0.775。
  - 左侧再纵向分割，比例 0.72：上半是 Hierarchy（0.21）和 Scene/Game；下半是一组 tab：Project、Console、Animation、VFX Graph。
  - 右侧是 Inspector 和 Material。
- 所有 Panel 都在 `rebuildEditorUi` 里的 `renderPanel(tabId, rect)` 中，用一条 if 链生成（`:1926-4073`）。

| Panel / 部件 | 位置 | 内容与操作 | 数据 |
|---|---|---|---|
| 顶栏（30px） | `:1516-1923` | 品牌名、菜单、撤销/重做、居中的 Play/Pause/Step、命令面板、设置、Zen、窗口最小化/最大化/关闭（`HostWindowControls`）。拖动标题栏移动窗口，双击最大化。 | 真实 |
| 菜单 | `:1320-1510` | File：New Entity、Reset Layout。Edit：Undo、Redo、Delete、Settings。GameObject：Create Empty、Reset Transform。Window：切换 tab、Zen。**没有 Save、Open、Import。** | 真实动作 |
| Hierarchy | `:1928-2121`，数据来自 `collectEntityTreeItems` `:720-767` | 新建按钮、搜索框、All/Camera/Mesh 过滤、树。标签取 SceneId，没有 SceneId 时显示 `Camera #n` 等。 | 真实（World）。`expanded: true` 写死（`:753`），不能折叠；不能重命名、改父子、拖放、多选，没有右键菜单 |
| Scene 视口 | `:2124-2851` | dock 主体透明，3D 画面从下方透出，靠 `RenderViews.setViewportRect` 设置视口（`:787-807`）。包含相机交互面、gizmo、工具条（Persp、View Mode 循环、Gizmos、QWER、相机速度、FPS）、Stat FPS HUD（`host.now` 时间差）和坐标轴指示。 | 真实 |
| Game 视口 | 同一分支，tab `game` | 不加任何叠加层，只清掉 View Override。Scene 和 Game 共用同一个 Window View，不能同时显示。 | 真实 |
| **Project** | `:2854-3125` | 左侧文件夹（按扩展名过滤，"scenes" 还会匹配 `.hdr`），面包屑，网格。点击只写一行日志，`.imaterial` 会切到 Material tab。 | **占位**：`assetLabels` 默认值写死在 `:1092-1101`，CLI 也不传这个参数，见下方代码 |
| Console | `:3128-3205` | Clear 按钮，显示 `state.logs` 最后 10 条（上限 60，`logMsg` `:1118-1122`）。 | 半真：只有编辑器自己写的消息，**没接 `log.read`** |
| Animation 时间轴 | `:3208-3244`，`editor-timeline.ts:106-411` | 播放、停止、打关键帧、拖动时间线，最多显示 6 条轨道。只记录 translation 和 scale，线性插值。 | 真实但只在内存里：不录 rotation，不能删除或移动关键帧，不持久化，不是 Animation Clip 资产 |
| **VFX Graph** | `:3247-3256`，`editor-vfx-graph.ts` | 5 个节点卡片加贝塞尔连线，节点可拖动，参数可拖改。 | **占位**：`createDefaultVfxGraph` 写死（`editor-vfx-graph.ts:27-79`），编辑结果不作用于任何对象 |
| **Material** | `:3259-3268`，`editor-material.ts` | 材质球预览、Shading Model 切换、Albedo、Metallic、Roughness。 | **占位**：全局只有一个假材质 `pbr_hero.imaterial`（`editor-material.ts:18-27`），不绑定任何 MeshRenderer 或资产 |
| Inspector | `:3271-4073` | 详见下方 §5.2。 | 混合 |
| 设置弹窗 | `:4205-4299`，`editor-settings.ts:350-1039` | 外观（主题、缩放、tooltip 延迟、重置布局）、渲染（超分后端、质量、锐化、着色模式）、Scene View、快捷键列表。 | 真实接线；快捷键列表是静态文本（`editor-settings.ts:194-236`），不持久化 |
| 命令面板 | `:4302-4491` | 6 个固定动作，**没有搜索框**。 | 真实动作，静态列表 |
| 错误 toast、tooltip、状态栏、缩放手柄、Zen | `:4494-4625`，`:841-985`，`:4129-4196`，`:4076-4104` | 状态栏的 "N Objects" 跟着 Hierarchy 的过滤条件变。 | 真实 / 静态文案 |

Project 面板默认资产列表（`editor-workbench.ts:1092-1101`）：

```ts
const assetLabels = options.assetLabels ?? [
  "scenes/main.iscene", "models/citadel.glb", "materials/pbr_hero.imaterial",
  "materials/obsidian.imaterial", "vfx/campfire.ivfx", "vfx/explosion.ivfx",
  "vfx/magic_portal.ivfx", "vfx/weather_snow.ivfx",
];
```

### 5.2 Inspector：哪些真、哪些假

- **真实：**
  - Transform 的 Position、Rotation（以欧拉角显示）、Scale，都经过 `mutateTransformUndoable`。
  - Visible 复选框，直接写 `Visibility`（`:3666-3669`）。
  - Camera 的 FOV 和 Near，直接写 `Projection`（`:3713-3738`）。没有 Far，没有 path、order 和投影类型。
  - Add Component：**写死的 4 项**（Transform、MeshRenderer、Camera+Projection、Visibility，`:3746-3812`），不是对已注册组件的反射，也没有移除组件的入口。
- **硬编码：**
  - 标题 `` `${isCam ? "Camera" : isMesh ? "Mesh" : "Object"} #${sel}` ``（`:3377`）不用 SceneId，和 Hierarchy 不一致。
  - `` `Tag  ${isCam ? "MainCamera" : "Untagged"}` ``（`:3456`）。
  - `"Layer  Default"`（`:3466`）。
  - Mesh 行显示 `` `MeshAsset #${sel}` ``，用的是实体 id 而不是网格句柄（`:3641`）。
  - Material 行和底部预览显示的都是全局假材质（`:3647-3656`，`:3944-4070`）。

### 5.3 功能

| 功能 | 现状 |
|---|---|
| 选择 | 只能单选（`state.selectedEntity`）。进入 Play 时按 SceneId 重新映射（`pie-session.ts:76-83`，`:259`），停止时按实体 id 恢复。**没有选中高亮**（`render.set_highlight` 已存在但没用）。 |
| Gizmo | `editor-gizmo.ts:151-807`，用 UI 树的矢量笔画绘制，用隐形按钮做命中。<br>• 平移：轴向加平面。<br>• 旋转：48 段圆环。<br>• 缩放：轴向加统一。<br>只有世界空间，没有吸附和 pivot 选项，屏幕上固定 82px。**缺陷：** 缩放沿世界轴绘制，却写进局部 scale，物体旋转后方向就错了（`editor-workbench.ts:2298-2306`）。 |
| 拾取 | CPU 射线对局部 AABB 求交（`editor-picking.ts:197-262`），只能拾取 MeshRenderer，移动小于 4px 才算点击。 |
| 撤销/重做 | 覆盖新建实体和所有 Transform 修改。**不覆盖**删除、加组件、Visible、FOV/Near、时间轴、材质和 VFX。Play 期间禁用。还有 §4 提到的合并缺陷。 |
| PIE | 双 App：进入 Play 时 `captureEditorScene` 抓场景，新建 `mode:"play"` 的 App，再 `loadScene`；停止时 dispose 这个 App，并把呈现目标重绑回 editApp（`pie-session.ts:202-336`）。 |
| Scene 相机 / 飞行 | 独立位姿，经 View Override 生效，不写 World。右键加 WASD/QE 飞行，中键平移，滚轮推拉；F 键对焦时偏移固定，不考虑物体大小（`editor-workbench.ts:4945-4967`）。 |
| 存 / 开场景 | **没有。** 只能在外部用 `--http` 调用 `scene.save`。 |
| 拖放 | **没有**（资产拖进场景、改父子、tab 重新停靠、OS 文件拖入都没有）。 |
| 快捷键 | 在 `:4973-5069` 注册：Q/W/E/R、F、Ctrl+N、Ctrl+Z、Ctrl+Y、Ctrl+Shift+Z、Ctrl+=/+/-/0、Ctrl+K、Ctrl+,、F11、Ctrl+Shift+H、F5、Escape、Delete。没有 Ctrl+S。 |
| 设置持久化 | **没有**：所有设置都在 `GpuEditorState` 里，退出即丢失。 |
| 主题 / 缩放 / 超分 / View Mode | 都是真实的。工具条只循环前 4 种 View Mode；设置弹窗里列的 4 种和它不同（设置里没有 lighting，工具条里没有 normals）。`depth`、`clusters`、`lod` 等模式都没有入口。 |
| 截图 | Editor 内没有。 |

### 5.4 架构形状

- `createGpuEditorPlugin`（`editor-workbench.ts:1089-5075`）是一个约 4,000 行的闭包。核心 `rebuildEditorUi` 每次生成整棵 `UiNode` 树，事件处理里直接改 `GpuEditorState`（约 60 个字段混在一起，`:140-204`）。
- 每帧逻辑在 PostUpdate 的 `editorSyncSystem` 里（`:4657-4816`）。Edit App 和 Play App 各装一份 Plugin，状态经 `sharedState` 共享，App 切换时靠一个 `WeakMap<World, rebuild>` 强制重建（`:209-214`）。
- 重复代码多：
  - 找主 3D View 的逻辑写了 4 遍（`:2129`，`:2224`，`:4199`，`:4710`）。
  - 物理尺寸换算逻辑尺寸写了 3 遍。
  - 应用超分写了 3 遍。
  - 撤销/重做处理写了 3 遍。
  - Zen 切换写了 4 遍。
  - `logMsg` 和 `pushLog` 各写了一份。
- 死代码：`state.viewportRect` 写了从不读，`emissive` 没有界面，`moveDockTab` 没被用，树的 `onToggleExpand` 没有接上。

---

## 6. 绕开 Inspection Protocol 的全部位置（ADR-0020）

**约束本身：** ADR-0020 规定 Editor 只能 import `core` 的协议客户端子路径，"绝不直接 import 引擎内部或持有 World"。Editor 缺什么能力，先在拥有数据的 Plugin 里加 Inspection Method。GLOSSARY 对 "Editor" 的定义也是"只通过 Inspection Protocol 和 Host Method 操作 App"（`GLOSSARY.md:297-299`）。ADR-0027 规定视口、高亮和 gizmo 都是渲染侧状态，经 `render.*` 设置。

**现状：** `editor-workbench.ts` 从 `@icicle-engine/core` import 了 `World`、`world`、`definePlugin`、`defineSystem`、`saveScene`、`Transform`、`ChildOf`、`SceneId`，又从 `@icicle-engine/render` import 了 `RenderViews`、`Camera`、`Projection`、`MeshRenderer`、`Visibility`（`:1-32`）。`editor-picking.ts` 还 import 了 `MeshExtract` 和 `RenderHidden`（`:1-16`）。`pie-session.ts` import 了 `createApp`、`loadScene`、`Renderer`（`:1-15`）。Editor 唯一用到协议的地方，是 desktop driver 应用 CLI 超分参数（`host-desktop/src/desktop-driver.ts:220`）。

直接访问的调用次数按 grep 统计：

- `editor-workbench.ts`：`w.get` 22、`w.insert` 12、`w.resource` 11、`w.alive` 11、`w.roots` 3、`w.spawn` 2、`w.despawn` 2、`w.children` 2、`w.insertResource` 1。
- `editor-picking.ts`：9 处。
- `pie-session.ts`：`*.world` 22 处。

下表把这些调用按功能归并成**约 41 个绕行点，分 10 组**。"协议"列里，✓ 表示已有可替代的方法，✗ 表示缺失。

| # | 功能组 | 绕行点（file:line） | 点数 | 对应 Inspection Method |
|---|---|---|---|---|
| 1 | **宿主结构：Editor 是 App 内的 Plugin** | ① `createGpuEditorPlugin` 用 `definePlugin`，`editorSyncSystem` 用 `defineSystem({on: PostUpdate, params: {w: world()}})`（WB `:1089`，`:4657-4660`）<br>② 编辑器状态存成 World 里的 `GpuEditorStateResource`（`:206`，`:4930`），外加 `WeakMap<World>` 重建钩子（`:209-214`）<br>③ `ensureEditorHudCamera` **往被编辑的 World 里 spawn 一个带 SceneId 的实体**（`:451-459`；调用处 `:4664`，pie `:244`，`:377`），破坏 ADR-0027 的"Edit Mode 下 Step 不改 World Hash"，只好由 `captureEditorScene` 再把它剔掉（`:466`）<br>④ 直接读 `UiRuntime` 资源取 controller 和 atlas（`:1300`，`:4720`，`:4933`，`:4969`；pie `:141`）<br>⑤ `onSpawnEntity` 选项把 `World` 交给调用方（`:128`） | 5 | ✗ 不是缺一个方法的问题，而是边界问题：Editor 要移到 App 外面，UI 作为客户端侧叠加层，不能占用实体（缺：**不占实体的编辑器叠加层**） |
| 2 | Hierarchy 读取 | `collectEntityTreeItems` 遍历 `roots`、`children`，读 SceneId、Camera、MeshRenderer（`:720-767`）；状态栏计数由它派生 | 1 | ✓ `world.hierarchy`（顺序）+ `world.query` / `world.get_components`；变化用 `world.changes` / `rpc.subscribe` |
| 3 | 选择与拾取 | ① `pickSceneEntity` 读 `MeshExtract`、`RenderHidden`、`Visibility`、`Transform`、`MeshRenderer` 并遍历层级（picking `:197-262`）<br>② `worldMatrixOfEntity` 沿 ChildOf 链自己合成矩阵（picking `:26-40`）<br>③ gizmo 取选中物体的世界位置（WB `:2264-2268`）<br>④ PIE 选择按 SceneId 重映射（pie `:76-83`，`:214-215`，`:260`，`:282`，`:321`） | 4 | ✓ `render.pick`（GPU 像素拾取，返回 Entity 和 Scene Id）；✓ `world.get_components` 读 `icicle.GlobalTransform`（derived，`core/src/transform.ts:24`）或 `render.bounds`；✓ `EntityRef` 接受字符串 SceneId（`protocol-client.ts:558`）；✓ 选中高亮 `render.set_highlight`（未使用） |
| 4 | Transform 编辑 | ① `mutateTransformUndoable` 用 `w.get` / `w.insert` 读写 Transform（`:1221-1247`）<br>② gizmo 平移、缩放、旋转三条写入路径（`:2280`，`:2337`，`:2355`）<br>③ `worldDeltaToParentLocal` / `worldAxisToParentLocal` 读 ChildOf 和父矩阵（`:339-392`）<br>④ Inspector 读 Transform，Reset 写 Transform（`:3411`，`:3479-3561`） | 4 | ✓ `world.mutate_components`（拖拽时每帧合并一次，ADR-0020）；✓ `world.apply` 返回逆操作，直接充当撤销记录（替代 `EditorUndoStack` 的闭包式撤销）；父矩阵 ✓ GlobalTransform |
| 5 | 实体增删 | ① `spawnNewEntity` 调 `w.spawn`，撤销时 `w.despawn`（`:1140-1166`）<br>② `deleteSelectedEntity` 调 `w.despawn`，不可撤销（`:1169-1178`） | 2 | ✓ `world.spawn_entity` / `world.despawn_entity` / `world.apply`（逆操作可撤销删除）；✓ `world.duplicate` |
| 6 | 组件读写（Inspector） | ① 读 Camera、Projection、MeshRenderer（`:3300-3302`）<br>② Visibility 的读和写（`:3666-3668`）<br>③ 写 Projection 的 fovY 和 near（`:3714`，`:3735`）<br>④ Add Component 四项（`:3762`，`:3777`，`:3792-3793`，`:3808`）<br>⑤ 组件列表写死，没有反射 | 5 | ✓ `world.get_components` / `world.insert_components` / `world.mutate_components` / `world.remove_components`；✓ `registry.schema` / `scene.schema` 可驱动通用 Inspector；✓ `scene.copy_components` / `paste_components` |
| 7 | 时间轴 | ① `applyTimelineToWorld` 每帧直接写 Transform（`:1103-1116`，调用处 `:3220`，`:3232`，`:4685`）<br>② 打关键帧时读 Transform（`:3237`）<br>③ `canKey` 判定（`:3211`） | 3 | ✓ `world.mutate_components`；更对的做法是 ✓ `animation.preview` / `animation.clip_keys`，因为预览属于渲染侧，不写 World（ADR-0033）。Clip 编辑走 ✓ `asset.write` |
| 8 | 视口、相机、渲染设置（直接调 `RenderViews`） | ① `setOverride` / `hasOverride`（`:417-448`）<br>② `collectWindowCameras` / `resetSceneCameraFromWorld` 读 Camera、Projection 和矩阵（`:256-280`，`:395-410`）<br>③ `views.setViewportRect`（`:806`）<br>④ `views.views.find` 取 CameraView（`:2129`，`:2224`，`:4199`，`:4710`）<br>⑤ `views.setMode`（`:2535`，`:4274`；pie `:89`）<br>⑥ `views.setUpscaling`（`:1256-1259`；pie `:93-99`）<br>⑦ `views.upscalingSetting` 读请求的配置（`:224`）<br>⑧ 窗口尺寸 `views.targets.windows` / `views.windows`（`:4694`，`:4830`） | 8 | ✓ `render.set_view_override`；✓ `render.view_info`（views 的 view/projection 矩阵、viewport、renderSize、upscaler，以及 windows 的 size）；✓ `render.set_view_mode`；✓ `render.set_upscaling`；✗ **视口矩形**（没有设置 View viewport 的 `render.*` 方法）；✗ **请求态超分读取**（`view_info.upscaler` 只给解析后的结果） |
| 9 | PIE / App 生命周期 | ① 直接 `createApp`，edit 和 play 各一个（pie `:167`，`:226`）<br>② 直接调用 App 的 `start`、`step`、`redraw`、`dispose`（pie `:237-449`）<br>③ 用 `saveScene` 抓场景（WB `:466`），用 `loadScene` 载入（pie `:243`，`:376`）<br>④ 等 `assets.settled()`（pie `:245`，`:378`）<br>⑤ `rebindPresentationTarget` 读 `Renderer.session.device`，再 configure 呈现目标（pie `:109-118`）<br>⑥ `blurUiController`（pie `:140-146`）<br>另外：desktop driver 只把当前 active App 暴露成 `"main"`（`desktop-driver.ts:270-283`），**Play 期间 agent 访问不到 Edit App**，这违反"Editor 能做的 agent 都能做"。 | 6 | ✓ `host.create_app` / `host.dispose_app` / `host.rebuild_app` / `host.apps`（Host Method）；✓ `scene.save` / `scene.load`；✓ `app.pause` / `app.resume` / `app.step`；✓ `render.ready`；✗ **呈现目标重绑**（应由 Host 负责，不需要新的 Inspection Method，但要有 Host 侧的"把 Window 交给某个 App"接口） |
| 10 | 宿主直接访问 | ① `host.now` 计算帧时间（`:4665-4672`）<br>② `host.windowControls`，包括最小化、最大化、关闭、移动、缩放（`:4904`，`:4918`）<br>③ `host.presentationTargets` 取画布尺寸（`:4824`） | 3 | ✓ 帧统计用 `render.frame_stats` / `perf.read`；✗ **窗口控制**（没有对应的 Host Method）；③ 可以用 ✓ `render.view_info.windows` 替代 |

**有协议方法却没用的功能**（不算绕行，但重设计接上就能变成真数据）：

- Project：`asset.list`、`asset.info`、`render.thumbnail`。
- Console：`log.read`。
- Material：`asset.read`、`asset.write`、`asset.preview`、`render.shading_models`。
- VFX：`particles.preview`、`particles.stats`。
- 存盘：`scene.save`，写到 Project 文件。
- 选中高亮：`render.set_highlight`。
- gizmo：`render.debug_draw`（ADR-0027 指定 gizmo 用它画）。

**汇总：** 10 组约 41 处。各组点数为：宿主结构 5、Hierarchy 1、拾取 4、Transform 4、实体增删 2、组件 5、时间轴 3、视口/渲染 8、PIE 6、宿主 3。其中第 1 组（5 处）属于结构性问题；另有 5 项协议能力缺失：视口矩形、请求态超分读取、窗口控制 Host Method、呈现目标重绑、不占实体的叠加层。其余约 33 处都能一对一换成现有方法。

---

## 7. 无头截图的保真度

- **5×7 回退：** `ASCII_5X7` 表在 `glyph-atlas.ts:44-143`，缩放为 `max(1, round(fontSize/10))`，advance 为 6·scale（`:145-151`）。非 ASCII 字符画成哈希图案的豆腐块（`:189-214`）。
- **`nodeHost` 不注入光栅器**（`host-node/src/node-host.ts:66-128`），Node 里也没有 `OffscreenCanvas`，所以所有无头截图都走 5×7 和豆腐块。
- **注入接口：**
  - 类型为 `Host.rasterizeGlyph?: HostGlyphRasterizer`（`core/src/plugin.ts:99`），签名是 `(codePoint, fontSize /*物理 px*/, family?: "sans"|"mono", weight?) => HostRasterizedGlyph | undefined`（`core/src/input.ts:34-39`）。
  - `UiPlugin.start` 会把它交给 `new GlyphAtlas({rasterizer})`（`ui-plugin.ts:446`）。
  - 原生插件从 `@icicle-engine/host-desktop` 导出 `loadDesktopNativeAddon(customPath?)` / `tryLoadDesktopNativeAddon()`（`host-desktop/src/index.ts:19`，`:34`；`native-addon.ts:280-309`）。路径解析顺序：参数 → `ICICLE_DESKTOP_ADDON` → `native/build/icicle-desktop.node`。本 worktree 没有构建产物，主 checkout 里有。
  - C++ 绑定是 `fnRasterizeGlyph`（`addon.cpp:759-805`）。
  - 无头 Node 下最简单的接法：`{ ...nodeHost(), rasterizeGlyph: tryLoadDesktopNativeAddon()?.rasterizeGlyph }`。函数不依赖 `this`。
  - `icicle editor` 自己不需要任何字体接线：`createDesktopHost` 会转发 `addon.rasterizeGlyph`（`desktop-host.ts:404-410`）。
- **FreeType 光栅器**（`font_rasterizer.cpp`）：
  - FreeType 2.13.3 静态链接，关闭 HarfBuzz。
  - 5 个槽位：sansRegular、sansBold、mono、cjkRegular、cjkBold（`:356-360`）。
  - 加载标志 `FT_LOAD_RENDER | FT_LOAD_TARGET_LIGHT`（`:104`）：灰度 AA，没有 LCD 亚像素，没有字距。
  - 回退链见 `:62-79`。
  - 字体路径全部写死：Linux 在 `:319-348`（Debian/Ubuntu 布局，依次 Inter → Noto Sans → DejaVu → Liberation），Windows 在 `:275-296`，macOS 在 `:298-316`。
  - `isSafeTrustedFontFile` 只接受系统字体目录、1 KiB–64 MiB、不可被组或其他用户写的文件（`:183-218`），用户字体目录会被拒绝，也不走 fontconfig。
- **跨机器为什么不确定：**
  - 加载哪个字体，完全取决于哪个写死的文件存在。Fedora、Arch、NixOS 很可能一个都命中不了，这时 `available=false`，连桌面 Editor 也会退回 5×7。
  - 只装了 OTF 版 Inter 时，常规体能命中（`:321`），粗体却命中不了（`:327`），常规和粗体会混成两个家族。
  - macOS 的 SFNS 是可变字体，代码不设字重轴，粗体渲染成常规体。
  - **本机实测：** 没有 Inter 和 JetBrains Mono；命中的是 `NotoSans-Regular.ttf`、`DejaVuSansMono.ttf`、`NotoSansCJK-{Regular,Bold}.ttc`。
  - 现有测试只断言 `available` 为真且有抗锯齿（`native-addon.test.ts:184-209`）。
- **对重设计的含义：**
  1. 字体（Inter、等宽字体、CJK 子集或回退字体）要随仓库入库，由引擎按路径加载，不再依赖系统路径。
  2. 光栅器要能从字体文件或字节加载。现在的 C++ 接口只认内置路径列表，需要新增接口。
  3. 截图工具在 Node 下注入原生光栅器，并报告实际命中的字体（`getFontStatus` 已存在，`native-addon.ts:217-225`），作为截图元数据。

---

## 8. 会整片失效的测试

仓库里没有任何编辑器截图 golden 或快照：`test/golden/` 的 34 张图和 `examples/showcase/__golden__/` 都是 3D/2D 渲染图，`packages/ui` 也不用 `toMatchSnapshot`。UI 测试的像素断言都是在内存里对 `render.screenshot` 的结果取点。

**锁死现有结构的测试（11 个，约 2,800 行）：**

| 测试 | 锁定内容 |
|---|---|
| `test/gpu-editor.gpu.test.ts` 用例 1（`:72-1323`，约 1,250 行） | 83 次 `findLayout` 和 92 个节点 id（`insp-*`、`vp-*`、`editor-btn-*`、`editor-menubar-*`、`dock-tab-bottom-group-*`、`tb-center-transport`、`status-log-btn`……）；精确尺寸，例如 `vp-scene-toolbar` 高 25（`:536`）、`editor-menubar` 高 30（`:902`）；960×540 下各 Panel 的硬编码矩形，用于 native 和 FSR 的像素区域对比（`:894-897`）；中文 tooltip 文案（`:236`，`:987`）；主题名（`:1140-1142`）；还断言某些旧元素不存在（`:510-511`，`:818-821`）。 |
| `test/gpu-editor.gpu.test.ts` 用例 3（`:1358`） | menubar 高度 30，`editor-win-*` 窗口控件不存在。 |
| `packages/ui/src/dock.test.ts`（1 个） | 表头高 23（`:72`）和强调条几何（`:78-80`）。树操作部分（`:123-131`）可以拆出来保留。 |
| `editor-modules.test.ts` 的 gizmo 和 Timeline/VFX/Material 用例（2 个） | `gizmo-axis-*` 等 id、"金色"激活色（`:103`）、三角形数量（`:265`，`:269`），以及 `vfx-card-vfx-spawn`、`mat-model-icicle.toon@1`。 |
| `editor-settings.test.ts`（2 个） | 约 25 个 prop 的签名（`:210-243`）、各类 `editor-settings-*` id、快捷键文案（`:320`）。 |
| `widgets.test.ts` 的 treeView 用例（1 个） | 行高 18、行距 19、引导线偏移 23（`:611-646`）。 |
| `pie-session.gpu.test.ts` 的 3 个 UI 驱动用例（`:504`，`:599`，`:914`） | 点击 `hier-btn-spawn`、`vp-camera-surface`、`gizmo-axis-x`、`dock-tab-viewport-group-*`。背后测的是真实行为（新建、拾取、飞行、gizmo），换 id 后重写即可，不应删除。 |

**重设计后可保留的测试（约 33 个，前提是保留对应模块）：**

- `layout.test.ts`（6 个）
- `glyph-atlas.test.ts`（5 个）
- `interaction.test.ts`（4 个）
- `raycast-ui.test.ts`（2 个）
- `editor-picking.test.ts`（4 个）：拾取改走 `render.pick` 后，这一组可以退役
- `ui-renderer.gpu.test.ts`（8 个，像素都取自测试自建的树）
- 撤销栈用例
- `pie-session.gpu.test.ts` 中只测会话 API 的 3 个（`:207`，`:383`，`:887`）
- `gpu-editor.gpu.test.ts` 用例 2 和 4（headless 冒烟、GLFW 下的 PIE）
- `test/upscale-and-ui.gpu.test.ts`、`ui-upscale-example.gpu.test.ts`、`view-modes.test.ts`
- `test/package-graph.test.ts`：`ui: ["core","gpu","render"]`（`:12`），并禁止 solid-js、electron、dockview-core（`:138`）

**值得抽成公共测试工具的代码**（目前都是各文件内联复制）：

- `makeMockPresentationHost`（`pie-session.gpu.test.ts:150-205`）
- `session.tick` 加 `Host.input` 队列的帧驱动，以及点击辅助 `clickNode`（`gpu-editor.gpu.test.ts:148-193`）和 `pushClick`（`pie-session.gpu.test.ts:522`）
- 纯树驱动 `click(tree, id)`（`editor-settings.test.ts:261-290`）和 `dragId`（`editor-modules.test.ts:113-152`）
- `pixelAt`（`ui-renderer.gpu.test.ts:83`，在 `upscale-and-ui.gpu.test.ts:79` 重复了一份）和 `checkRegionIdentical`（`gpu-editor.gpu.test.ts:876`）
- `windowControls` mock（`gpu-editor.gpu.test.ts:86-100`）

---

## 9. 重设计起点：保留 / 重写 / 删除

| 模块 | 结论 | 理由 |
|---|---|---|
| `ui-renderer.ts` | **重写，挑部件保留** | 保留实例化骨架、预乘混合、SDF 辅助函数、Render Graph 接线和背景模糊管线。重写 AA 与像素对齐、逐角圆角、内/外边框、真阴影、折线与贝塞尔、圆角裁剪、缓冲复用和 DPI 接入；材质球和 topHighlight 移出核心 |
| `glyph-atlas.ts` | **重写** | 改成 skyline 打包、多页加 LRU、脏矩形上传、字体级度量与字距、亚像素定位；保留光栅器注入接口和 5×7 测试回退 |
| `font_rasterizer.cpp` | **改造** | 改为从入库的字体文件或字节加载，补字距和小数 advance，不再写死系统路径 |
| `layout.ts` | **保留并扩展** | 求解器正确且有测试；补换行测量、内容尺寸、wrap、min-content、缓存和增量布局 |
| `ui-tree.ts` | **重写** | 引入弹层/portal 层，节点 id 由框架生成或校验唯一，拆开样式与绘制字段，支持保留式增量更新 |
| `interaction.ts` | **重写** | 文本编辑模型、剪贴板、IME 按光标上报、拖放、冒泡、焦点作用域、焦点环、带作用域的快捷键 |
| `dock.ts` | **模型保留，视图重写** | 不可变的 split/tab 操作可以直接用；补拖 tab 停靠、浮动、持久化和像素下限 |
| `widgets.ts` | **重写** | 无状态、靠猜测的度量、不支持键盘；Inspector 需要的文本框、下拉框、颜色、资源引用等字段全都缺 |
| `icons.ts` | **删除，换机制** | 改用入库的 SVG 图标集，转成 SDF/MSDF 或图标字体 |
| `theme.ts` | **保留结构** | token 形状可用；按 #640 的 OKLCH 方案重算数值，补间距、字体、阴影层级和动效 token，用 mode 字段代替名字判断 |
| `raycast-ui.ts` | **保留** | 纯数学，有测试，与设计无关 |
| `editor-undo.ts` | **删除** | 改为保存 `world.apply` 的逆操作（ADR-0020），并加事务边界 |
| `editor-workbench.ts` | **删除重写** | 4,000 行闭包，约 41 个 World 绕行点，大量重复和硬编码 |
| `editor-picking.ts` | **删除** | 改用 `render.pick`，世界矩阵从 GlobalTransform 读 |
| `editor-gizmo.ts` | **重写** | 改用 `render.debug_draw` 加 `render.view_info`（ADR-0027）；补 local/world 切换和吸附，修缩放空间错误 |
| `editor-timeline.ts` | **重写** | 改为编辑 Animation Clip 资产，预览走 `animation.preview` |
| `editor-vfx-graph.ts` / `editor-material.ts` | **删除** | 纯占位；真实版本要接资产和 `particles.preview` / `render.shading_models` |
| `editor-settings.ts` | **重写** | 设置要持久化（参照 ADR-0048 的用户偏好），快捷键列表从注册表生成 |
| `pie-session.ts` | **重写** | 改用 Host Method（`host.create_app` / `dispose_app`）加 `scene.save` / `scene.load`；Edit App 在 Play 期间也要能被 agent 访问 |
| 宿主结构（Editor 作为 App 内的 Plugin） | **删除** | Editor 移出被编辑的 App：UI 跑在自己的上下文里，以客户端身份连 App；不再生成 HUD 相机实体 |
| 测试 | 锁结构的 11 个随重写删除；PIE、拾取、gizmo 的行为测试换新 id 重写；机制测试保留；抽出公共测试工具 | 见 §8 |

**需要先开协议票的缺口**（ADR-0020 要求"先协议方法，后界面"）：

1. 设置 View 视口矩形的 `render.*` 方法，或者把视口并进 `render.set_view_override`。
2. 窗口控制 Host Method：最小化、最大化、关闭、移动、缩放。
3. 读取请求态超分设置。
4. Host 侧把 Window 呈现交给某个 App。
5. 不占实体的编辑器 UI 叠加层，例如由客户端提交 UI 绘制列表，或 Host 级的叠加 Window。

前两项可以并入"重设计后 Editor 与 App 的边界"票一起裁定。
