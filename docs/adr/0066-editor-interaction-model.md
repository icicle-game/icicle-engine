# Editor 的交互模型：一套控件状态规则；Editor Command 带 When Clause 与 Keymap，Command Palette 兼作 Quick Pick；浮层、拖放、Tooltip、数值字段与选择各一套统一行为；撤销以手势为界，反馈先就地、再状态栏、最后才 Toast

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

ADR-0058 定了"每个动作都有名字""强调色可数""没有哑按钮"，ADR-0060 给了状态色与动效 Token，ADR-0061 列了外壳的命令与键并把"键位冲突与作用域"留给本文，ADR-0062 定了交互的**机制**（命中、冒泡、捕获、4 px 拖动阈值、拖放负载、焦点与焦点可见、Portal 与浮层栈、滚动、文本编辑模型），ADR-0063 定了文案（Command 标题、Tooltip 三行、Toast 形状）。本文定**用户看得见的行为规则**：每种状态长什么样、按什么键发生什么、浮层怎么开怎么关、拖到哪里会怎样、数值怎么拖、怎么选、怎么撤销、出了事在哪里告诉用户。凡 ADR-0062 已定的机制，本文只引用、不重复；本文需要而 ADR-0062 没有的机制列在文末"机制要求"。

数值是 Default Density 下的逻辑像素。新出现的时长与距离是交互 Token（见"交互 Token"），与 ADR-0060 的 `motion.*`、`delay.*` 同层，不属于 Theme。

## 控件状态

**一张状态表，所有控件照用。** 状态叠加的次序固定：底色 → 选中 → 悬停/按下叠加 → 拖放目标 → 校验 → 焦点环；不可用压过悬停与按下。

| 状态 | 规则 | Token |
|---|---|---|
| 静止 | 动作控件（按钮、下拉、分段、标签）画 `surface.control` 底或透明底（图标按钮、工具条按钮）；输入控件（文本框、数值字段、搜索框）画 `surface.input` 底加 1 px 内描边 | `surface.control`、`surface.input`、`border.default` |
| 悬停 | 动作控件把 `state.hover` 叠在当前底色上；输入控件不改底色，内描边换 `border.strong`（"动作控件亮底、输入控件亮边"） | `state.hover`、`border.strong` |
| 按下 | 叠 `state.press`；松开回到悬停 | `state.press` |
| 开启（开关、当前工具、单选的当前项） | 图标或文字换 `accent.base`，底叠 `state.press`；不用实心强调色底（ADR-0061 视口工具组同此）。Inspector 布尔字段的复选框是值、不是开关：勾用 `text.primary`，不换强调色（ADR-0065） | `accent.base`、`state.press` |
| 选中，焦点在所属 Panel 内 | 行或格画选中块（左右各内缩 `space.1`、`radius.sm`） | `selection.focused` |
| 选中，焦点不在所属 Panel 内 | 同上，换中性色 | `selection.unfocused` |
| 选中 + 悬停 | 选中块上再叠 `state.hover` | |
| Active Entity（Selection ≥ 2 时） | 选中块额外画 1 px 内描边 | `border.strong` |
| 焦点可见 | 独立控件画 2 px 外环、留 1 px 缝；紧贴滚动容器或相邻排列的行、格、标签画 2 px **内**环（外环会被裁或压到邻居）；菜单与 Quick Pick 里不画环，高亮项就是焦点 | `focus.ring`、`stroke.focus` |
| 文本框编辑中 | 不论输入方式都画焦点环（ADR-0062）；选区用 `selection.focused`，光标 1 px（至少 1 设备像素）`text.primary` | `focus.ring` |
| 不可用 | 文字与图标 `text.disabled`；保留底色与形状（布局读得出），不响应悬停与按下，光标不变；Tab 跳过，但菜单、工具条与列表里的方向键仍会停在它上面，以便读到原因 | `text.disabled` |
| 只读 | 值用 `text.secondary`，没有输入底与描边，可选中、可复制；与"不可用"不是一回事 | `text.secondary` |
| 拖放目标（接受） | `accent.muted` 底加 1 px `accent.base` 边（ADR-0061、ADR-0062） | `accent.muted`、`accent.base` |
| 拖动源 | 被拖的行或格内容降为 `text.tertiary`，直到落下或取消 | `text.tertiary` |
| 非法值 | 内描边换 `status.danger`；错误文字见"数值字段" | `status.danger` |
| 混合值（多选里不同） | 显示 `—`（U+2014），`text.tertiary`，不显示单位 | `text.tertiary` |

- **"焦点在所属 Panel 内"** 指键盘焦点在该 Panel 的焦点作用域里；从这个 Panel 打开的浮层（菜单、Quick Pick、弹出层）开着时，它仍算有焦点，所以打开右键菜单不会让选中块变灰。
- **过渡**：悬停与开关颜色走 `motion.hover`，按下走 `motion.press`（ADR-0062 的 `transition: "auto"`）；选中、焦点环、不可用的出现与消失是瞬时的——选择必须立即可见，焦点环迟到会让键盘用户以为没按到。
- **命中区**：可点元素的命中区至少 20×20（`size.controlSm`），不足的用 `hitSlop` 补；16 px 的行内图标按钮也是。
- **光标**：按钮与菜单项用默认箭头（桌面习惯，不用手形）；手形只给空状态与 Tooltip 外的文字链接；文本框 `text`；数值字段的标签与本体 `ew-resize`；分隔条 `col-resize` / `row-resize`；不能落下时 `not-allowed`。GLFW 没有"抓手"光标，拖动期间保持箭头。
- **整块区域从不整体灰掉**，标签页也没有不可用态（调研"明确不学"第 9 条）；某个 Panel 暂时无事可做时显示空状态（ADR-0061）。

## 焦点与 Panel 内导航

ADR-0062 定了 Tab 次序、roving、焦点可见与 F6。在此之上：

- **指针按下任何岛就聚焦那个 Panel**：落在可聚焦控件上就聚焦控件，否则聚焦 Panel 的默认焦点目标（Hierarchy 的树、Viewport 的焦点格、Assets 的网格、Console 的列表、Inspector 的第一个字段）。所在组的标签指示线随之变成 `accent.base`（ADR-0061）。
- **Tab / Shift+Tab** 只在当前 Panel 里循环，到头回绕；**F6 / Shift+F6** 按版面次序（左列 → 中上 → 中下 → 右列，头部与状态栏不在内）在 Panel 间移动；**Ctrl+1…9** 直接到某个 Panel（ADR-0061）。浮层与模态框里 Tab 的行为见 ADR-0062。
- **"激活"与"改名"在所有列表里同义**：Enter ≡ 双击（激活：Hierarchy 里是 Frame Selection，Assets 里是打开），F2 = 改名。
- **列表与树的方向键**：Up / Down 移动并选中（替换），Shift+Up / Down 扩展区间，Ctrl+Up / Down 只移焦点不改选择，Space 选中焦点行（替换），Ctrl+Space 切换焦点行，Home / End、PageUp / PageDown 同 ADR-0062；树里 Left 折叠、已折叠时到父项，Right 展开、已展开时到第一个子项，Shift+Left / Right 递归折叠 / 展开。
- **首字母跳转**（ADR-0062，500 ms 前缀）在 Hierarchy、Assets（网格与列表两种视图）、Console 与所有菜单里开着；前三者在全部行里找，跳到的行同时被选中（替换）。因为焦点节点先于 Panel 快捷键收到按键，**有列表焦点的 Panel 里不绑无修饰的字母键**：Hierarchy 里没有 F（用 Enter 或双击对焦），Q/W/E/R、F、X、Shift+A 只在 Viewport 生效。
- **Esc 的含义按次序取第一个适用的**：取消进行中的手势（拖动、拖改、框选、Gizmo，值还原）→ 关最上层浮层（一层）→ 退出文本编辑并还原 → 清空焦点所在的过滤框 → 在 Viewport / Hierarchy 里清空 Selection（`selection.none`）。Esc 不停止 Play（Game View 拿着输入时 Esc 属于游戏）。
- **窗口失去系统焦点**：关掉所有菜单与 Tooltip；拖放取消；拖改、Gizmo、滑条按"松开"结束并提交；所有按住的键视为抬起（飞行不会卡住）。

## Editor Command

### 命名、标题与分类

- **id**：`<namespace>.<verb>[-<object>]`，全小写、连字符分词，匹配 `^[a-z][a-z0-9]*(\.[a-z0-9]+(-[a-z0-9]+)*){1,2}$`。第二段动词在前（`scene.save-as`、`viewport.frame-selection`）；第三段只给按 Panel 生成的命令族（`panel.focus.hierarchy`）。开关命令用 `toggle-` 前缀作 id（`viewport.toggle-grid`），标题仍按 ADR-0063 写开启时的状态（`Show Grid`）。
- **命名空间与分类**：分类决定 Command Palette 里的前缀（ADR-0063 的"菜单名: 标题"），由命名空间查固定表得出，不能单独写错：

  | 命名空间 | 分类（Palette 前缀） |
  |---|---|
  | `palette`、`menu`、`help` | Help |
  | `app`、`project`、`scene` | File |
  | `edit`、`selection`、`settings`、`keymap` | Edit |
  | `entity` | Entity |
  | `view` | View |
  | `dock`、`panel`、`layout`、`window` | Window |
  | `play` | Play（菜单里放在 Edit 下的 Play 分组） |
  | `tool`、`viewport` | Viewport |
  | `hierarchy`、`inspector`、`assets`、`console`、`timeline`、`vfx`、`theme-editor` | 对应 Panel 标题 |

  这把 ADR-0063 `EditorCommand.menu?: MenuId` 改为由 id 推出的 `category: MenuId | PanelId | "play" | "viewport"`；主菜单的结构另由 `MAIN_MENU` 声明（见"菜单"），因为它要表达次序、分隔与子菜单。
- **标题与描述**来自 Message Catalog（ADR-0063：`title: (msg) => string`、`description?`），遵守那里的 Title Case、省略号与开关命名规则。

### 注册表

```ts
// packages/editor/src/commands/registry.ts
export interface EditorCommand<A = undefined> {
  readonly id: string;
  readonly title: (msg: Messages) => string;
  readonly description?: Optional<(msg: Messages) => string>;
  readonly icon?: Optional<IconName>;                 // 菜单、Palette 与工具条用
  readonly keys?: Optional<readonly string[]>;        // 默认 Shortcut，规范写法，见 Keymap
  readonly when?: Optional<string>;                   // When Clause，注册时解析，非法即抛错
  readonly repeat?: Optional<boolean>;                // 按住时随系统按键重复再次运行，默认 false
  readonly params?: Optional<Schema<A>>;              // editor.run_command 的参数；Palette 运行时不带参数
  readonly palette?: Optional<boolean>;               // 默认 true；内部命令（列表移动）设 false
  enabled?(ctx: CommandContext): Optional<(msg: Messages) => string>; // undefined = 可用，否则是不可用原因
  checked?(ctx: CommandContext): boolean;             // 开关与单选在菜单里打勾
  run(ctx: CommandContext, args: A): Optional<JsonValue> | Promise<Optional<JsonValue>>;
}

export interface CommandContext {
  readonly source: "key" | "menu" | "context-menu" | "palette" | "button" | "drop" | "protocol";
  readonly interactive: boolean;                      // 可以弹 Quick Pick / 输入框等用户
  readonly keys: ContextKeys;                         // 运行那一刻的 Context Key 快照
  readonly selection: SelectionStore;
  readonly group: UndoRecorder;                       // 本次运行的 Undo Group；call 对 World 的写自动记入，其余写用 group.record
  call<M extends string>(appId: string, method: M, params: unknown): Promise<unknown>;
  quickPick<T>(spec: QuickPickSpec<T>): Promise<Optional<T>>;
  inputBox(spec: InputBoxSpec): Promise<Optional<string>>;
  status(receipt: StatusReceipt): void;
  toast(spec: Toast): void;                           // ADR-0063 的 Toast
}

export interface CommandRegistry {
  register(command: EditorCommand<never>): void;      // id 重复、id 不合规、When Clause 无法解析时抛错
  get(id: string): Optional<EditorCommand<never>>;
  list(): readonly EditorCommand<never>[];            // 注册次序
  run(id: string, args: Optional<JsonValue>, source: CommandContext["source"], interactive: boolean): Promise<CommandOutcome>;
  resolve(chord: KeyChord, keys: ContextKeys): Optional<EditorCommand<never>>;
}

type CommandOutcome =
  | { readonly ok: true; readonly result?: Optional<JsonValue> }
  | { readonly ok: false; readonly code: "editor.unknown_command" | "editor.command_disabled" | "editor.invalid_args" | "editor.command_failed"; readonly message: string };
```

- **不可用一定带原因**：`enabled` 返回的不是布尔而是原因选择器，所以"灰着却说不出为什么"在类型上写不出来；原因按 ADR-0063 以 `Available …` / `Requires …` 开头。
- **一条命令就是一个 Undo Group**：`registry.run` 给每次运行一个自己的组，`ctx.call` 对所示 World 的写与 `ctx.group.record` 记进它，命令自己不必管边界（手势类除外，见"撤销"）。组只收本次运行的写：运行期间别的命令、手势的写各进各的组，没有写的运行不留组。一次落下要跑几条命令时用 `registry.group(label, source, body)`，它们合成一个组。
- **需要参数的命令自己发问**：`interactive` 为真且缺参数时，命令在 `run` 里用 `ctx.quickPick` / `ctx.inputBox` 问（`view.theme`、`layout.apply`、`scene.open`）；为假时缺必填参数就返回 `editor.invalid_args`，`message` 列出缺的参数。所以 agent 的调用永远不会停下来等人。
- **运行前先提交编辑中的字段**：任何命令（`when` 里写了 `textInputFocus` 的除外）运行前，正在编辑的文本或数值字段按 Enter 提交；Ctrl+S 在 Inspector 里改到一半也会存进去。

### When Clause 与 Context Key

`when` 是一条小表达式：标识符、`!`、`&&`、`||`、括号、`==` / `!=` 比字符串（单引号）、`>` `>=` `<` `<=` 比数字。由 `packages/editor/src/commands/when.ts` 解析成 AST 后求值；它只决定**快捷键是否生效**与**是否出现在 Palette**，不决定能否运行——那是 `enabled`。`editor.run_command` 忽略 `when`（agent 从哪里都能运行），但遵守 `enabled`。

| Context Key | 类型 | 含义 |
|---|---|---|
| `focusedPanel` | Panel id \| `"none"` | 键盘焦点所在的 Panel；浮层开着时取打开它的 Panel |
| `textInputFocus` | boolean | 有文本或数值字段在编辑中 |
| `listFocus` | boolean | 焦点在 list / tree / grid 上 |
| `popupOpen` / `modalOpen` | boolean | `overlay` 层有菜单、弹出层、Palette / 模态框 |
| `gesture` | boolean | 有指针手势进行中（拖动、拖改、框选、Gizmo、相机） |
| `flying` | boolean | Viewport 里按着右键在飞 |
| `projectOpen` / `sceneOpen` / `sceneDirty` | boolean | |
| `playState` | `"stopped"` \| `"running"` \| `"paused"` | |
| `inputToGame` | boolean | Input Focus 在 Play App（此时 Editor 只收到焦点事件） |
| `selectionCount` | number | Selection 大小 |
| `viewportTool` | `"select"` \| `"move"` \| `"rotate"` \| `"scale"` | |
| `canUndo` / `canRedo` | boolean | |

Palette 求值时用打开 Palette 之前那一刻的快照，所以在 Hierarchy 里按 Ctrl+K 能看到 Hierarchy 的命令。

### Keymap

- **写法**：`[Ctrl+][Alt+][Shift+][Meta+]<Key>`，修饰键次序固定，解析不分大小写，显示与存储用规范写法。`<Key>`：`A`–`Z`、`0`–`9`、`F1`–`F24`、`Enter`、`Escape`、`Space`、`Tab`、`Backspace`、`Delete`、`Insert`、`Home`、`End`、`PageUp`、`PageDown`、`Up`、`Down`、`Left`、`Right`、`Numpad0`–`Numpad9`、`NumpadAdd`、`NumpadSubtract`、`NumpadDecimal`、`=`、`-`、`[`、`]`、`;`、`'`、`,`、`.`、`/`、`\`、`` ` ``、`ContextMenu`；另有单独的 `Alt`（单击 Alt，见下）。macOS 上 `Ctrl` 显示并匹配为 ⌘，`Meta` 为 Control（不在本次验证范围）。
- **匹配**：字母按键盘布局产生的 `key`（AZERTY 上的 Ctrl+Z 在印着 Z 的键上），其余按物理 `code` 的美式名（`Equal` → `=`，`Digit1` → `1`），所以 Shift 不会把 `=` 变成另一个键：`Ctrl+Shift+=` 就是"Ctrl 加 +"。飞行的 WASD / QE 不是命令，按物理位置读按住状态。
- **单击 Alt**：Alt 按下又抬起、其间没有别的键或指针按键、且在 500 ms 内，才算一次 `Alt`；所以 Alt+左键环绕视口后松开 Alt 不会打开菜单。
- **没有多键序列**（没有 `Ctrl+K Ctrl+S`）：Ctrl+K 已是 Palette；序列要等第二键、难以发现，Palette 已经覆盖了低频命令。
- **按键重复**：系统给的重复（`repeat: true` 的按键事件）只会再次运行 `repeat: true` 的命令（撤销、重做、单步、时间轴逐帧、列表移动、文本编辑），其余忽略。Editor 不自己合成重复，速率与延迟跟系统设置。
- **分发次序**：Host 保留的 Shift+F1 不进 Editor（ADR-0059）→ 进行中的手势先拿 Esc 与修饰键 → `overlay` 栈顶的浮层或模态框吞掉全部按键（Esc 关一层，见"浮层"）→ 焦点节点冒泡（ADR-0062；文本框先拿可打印字符与编辑组合键，列表拿方向键与首字母）→ `when` 里含 `focusedPanel` 的绑定 → 其余绑定。同一层里用户绑定先于默认，再按注册次序；同一键在 `when` 都可能为真的两条命令上（同为全局，或同一个 `focusedPanel` 字面值）算冲突，启动时在 Console 记一条警告，Settings › Keymap 里两行都标出。
- **用户覆盖**：`<config>/icicle/editor/keymap.toml`（ADR-0048 的位置与规则）：

  ```toml
  [bindings]
  "edit.redo" = ["Ctrl+Shift+Z"]          # 整条替换默认
  "viewport.frame-selection" = []         # 解绑
  ```

  只能改组合键，不能改 `when`。与 `settings.toml` 一样监听、100 ms 去抖热重载；无法解析的组合键与未知 id 是警告，该条忽略。改键的 Editor Command：`keymap.set {command, keys: string[]}`、`keymap.reset {command?}`（不带参数全部恢复）、`keymap.open`（打开 Settings › Keymap，可按标题、id 或按下组合键搜索）。
- **显示**：菜单、Palette 与 Tooltip 一律写成文字 `Ctrl+Shift+S`，`type.caption`、`text.tertiary`、右对齐（ADR-0063）；多个绑定只显示第一个。键帽样式只出现在头部的 Palette 入口（ADR-0061）。键名不翻译。

### 默认键位

ADR-0061 的 Play 三键在这里改动：F6 归 ADR-0062 的 Panel 间焦点循环（Windows、GTK、VS Code 的通行键，也是可访问性的通路），所以 **Pause 改为 F7、Step 改为 F8**，与头部段控件 Play | Pause | Step 的次序一致。

**全局**（`!inputToGame`；`modalOpen` 时只有模态框自己的键）：

| id | 键 | when / 说明 |
|---|---|---|
| `palette.open` | Ctrl+K、Ctrl+Shift+P | 参数 `{query?}` |
| `assets.quick-open` | Ctrl+P | `projectOpen`；Palette 以 `#` 前缀打开 |
| `menu.open` | Alt（单击）、F10 | 参数 `{path?: string[]}`，例如 `["file"]` |
| `settings.open` | Ctrl+, | |
| `keymap.open` | F1 | 快捷键一览就是 Keymap 页 |
| `app.quit` | Ctrl+Q | 有未保存的 Scene 时先确认 |
| `project.open` | Ctrl+O | |
| `scene.save` / `scene.save-as` | Ctrl+S / Ctrl+Shift+S | `sceneOpen` |
| `edit.undo` | Ctrl+Z（重复） | `!textInputFocus`；编辑中的文本框里是文本撤销 |
| `edit.redo` | Ctrl+Shift+Z、Ctrl+Y（重复） | 同上 |
| `play.toggle` | F5 | Play / Stop |
| `play.pause` | F7 | 暂停 / 继续 |
| `play.step` | F8（重复） | |
| `entity.create-empty` | Ctrl+N | `sceneOpen`（ADR-0061 的空状态写的就是它） |
| `view.zoom-in` / `view.zoom-out` / `view.zoom-reset` | Ctrl+=、Ctrl+Shift+=、Ctrl+NumpadAdd / Ctrl+-、Ctrl+NumpadSubtract / Ctrl+0 | UI 缩放 ±0.25、回到 1，与 `view.ui-scale` 同一组档位 |
| `window.toggle-fullscreen` | F11 | 经 `host.window_control` 的 `fullscreen` / `restore`；`host.window` 给出 `fullscreen` |
| `dock.toggle-maximize` | Shift+Space | `!textInputFocus` |
| `dock.close-tab` | Ctrl+W | 焦点组的活动标签可关闭时 |
| `dock.next-tab` / `dock.previous-tab` | Ctrl+PageDown、Ctrl+Tab / Ctrl+PageUp、Ctrl+Shift+Tab | 焦点组内切标签 |
| `panel.focus-next` / `panel.focus-previous` | F6 / Shift+F6 | ADR-0062 的岛间循环，做成命令以便改键；`UiSurface` 自己不再认 F6 |
| `panel.focus.<panel-id>` | Ctrl+1 … Ctrl+9 | `hierarchy`、`viewport`、`game`、`inspector`、`assets`、`console`、`timeline`、`vfx-graph`、`theme-editor` |

**Entity**（`focusedPanel == 'viewport' \|\| focusedPanel == 'hierarchy'`）：

| id | 键 | 说明 |
|---|---|---|
| `entity.delete` | Delete | 可撤销，不确认 |
| `entity.duplicate` | Ctrl+D | `world.duplicate`，新副本成为 Selection |
| `entity.copy` / `entity.paste` | Ctrl+C / Ctrl+V | 复制记下 SceneId 并把它们写进系统剪贴板（每行一个）；粘贴是把这些 Entity `world.duplicate` 到 Active Entity 的父项下（`entity.paste-as-child` 是 Active Entity 之下），世界位置不变，没有 Active Entity 时是根；没有 SceneId 的 Entity 不能复制 |
| `entity.rename` | F2 | Viewport 里触发时，Hierarchy 揭示该行并进入行内改名 |
| `entity.create-child` | Ctrl+Shift+N | `selectionCount > 0` |
| `entity.group` | Ctrl+G | 在选中物包围盒中心建一个父 Entity 并把它们挂上去 |
| `entity.move-up` / `entity.move-down` | Alt+Up / Alt+Down（重复） | 在兄弟间移一位：拖动排序的键盘替代 |
| `entity.move-to` | — | Quick Pick 选新父项：拖动换父的键盘替代 |
| `entity.create` | — | 参数 `{component, at?}`：建一个带某个内置 Component 的 Entity；`entity.create-empty` / `-child` 也接受 `at` |
| `selection.all` / `selection.invert` | Ctrl+A / Ctrl+I | Hierarchy 里只算过滤后可见的行 |
| `selection.none` | Alt+A、Escape | Escape 排在 Esc 次序的最后 |

**Viewport**（`focusedPanel == 'viewport' && !flying`）：

| id | 键 |
|---|---|
| `tool.select` / `tool.move` / `tool.rotate` / `tool.scale` | Q / W / E / R |
| `viewport.toggle-space`（World / Local） | X |
| `viewport.frame-selection` | F（`selectionCount > 0`） |
| `viewport.frame-all` | Shift+F |
| `entity.add-menu` | Shift+A：在指针处打开 Entity › Create 子菜单，新 Entity 放在指针下的拾取点 |
| `viewport.view-top` / `-bottom` / `-front` / `-back` / `-right` / `-left` | Numpad7 / Ctrl+Numpad7 / Numpad1 / Ctrl+Numpad1 / Numpad3 / Ctrl+Numpad3 |
| `viewport.toggle-projection` | Numpad5 |

**Viewport 的指针手势**（不是命令，不可改键；右键在视口里永远是相机，**视口里没有右键菜单**）：

| 手势 | 作用 |
|---|---|
| 左键单击（位移 < 4 px） | 拾取并选择，见"选择" |
| 左键拖动，起点不在 Gizmo 上 | 框选（不论当前工具）；在视口里拖物体本身不会移动它 |
| 左键拖 Gizmo | 变换；按住 Ctrl 临时反转吸附开关；起拖时按着 Shift 先复制再拖副本；拖动中 Esc 或按右键取消并还原 |
| 按住右键 | 环视；同时 WASD 平移、Q / E 下降 / 上升，Shift ×3、Ctrl ×0.25；此时滚轮改飞行速度，每格 ×1.2，范围 0.05–200 m/s，默认 4，按格记住；底部居中临时提示 ADR-0061 的 "Fly: WASD · Shift faster" |
| 右键单击（不飞） | 什么也不做 |
| 中键拖动，或 Alt+Shift+左键拖动 | 平移（后者给触控板） |
| Alt+左键拖动 | 绕枢轴环绕：有选择时是选择包围盒中心（`render.bounds`），否则是按下点的拾取点，都没有时是视线前方 10 m |
| Alt+右键拖动 | 推拉 |
| 滚轮 | 朝指针下的拾取点推拉，每格移动到该点距离的 10%（至少 0.01 m）；没拾到时朝枢轴 |

**Hierarchy**（`focusedPanel == 'hierarchy'`）：方向键、Home / End、PageUp / PageDown、Space、Shift / Ctrl 组合见"焦点与 Panel 内导航"；Enter = `viewport.frame-selection`；`hierarchy.filter` Ctrl+F（聚焦过滤框；在过滤框里 Esc 清空并回到树）。

**Inspector**（`focusedPanel == 'inspector'`）：Tab / Shift+Tab 逐字段（跨组件卡片，向量字段 X → Y → Z → 下一行）；焦点在未编辑的字段上时 Enter 或 F2 开始编辑、直接键入数字则以该数字开始编辑；Space 切换复选框、打开下拉；Up / Down 按步长增减（重复，见"数值字段"）；`inspector.copy-value` / `inspector.paste-value` 为 Ctrl+C / Ctrl+V（值的文本形式，向量写成 `1, 2, 3`）。`inspector.toggle-lock`、`inspector.add-component` 不绑键。

**Assets**（`focusedPanel == 'assets'`）：方向键在网格里移动；`assets.open` Enter；`assets.rename` F2；`assets.delete` Delete（不可撤销，先确认）；`assets.duplicate` Ctrl+D；`assets.copy-path` Ctrl+C；`assets.parent-folder` Alt+Up、Backspace；`assets.back` / `assets.forward` Alt+Left / Alt+Right 与鼠标侧键；`assets.new-folder` Ctrl+Shift+N；`assets.filter` Ctrl+F；Ctrl+滚轮改缩略图大小（64–160，步长 16）。

**Console**（`focusedPanel == 'console'`）：`console.filter` Ctrl+F；`console.clear` Ctrl+L；`console.copy` Ctrl+C（复制选中的行）；Ctrl+A 选中全部行。

**Timeline**（`focusedPanel == 'timeline'`）：`timeline.toggle-playback` Space；`timeline.previous-frame` / `next-frame` Left / Right（重复），`timeline.back-ten-frames` / `forward-ten-frames` Shift+Left / Shift+Right（±10 帧，重复）；`timeline.first-frame` / `last-frame` Home / End；`timeline.previous-key` / `next-key` Up / Down；`timeline.frame-all` F（Timeline 里的 F 只作用于时间轴）；Ctrl+滚轮横向缩放。

**文本字段**（编辑中，控件自己处理，不是命令）：可打印字符、Backspace / Delete、Ctrl+Backspace / Ctrl+Delete 按词删、Left / Right、Ctrl+Left / Right 按词、Home / End、以上加 Shift 扩展选区、Ctrl+A 全选、Ctrl+C / X / V、Ctrl+Z / Ctrl+Shift+Z / Ctrl+Y（该字段自己的撤销栈，ADR-0062）、Enter 提交（多行框里 Enter 换行、Ctrl+Enter 提交）、Esc 还原并退出、Tab / Shift+Tab 提交并移到下一个 / 上一个字段。其余组合键（Ctrl+S、F5、Ctrl+K、Ctrl+1）照常走命令。

**Game View 拿着输入时**：所有按键与指针给游戏，只有 Host 保留的 Shift+F1 还给 Editor（ADR-0059）。

## Command Palette 与 Quick Pick

**同一个浮层，两种用法。** Palette 列命令；Quick Pick 是命令向用户要一个选项时用的同一套界面（主题、Layout、Scene、语言、Add Component、`entity.move-to` 的父项）。

- **外观**：位置与宽度按 ADR-0061（居中，贴头部下沿 8，宽 `min(0.62·W, 600)`）；`surface.overlay`、`radius.lg`、`elevation.high`、1 px `border.default`；输入行高 40、`type.heading`；条目行高 28（组件 Token `palette.row`，Compact 24），最多显示 12 行，多出的在列表里滚动。Quick Pick 也可以锚到一个控件下方（`anchor`，宽取 `max(锚点宽, 320)`）：Add Component、资产字段的选择按钮，以及头部的 Scene、主题与 Layout 按钮这样用（从按钮运行的命令所问的 Quick Pick 都锚在那个按钮下）。
- **条目**：左侧 16 的图标槽（没有图标留空）→ 前缀（分类名，`text.secondary`，ADR-0063）→ 标题 → 右对齐的第一个 Shortcut。不可用的命令照样列出：标题 `text.disabled`，右侧换成不可用原因（`text.tertiary`），Enter 无效。匹配到的字符用 `type.bodyStrong` + `text.primary`，其余标题字符 `text.secondary`——用户键入的东西最亮（ADR-0058 原则 1），不动用强调色。高亮项（键盘与指针共用一个）叠 `state.press`。
- **前缀模式**：空 = 命令；`#` = Project 里的全部 Asset（按 Asset Path 匹配，Enter 打开 Scene、其余在 Assets 里揭示并检视）；`@` = 当前 Scene 的 Entity（按名字匹配，Enter 选中并对焦）；`?` = 列出这些前缀。Quick Pick 没有前缀。
- **模糊匹配**（`packages/ui/src/fuzzy.ts`，纯函数）：不分大小写的子序列匹配，用 DP（O(|q|·|t|)）取得分最高的匹配位置。每个命中字符 +1；位于词首（串首，或前一个字符是空格、`.`、`-`、`_`、`/`、`:`，或小写后的大写）+8；串首再 +4；与上一个命中字符相邻 +5；大小写完全一致 +1；两次命中之间每跳过一个字符 −1（每段最多 −3）；第一个命中之前每个字符 −1（最多 −5）。查询按空白切成词，每个词都要命中（不要求次序），总分相加。每条命令对三个字段打分取最高：当前语言的"前缀: 标题"、en-US 的"前缀: 标题"减 1、id 减 3（ADR-0063 要求同时匹配本地标题、英文标题与 id）。
- **排序**：查询为空时，先是"Recently Used"分组（最近运行的 8 条，新的在前），再是其余全部（按分类、再按标题）；有查询时按"得分 + 新近加成"降序，加成是最近运行的第 1–6 条依次 +6 … +1，再按标题长度、字母序。新近列表存在用户配置目录 `icicle/editor/history.toml` 的 `[palette] recent`（最多 50 个 id，跟人走），经 ADR-0060 的 `UserPreferenceStore` 读写。
- **键盘**：Up / Down 移动（回绕）、PageUp / PageDown 一次 11 行、Ctrl+Home / Ctrl+End 到首尾（Home / End 留给输入框）、Enter 运行、Esc 关闭；没有匹配时列表显示 "No matching commands"（`text.tertiary`）。指针只在真的移动后才改变高亮，列表在静止的指针下滚过时不会抢高亮。
- **Quick Pick 的规格**：

  ```ts
  interface QuickPickSpec<T> {
    readonly placeholder: (msg: Messages) => string;
    readonly items: readonly QuickPickItem<T>[];
    readonly activeId?: Optional<string>;              // 初始高亮（当前主题、当前 Layout）
    readonly anchor?: Optional<string>;                // 节点 id；缺省居中贴头部
    readonly onActive?: Optional<(value: T) => void>;  // 移动高亮即实时预览（主题、语言）
    readonly onCancel?: Optional<() => void>;          // Esc 或外部点击：还原预览
  }
  interface QuickPickItem<T> {
    readonly id: string; readonly value: T;
    readonly label: string | ((msg: Messages) => string);      // 数据名原样显示，界面名经目录
    readonly description?: Optional<string | ((msg: Messages) => string)>;
    readonly icon?: Optional<IconName>; readonly keys?: Optional<string>;
    readonly disabledReason?: Optional<(msg: Messages) => string>;
    readonly group?: Optional<(msg: Messages) => string>;     // 分组标题，`type.caption` `text.tertiary`
  }
  ```

  `inputBox({placeholder, value?, validate(text) → Optional<(msg) => string>})` 用同一个浮层只显示输入行，`validate` 的错误显示在输入行下方一行 `status.danger` 文字，Enter 被拦下。
- **关闭**：Esc、外部按下、运行命令后；关闭后焦点回到打开前的节点（ADR-0062）。

## 菜单、右键菜单、下拉与弹出层

**一套浮层行为**，放在 ADR-0062 的 `overlay` 层与 Portal 之上。

- **种类**：Menu（主菜单、右键菜单、下拉菜单、`⋯` 溢出菜单、字段的选项下拉）、Popover（非菜单内容：颜色选取、吸附步长、Gizmo 设置）、Quick Pick / Palette（上节）、Modal（Settings、确认框）。Tooltip 另见下节。
- **菜单外观**：`surface.overlay`、`radius.md`、`elevation.mid`、1 px `border.default`、内边距 4；行高 `size.row` 24，高亮块左右内缩 4、`radius.sm`；行内左右内边距 8；只要菜单里有一项带图标或勾，所有项都留 16 的图标槽；标签 `type.body` `text.primary`；Shortcut 右对齐，与标签至少隔 24；子菜单项右端 16 的 `chevron-right`（`text.tertiary`）；分隔线占 8 高、中间 1 px `border.subtle`；分组标题 `type.caption` `text.tertiary`，只在超过三组时用。宽度 200–360，超长标签省略并给出全文 Tooltip。高亮项叠 `state.press`（不用强调色，ADR-0058 规定悬停不用强调色）。
- **定位**：ADR-0062 的 `UiPortal.anchor`：下拉 `bottom-start`、偏移 4；右键菜单锚在指针点 `bottom-start`、偏移 2；子菜单 `right-start`，向上错开 4 使首项与父项对齐；放不下就翻到对侧，再沿边平移，保持距窗口边 8；翻转后仍放不下就把高度限到可用空间并在菜单里滚动。所有浮层用同一个算法。
- **打开**：菜单按钮在**按下**时打开；按住拖到某项松开即执行（按下后移动超过 4 px 或按住超过 300 ms 再松开才算），快速单击则保持打开。字段下拉打开时当前值预先高亮。右键菜单在右键**松开**时打开，打开的是指针下最近一个有右键菜单的节点的菜单（在字段的输入框上右键即该字段的菜单）；Shift+F10 与 `ContextMenu` 键为焦点项打开；在未选中的行上右键先把选择替换成这一行，在已选中的行上右键保持多选（Blender HIG）。
- **子菜单与悬停意图**：指针停在子菜单项上 200 ms（`delay.submenu`）打开；向已打开的子菜单移动时，只要指针还在"当前位置到子菜单近侧两角"的三角形里，就不切到途经的兄弟项（安全三角），离开三角形或停顿 300 ms（`delay.submenuGrace`）后才按指针所在项切换。键盘 Right / Enter 立即打开并高亮首项，Left 关闭回到父项。同一时刻只有一条打开的链。
- **键盘**：Up / Down 移动并回绕，跳过分隔线，停在不可用项上（读得到原因）；Home / End；Enter / Space 执行；首字母键入（ADR-0062 的 500 ms 前缀，同一字母重复则在同首字母的项间循环）；Esc 关一层；Tab 关闭整条链。键盘打开时高亮首项，指针打开时不高亮。
- **关闭**：Esc 一次关一层；在整个浮层栈之外按下指针关闭全部，这次按下被吞掉、不传给下面（不会误点到按钮）；例外是右键：在别处右键先关闭再在新位置打开右键菜单。执行任意项关闭整条链；只有 Viewport 的 Show 下拉里的复选项执行后保持打开（一次勾选多项是常态）。锚点被滚走、所在 Panel 被关或窗口失去焦点也关闭。
- **动效**：出现用 ADR-0062 的 `presence: "fade-slide"`（`motion.enter`，4 px 从锚点一侧滑入），消失 `motion.exit` 只淡出；子菜单只淡入不滑动。
- **Popover**：定位与关闭同菜单；焦点在里面时 Tab 在内部循环，Tab 出界即关闭（ADR-0062）；里面的编辑即时生效，从打开到关闭是**一个** Undo Group；Esc 关闭并还原到打开时的值，外部按下关闭并保留。
- **Modal**：居中、`scrim`、焦点困住（ADR-0062）；Esc 等于 Cancel；焦点不在多行文本框里时 Enter 等于主按钮；点 `scrim` 只关闭没有未提交输入的模态框（Settings 即改即生效，可以点外面关；带表单的确认框不行）。
- **确认框只给不可撤销的破坏性操作**：删除 Asset、删除用户主题、丢弃未保存的 Scene（Save / Don't Save / Cancel，按钮文案按 ADR-0063）。能撤销的操作（删 Entity、换父、改值）一律不确认。
- **主菜单**（`MAIN_MENU`，每项是命令 id；`—` 是分隔线）：

  | 菜单 | 内容 |
  |---|---|
  | File | `scene.new`、`scene.open`、`scene.save`、`scene.save-as` — `project.new`、`project.open`、Recent Projects ▸、`project.close` — `app.quit` |
  | Edit | `edit.undo`、`edit.redo` — `entity.copy`、`entity.paste`、`entity.duplicate`、`entity.delete` — `selection.all`、`selection.none`、`selection.invert` — `play.toggle`、`play.pause`、`play.step` — `settings.open`、`keymap.open` |
  | Entity | Create ▸（`entity.create-empty`、`entity.create-child`，以及按内置 Component 生成的 Camera、Mesh、Particle System，只列游戏注册了的；灯光不是 Component，没有这一项）、`entity.group`、`entity.move-to`、`entity.rename` — `viewport.frame-selection` |
  | View | `view.theme`、Language ▸、`view.density`、`view.zoom-in`、`view.zoom-out`、`view.zoom-reset`、`view.reduce-motion` — `window.toggle-fullscreen` |
  | Window | 每个 Panel 的 `panel.focus.<id>`（打勾表示已打开）— Layout ▸（预设与 Named Layout、`layout.save-as`、`layout.reset`、`layout.delete`）、`dock.toggle-maximize` |
  | Help | `palette.open`、`keymap.open`（还没有可打开的文档，也没有可显示的版本号，所以没有 `help.docs` 与 `help.about`：菜单里不放哑按钮） |

- **右键菜单内容**（都是命令；不可用的照样列出并给原因）：Hierarchy 行：Create ▸、`entity.rename`、`entity.duplicate`、`entity.delete` — `entity.copy`、`entity.paste`、`entity.paste-as-child` — `entity.move-to`、`entity.unparent` — `viewport.frame-selection` — `entity.copy-scene-id`；Hierarchy 空白处：Create ▸、`entity.paste`。Assets 项：`assets.open`、`assets.place`、`assets.reveal` — `assets.rename`、`assets.duplicate`、`assets.delete` — `assets.copy-id`、`assets.copy-reference`、`assets.copy-path`；Assets 空白处：`assets.import`、`assets.new-folder`、New ▸、`assets.reveal`。Inspector 组件卡片头（右键与 `⋯` 相同）：`inspector.reset-component`、`inspector.copy-component`、`inspector.paste-component-values`、`inspector.remove-component`（Entity 的 Component 没有次序，所以没有上移、下移）。Inspector 字段：`inspector.reset-value`、`inspector.copy-value`、`inspector.paste-value`、`inspector.copy-field-path`；资产字段有值时以三个 `assets.copy-*` 代替 `inspector.copy-value`。标签：`dock.close-tab`、`dock.close-other-tabs`、`dock.toggle-maximize`、`panel.move-to`。Console 行：`console.copy`、`console.copy-all`、`console.clear`。

## 拖放

ADR-0062 给了机制（4 px 阈值、JSON 负载、`accept` / `onDrop`、`drag` 层预览、`files` 负载、Esc 取消）。行为规则：

- **阈值**：行、格、标签、资产、框选 4 px（ADR-0062、ADR-0059）；数值字段拖改 3 px（见下）；分隔条、滚动条滑块、Gizmo、滑条按下即开始，没有阈值（它们没有"单击"的含义）。
- **负载种类**：`entities {sceneIds}`、`assets {paths, kinds}`、`tab {panel}`、`files {paths}`（系统拖入）。
- **预览**：缺省是胶囊（ADR-0062）：`surface.overlay`、`radius.sm`、`elevation.low`、高 24、最宽 240，图标 + 第一项名字，多项时后跟 `+N`；跟在指针右下 (12, 12)。按着 Ctrl 落下表示复制时胶囊前加 `+` 图标。
- **落点反馈**：接受时目标画拖放目标态；不接受时光标 `not-allowed`、目标不变。插入线 2 px `accent.base`，从目标深度的缩进处画到行右端，起点带一个 6 px 的空心圆（2 px 环）；在标签条里是竖线。
- **自动滚动**：指针在滚动容器上下（或左右）边缘 24 px 内时，按 `v = 20 + 980·(1 − d/24)²` px/s 滚动（`d` 为到边的距离）。
- **悬停展开与切换**：拖着任何负载悬停在折叠的树行上 600 ms（`delay.dragExpand`）展开它；悬停在另一个标签上 500 ms（`delay.dragSwitch`，ADR-0061）切到它——所以可以把资产拖进被 Assets 挡住的 Inspector 字段。
- **每个拖放都有不拖的替代**（可访问性，也是 ADR-0020 对 agent 的等价）：排序 `entity.move-up` / `-down`，换父 `entity.move-to`，资产进视口 `assets.place`，资产进字段用字段右端的选择按钮（锚定的 Quick Pick，只列同类资产），重新停靠 `panel.move-to`，导入 `assets.import`。
- **一次落下是一个 Undo Group**，落下后的新对象或被移动的对象成为 Selection。

**Hierarchy 排序与换父**：

- 行纵向分三区：上 25% = 插到它前面（同级），下 25% = 插到它后面（同级；该行展开且有子项时是插成它的第一个子项），中间 50% = 成为它的最后一个子项（行画拖放目标态）。
- 插入线落在一个子树最后一个子项之后时，横向位置决定深度：`depth = clamp(round((x − 行左) / size.indent), 最浅, 最深)`，可以一路退到任何祖先层级（Unity 的"横向拖表示嵌套"）。
- 不接受：拖到自己或自己的后代上；拖进 Scene Instance 或它的子树；拖动 Scene Instance 子树里的 Entity（`world.apply` 本来就拒绝，见 Scene Instance 词条）。
- 从未选中的行起拖：先把选择替换成它再拖；从选中的行起拖：拖整个 Selection，保持 Hierarchy 中的次序。
- 落下 = 一次 `world.apply`，每个被拖的 Entity 一个 `reparent {entity, parent, before, keepWorldTransform: true}`；按着 Shift 落下改为 `keepWorldTransform: false`（保留局部变换）；按着 Ctrl 落下先 `world.duplicate` 再放副本。拖到最后一行之下的空白 = 移到根的末尾。

**资产拖进视口**：

- 拖过视口时预览胶囊隐藏，换成落点标记：每帧至多一次 `render.pick`，取 `point`；没有命中就用视线与 y = 0 平面的交点，平行时取视线前方 10 m。标记用 Debug Draw 图层 `editor.drop:<window>` 画一个 0.5 m 的三轴十字与地面圆（`viewport.hover` 色），落下或离开时清掉。不在被编辑的 World 里生成临时实体预览。
- 按 **Drop Recipe**（`packages/editor/src/drop-recipes.ts`，按资产 kind 查表）落下：

  | 资产 kind | 落在空处或任何物体上 | 落在带 `icicle.MeshRenderer` 的物体上 |
  |---|---|---|
  | `icicle.scene`（含导入模型生成的 Scene） | 生成 `{icicle.SceneId: 由文件名得出的唯一名, icicle.Transform: {translation: 落点}, icicle.SceneInstance: {scene}}` | 同左 |
  | `icicle.mesh` | 生成 SceneId + Transform + `icicle.MeshRenderer {mesh}` | 同左 |
  | `icicle.vfx` | 生成 SceneId + Transform + `icicle.ParticleSystem {effect}` | 同左 |
  | `icicle.material` | 不接受 | 把那个 Entity 的 `MeshRenderer.material` 换成它（悬停的物体画 `viewport.hover` 轮廓） |
  | 其他 | 不接受 | 不接受 |

  唯一名在重名时依次加 `-2`、`-3`。落下后 Viewport 获得焦点、新 Entity 成为 Selection。
- **资产拖进 Hierarchy**：同一张表，位置为原点；落在行中间区 = 成为它的子项（局部变换为单位），落在行间 = 插在那个位置。
- **资产拖进字段**：资产引用字段只接受与字段 kind（`asset("icicle.mesh")`）相同的资产，整个字段画拖放目标态；落下是一次 `world.apply` 的 `mutate`。拖到 Inspector 的非字段区域不接受。VFX Graph 的资产字段同此。焦点在资产字段上按 Ctrl+V（或 `inspector.paste-value`）粘贴 Asset Id、Asset Reference 或 Asset Path 同样写入，写入的总是 id 引用；不是这种资产的文字不写入，状态栏说明。
- **系统文件拖入**：GLFW 只在落下那一刻给出路径，没有悬停过程，所以没有落点反馈。落在 Assets 上 = 导入到它当前的文件夹；落在其他地方 = 导入到 Assets 当前文件夹，若落在视口上，导入完成后按 Drop Recipe 放到落点。导入经新的 Host Method `host.import_files`（见"新增协议能力"），进度在状态栏的后台任务项（ADR-0061），失败用 Toast。

**重新停靠标签**：越过 4 px 后标签离开标签条，预览是标签本身的胶囊。悬停在任何岛上显示 5 个落区（ADR-0061）：上下左右四个边区各占岛该方向尺寸的 25%（限制在 40–120 px），中间是"并入标签"；悬停在标签条上显示标签间的竖插入线；Dock 外沿 24 px 内是根级拆分（整列或整行）。预览画"落下后这块会占的矩形"（`accent.muted` + 1 px `accent.base`），换落区时以 `motion.layout` 滑过去；放下后组的最小尺寸塞不下就不接受。Viewport 标签照样能拖，只是不能关闭（ADR-0061）。

## Tooltip

ADR-0062 定了出现与消失的机制，ADR-0063 定了三行文案。行为规则：

- **延迟**：悬停 500 ms（`delay.tooltip`）出现；上一个 Tooltip 消失后 1 s 内移到另一个带 Tooltip 的元素上只等 150 ms（`delay.tooltipWarm`），并且直接换内容、不做入场动画。键盘焦点可见地停在元素上 500 ms 也出现。
- **消失**：指针离开、指针按下（之后在同一元素上不再出现，直到指针离开）、按任意键、滚动、开始拖动、窗口失去焦点。悬停期间不自动消失（不设 10 s 超时）。Tooltip 不可悬停、不可交互，指针移到它上面即消失。
- **位置**：锚在元素上，不跟指针；缺省 `bottom`、偏移 8；状态栏里的元素用 `top`；翻转与平移同浮层。
- **外观**：`surface.overlay`、`radius.sm`、`elevation.low`、1 px `border.default`，内边距 4×8（单行高 24），最宽 280；标题行 `type.body` `text.primary`，Shortcut 右对齐 `type.caption` `text.tertiary`；描述行与原因行 `type.body` `text.secondary`，与标题间隔 4，合计最多 3 行。入场 `motion.enter` 淡入，退场 `motion.exit`。
- **何时有**：
  - 每个纯图标按钮：命令标题 + Shortcut（ADR-0058 原则 5）。
  - 有可见标签的按钮：只在有 Shortcut 或描述时才有，内容不能只是重复标签。
  - 被省略号截断的文字（Entity 名、路径、菜单项、标签页）：显示全文，延迟相同。
  - 不可用的元素：**只在有原因时**显示，标题 + 原因行；没有原因的不可用元素（例如只读字段）不显示 Tooltip。
  - 视口画面本身没有 Tooltip（3D 里的悬停用 `viewport.hover` 轮廓表达）；视口里的浮动工具组照常有。

## 数值字段

控件在 `packages/editor`（ADR-0062），表达式求值是纯函数 `packages/ui/src/number-expression.ts`。

- **外观**：高 `size.control` 24；`surface.input` 底、`radius.sm`、1 px `border.default` 内描边；数字左对齐、等宽数字（`tnum`）；单位写在字段内右端，`type.caption` `text.tertiary`。**等于默认值的值用 `text.secondary`，改过的用 `text.primary`**——改过的东西更亮，扫一眼就知道动过哪里（ADR-0058 原则 1，取 Houdini 的"非默认值加粗"之意，但不改字重以免宽度跳动）。
- **单位**：来自新的 Field Hint `unit`（`.unit("m")` → `x-icicle.unit`，见"新增协议能力"）；旋转字段（`x-icicle.rotation`）以欧拉角度数显示，单位 `°`。
- **拖改（Scrub）**：在字段标签上或未编辑的字段本体上按下，移动 ≥ 3 px（`drag.scrubThreshold`）开始拖改；不到 3 px 就松开是单击：本体单击进入编辑并全选，标签单击聚焦字段并进入编辑。拖改期间指针锁定（光标隐藏、只取相对位移，不会被屏幕边挡住），松开后光标回到按下的位置。只有横向位移改值，纵向忽略。
- **速度**（每逻辑像素）：
  - 有软范围（`x-icicle.slider {min, max}`）：`(max − min) / max(字段宽, 120)`，即拖过一个字段宽走完全程；
  - 有步长（`slider.step`）而无范围：`step`；
  - 角度：1°；
  - 整数：0.25（4 px 一格）；
  - 其余浮点：`0.01 × max(1, |起始值|)`，值越大走得越快。
  - Shift ×10、Ctrl ×0.1，按每次移动事件当时的修饰键作用于这一段位移，不回溯已走的部分。
- **取整**：值取整到显示精度 `d = max(0, −floor(log10(速度 × 修饰倍率)))` 位小数，有步长时取整到步长的倍数，再 `Math.fround`，去掉浮点噪声；整数字段取整数。
- **范围**：硬范围（schema 的 `minimum` / `maximum`）始终钳住；软范围只限制拖改，键入可以超出软范围、不超出硬范围。有软范围的字段在字段里画填充条（从左到当前值，`state.press` 叠加，中性色）；没有软范围就没有填充条，不另做滑条控件。
- **写入与撤销**：拖改中每帧至多一次 `world.apply`（ADR-0059），整个拖改是一个 Undo Group；拖改中 Esc 还原到起始值且不入栈。
- **键盘**：焦点在字段上（未编辑）时 Up / Down 按"速度"规则的一步增减（Shift ×10、Ctrl ×0.1；整数字段默认一步是 1，乘 Ctrl 之后也不小于 1），连续按键在同一字段上 500 ms 内（`delay.keyBurst`）合并为一个 Undo Group；编辑中 Up / Down 同样增减并刷新文字。
- **显示**：浮点最多 3 位小数，去掉末尾的 0 但至少留 1 位（`1.0`、`0.25`、`12.375`）；整数不带小数；编辑时显示完整精度（f32 的最短往返表示）。
- **编辑与提交**：Enter 提交；Tab / Shift+Tab 提交并移动；点别处提交；Esc 还原。无法求值时字段内描边变 `status.danger`，下方一行 `type.caption` `status.danger` 的错误文字（ADR-0063 的"发生了什么"，例如 "Unexpected “)” at 5"），Enter 被拦下；带着非法值失焦则还原，状态栏回执 "Reverted Position X"。文本、颜色文本、Inspector 里的名称与列表里的改名是同一套规则（`UiTextInput.OnCommit`）：草稿只在编辑期间存在，没改过就不写；换选或字段消失时提交给原来的 Entity；颜色文本的非法值只描边，没有错误文字。
- **表达式**：数字（`1e-3`、`.5`）、`+ − * / % ^`、一元负号、括号、常量 `pi`、`tau`，函数 `sqrt abs min max round floor ceil`；开头为 `+=`、`-=`、`*=`、`/=` 时相对当前值运算；可带与字段单位同量纲的后缀并换算：长度 `m` `cm` `mm` `km`，角度 `°` `deg` `rad`。全角数字与符号先做 NFKC 归一。自写递归下降解析，不用 `eval`。返回 `{value} | {error, at}`。
- **多选混合值**：显示 `—`；从混合值拖改时每个 Entity 按同一增量相对于各自的起始值变化；键入的值写给全部；`+=` 一类对每个各自相对。任一个与默认值不同就显示重置箭头。
- **标签列**：整个 Inspector 的标签与字段之间只有一条分界线，各卡片、各层分组都对齐到它。标签永远只有一行。标签列取其中最长标签的宽度（按加粗、带重置按钮算，改值时不跳）；Panel 窄时它让给字段，直到三个数字在一行里放得下（字段至少 96，标签至少 56），放不下的名字以 `…` 截断，悬停看全名。拖动分界线（悬停 150 ms 显示）改标签列的宽度，同样只到三个数字还放得下为止，双击还原；宽度是 User Preference `inspector.labelWidth`（逻辑像素）。悬停就能看到全名，所以分界线不进 Tab 顺序。Godot 与 Unreal 都是整个面板共用一条线、名字一行、放不下就截断，都没有标签折行。试过两种别的：按卡片各取宽度，分界线左右跳动；长标签折行，行高参差。两种都很难看。
- **行的左右边**：字段的右边缘与卡片标题的右边缘对齐。
- **重置为默认**：标签列右端总为它留 16 的槽（布局不跳），值与默认值不同时显示 `reset` 图标按钮（Lucide `rotate-ccw`，ADR-0065）（`text.tertiary`，悬停 `text.secondary`），Tooltip "Reset to Default" + 描述行给出默认值；默认值取 schema 的 `default`，没有就是类型的零值。也在字段右键菜单里（`inspector.reset-value`）。放在行右端试过：字段会窄一截，三个数字更早放不下。
- **开关**：只能是 0 或 1 的整数（`Bounds(0, 1)`）与布尔值一样显示复选框。Material 的参数除外，那里的 0 和 1 是 UV 通道。
- **不做**：滚轮改值（滚轮永远滚动 Panel，避免滚过时误改）；Houdini 的中键数值阶梯；Blender 的竖拖多字段同时编辑。

**向量字段**：2 / 3 / 4 个分量排在一行，分量间隔 3、等宽。数字从不截断：每个分量至少留出 `-12.345` 的宽度，数字更长时留它自己的宽度；放不下时先让标签列变窄；四个分量排成 2×2，数字再长就在字段列里折行，标签始终在左边。标签列宽度固定的 Panel（设置、VFX、Theme Editor）里，放不下的向量整行移到标签下面，和 Godot 一样。轴用框左缘 3 px 的竖条表示（`axis.x` / `axis.y` / `axis.z`，W 用 `text.tertiary`），与资产字段的竖条是同一个；字母只在无障碍名称里，`m` 这样的单位只在标签的 Tooltip 里，`°` 与 `%` 留在数字后面。行标签拖改时所有分量以同一增量变化。`icicle.Transform` 的 scale 行在标签列的右端多一个 16 的比例锁开关（开启时改一个分量，其余按同比例变化），开关状态是 User Preference `inspector.scaleLock`。放在标签列而不是字段里：后者会让 scale 行的分量比上下两行窄、X / Y / Z 列对不齐。颜色字段（`x-icicle.color`）不是向量字段，是色块加 Popover。

## 选择

Selection 是 Editor App 里按 SceneId 存的有序集合，最后选中的是 Active Entity（词表）；Assets 另有自己的 Asset Selection。Inspector 跟随两者中最后变化的那个（ADR-0061）；按下一个资产时它等到松手才切换，变成拖动就不切换，所以资产能拖进正显示的字段。

- **列表**（Hierarchy、Assets、Console）：
  - 单击：替换为该项，它成为锚点与 Active。
  - Ctrl+单击：切换该项，它成为锚点；加入时成为 Active，移除时 Active 退回到剩下的最后选中的那个。
  - Shift+单击：从锚点到该项的区间（只算可见行，折叠或被过滤的不算）替换选择；Ctrl+Shift+单击把区间加进现有选择。锚点不变，Active 为被点的项。
  - 单击空白：清空。
  - 在已选中的项上无修饰按下：松开时没有拖动才替换为该项（这样才能拖动多选）。
  - 折叠父项时，选中的后代保持选中；过滤时，被滤掉的选中项保持选中，状态栏的计数照算。
- **视口**：
  - 单击：`render.pick`；命中的 Entity 若在某个 Scene Instance 的子树里，提升为那个 Scene Instance 的根（"改了也会丢"已不成立：子树成员的改动记入 Scene Overrides，见 ADR-0079）；双击子树里的部件进入这个 Scene Instance 并选中部件，之后的单击与框选直接选部件，直到 Selection 里不再有它的部件；无修饰替换，Shift 加入（已在选择里则改成 Active），Ctrl 切换；点空处无修饰时清空。
  - 框选：替换 / Shift 加入 / Ctrl 减去；只选可见的（矩形里至少有一个可见像素），经新的 `render.pick_rect`；Active 若仍在选择里就保持，否则取结果的第一个。框画在 Editor 界面里：1 px `accent.base` 边加 `accent.muted` 底。
  - 悬停预选：选择工具或指针不在 Gizmo 上时，每帧至多一次 `render.pick`，单击会选中的对象画 `viewport.hover` 轮廓。Scene Instance 的轮廓与按 F 的取景都含它的全部部件。
  - Scene Instance 的部件不能删除（结构由它的 Scene 决定）：Delete 保留它们的选中状态，并在状态栏说明原因。也不能改名（名字同样由它的 Scene 决定）：菜单与 Palette 里 `entity.rename` 不可用并给原因，按 F2 在状态栏说明。
  - 指针位置只在一处换算成画面像素（取整，超出画面的点不拾取）；拖动 Gizmo 与框选时指针可以离开画面，框选取画面内的部分。
- **同步**：Hierarchy 与 Viewport 读同一个 Selection。在视口里选中时，Hierarchy 展开 Active Entity 的祖先，若它不在可见范围就 `scrollIntoView(id, "center")`；在 Hierarchy 里选中时视口相机不动（要看就按 F）。视口里三种轮廓分三层下发（新的 `render.set_highlight` 图层）：`hover`（`viewport.hover`）、`selection`（`viewport.selection`）、`active`（`viewport.active`），后者压前者。
- **别处的删除**：Change Feed 报告 Entity 被删时（agent、另一个客户端），它从 Selection 里静默移除。
- **agent**：读 `editor.state.selection`；写用命令 `selection.set {entities: string[]}`、`selection.add`、`selection.remove`。

## 撤销

ADR-0059 定了 Undo Group 存逆操作、只记 `main` 上的写、冲突时提示可强制。分组边界：

| 手势 | 一个 Undo Group 的范围 |
|---|---|
| 指针拖动（Gizmo、数值拖改、滑条、颜色拖选、拖放） | 按下到松开 |
| Popover 会话（颜色选取、吸附设置） | 打开到关闭 |
| 一次文本 / 数值字段编辑 | 进入编辑到提交 |
| 一次命令运行（菜单、按键、Palette、按钮、`editor.run_command`） | 整个 `run`，不论里面发了几次 `world.apply` |
| 连续按键（数值 Up / Down、`entity.move-up` / `-down`） | 同一目标上相邻两次按键间隔 < 500 ms，换目标或失焦即结束 |
| 多选同时修改 | 与单选相同，一个组 |

- **同时开着的组互不吸收**：每个组由开它的手势或命令持有，按结束的先后入栈；取消几个手势时后开始的先写回。
- **标签**：每个组带一个标签（命令标题，或 "Change <字段名>"、"Move"、"Reparent"），Edit 菜单显示 `Undo Change Position` / `Redo Move`（ADR-0063），撤销后状态栏回执 `Undid Change Position`。
- **深度** 256 个组；新组清空重做栈；Scene 保存时记下栈位置。
- **手势没结束就换了 World**（Play、Stop、Play App 没了、载入另一个 Scene、换 Project）：手势被**取消**，和 Esc 一样写回手势前的值、不入栈；已经松手的手势照常写完入栈。取消时写不回去（被别的客户端改过）的组留在栈上。撤销、重做与取消一个接一个做，按住 Ctrl+Z 不会把同一组撤两次。
- **拖动自己的写入**：一次拖动只写它开始时的那个 App 或文件，不论 Editor 此刻显示哪个 World；起拖时按着 Shift 的复制记进这次拖动的组，复制不成就取消拖动；写入被拒绝时弹一条错误 Toast 说明原因，同一次拖动只说一次。
- **一组全部成功或全部不动**：撤销与重做先改 World 再动文件；其中一处失败时，已改的部分退回去，组留在原来的栈上。
- **文件的出现与消失不入栈**：新建、复制与删除 Asset 没有撤销步骤，写新文件的命令（如 `timeline.make-editable`）也只有它对 World 的改动入栈。撤销“新建”就是删文件，而那时里面可能已有后来的修改，也可能已被别处引用；要去掉它就用 `assets.delete`，它先确认并说明谁在用。移动、改名与改内容不丢东西，照常可以撤销。Unreal 的 Content Browser 也不撤销新建与删除。
- **选择随撤销恢复**：每个组记下前后的 Selection；撤销恢复"之前"、重做恢复"之后"。单纯的选择变化不入栈。
- **Play 期间** `edit.undo` / `edit.redo` 不可用，原因 "Available while not playing"：Play App 上的改动本来不入栈，而在 Play 时撤销 Edit App 上看不见的改动只会让人困惑。
- **冲突**：撤销遇到 `icicle.conflict`（被别的客户端改过）时弹错误 Toast，带 `Force Undo` 与 `Cancel` 两个动作。

## 反馈

**先就地，再状态栏，最后才 Toast。** 成功的直接操作不发消息——值变了、轮廓出现了，那就是反馈。

1. **就地**：默认。改值、选择、落下、切换都以界面自身的变化为准。
2. **状态栏回执**（ADR-0061 第 2 项）：效果在屏幕上看不见的命令写一条过去时回执（ADR-0063：`Saved main`、`Copied 3 entities`、`Undid Move`、`Theme: Basalt`）。显示 4 s（`delay.statusReceipt`），新的替换旧的，之后回到显示最新一条警告或错误日志；只做 `motion.hover` 的淡入淡出。耗时超过 300 ms 的命令在后台任务项显示进度（`Importing 3 of 12`，ADR-0061），不弹模态框、不转圈。
3. **Toast**：只用于（a）用户发起的操作失败（保存、导入、撤销冲突）；（b）用户必须知道的后台结果（导入有失败）；（c）ADR-0060 / ADR-0063 规定的回退提示（主题文件坏了、语言偏好非法）；（d）需要用户选择的事（`Force Undo`）。游戏自己的日志从不弹 Toast，只进 Console 与状态栏计数。
   - **位置**：Dock 区右下角，距右边 12、距状态栏 12（`x = W − 4 − 12 − 360`，底边 `H − 24 − 12`），新的在下、旧的往上推，间隔 8。
   - **外观**：宽 360，`surface.overlay`、`radius.md`、`elevation.mid`、1 px `border.default`、内边距 12；左侧 16 的状态图标（`status.*` 色），`text`（ADR-0063，`type.body` `text.primary`），`detail`（原样数据，`text.secondary`，最多 3 行）；最多两个动作（文字按钮，就是 Editor Command）；右上角 16 的关闭按钮。
   - **时长**：info 4 s、warning 8 s、error 与带动作的 Toast 不自动消失；指针悬停时暂停计时，离开后至少再留 2 s。
   - **数量**：最多同时 3 条；第 4 条到来时最旧的一条移走。所有 Toast 同时作为 Editor 日志写进 Console，移走的不会丢。同一 key 的 Toast 10 s 内再次出现时替换原位并显示 `×2`。
   - **焦点**：Toast 不抢键盘焦点，Esc 不关闭它（Esc 属于焦点所在的地方）。
   - **动效**：进入 `presence: "fade-slide"`（自下 8 px），退出淡出，其余 Toast 以 `motion.layout` 让位。
   - 不论命令来自用户还是 `editor.run_command`，失败都弹 Toast：屏幕前的人需要知道 agent 做的事失败了。

## 文本字段与输入法

文本编辑模型归 ADR-0062，排版层的 `caretRect` 与 `decoration: "composition"` 归 ADR-0064。行为规则：

- **聚焦方式决定初始选区**：Tab 进入或数值字段单击 → 全选；字符串字段单击 → 光标落在点击处；双击选词、三击全选（ADR-0062）。
- **光标闪烁**：530 ms 亮 / 灭，每次按键重置为亮；空闲 5 s（`delay.caretIdle`）后停在亮，让 Editor 可以停止重绘（ADR-0040 的 Redraw）。
- **Ctrl+Z 在编辑中的文本框里是该字段的文本撤销**（ADR-0062），提交后整个编辑成为一个 Undo Group，字段撤销栈清空。
- **输入法——现在可接受的状态**：GLFW 3.4 没有预编辑回调。桌面 Host 在 Linux 上默认用 X11 平台（Wayland 会话里经 XWayland），以 XIM 的 `XIMPreeditNothing` 风格工作：预编辑串和候选画在输入法（fcitx5、IBus）自己的浮窗里，上屏文字经字符回调作为一次插入进来。这一版接受这个状态，要求是：
  1. 文本字段进入编辑和光标移动时调 `HostInput.setImeState(window, {rect: caretRect})`，退出编辑时传 `null`，浮窗跟着光标走；
  2. 被输入法吃掉的按键（组字时的 Enter、Backspace、方向键）不再作为 `key` 事件送达，否则组字时按 Enter 会顺带提交字段；
  3. 粘贴永远可用，中文可以从剪贴板进来；
  4. 原生 Wayland（`GLFW_PLATFORM=wayland`）、Windows、macOS 没有输入法支持，这是已知限制，写进 `icicle editor --help`。
  Host 一旦送来 `ime` 事件（浏览器 Host 已经能送：`start` / `update` / `commit` / `cancel`），文本字段就在光标处内联画预编辑串，带 1 px `text.secondary` 下划线（ADR-0064 的 `composition` 装饰），它不进字段值、不进撤销栈，`commit` 时作为一次插入。内联预编辑的桌面方案（XIM on-the-spot 回调、GLFW 补丁或换窗口库）仍留给地图里"文本输入与 IME"一项。
- 数值字段不需要输入法，全角字符经 NFKC 归一后再解析。

## 键盘重复与滚动

- **按键重复**：见 Keymap。按住类输入（飞行、Gizmo 修饰键）读按住状态，不看重复事件。
- **滚动**：ADR-0062 已定（无惯性与回弹、一格 = 3 × `size.row`、整数增量以 120 ms 阻尼平滑、小数增量直接生效、滚动链、Shift 横向、叠加滚动条）。本文只补各处的滚轮含义：Viewport 里滚轮是推拉（按着右键时是飞行速度），不是滚动；Timeline 里滚轮纵向滚轨道、Shift 横向滚时间、Ctrl 横向缩放；Assets 里 Ctrl+滚轮改缩略图大小；VFX Graph 里 Ctrl+滚轮缩放、滚轮平移；数值字段与下拉从不响应滚轮；键盘导航保持焦点行可见并留一行余量（`scrollIntoView(id, "nearest")`）。
- **越界**：没有越界滚动，到头即停；拖放的自动滚动按上文公式。
- **双击**：400 ms、4 px（ADR-0062）；GLFW 读不到系统的双击时间，不做设置项。

## 交互 Token

加到 `packages/ui/src/tokens/scale.ts`，与 `motion.*`、`delay.tooltip` 同层；`reduceMotion` 只把动效时长取 0，延迟不变：

| Token | 值 |
|---|---|
| `drag.threshold` / `drag.scrubThreshold` | 4 / 3 px |
| `drag.autoScrollEdge` | 24 px |
| `delay.submenu` / `delay.submenuGrace` | 200 / 300 ms |
| `delay.menuDragSelect` | 300 ms（按住菜单按钮超过它再松开即执行） |
| `delay.dragSwitch` / `delay.dragExpand` | 500 / 600 ms |
| `delay.altTap` | 500 ms |
| `delay.keyBurst` | 500 ms |
| `delay.statusReceipt` | 4000 ms |
| `delay.toastInfo` / `delay.toastWarning` | 4000 / 8000 ms |
| `delay.caretBlink` / `delay.caretIdle` | 530 / 5000 ms |

## 机制要求

本文依赖、而 ADR-0062 尚未写出的机制（都在 `packages/ui` 或 Host 接口里，不是协议）：

1. **焦点作用域可查询**：按 Panel 判断"焦点在其内"（选中块用 focused 还是 unfocused、标签指示线用什么色），浮层开着时归打开它的 Panel。
2. **分发次序可插入**：浮层栈吞键、焦点节点冒泡、Panel 作用域、全局四段，Editor 能在 Panel 与全局两段挂 `CommandRegistry.resolve`；手势进行中优先拿到 Esc。
3. **悬停计时器**：节点级的停留计时（Tooltip 500 / 150、子菜单 200、拖放切标签 500、展开 600），指针静止判定与离开取消；安全三角的命中判断。
4. **拖动会话的落点查询**：拖动中每次移动对悬停路径上的 `drop.accept` 求值，返回接受方式以及控件要画的反馈（插入线位置、落区矩形），`drag` 层预览可以被落点隐藏（视口里换成 3D 标记）；自动滚动钩子。
5. **指针锁定**：`HostInput.setPointerLock?(window, locked: boolean)`，锁定期间指针事件带 `dx, dy` 相对位移、`x, y` 停在按下点，解锁时光标回到原位；GLFW 用 `GLFW_CURSOR_DISABLED`，浏览器用 `requestPointerLock`。不支持时数值拖改退回为不锁定。
6. **滚轮事件带修饰键**：现在 GLFW 的滚轮回调里 `modifiers` 恒为 0，Host 改为填入当前的修饰键状态（Shift 横向、Ctrl 缩放都靠它）。
7. **失焦时抬起全部按键**：窗口失去系统焦点时 Host 对每个按住的键补发 `up`，对按住的指针补发 `cancel`。
8. **输入法吃掉的按键不送达**：XIM 过滤（`XFilterEvent` 返回真）的按键不产生 `key` 事件。
9. **光标形状**：`ew-resize`、`col-resize`、`row-resize`、`not-allowed` 映射到 GLFW 3.4 的标准光标。

## 新增协议能力

按 ADR-0020，界面上能做的 agent 也要能做：

1. **`render.pick_rect {window, x, y, width, height}`**（read）→ `{entities: [{entity, sceneId?}], stale?: true}`：矩形（Window 像素坐标）内至少有一个可见像素的 Entity，读与 `render.pick` 同一张 ID 缓冲，按矩形内的像素数降序；框选用。
2. **`render.set_highlight` 增加 `layer?: string`**（默认 `"selection"`）：每个图层各有自己的 `entities`、`color`、`windows`，互相独立地设置与清除；增加 `order?: number`（默认 0），一个 Entity 在多个图层里时用 `order` 最大的那层的颜色。Editor 用 `hover` 0、`selection` 1、`active` 2。
3. **Field Hint `unit`**：`Field.unit(symbol: string)` → JSON Schema 的 `x-icicle.unit`，经 `registry.schema` / `scene.schema` 给出；`icicle.Transform.translation` 标 `m`。
4. **Host Method `host.import_files {paths: string[], folder: string}`**（control）→ `{imported: [{source, path}], failed: [{source, error}]}`：把绝对路径的文件复制进 `folder`（Project 的资产目录或代码目录，或其下的目录，从 Project 根目录算起），重名依次加 `-2`、`-3`，随后按正常的资产监听导入。Editor 没有文件系统，系统文件拖入只能经它；agent 也可以直接用它。
5. **`editor.commands` 定形**（修订 ADR-0059 的 `shortcut?`）：`[{id, title, category, keys: string[], when?, enabled: boolean, disabledReason?, checked?, params?}]`；`title` 与 `disabledReason` 为 en-US（ADR-0063），`keys` 是生效的组合键（含用户覆盖）。
6. **`editor.run_command` 增加 `interactive?: boolean`**（默认 false）：为 false 时缺必填参数返回 `editor.invalid_args`；为 true 时与 Palette 一样弹出 Quick Pick / 输入框并立即返回 `{result: {prompted: "quick-pick" | "input"}}`，供截图摆状态。错误码 `editor.unknown_command`、`editor.command_disabled`（`message` 是不可用原因）、`editor.invalid_args`、`editor.command_failed`。
7. **`editor.state` 增加**：`focus: {panel: Nullable<string>, popup: Nullable<"menu" | "popover" | "palette" | "quick-pick" | "modal">}`、`assetSelection: string[]`、`undo: {canUndo, canRedo, undoLabel?, redoLabel?, depth}`、`status: Nullable<string>`（当前回执，en-US）、`toasts: [{id, kind, text, detail?, actions: string[]}]`（en-US）。
8. 新的 Editor Command（经 `editor.run_command`，不是新方法）：`selection.set` / `add` / `remove`、`keymap.set` / `reset` / `open`、`palette.open {query?}`、`menu.open {path?}`、`assets.place {path, at?: [x, y, z]}`、`panel.move-to {panel, target: {group, edge?}}`、`entity.move-to {parent}`。悬停、焦点、拖放这类纯指针状态经 ADR-0062 的 `editor.input` 摆出。

## Considered Options

- **快捷键用一张全局表、靠注册先后覆盖**（现状）：拒绝。重复注册静默覆盖，没有作用域，文本框里的 Ctrl+Z 会撤销场景；When Clause 与分发次序一起解决。
- **When Clause 写成 TS 谓词**：拒绝。字符串能经 `editor.commands` 给 agent 看、能在 Keymap 页显示、能做冲突检测；表达式很小，解析器几十行。
- **多键序列（`Ctrl+K Ctrl+S`）**：拒绝。理由见 Keymap。
- **所有键按物理位置匹配**：拒绝。非 QWERTY 布局上 Ctrl+Z 会跑到印着别的字母的键上；只有飞行这类"位置即含义"的按住键按物理位置。
- **保留 ADR-0061 的 F6 = Pause**：拒绝。F6 是 ADR-0062 与各平台通行的区域焦点循环键，可访问性优先；Pause / Step 顺移到 F7 / F8，次序与段控件一致。
- **Hierarchy 里也绑 F 对焦**：拒绝。ADR-0062 的首字母跳转先拿到字母键；有列表焦点的 Panel 不绑无修饰字母，用 Enter 与双击对焦。
- **视口里右键单击弹菜单、右键拖动才是相机**（Blender、UE 的做法）：拒绝。单击与拖动要靠阈值与时长区分，飞行起步总会误弹菜单；对象的操作在 Hierarchy 右键菜单、Shift+A 与快捷键里都有。
- **在视口里拖物体直接移动它**：拒绝。点选时手一抖就改了 Transform；移动只经 Gizmo，空拖一律框选。
- **Palette 用简单子串匹配**：拒绝。`fs` 找不到 `Frame Selection`；DP 子序列打分在千条命令上每次击键不到 1 ms。
- **Palette 与 Quick Pick 两套界面**：拒绝。外观、键盘与关闭规则完全相同，分开只会走样。
- **匹配字符用强调色高亮**（VS Code）：拒绝。强调色要可数（ADR-0058 原则 2）；用字重与亮度区分已经足够。
- **菜单高亮项用强调色实底**（macOS、Windows 11）：拒绝。ADR-0058 规定悬停与高亮不用强调色；`state.press` 叠加在 `surface.overlay` 上对比足够。
- **菜单在指针松开时才打开**：拒绝。按下即开加"按住拖到项上松开"少一次点击，专家用户更快；单击照样能用。
- **外部点击关闭菜单后把这次点击传下去**：拒绝。会在关菜单的同时误点到下面的按钮。
- **Tooltip 定时自动消失**（JetBrains 10 s）：拒绝。桌面上悬停本身就是意图；读到一半消失更糟。
- **Tooltip 跟随指针**：拒绝。锚在元素上位置稳定，不会挡住正要点的东西。
- **成功也弹 Toast**：拒绝。打断注意力，也会很快堆满；成功是就地可见的，看不见的用状态栏回执。
- **通知中心**：拒绝。Console 已经保存全部 Editor 日志与移走的 Toast，再做一个列表是重复。
- **滚轮改数值**：拒绝。滚过 Inspector 时会误改值。
- **数值阶梯（Houdini 中键）与竖拖多字段**：不做。前者依赖中键，后者与标签对齐的版式冲突；表达式与 `+=` 覆盖了批量改值。
- **拖资产进视口时生成临时实体做实时预览**：拒绝。每帧写被编辑的 World，污染 Change Feed 与 World Hash，取消时还要清理；Debug Draw 的落点标记足够定位。
- **选择进撤销栈**（Blender 的物体选择）：拒绝。撤销一次只想撤回改动，不想撤回点选；组里记前后 Selection 已经保证撤销后选中的是对的东西。
- **Play 期间仍允许撤销 Edit App 的改动**：拒绝。改的是看不见的 World，结果只会在 Stop 后才出现。
- **自己实现输入法协议拿到内联预编辑**（经 D-Bus 直连 fcitx5 / IBus）：现在不做。只覆盖 Linux 的两种输入法、维护成本高；XIM 浮窗可用，内联预编辑跟窗口库一起定。
- **滚动锁定在第一个滚动容器、不做滚动链**：不采用。ADR-0062 已定滚动链；本文不另立一套。

## Consequences

- **修订 ADR-0061**：`play.pause` 从 F6 改为 F7，`play.step` 从 F7 改为 F8；F6 / Shift+F6 是 `panel.focus-next` / `-previous`。头部 Pause 与 Step 的 Tooltip 跟着变。
- **修订 ADR-0063**：`EditorCommand.menu?` 改为由 id 命名空间推出的 `category`，主菜单结构由 `MAIN_MENU` 声明；`EditorCommand` 的完整形状以本文为准。
- **修订 ADR-0059**：`editor.commands` 与 `editor.run_command` 的形状、`editor.state` 的新字段如上；`render.set_highlight` 增加图层。
- **补充 ADR-0062**：上面的九条机制要求进交互切片；交互 Token 进 `scale.ts`。
- **补充 ADR-0048**：`keymap.toml` 热重载；用户配置目录新增 `history.toml`。
- **盘点里的缺陷随之消失**：文本框里的 Ctrl+Z 撤销场景、Tab 按绘制序、焦点环不可见、拖动没有阈值、撤销合并没有拖动结束边界（`gizmo-move-${e}-${axis}` 的合并键）。
- 纯函数都能直接写单元测试：`fuzzy.ts`（打分与排序表）、`when.ts`（解析与求值）、`keymap.ts`（解析、规范化、布局匹配、冲突）、`number-expression.ts`（语法、单位换算、错误位置）、拖改速度与取整、浮层定位、选择的归约（单击、Ctrl、Shift、区间、过滤）、Undo Group 的边界、Hierarchy 落点的三区与深度计算、Toast 队列（时长、上限、去重）。行为截图用 `icicle editor-shot` 经 `editor.input` 摆出悬停、菜单、拖放与 Tooltip。
- Editor 包里新增 `commands/registry.ts`、`commands/when.ts`、`commands/keymap.ts`、`commands/default-keymap.ts`、`palette.ts`、`selection.ts`、`undo.ts`、`drop-recipes.ts`、`feedback.ts`；`packages/ui` 新增 `fuzzy.ts`、`number-expression.ts` 与交互 Token。
