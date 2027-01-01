# 每天的循环里什么最费时间：各编辑器的做法，和 Icicle 可以借用的

调研日期 2027-01-01，对应 issue 1449。Icicle 一侧读的是 `ec4a6a2c` 的源码，没有运行编辑器，也没有计时。

## 结论

1. 最常见的抱怨不是缺功能，是**等**和**找**：改了代码要等，出了错要自己去找那一行，字段要滚很久才看到。
2. Icicle 的底子已经不错：命令面板、多选编辑、表达式、实例覆盖、2 秒一次的恢复快照、回看过去的步，都有了。
3. 最大的空档是**引擎已经知道、编辑器没有带人过去**：编译错误里有文件和行号但点不开；协议里有“谁引用了它”和导入设置，编辑器里没有入口。这几项花费小，先做。

## 依据怎么看

- **票数**是 GitHub 上的 👍，2027-01-01 用 API 读取。票多说明想要的人多，不说明每天省多少时间；Godot 的票也偏向语言功能。
- **没有找到任何一份官方调查直接问“日常循环里什么最费时间”。** 下面的排序是我按“多久遇到一次 × 每次花多久”做的判断，不是别人的排名。
- 标 △ 的说法，只读到搜索结果里官方页面的摘录，没有打开原页。没有标的都读过原页、原始数据或源码。

### 两份官方调查的原始数据（我自己算的）

**[Godot 2026 社区调查](https://godotengine.org/article/godot-community-poll-2026)**，[CSV](https://godotengine.org/storage/data/GodotCommunityPoll2026.csv)，11,195 份。问的是“对各方面的开发**进度**满意吗”，下表是“勉强”加“不满意”的占比：

| 方面 | 占全部回答 | 去掉“不知道” |
|---|---|---|
| C# | 15.7% | 36% |
| 资产导入 | 19.3% | 22% |
| 动画 | 15.8% | 20% |
| 性能 | 12.0% | 13% |
| 编辑器易用性 | 10.9% | 11.5% |

资产导入在 18 个方面里占全部回答的比例最高。在说得出看法的人里 C# 最差，而 Icicle 正是 C# 引擎。另外，73% 的人独自工作，37% 主要用外部代码编辑器（VS Code 20%，Rider 6%）。

**[Blender 2026 调查](https://opendata.blender.org/snapshots/blender_feedback_survey_2026.zip)**（CC BY 4.0，survey.blender.org），6,421 份。“最该投入的方面”（可多选，5,944 人答）：修 bug 14.4%，资产 11.8%，界面 9.4%，都排在动画（29.7%）等创作功能之后。2,227 条自由留言里按关键词粗数：界面 5.6%，性能 4.2%，快捷键 1.6%，崩溃 1.2%，撤销只有 1 条。

## 各主题对照

### 1. 找东西与命令面板

| | 做法 |
|---|---|
| Unity | [Ctrl+K 一个窗口](https://docs.unity.com/en-us/engine/6000.7/manual/unity-editor/editor-navigating-managing/editor-searching/search-overview/search-window-reference)搜资产、包、日志等 △；[`ref:` 按依赖查](https://docs.unity.com/en-us/engine/6000.6/manual/unity-editor/editor-navigating-managing/editor-searching/search-overview/search-textual-query/search-query-operators) △；[选择历史](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-navigating-managing/selection-history)记最近 50 次，Ctrl+Shift+[ 和 ] 前后走 |
| Godot | 命令面板与几个“快速打开”是分开的窗口；[检查器](https://docs.godotengine.org/en/stable/tutorials/editor/inspector_dock.html)有筛选、收藏和前进后退 |
| Unreal | [Details](https://dev.epicgames.com/documentation/en-us/unreal-engine/level-editor-details-panel-in-unreal-engine) 有搜索、收藏、锁定 △；[引用查看器](https://dev.epicgames.com/documentation/en-us/unreal-engine/working-with-assets-in-unreal-engine)画出谁引用谁 △ |
| Figma / VS Code | [Ctrl+K 动作菜单](https://help.figma.com/hc/en-us/articles/23570416033943-Use-the-actions-menu-in-Figma-Design) △；[命令面板](https://code.visualstudio.com/docs/editing/getting-started/userinterface)里打 `?` 列出能用的前缀 |

- **需求：** 检查器钉住常用属性 [#4274](https://github.com/godotengine/godot-proposals/issues/4274) 84 票（4.4 完成）；属性分标签页 [#12270](https://github.com/godotengine/godot-proposals/issues/12270) 153 票；同时开几个检查器 [#7459](https://github.com/godotengine/godot-proposals/issues/7459) 90 票；只看改过的 [#2651](https://github.com/godotengine/godot-proposals/issues/2651) 26 票。合并命令面板与快速打开 [#9414](https://github.com/godotengine/godot-proposals/issues/9414) 只有 9 票。
- **Icicle 已有：** Ctrl+K 命令面板，中英文和 id 都能模糊匹配，最近用过的在前，`#` 找资产、`@` 找实体、`?` 列前缀（`Palette/CommandPalette.cs`）；Ctrl+P 转到资产；层级可按组件类型筛选；检查器可锁定。
- **Icicle 没有：** 检查器里的筛选（`PanelFilter` 只用在层级、控制台、资产三处）；选择历史（资产文件夹有前进后退，选择没有）；查引用；从检查器的资产字段走到那个资产（点字段是换资产，右键只有三种复制，见 `Assets/AssetReferenceMenu.cs`）。

### 2. 从改动到看见结果

| | 做法 |
|---|---|
| Unity | 长年最大的抱怨。6.6 起[进入运行默认不重载域](https://docs.unity.com/en-us/engine/current/manual/programming-environment/code-reload-serialization/code-reload/code-reloading-editor/domain-reloading)，代价是静态变量要自己清；[7.0 随 Mono 一起取消域重载](https://discussions.unity.com/t/coreclr-scripting-and-serialization-update-june-2026/1723299)；2026-10 出了实验性的[方法级重载](https://unity.com/blog/skipping-domain-reload-faster-iteration-using-the-methodreload-feature)，只换标记过的方法体，不支持 `try`、`await` 等 |
| Unreal | [Live Coding](https://dev.epicgames.com/documentation/en-us/unreal-engine/using-live-coding-to-recompile-unreal-engine-applications-at-runtime)，Ctrl+Alt+F11，运行中也能打补丁；大的结构改动靠对象重建，关掉它会崩 |
| Godot | 4.4 起游戏可嵌在编辑器里；脚本可在运行中重载，C# 还不行（#7746 仍开着） |

- **需求：** 嵌入运行窗口 [#7213](https://github.com/godotengine/godot-proposals/issues/7213) 526 票，是编辑器类最高票；C# 热重载 [#7746](https://github.com/godotengine/godot-proposals/issues/7746) 101 票；运行中更新重新导入的资产 [#9519](https://github.com/godotengine/godot-proposals/issues/9519) 91 票；C# 工具脚本重载 [#9001](https://github.com/godotengine/godot-proposals/issues/9001) 71 票。Unity [讨论串](https://discussions.unity.com/t/why-is-domain-reload-sooo-slow-and-will-this-ever-be-fixed/798176)里有人报告每改一次脚本编辑器锁 12–14 秒，其中编译只占 2.18 秒（2020 年，个人报告）。
- **运行时调好的值留下来：** Unreal 有 [Keep Simulation Changes](https://dev.epicgames.com/documentation/unreal-engine/keep-simulation-changes?application_version=4.27)，选中按 K，只对关卡里原有的物体有效（4.27 文档）。Unity 没有，[讨论串](https://discussions.unity.com/t/copy-play-mode-values-to-scene/842841)里的办法是一个组件一个组件地复制，有人说东西一多就不现实。
- **Icicle 已有：** 保存 `.cs` 后编辑中的场景自动重建并保留改动（`GameCode.cs`，文件静下来 150 毫秒后触发）；游戏画面就在编辑器里；可以回看过去的步，并从那里继续（`docs/guides/rewind.md`）。后一项在这几家里没有看到同样的做法。
- **Icicle 没有：** 运行中的游戏沿用开始时的代码（`GameCode` 只跟编辑的那个 App）；停止就“丢弃运行期间的改动”（`commands.playStopDescription`）；看不到重建花了多久、花在哪里。

### 3. 批量编辑与复制粘贴

| | 做法 |
|---|---|
| Unity | 多选编辑共有的组件，值不同显示横线，右键标签可选用哪一个的值 △ |
| Unreal | [Property Matrix](https://dev.epicgames.com/documentation/en-us/unreal-engine/property-matrix-in-unreal-engine)：物体一行、属性一列，可同时改几千个 |
| Blender | 按住 Alt 改一个值，作用于全部选中（[源码](https://github.com/blender/blender/blob/main/source/blender/editors/interface/interface_handlers.cc) `USE_ALLSELECT`）；修改器、材质可“复制到选中” △ |
| Godot | [4.7](https://godotengine.org/releases/4.7/) 起可整段复制粘贴检查器的分组（PR 111469） |
| Figma | [选中各处相同的图层](https://help.figma.com/hc/en-us/articles/21523793229463-Identify-matching-objects)一起改；按相同填充、描边等全选 △ |

- **需求：** 整段复制粘贴 [#13343](https://github.com/godotengine/godot-proposals/issues/13343) 只有 17 票，不过官方发布说明称它呼声很高 △。编辑器里处处可用复制粘贴 [#955](https://github.com/godotengine/godot-proposals/issues/955) 47 票。
- **Icicle 已有，而且比多数完整：** 多选显示 `—`，拖动时各自按相同增量变化，`+=`、`*=` 对每个各自生效，支持单位和函数（ADR-0066）；字段可复制、粘贴、重置；组件可复制、粘贴值。
- **Icicle 没有：** 把复制的组件贴给**还没有它**的实体（命令只取已有该组件的实体，`Inspector/InspectorPanel.cs` 的 `EntitiesHaving`；要先添加再粘贴）；一次复制几个组件；选中同类（同一个网格、材质或源场景）；表格视图。

### 4. 撤销

| | 做法 |
|---|---|
| Unity / Blender | 都有可以点的[历史列表](https://docs.unity3d.com/Manual/UndoWindow.html) △；Blender 还有[调整上一步（F9）](https://docs.blender.org/manual/en/latest/interface/undo_redo.html)和重复上一步 △ |
| Godot | 4.0 起每个场景各有一份历史（[#1630](https://github.com/godotengine/godot-proposals/issues/1630)）和历史面板（[#953](https://github.com/godotengine/godot-proposals/issues/953)） |

- **需求：** 重做撤销使其可预料 [#2109](https://github.com/godotengine/godot-proposals/issues/2109) 64 票（4.0 完成）。历史面板只有 10 票。重要的是**不出意外**，不是列表。
- **Icicle 已有：** 256 步，按手势分组，带名字（“撤销 更改位置”），改名、移动、改内容都能撤，撤销后选中的东西也回来。
- **Icicle 的缺口：** “应用到源场景”会**清空整个撤销历史**（`InspectorPanel.cs`，`Undo.Clear()`）；删除资产不能撤销，而且是直接删文件，不进回收站（`RootFs.cs` 的 `File.Delete`）；换场景也清空历史。

### 5. 出错时带人到出错的地方

| | 做法 |
|---|---|
| Unity | 控制台的调用栈是[链接](https://docs.unity.com/en-us/engine/6000.7/manual/unity-editor/editor-windows-views-reference/console-window/stack-trace)，点了就在外部编辑器打开那一行 △ |
| Godot | [4.6](https://godotengine.org/releases/4.6/) 起输出里的文件可点；[外部编辑器](https://docs.godotengine.org/en/stable/tutorials/editor/external_editor.html)用 `{file} {line} {col}` 模板，4.5 起自动认出常见的编辑器 |
| Unreal | 5.8 把打开源码改成异步，不再卡住编辑器 △ |

- **需求：** 点路径打开脚本 [#1628](https://github.com/godotengine/godot-proposals/issues/1628) 23 票（4.6 完成）；平时不弹、有错才弹出调试面板 [#8507](https://github.com/godotengine/godot-proposals/issues/8507) 46 票（4.3 完成）；停止后仍能看到最后的错误和调用栈 [#10063](https://github.com/godotengine/godot-proposals/issues/10063) 13 票。VS Code 里“列出整个项目的错误，不只是打开的文件”（JS/TS）[#13953](https://github.com/microsoft/vscode/issues/13953) 有 1,511 票。
- **Icicle 现状，这是最大的空档：**
  - 编译错误的文字里已经有 `路径(行,列): error CS…`（`RoslynGameLoader.cs` 的 `CompileFailure`），但提示和控制台里都只是文字。
  - 控制台的行没有“打开”动作，右键只有复制和清空（`Console/ConsolePanel.cs`）。
  - `host.open_code` 只收 `path`，不收行号。Linux 和 macOS 上运行 `code <项目> <文件>`；Windows 上调用的是系统的“打开方式”（`OpenAs_RunDLL`）。换编辑器只能靠环境变量 `ICICLE_CODE_EDITOR`，设置里没有这一项（`ProjectTools.cs`）。
  - 运行时异常只记 `ex.Message`（`Icicle.Core/App/AppDriver.cs`，“The Driver paused: a Step failed”），没有调用栈，也没有是哪个 System。脚本带着 PDB 编译，行号本来拿得到。

### 6. 多场景与预制体

| | 做法 |
|---|---|
| Unity | 选中实例点“打开”，[在原位编辑预制体](https://docs.unity3d.com/Manual/EditingInPrefabMode.html)，其余场景可见但锁住 △；2020.1 文档说退出后这些改动就不能再撤销 △ |
| Godot | 每个场景一个标签页；4.6 加了列出全部打开场景的菜单，以及改名移动后仍有效的节点 id |

- **需求：** 把实例里的改动应用回原场景 [#7649](https://github.com/godotengine/godot-proposals/issues/7649) 176 票；“可编辑的子节点”更好用 [#3248](https://github.com/godotengine/godot-proposals/issues/3248) 120 票；复制出来的到底是共用还是独立 [#317](https://github.com/godotengine/godot-proposals/issues/317) 115 票；把节点换成场景实例 [#4991](https://github.com/godotengine/godot-proposals/issues/4991) 57 票。
- **Icicle 已有：** 直接在实例里改，差异记成覆盖；可逐项还原或应用到源场景；场景继承（Scene Variant）和流式子场景。Godot 票数最高的那条，这里已经有了。
- **Icicle 没有：** 从实例一步打开源场景（双击只是对准镜头）再一步回来；同时打开两个场景；每次打开项目都从起始场景开始，不是上次那个（`SceneSession.StartAsync`）。

### 7. 资产导入与替换

| | 做法 |
|---|---|
| Unity | 贴图、模型等可[并行导入](https://docs.unity.com/en-us/engine/6000.6/manual/assets-and-media/import-assets/parallel-import) △；有[导入记录窗口](https://discussions.unity.com/t/reducing-assets-import-times-in-unity/1702346)，列出原因和用时 △ |
| Unreal | [监视文件夹自动重新导入](https://dev.epicgames.com/documentation/en-us/unreal-engine/reimporting-assets-automatically-in-unreal-engine)；[替换引用](https://dev.epicgames.com/documentation/en-us/unreal-engine/consolidating-assets-in-unreal-engine)把几个资产并成一个 △；移动后留下转向文件，要另外清理 △ |
| Godot | 有高级导入设置窗口；文件有自己的 UID（[#11223](https://github.com/godotengine/godot-proposals/issues/11223) 在讨论怎样存放） |

- **需求：** 见上面的调查，资产导入是 Godot 用户最不满的一项。重做 3D 导入流程 [#1823](https://github.com/godotengine/godot-proposals/issues/1823) 77 票、[#8756](https://github.com/godotengine/godot-proposals/issues/8756) 44 票；模型直接当网格导入 [#7494](https://github.com/godotengine/godot-proposals/issues/7494) 70 票。“改名应当改掉引用” [godot#3163](https://github.com/godotengine/godot/issues/3163) 59 票。
- **Icicle 已有：** 外部改了文件就重新载入；改名移动不断引用（Asset Id），也没有转向文件要清理；删除前列出会断的引用。
- **Icicle 没有入口：** 协议能读写导入设置并给出每种导入器的字段表（`asset.configure`、`asset.importers`），编辑器里没有任何地方能改；`asset.referrers`、`asset.unreferenced`、`asset.broken_refs` 也都没有界面。

### 8. 崩溃后的恢复

| | 做法 |
|---|---|
| Blender | 默认每 2 分钟自动保存，只留一份，编辑模式里的改动不含在内 △ |
| Unreal | 自动保存，加一个默认关闭的 [Recovery Hub](https://dev.epicgames.com/documentation/unreal-engine/recovery-hub-in-unreal-engine)，能重放操作 △ |
| Godot | [恢复模式](https://docs.godotengine.org/en/stable/tutorials/editor/project_manager.html)：停用插件和工具脚本再打开；没有场景自动保存 |
| VS Code | 退出不丢未保存的改动；[本地历史](https://code.visualstudio.com/docs/sourcecontrol/history)每个文件默认留 50 份，删掉的也能找回 △ |

- **需求：** Godot 自动保存 [#940](https://github.com/godotengine/godot-proposals/issues/940) 只有 14 票，从 2020 年开到现在。
- **Icicle 已有，而且更好：** 场景有改动时最多每 2 秒写一份快照，下次打开时问要恢复还是丢弃（`SceneSession.cs`）；游戏在另一个 App 里跑，它坏了编辑的场景还在。**这一项不用再投入**，除了删掉的资产找不回来。

### 9. 快捷键与自定义

| | 做法 |
|---|---|
| Unity | [快捷键窗口](https://docs.unity.com/en-us/engine/6000.6/manual/unity-editor/editor-navigating-managing/shortcuts-manager.md)，可存多套 |
| VS Code | [按键搜索、查冲突，扩展提供别家的键位](https://code.visualstudio.com/docs/getstarted/keybindings)，可打印的速查表 |
| Blender | 任何工具或菜单项都能右键加进“快速收藏”（Q）△；另有一套“业界通用”键位 △ |

- **需求：** 鼠标也能设快捷键 [vscode#3130](https://github.com/microsoft/vscode/issues/3130) 1,943 票。Godot 这边很低，多数是补某一个缺的键，例如停用节点 [#7715](https://github.com/godotengine/godot-proposals/issues/7715) 93 票、逐帧运行 [#3105](https://github.com/godotengine/godot-proposals/issues/3105) 40 票（Icicle 有，F8）。
- **Icicle 已有：** 快捷键页可搜索、可按键反查、标出冲突、改动立即生效；保存布局；四套主题。

## 给 Icicle 的点子，按省下的时间排

大小：**S** 一个面板或命令，不动协议；**M** 几处代码，或改一个协议方法；**L** 新机制，要先单独决定。

| # | 点子 | 现在 → 变成 | 依据 | 大小 |
|---|---|---|---|---|
| 1 | **点错误就到那一行** | 见第 5 节 → `host.open_code` 加 `line`、`column`；控制台里带位置的行双击或回车打开；“无法重建游戏”的提示多一个“打开第一处错误”；设置里能选代码编辑器，认出装了哪些 | Godot 4.6、Unity 都这样；#1628、#8507 | M |
| 2 | **运行时异常说清在哪里** | 只有一句 `ex.Message` → 记下 System 名和项目代码里最上面那一帧的文件与行，点开即到 | #10063；Unity 的调用栈链接 | M |
| 3 | **把运行时调好的值带回场景** | 停止就丢 → 选中实体，“把改动带回场景”，只写作者在运行中亲手改过的字段，成为一个撤销步。引擎已能认出这些改动（`StepHistory.cs` 的 `edit`），但现在只记第一处 | Unreal 的 K 键；Unity 讨论串 | M |
| 4 | **检查器里的筛选** | 没有 → 检查器里 Ctrl+F，按字段名（中英文）留下匹配的行，加一个“只看改过的” | #4274 84 票、#12270 153 票、#2651 | S |
| 5 | **导入设置的界面** | 只有协议和 `.import` 文件 → 选中源文件时，检查器按导入器给的字段表画出设置，多选一起改；再加“从磁盘替换…”，保留 Asset Id | 资产导入不满比例最高；#1823、#8756 | M |
| 6 | **从引用走到资产，从资产走到引用者** | 都走不到 → 资产字段右键加“在资产里显示”“打开”；资产右键加“谁在用它”，选一个就跳过去 | Unity `ref:`、Unreal 引用查看器 | S；查没有载入的文件是 M |
| 7 | **选择的前进后退** | 没有 → 视口、层级、检查器里 Alt+← / → 和鼠标侧键，实体与资产混在一条历史里 | Unity 记 50 次；Godot 检查器有 | S |
| 8 | **运行中换上新代码** | 要停下再运行 → 第一步在状态栏写出重建用时（编译、载入各多少）；第二步“用新代码重玩到这一步”，借用已有的重跑 | #7746 101 票、#9001；Unity 从 6.6 到 7.0 都在做这件事 | 第一步 S，第二步 L |
| 9 | **打开源场景再回来** | 先在资产里找到它 → 实例右键和检查器标题加“打开源场景”，顶部留“回到 X”；同时让“应用到源场景”能撤销，不再清空历史 | #7649 176 票、#3248 120 票；Unity 的原位编辑 | 打开 S，可撤销 M |
| 10 | **选中同类，组件贴给没有它的实体** | 见第 3 节 → “选择相同的网格 / 材质 / 源场景”；粘贴时没有该组件就加上；一次复制几个组件 | Figma、Blender；Godot 4.7 | S |
| 11 | 打开时回到上次的场景 | 总是起始场景 → 记住每个项目上次的场景 | VS Code 恢复上次状态 | S |
| 12 | 删掉的资产能找回 | 直接删文件 → 移到系统回收站，提示里说明。仍不入撤销栈，与 ADR-0066 一致 | VS Code 本地历史 | S–M |
| 13 | 替换引用 | 没有 → 在“谁在用它”里把全部引用换成另一个资产，一步撤销 | Unreal 替换引用 | M |
| 14 | 命令没有匹配时直接列出资产和实体 | 要先知道 `#`、`@` → 命令结果下面自动列出 | #9414、#5586，票都不多 | S |
| 15 | 在菜单里右键就能改快捷键 | 要去设置里找 → 右键菜单项，“设置快捷键…” | Blender △ | S |

**建议先做 1、2、4、6、7、10。** 它们小，引擎的能力大多已经在，每天都会碰到。3 和 5 接着做。8 先做计时，看到真实数字再决定要不要第二步。

两处要先定的事：
- **3 与 ADR-0066 不冲突**：运行时的改动仍不入撤销栈，入栈的是“带回场景”这一次写入。运行中新生成的实体带不回来，要明说。
- **8 的第二步**：换了代码以后，重跑的结果本来就会不同，现在每 60 步一次的 World Hash 核对会叫停。要么不核对并写明“可能与刚才不同”，要么不做。

## 明确不该学的

- **Unity 为了快而让静态变量跨运行留着。** 错误只在第二次运行出现，作者还要学一套清理标记。Icicle 每次运行都是新的 App，应当保住。
- **Unity 的方法级重载、Unreal 的 Live Coding 补丁。** 前者禁掉一大片 C# 语法，后者的文档自己写着哪些情况会崩。对确定性引擎，半新半旧的代码更难解释。
- **Unreal 移动资产后留下转向文件。** Asset Id 已经解决，不必带来另一件要清理的东西。
- **Godot 分成几个窗口的快速打开。** 自己的用户也在要求合并；保持一个入口。
- **停止运行时自动保留所有改动。** 物理和脚本改的值会混进来。只在作者要求时带回，只带亲手改的。
- **把选择放进撤销栈（Blender）。** ADR-0066 已拒绝，理由成立；第 7 项的历史正好补上。
- **现在就做属性表格、几套别家键位、可点的撤销历史。** 票数低，或多选编辑已覆盖大半。等有人要再说。
- **更多的自动保存选项。** 2 秒一次的快照已经比别家密，加间隔、份数设置只是多出要理解的东西。

## 没能核实的

- **Unreal 的票数**：没有找到公开的排名。**Unity** 员工说过不公开路线图票数，互动路线图也[已改为只读](https://discussions.unity.com/t/interactive-public-roadmap-changes/1693017) △。所以票数依据几乎全来自 Godot 和 VS Code。
- **Blender 手册和调查网页**拒绝自动读取；手册只看到摘录，调查用的是公开数据包。Right-Click Select 已停用、只剩归档，没有拿到票数排名。
- **Unity 崩溃后的场景恢复**：只有论坛说法，互相矛盾，所以没有写进对照。
- **Godot“编辑器易用性”不满的具体原因**：调查没有问。
- **Icicle 的重建、导入、进入运行各要多久**：没有测。第 8 项的价值取决于这个数字。
- 关于 Icicle“没有”的说法都来自读源码和界面文字，没有在运行的编辑器里点过；走查那张票（1450）可以顺手确认。
