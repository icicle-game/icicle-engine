# 可见性分为状态 Component 和 Render Hiding，不画的 Entity 不占 Pool 槽位

可见性是两个互不相干的概念。

**Visibility** 是状态。`icicle.Visibility { mode: "inherited" | "hidden" }` 进 Scene 和 World Hash，游戏里也生效；没有它等同 `inherited`。一个 Entity 不画，当且仅当它自己或沿 `icicle.ChildOf` 往上的某个祖先的 `mode` 是 `hidden`；中间节点没有可画的东西也照样传递，子项不能压过父项，Scene Instance 的根被隐藏时整棵实例子树都隐藏。派生的 `icicle.InheritedVisibility { state: "visible" | "hidden" }` 由 `icicle.visibility.propagate` 在 `postUpdate`（`icicle.transform` 之后，Edit Mode 照常运行）算出，只在值不同的地方通过写 Query 的 `get` 写入，所以没变的 Chunk 不被标脏，Edit Step 也不改 World Hash。`MeshRenderer` 和 `Sprite` 的 `requires` 带上它，插入时读作 `visible`。Scene 不存它，读回后由 `requires` 补上、由传播算对。`VisibilityPlugin`（`icicle.visibility`）在 render 包里，MeshRendererPlugin 和 SpritePlugin 依赖它。可见性只决定画不画，不影响模拟、物理和动画。

**Render Hiding** 是渲染侧状态，和 Highlight、View Override 同类：一份不画（或只画）的 Entity 列表，不改 World，不进撤销栈和 World Hash，作用于这个 App 的所有 View。`render.set_hidden { entities, only? }` 每次整体替换它，`only: true` 时只画列出的 Entity；它不按 Hierarchy 展开，后代由客户端自己列出。它存在 `state: false` 的 Object Resource `icicle.RenderHidden` 里，GPU 设备丢失后的重建照样生效。Editor 的眼睛只操作它。

两种隐藏在 Extract 用同一个判定 `drawn()`：不画的 Entity **释放它的 Instance Pool / Sprite Pool 槽位**，蒙皮 Entity 也释放 Deformer 区域。Instance Pool 的一次 cull 同时给 shadow、prepass、opaque 和 Toon 描边出 Draw Bucket，空槽位的记录是 0，所以主画面、阴影、描边、`icicle.sceneId`（拾取和 Highlight）都不用改 shader，一起消失；Sprite 从排序序列里删掉，其余 Sprite 的相对顺序不变。`render.bounds` 按 Component 算，隐藏的 Entity 仍能被对焦。GPU 设备丢失后的全量重放照样判定。以后新增的绘制者都必须调用 `drawn()`。

## Considered Options

- 只做 Component（Godot 的眼睛改数据）：点一下眼睛就改掉游戏数据、弄脏 Scene。只做渲染侧状态（Unity、UE 的眼睛）：游戏没有能存进 Scene 的可见性。
- 用 `Hidden` Tag：频繁开关的状态用 Tag 时每次切换都要迁移 Archetype。Bevy 的三态（含强制 `visible`）很少用到；两态枚举以后可以在末尾追加。
- Extract 每次往上查祖先：父项一变，Extract 不知道该重放哪些子项。切换时把标志写到每个子项上：改掉子项的状态数据。
- 在 Instance/Sprite 记录里加 hidden 标志位让 GPU cull 跳过：要改 shader，也省不下蒙皮。释放槽位的代价是显示和隐藏来回切换时重新分配并上传，在点击频率下可以忽略；以后有每帧闪烁的大量实体再改。
- 按 View 的隐藏掩码：需要 shader 标志位；多视口真要按视口隐藏时再单独决定。
