# 研究：实体可见性与类型图标的语义

> 调研日期 2026-11-23。对象：Unity 6（手册 6000.6，部分细节取自 2022.3 手册）、Godot 4（`master`，4.8 beta，源码 `a661dfd`）、Unreal Engine 5（`release` 分支 5.8.4，源码 `f45729c`）、Bevy 0.20.1。
> 来源：官方手册与 API 参考，以及官方仓库的源码（Godot、Bevy 公开；UE 仓库要先把 GitHub 账号关联到 Epic 账号才能打开）。没在一手来源里核对到的说法标为「推断」或「未核实」。
> 用途：给 Editor 的层级树加「眼睛」开关、类型图标和按类型筛选提供语义依据，并对上 icicle 的 Component、Scene、World Hash、Highlight、Registry 这几个概念。

## TL;DR

1. **「可见性」在主流引擎里其实是三件事，各家都分开做。**
   - **运行时可见**：Godot `visible`、UE `bHidden` 和组件的 `bVisible`/`bHiddenInGame`、Bevy `Visibility`、Unity `Renderer.enabled`。它是数据，会进场景文件，只管画不画，不停模拟。
   - **编辑器里临时隐藏**：Unity SceneVisibility、UE `bHiddenEdTemporary`。只影响编辑器视口，不进场景，也不把场景标成已修改。
   - **停用**：Unity `activeSelf`、Bevy `Disabled`、Godot `process_mode = DISABLED`。它会停掉逻辑，Unity 连渲染和碰撞一起关掉。
2. **继承有两种做法。** 一种是读时算出结果（Unity `activeInHierarchy`、Godot `is_visible_in_tree()`、Bevy `InheritedVisibility`）。另一种是切换时把标志逐个写到子项上（UE Outliner 的眼睛，以及 Unity 在 Hierarchy 里不按 Alt 的点击）。Bevy 还多一个 `Visibility::Visible`，可以压过被隐藏的父实体。
3. **拾取跟着渲染走，另外加一个「锁定/不可拾取」开关。** 看不见的东西各家都点不到。看得见但点不到，要靠单独的开关：Unity 的 Scene picking（手形图标）和 Godot 的 `_edit_lock_`。
4. **眼睛图标的交互是共识。** 点一下作用于这一项和它的后代，Unity 用 Alt+点击只切换自己。拖着划过一列眼睛可以连续刷（Godot、UE）。点中已选中的项时，作用于整个选区。父项的部分后代被隐藏时，用带点的眼睛或调暗来提示。快捷键方面，Unity 用 H 隐藏、Shift+H 孤立；UE 用 Ctrl+H 全部显示、Shift+H 只显示选中层级。
5. **类型图标的依据和各引擎的「类型」概念一致。** Godot 按节点类，脚本可以用 `@icon` 覆盖。UE 按 Actor 类，Actor 可以覆盖。Unity 没有「对象类」，所以按组件定图标，优先级是：自定义图标 > Prefab > Transform 之后的第一个组件 > Transform。**icicle 是 ECS，最接近 Unity 的做法**，但不能照抄「第一个组件」这条，因为 icicle 的 Component 没有作者排定的顺序。
6. **按类型筛选，三家都是「前缀语法 + 下拉菜单插入前缀」。** Unity 写 `t:Camera`（`:` 部分匹配，`=` 精确匹配，`-t:` 取反）。Godot 写 `type:`/`t:`（连父类一起匹配），Filter 菜单会帮你插入前缀。UE 是筛选条里的类型开关，加一个 Type 列。**icicle 的 `world.query {with, without}` 正好能当 `t:` 和 `-t:` 的后端。**

---

## 1. 可见性

### 1.1 各引擎有哪几种「可见性」

| 引擎 / 标志 | 层级 | 进存档 / 场景文件 | 影响模拟 | 随层级继承 | 影响拾取 |
|---|---|---|---|---|---|
| **Unity `GameObject.activeSelf`**（`SetActive`） | 运行时 | 是（推断：它是 GameObject 的序列化字段，Inspector 里是名字左边的勾选框 ([GameObject](https://docs.unity3d.com/2022.3/Documentation/Manual/class-GameObject.html))） | **是**。「Deactivating a GameObject disables each component, including attached renderers, colliders, rigidbodies, and scripts」，`Update` 不再调用，协程也停止 ([SetActive](https://docs.unity.com/en-us/engine/current/script-reference/unityengine/gameobject/setactive)) | 是，读时算：`activeInHierarchy` 要求「its GameObject.activeSelf property is enabled, as well as that of all its parents」 ([activeInHierarchy](https://docs.unity3d.com/2022.3/Documentation/ScriptReference/GameObject-activeInHierarchy.html)) | 间接影响（渲染器被关，画面里就没有它） |
| **Unity `Renderer.enabled`** | 运行时，组件级 | 是（组件字段） | 否，只管渲染：「Makes the rendered 3D object visible if enabled」 ([Renderer.enabled](https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Renderer-enabled.html)) | 否 | 间接影响 |
| **Unity Scene visibility（眼睛）** | 仅编辑器 | **否**。存在 `Library/SceneVisibilityState.asset`，跨会话保留 ([Scene visibility](https://docs.unity3d.com/2022.3/Documentation/Manual/SceneVisibility.html))；「without changing the scene or runtime visibility」 ([6000.6](https://docs.unity.com/en-us/engine/current/manual/working-with-scenes/scenes-manage-gameobjects/scene-visibility)) | 否，「visibility options only affect the Scene view」 | 切换时写到后代上（见 1.2） | 看不见就点不到（推断） |
| **Unity Scene picking（手形）** | 仅编辑器 | 否。「persists only in the Editor and only for the user in the Project where it was set」，也不会把场景标成已修改 ([Scene picking](https://docs.unity3d.com/2022.3/Documentation/Manual/ScenePicking.html)) | 否 | 同上 | **是**。物体照常渲染，但不能在 Scene 视图里点选，框选也跳过它（同上） |
| **Godot `visible`**（`CanvasItem`、`Node3D`） | 运行时 | 是。它是普通属性，Scene dock 的眼睛就是在改它，所以会进 `.tscn` | 否。`visible` 只决定「may be drawn」([CanvasItem](https://docs.godotengine.org/en/stable/classes/class_canvasitem.html))，处理与否由 `Node.process_mode` 单独控制 ([Node](https://docs.godotengine.org/en/stable/classes/class_node.html)) | 是，读时算：「The node is only rendered when all of its ancestors are visible」。`is_visible_in_tree()` 只沿同类祖先往上查，「An ancestor of any other type ... breaks the sequence」 ([Node3D](https://docs.godotengine.org/en/stable/classes/class_node3d.html)) | 是。2D 编辑器点选时跳过 `!is_visible_in_tree()` 的节点 ([canvas_item_editor_plugin.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/scene/canvas_item_editor_plugin.cpp#L478)) |
| **Godot `_edit_lock_` / `_edit_group_`** | 仅编辑器，但存成节点 metadata，会随场景保存（推断：metadata 默认序列化） | 是（推断） | 否 | 否（`_edit_group_` 的意思是「Children are not selectable」） | **是**。2D 点选默认跳过被锁的节点（同上，L397/L478），3D 被锁的节点不参与 gizmo 变换 ([node_3d_editor_plugin.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/scene/3d/node_3d_editor_plugin.cpp#L179)) |
| **Godot `process_mode`** | 运行时 | 是 | **是**。`PROCESS_MODE_DISABLED`：「Never processes」 | 是，默认值就是 `PROCESS_MODE_INHERIT` ([Node](https://docs.godotengine.org/en/stable/classes/class_node.html)) | 否 |
| **UE `AActor::bHidden`**（Actor Hidden In Game） | 运行时 | 是（`UPROPERTY(EditAnywhere, Replicated, Interp)`） | 否。`SetActorHiddenInGame` 只调用 `SetHidden` 和 `UpdateComponentVisibility`，碰撞和 tick 由 `SetActorEnableCollision`、`SetActorTickEnabled` 另外控制 ([Actor.cpp](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Runtime/Engine/Private/Actor.cpp#L5313-L5320)) | 作用于 Actor 的全部组件；挂在它下面的其他 Actor 不受影响（推断） | 间接影响。注释写的是「Allows us to only see this Actor in the Editor, and not in the actual game」 ([Actor.h](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Runtime/Engine/Classes/GameFramework/Actor.h#L360-L365))，编辑器里照样显示 |
| **UE `USceneComponent::bVisible` / `bHiddenInGame`** | 运行时，组件级 | 是 | 否。`bVisible` 为 false 时「the primitive is not drawn, does not cast a shadow」；`bHiddenInGame` 只在游戏里生效 ([SceneComponent.h](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Runtime/Engine/Classes/Components/SceneComponent.h#L181-L226)) | 由调用方选：`SetVisibility(bNewVisibility, bPropagateToChildren=false)`，默认不传给子组件（同上 L913-L935） | 间接影响 |
| **UE `bHiddenEdTemporary`**（Outliner 的眼睛） | 仅编辑器 | **否**，`UPROPERTY(Transient)`。注释是「used for show/hide/etc functionality w/o dirtying the actor」 ([Actor.h](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Runtime/Engine/Classes/GameFramework/Actor.h#L1332-L1335)) | 否 | Outliner 切换时写到每个后代上（见 1.2） | 间接影响（不画就点不到） |
| **UE `bHiddenEd`**（「Hide Selected At Startup」） | 仅编辑器 | **是**（`UPROPERTY()`，非 Transient）。加载时复制给临时标志：「Propagate the hidden at editor startup flag to the transient hidden flag」 ([Actor.cpp](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Runtime/Engine/Private/Actor.cpp#L1144-L1147)) | 否 | 否 | 间接影响 |
| **UE `bHiddenEdLayer` / `bHiddenEdLevel`** | 仅编辑器，由 Layer 或 Level 浏览器决定 | 否（Transient） | 否 | 按 Layer 或 Level 成组 | 间接影响 |
| **Bevy `Visibility`**（`Inherited` / `Hidden` / `Visible`） | 运行时 | 是（推断：它是普通的反射 Component，DynamicScene 按反射导出） | 否，只决定是否进入渲染提取 | 是。`Inherited` 跟随 `ChildOf` 的目标；`Visible`「will be visible regardless of whether the ChildOf target entity is hidden」 ([visibility/mod.rs](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_camera/src/visibility/mod.rs#L71-L95)) | 是，mesh picking 默认 `RayCastVisibility::VisibleInView` ([mesh_picking/mod.rs](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_picking/src/mesh_picking/mod.rs#L48-L60)) |
| **Bevy `InheritedVisibility`** | 派生 | 推断：会被反射导出，但读回后会被重算 | 否 | 它就是继承的结果，在 `PostUpdate` 的 `visibility_propagate_system` 里算，「a computed component that users should not change manually」 (同上 L149-L164) | 是（同上，`Visible` 档） |
| **Bevy `ViewVisibility`** | 派生，每帧重算 | 同上 | 否 | — | 是（`VisibleInView` 档：至少被一个相机或光源看见） |
| **Bevy `Disabled`** | 运行时 | — | **是**。「Disabled entities do not show up in queries unless the query explicitly mentions them」，它靠全局的默认查询过滤器实现 ([entity_disabling.rs](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_ecs/src/entity_disabling.rs#L1-L51)) | **否**。「this only disables the entity itself, not its children」，整棵树要用 `insert_recursive` (同上 L120-L136) | 间接影响 |

### 1.2 编辑器里怎么切换

| 引擎 | 开关写到哪个标志 | 单击 | 修饰键 | 拖动 | 多选 | 父项状态提示 | 撤销 / 脏标记 | 快捷键 |
|---|---|---|---|---|---|---|---|---|
| **Unity Hierarchy** | 眼睛写 Scene visibility，手形写 Scene picking；6.x 的新 Hierarchy 另有 Active 列（勾选框，写 `activeSelf`） ([Configure](https://docs.unity.com/en-us/engine/6000.6/manual/unity-editor/editor-windows-views-reference/hierarchy-window/configure)) | 作用于这一项和全部后代 | **Alt+点击只切换自己**：「Toggling visibility for a single object does not affect its children」 ([Scene visibility](https://docs.unity3d.com/2022.3/Documentation/Manual/SceneVisibility.html)) | 未核实 | H 切换选中项的可见性，L 切换可拾取 ([Hierarchy](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-windows-views-reference/hierarchy-window/hierarchy)) | 四种图标：可见、隐藏、「Visible parent」（自己可见、但有后代被隐藏，眼睛右下角加一个点）、「Hidden parent」；默认的可见状态只在悬停时显示 ([Hierarchy reference](https://docs.unity.com/en-us/engine/6000.6/manual/unity-editor/editor-windows-views-reference/hierarchy-window/hierarchy-reference)) | 不改场景，不标脏 | **Shift+H 孤立选中项**（「isolates all selected GameObjects and their children」，再按一次退出）；Scene 视图工具条有一个总开关，可以临时显示全部 |
| **Godot Scene dock** | 眼睛直接调用 `set_visible`，就是改运行时属性 ([scene_tree_editor.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/scene/scene_tree_editor.cpp#L349-L356)) | 只切换这一项（子项靠继承跟着隐藏） | — | **按住拖过一列眼睛可以连续刷**，整串操作合成一步撤销「Toggle Visibility of %d Nodes」（同上 L97-L165） | 点中已选中的项时，选区里的项一起切换（同上 L213-L230） | 被祖先隐藏时，眼睛按钮的 alpha 降到 0.6（同上 L853-L863） | 能撤销，场景会标脏（它改的就是数据） | — |
| **Godot 锁定 / 组** | 行内锁形和组形按钮，读写 `_edit_lock_`、`_edit_group_` metadata（同上 L231-L262、L711-L715） | 点一下解除 | — | — | 3D 视口菜单可以对选区批量加锁或成组 | — | 可撤销 | — |
| **UE Outliner** | 眼睛调用 `SetIsTemporarilyHiddenInEditor`，只写入事务缓冲：「do not call Modify, as we do not want to dirty the actor's package」 ([ActorTreeItem.cpp](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Editor/SceneOutliner/Private/ActorTreeItem.cpp#L364-L385)) | 作用于这一项，并且 `ShouldPropagateVisibilityChangeOnChildren()` 默认返回 true，把同一个值写到每个后代 ([SceneOutlinerGutter.cpp](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Editor/SceneOutliner/Private/SceneOutlinerGutter.cpp#L287-L300)) | — | **可以拖动连续刷**（`FVisibilityDragDropOp`，同上 L61-L145） | 点中已选中的项时作用于整个选区（同上 L147-L185） | 可见时眼睛透明，悬停或选中时才显示；文件夹按「有任一子项可见」显示（同上 L15-L60、L238-L255） | 有撤销事务，但不标脏 | Ctrl+H「Show All」，Shift+H「Show Selected Hierarchy」；另有「Hide/Show Selected At Startup」，写入会保存的 `bHiddenEd` ([LevelEditorActions.cpp](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Editor/LevelEditor/Private/LevelEditorActions.cpp#L4579-L4594)) |
| **Bevy** | 没有官方编辑器 | — | — | — | — | — | — | — |

### 1.3 结论

- **眼睛图标有两种流派。** Unity 和 UE 的眼睛是**编辑器视图状态**：不进场景，不标脏（UE 仍可撤销）。Godot 的眼睛**直接改运行时数据**：会进场景，可以撤销。前一种的好处是整理视图时不会误改游戏；后一种只有一个概念，所见即所存。两种都要另外提供运行时可见性，Unity 在 Inspector 里改，UE 在 Details 里改。
- **继承最好在读时算，切换时不要往子项上写。** Godot 和 Bevy 都在读时计算，Bevy 还另存一个派生组件，用户从不直接写它。UE Outliner 和 Unity 是逐个往后代写标志，所以需要「部分隐藏」的图标和 Alt 键来补救。
- **「不可拾取但可见」是一个单独的开关。** Unity 的手形图标和 Godot 的锁都是。不可见本身就意味着点不到。
- **停用模拟不该和可见性混在一起。** Unity 把两者合进了 `activeSelf`。Godot 和 Bevy 都拆开了：可见性只管渲染，`process_mode` 和 `Disabled` 只管逻辑。Bevy 的 `Disabled` 还特意不往下传。

---

## 2. 类型图标与按类型筛选

### 2.1 图标由什么决定

| 引擎 | 依据 | 覆盖方式 | 附加标记 |
|---|---|---|---|
| **Unity Hierarchy** | **组件**。「based on the components attached to that GameObject」。优先级：1. 自定义图标；2. Prefab 根（再分 variant 和 model）；3. **「The icon of the first component listed after the Transform or Rect Transform component」**；4. Transform 图标 ([Hierarchy reference](https://docs.unity.com/en-us/engine/6000.6/manual/unity-editor/editor-windows-views-reference/hierarchy-window/hierarchy-reference)) | 在 Inspector 里给对象指定图标。Preferences 的「GameObject Icons」可以选只显示组件图标或只显示默认图标（同上） | Prefab 实例有覆盖时，在左侧画一条蓝线；在 Prefab 里新加的对象带「+」角标（同上） |
| **Godot Scene dock** | **节点类**。`get_object_icon` 先找脚本图标（`@icon`），找不到就退回到类图标；脚本没有图标时，按它的原生基类去找 ([editor_node.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/editor_node.cpp#L5944-L6070)) | 脚本里写 `@icon` | 行内按钮另外显示脚本、场景实例、唯一名、分组、锁、组、可见性；tooltip 里有「Type:」（[scene_tree_editor.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/scene/scene_tree_editor.cpp#L793)） |
| **UE Outliner** | **Actor 类**。`FindSlateIconForActor` 先看 `Actor->GetCustomIconName()`，没有就用类图标 `FindIconForClass(Actor->GetClass())`；多选时取共同基类的图标 ([ClassIconFinder.cpp](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Editor/UnrealEd/Private/ClassIconFinder.cpp#L19-L75)) | Actor 子类重写 `GetCustomIconName` | Sequencer 的 spawnable 和 replaceable Actor 有叠加角标 ([ActorTreeItem.cpp](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Editor/SceneOutliner/Private/ActorTreeItem.cpp#L181-L195))；可选的 **Type 列**显示类名 ([SceneOutlinerActorInfoColumn.cpp](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Editor/SceneOutliner/Private/SceneOutlinerActorInfoColumn.cpp#L40-L60)) |

### 2.2 按类型筛选

| 引擎 | 语法 / 交互 | 匹配规则 | 非匹配项在视口里的表现 |
|---|---|---|---|
| **Unity（经典搜索框）** | Hierarchy 和 Scene 视图共用一个搜索框，内容互相同步；点放大镜可以把范围限定为按名字或按类型 ([Classic search](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-navigating-managing/editor-searching/search-classic)) | 未细述 | 「GameObjects that match the search appear in full color; everything else is grayed out」，可以在 Preferences 里关掉（同上） |
| **Unity Search（`h:` provider）** | **`t:` 按组件筛**：「Use the t prefix to search for a component. ... exact match if you use =, or a partial match if you use :」，例如 `h: t:Came`、`h: t=Camera`；`-t:LODGroup` 取反；可以和属性一起筛，如 `t:Camera #fieldofview>70`；另有 `is:hidden`、`is:visible`、`active=true` 等 ([Search scene](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-navigating-managing/editor-searching/search-overview/search-by-provider/search-project-scenes/search-scene)) | 匹配**组件**类型名，因为 Hierarchy provider「doesn't have a Type filter」，只有 Components 和 Properties 两种筛选 | — |
| **Godot Scene dock** | 搜索框写 `type:`/`t:` 或 `group:`/`g:`，多个词之间是「与」；Filter 菜单的「Filter by Type」会帮你插入 `type:` ([scene_tree_dock.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/docks/scene_tree_dock.cpp#L4475)、[L4502-L4530](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/docks/scene_tree_dock.cpp#L4502-L4530))；不认识的前缀会给出警告 | 不区分大小写的子串匹配。**沿继承链匹配**，先比脚本的 `class_name` 链，再比原生类链，一直到 `Node` 为止 ([scene_tree_editor.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/scene/scene_tree_editor.cpp#L1250-L1330)) | 只筛树，视口不变 |
| **UE Outliner** | 筛选条里的类型开关（和 Content Browser 同一套），保存的搜索会成为每个用户的自定义筛选；文本搜索支持 `-`（排除）和 `+`（精确）等高级语法，并且会搜「all columns ... whether or not they are visible」 ([Outliner](https://dev.epicgames.com/documentation/unreal-engine/outliner-in-unreal-engine)) | 按类路径精确比对；Blueprint 的类和它的父类都算匹配 ([ActorBrowsingMode.cpp](https://github.com/EpicGames/UnrealEngine/blob/f45729c0b6f097038e72b52d366a62baeca3275b/Engine/Source/Editor/SceneOutliner/Private/ActorBrowsingMode.cpp#L2000-L2020)) | 只筛树 |

### 2.3 结论

- **图标和筛选都跟着引擎的「类型」走。** OOP 引擎按类，Unity 这种「容器 + 组件」的引擎按组件。ECS 的 Entity 没有类，只能从它的 Component 集合推出一个代表组件，这正是 Unity 的第 3 条规则。
- **Unity 的「Transform 之后的第一个组件」依赖作者排定的组件顺序。** icicle 的 Component 没有这种顺序：Scene 里按注册名排序，Archetype 是一个集合。所以只能改成**按优先级挑选**。
- **筛选语法收敛到 `t:`。** Unity 和 Godot 都用 `t:` 作简写，Godot 和 Unity Search 都允许多个词组合，Unity 还支持 `-t:` 取反。下拉菜单的作用只是帮用户把前缀插进搜索框（Godot），不是另一套筛选。

---

## 3. 对 icicle 的映射（建议）

以下是推断，供 ADR 讨论用。

### 3.1 三个概念分开做

| 概念 | icicle 里的位置 | 依据 |
|---|---|---|
| **运行时可见性** | 一个普通 Component，例如 `icicle.Visibility { mode: enum(inherited, hidden, visible) }`，学 Bevy 的三态。它属于状态，所以**进 Scene，也进 World Hash**。继承的结果放进一个**派生** Component（`derived: true`，见 `packages/core/src/component.ts` 的 `ComponentOptions`），在 `postUpdate` 里沿 Hierarchy 计算，**不进 Scene，也不进 World Hash**（ADR-0012、ADR-0019 对派生数据的分类）。Extract 读这个派生值，决定 Instance Pool 和 Sprite Pool 里画不画 | ADR-0011 规定「频繁开关的状态用字段里的标志位表示，不靠增删 Tag」，所以用字段而不是 `Hidden` Tag，否则每次切换都要迁移 Archetype。`postUpdate` 在 Edit Mode 下照常运行（ADR-0027），编辑器里改了值，画面马上就变 |
| **编辑器隐藏**（层级树里的眼睛） | **渲染侧状态**，和 Highlight、View Override 同一类：比如加一个 `render.set_hidden { entities }`，Extract 时跳过这些 Entity。**不进 World**，World Hash 不变，Scene 也不被标脏；App 重建后状态丢失，由客户端重新设置（ADR-0027 对渲染侧状态就是这么规定的）。Editor 按 Project 把它存在用户级存储里，对应 Unity 的 `Library/SceneVisibilityState.asset` | Unity 和 UE 的眼睛都是这个语义；ADR-0020 规定选择和 gizmo 属于客户端状态，与这里一致；agent 也能用同一个方法清理截图画面 |
| **停用模拟** | **这次不做。** 将来如果需要，参考 Bevy 的 `Disabled`（默认查询过滤器，不往下传），并在 Schedule Report 和 Inspection Protocol 里显示出来 | Unity 把它和可见性合进 `activeSelf`，Godot 和 Bevy 都拆开了；混在一起会让「隐藏」悄悄停掉物理 |

层级树里的眼睛只写编辑器隐藏；运行时可见性在 Inspector 里编辑，和别的 Component 一样，可撤销，也会进 Scene。Entity 被运行时隐藏时（派生值为 false），树里的行调暗（Godot 的 alpha 0.6），这样两种隐藏能一眼分开。

### 3.2 交互

- 单击眼睛：作用于这个 Entity 和它的后代（Unity、UE）。因为编辑器隐藏的集合在渲染侧，客户端可以直接展开 Hierarchy，把整个子树发过去，引擎不需要实现继承。
- Alt+单击：只切换自己（Unity）。
- 按住拖过一列眼睛：连续刷，最后合成一步（Godot、UE）。
- 点中已选中的行：作用于整个选区（Godot、UE）。
- 父行显示部分隐藏状态（Unity 带点的眼睛）；可见时眼睛只在悬停时显示（Unity、UE），以减少视觉噪声。
- Editor Command：H 隐藏或显示选中项，Shift+H 孤立（Unity），Ctrl+H 全部显示（UE）。命令要能在命令面板里找到。
- 撤销：编辑器隐藏不进 World 的 Undo stack。UE 把它放进事务，Unity 不放；icicle 的 Undo 是针对 World 的，建议不放。

### 3.3 拾取

`render.pick` 读的是 `icicle.sceneId` 纹理（`packages/render/src/extract/render-plugin.ts`），所以**被隐藏、没画出来的东西天然点不到**，编辑器隐藏和运行时隐藏都是这样，不需要额外处理。

「可见但不可拾取」（Unity 的手形、Godot 的锁）要单独实现，但这里有一个冲突：如果让这些 Entity 在 `icicle.sceneId` 里写 0，Highlight（它也读 `icicle.sceneId`，见 ADR-0027）就画不出它们的描边。可选方案：

- (a) `render.pick` 接受一个排除集合，渲染侧在读回时跳过，但这样点不到它后面的物体，因为一个像素只记最上面那个；
- (b) 给 `icicle.sceneId` 加一个「不可拾取」标志位；
- (c) 先不做。

建议先做 (c)，等有真实需求再定。

### 3.4 类型图标

图标按 Unity 的优先级思路来，但第 3 条改成按优先级挑：

1. 作者自定义：可选，以后再说；
2. **Scene Instance 根**（`icicle.SceneInstance`，对应 Unity 的 Prefab 图标）；
3. **代表 Component**：从一张有序表里取第一个命中的，例如 Camera > Light > SkinnedMesh > MeshRenderer > Sprite > RigidBody > Joint；
4. 默认图标，就是现在 `tree-panel.tsx` 里所有行共用的 `Box`。

这张表放在哪里有两种选择：

- **Editor 侧的表**，以注册名为键。最简单，Editor 只依赖 `core`，不必改协议（ADR-0026）。缺点是第三方 Component 只能拿到默认图标。
- **Registry 里的展示提示**，比如在 Component 上登记一个 `editor: { icon, rank }`，经 `registry.report` / `registry.schema` 交给客户端。第三方也能有图标，agent 也能读到。但这会让 Component 的定义里出现 UI 概念，而 ADR-0017 要求 Registry Entry 的数据契约保持稳定。

建议先做 Editor 侧的表，等第三方确实需要时，再把它提升成一种 Registry 种类（ADR-0017 允许 Plugin 定义新种类，例如 `editor.componentIcon`）。图标 id 用 `@lucide/solid` 的名字，Editor 已经依赖它（ADR-0026）。

### 3.5 按类型筛选

- 语法照 Unity 和 Godot：`t:sprite` 对注册名做不区分大小写的子串匹配，可以省掉 `icicle.` 前缀；`t=icicle.Sprite` 精确匹配；`-t:` 取反；多个词之间是「与」。搜索框旁边的下拉菜单负责插入 `t:`，并列出已注册的 Component（来自 `registry.schema`），像 Godot 的「Filter by Type」那样。
- 后端用现成的 `world.query { with, without }`（`packages/core/src/world-methods.ts`）。层级树现在只拉 `icicle.ChildOf`（`packages/editor/src/entity-tree.ts`），所以筛选时按需查询一次，不必把每个 Entity 的 Component 列表都同步到客户端。命中的行显示时，保留它们的祖先链（Godot 的 `keep_for_children` 也是这么做的）。
- 视口里把非匹配项灰掉（Unity）可以以后再做，作为 Highlight 的一种变体；第一版只筛树。

### 3.6 待决问题

- `icicle.Visibility` 叫什么，要不要三态。Bevy 的 `Visible`「压过被隐藏的父实体」很少有人用，用两态 `hidden: bool` 也能满足 Godot 那种语义。
- 编辑器隐藏是按 Scene Id 还是按 Entity 记。Highlight 读的是 `icicle.sceneId`，而没有 Scene Id 的 Entity 在 App 重建后无法重新对上，所以建议按 Scene Id 记，和 Editor 现有的 `entityRef` 规则一致。
- Camera 的 `layers` 位掩码（`packages/render/src/extract/camera.ts`）以后如果要给实体加 render layer，它和可见性是两个正交的维度（Unity Layer、Bevy `RenderLayers`），不要合并。

---

## 来源

**Unity**
- [Scene visibility（2022.3）](https://docs.unity3d.com/2022.3/Documentation/Manual/SceneVisibility.html)、[Scene visibility（6000.x）](https://docs.unity.com/en-us/engine/current/manual/working-with-scenes/scenes-manage-gameobjects/scene-visibility)
- [Scene picking（2022.3）](https://docs.unity3d.com/2022.3/Documentation/Manual/ScenePicking.html)
- [SceneVisibilityManager](https://docs.unity3d.com/2022.3/Documentation/ScriptReference/SceneVisibilityManager.html)
- [Hierarchy window reference（6000.6）](https://docs.unity.com/en-us/engine/6000.6/manual/unity-editor/editor-windows-views-reference/hierarchy-window/hierarchy-reference)、[Configure the Hierarchy window](https://docs.unity.com/en-us/engine/6000.6/manual/unity-editor/editor-windows-views-reference/hierarchy-window/configure)、[Manage GameObjects in the Hierarchy](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-windows-views-reference/hierarchy-window/hierarchy)
- [GameObject.SetActive](https://docs.unity.com/en-us/engine/current/script-reference/unityengine/gameobject/setactive)、[GameObject.activeInHierarchy](https://docs.unity3d.com/2022.3/Documentation/ScriptReference/GameObject-activeInHierarchy.html)、[Renderer.enabled](https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Renderer-enabled.html)、[GameObject](https://docs.unity3d.com/2022.3/Documentation/Manual/class-GameObject.html)
- [Classic search](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-navigating-managing/editor-searching/search-classic)、[Search the scene（`h:` provider）](https://docs.unity.com/en-us/engine/current/manual/unity-editor/editor-navigating-managing/editor-searching/search-overview/search-by-provider/search-project-scenes/search-scene)

**Godot**（源码 `a661dfd`）
- [CanvasItem](https://docs.godotengine.org/en/stable/classes/class_canvasitem.html)、[Node3D](https://docs.godotengine.org/en/stable/classes/class_node3d.html)、[Node（process_mode）](https://docs.godotengine.org/en/stable/classes/class_node.html)
- [editor/scene/scene_tree_editor.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/scene/scene_tree_editor.cpp)、[editor/docks/scene_tree_dock.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/docks/scene_tree_dock.cpp)、[editor/editor_node.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/editor_node.cpp)、[canvas_item_editor_plugin.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/scene/canvas_item_editor_plugin.cpp)、[node_3d_editor_plugin.cpp](https://github.com/godotengine/godot/blob/a661dfdbccc664ccca57ad76c2bb5dcd8f3fc768/editor/scene/3d/node_3d_editor_plugin.cpp)

**Unreal Engine**（`release` 5.8.4，`f45729c`；仓库需要关联 Epic 账号）
- `Engine/Source/Runtime/Engine/Classes/GameFramework/Actor.h`、`Private/Actor.cpp`、`Classes/Components/SceneComponent.h`
- `Engine/Source/Editor/SceneOutliner/Private/{ActorTreeItem,SceneOutlinerGutter,ActorBrowsingMode,SceneOutlinerActorInfoColumn}.cpp`、`Public/SceneOutlinerGutter.h`
- `Engine/Source/Editor/UnrealEd/Private/ClassIconFinder.cpp`、`Engine/Source/Editor/LevelEditor/Private/LevelEditorActions.cpp`
- [Outliner 手册](https://dev.epicgames.com/documentation/unreal-engine/outliner-in-unreal-engine)

**Bevy**（v0.20.1）
- [crates/bevy_camera/src/visibility/mod.rs](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_camera/src/visibility/mod.rs)
- [crates/bevy_ecs/src/entity_disabling.rs](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_ecs/src/entity_disabling.rs)
- [crates/bevy_picking/src/mesh_picking/mod.rs](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_picking/src/mesh_picking/mod.rs)、[ray_cast/mod.rs](https://github.com/bevyengine/bevy/blob/v0.20.1/crates/bevy_picking/src/mesh_picking/ray_cast/mod.rs)

**icicle**：ADR-0011、0012、0017、0019、0020、0026、0027；`GLOSSARY.md`（Component、Tag、Hierarchy、World Hash、Scene、Scene Id、Highlight）。
