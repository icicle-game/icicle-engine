# 资产回收与显存预算：显式 Release 在 Step 开头生效；驻留结果不回流到 Asset；超出预算时先降档再拒绝，从不逐出

> 平铺纹理的部分（逐页组的预算、降到低一档、从不逐出）已被 ADR-0083 取代：它们按页驻留，放不下时先让出最细一级。Release、网格、图集和粒子池仍以本文为准。

Asset 的生命周期只由显式调用决定：`assets.load` 持有一个 Asset，`assets.release` 放弃它。引擎不做引用计数，也不自动回收。Release 和加载一样，只在 Step 开头（`icicle.applyAssetLoads`）按请求顺序生效，并写出 `released` 资产事件。在它生效前，Asset 的状态不变，只是 `pending` 为真。如果 Release 生效前又对同一 Asset 调用了 `load`，这次 Release 就被撤销，不产生事件。渲染侧的驻留只在收到事件时变化：收到 `released` 时，交还 Geometry Pool 区段、整层 Texture Page、图集区域和 Material Table 记录，然后由 MeshRenderer 的 Extract 重新放置全部实体。仍被实体或其他 Asset 引用的 Asset 照样释放，效果等同于"尚未加载"：纹理退回白色占位，网格和材质不画，同时写一条 App 日志，给出引用者的数量。想知道哪些 Asset 还能放心释放，可以用只读查询列出某个 Asset 的引用者，或者列出没有任何引用者的 Asset。引用者的范围是：所有组件和 Resource 里 `asset` 字段的值（Component Schema 知道这些字段在哪），以及 Asset 解码时经 `ctx.load` 请求的依赖。什么时候释放由 Game 或 agent 决定：切关时、按自己的节奏，或者交给第三方 Plugin 里的一个 System。

每个 Texture Page Group 和 Geometry Pool 可以各自配置一个 Residency Budget，即最多向 GPU 申请多少字节。它和设备上限（`maxTextureArrayLayers`、`maxStorageBufferBindingSize`）一起限制扩容。WebGPU 不提供查询显存总量或剩余量的接口，只会在分配失败后报出 `GPUOutOfMemoryError`，所以预算只能由 App 明确设定，默认不设，只受设备上限约束。一张整层纹理放不进它的 Size Tier 时，先降档：同色彩空间、低一档的页组里还有空间，就丢掉 Baked Data 的第一级 mip 放进去。这一级 mip 正好是低一档的尺寸，不需要在运行时重采样。降到最小一档仍放不下，或者放不下的是网格、图集图像，就拒绝驻留：纹理指向品红占位，网格不画，写一条 App 日志。降档和拒绝都不会改变 Asset 的状态，`assets.info` 仍然报告 `ready`。驻留的结果取决于显卡和预算，如果让它回流成 `failed`，Game 的 System 就能看到，World 的走向会随显卡不同而改变，这违反 ADR-0003。所以驻留状态只通过 `render.residency` 和 App 日志被观察。

图集里释放出的区域先记为空洞，不立即整理。下一张图像放不下、页组本来要扩容时，先把整组仍在使用的区域按高度重新做 shelf 打包，拷进一个新数组，并改写这些区域的 Texture Table 表项，然后再试一次。重排后仍放不下，才扩容。Texture Handle 在 Asset 的整个运行期内都不回收，所以 Material Table 和 Sprite Pool 里存的句柄在重排前后都有效，也不会在释放后指向另一张纹理。

GPU 粒子池也受 Residency Budget（`icicle.particles` 的 `budget`）和设备上限约束，和 Geometry Pool 同一套规则：先翻倍，翻倍超限就只扩到够用，仍超限就拒绝。放不下的 ParticleSystem 整个不模拟也不画，按 Entity 和 VFX Effect 的代数写一条 App 日志；World 不变。粒子池的空间随 Entity 生灭腾出，所以每次 Extract 都会再试，腾出后自动出现。

Mesh SDF 池和 Instance Pool 不设预算，只受设备上限约束。网格放得下而 Mesh SDF 放不下时，网格照常驻留和绘制，只是缺 SDF 的 Section 不参与全局光照，写一条 App 日志，`render.residency` 在这个网格上报告原因。Instance Pool 还按簇数把关：一条 Render Path 的可见簇缓冲装不下所有实例的簇时，多出来的实例同样不放。只算上一幅画面用过的 Render Path 真正写的清单：透明材质不算，太阳阴影按现在的级数算。清单变多时（例如阴影多了几级），画之前先让出后来的实例；变少后自动补回。放不下的 MeshRenderer、草和水面不画，每次 Extract 把新放不下的 Entity 合成一条 App 日志；腾出空间后和粒子一样自动出现。

Scene Asset 的数据生效时（`reloaded`，或者 Release 之后重新 `loaded`），已经由它生成子树的 Scene Instance 会整棵重建子树。子树本来就是派生内容，不入档，也不进 World Hash。

## Considered Options

- **引用计数**（Bevy 的强 Handle、Godot 的 RefCounted）：拒绝。组件字段是 typed array 里的 u32，每次写入都要加减计数，而 JS 拦不住对 Chunk 列的直接写入。预加载、切关时的短暂零引用也会让 Asset 被提前卸载。
- **每次 Step 自动做 mark-sweep**：拒绝。没被引用的 Asset 往往是有意预加载的。自动回收的时机属于策略，应该由 Game 选择。标记这一步保留下来，作为只读查询；回收这一步交给调用方。
- **Release 立即生效**（现状）：拒绝。渲染侧只能从事件流得知变化，加载结果在 Step 开头生效，Release 也应在同一时刻生效。否则一次 Step 中途，有的 System 看到 Asset 已释放，有的还没看到。
- **释放仍被引用的 Asset 时报错**：拒绝。切关时 Game 要先销毁实体，等下一次 Step 才能释放，顺序很别扭。释放后引用者表现为"未加载"，并写日志，已经足够定位问题。
- **超出预算时逐出别的 Asset**（LRU）：拒绝。被逐出的 Asset 只要仍被引用，就会在画面上消失，而且要从 Asset Source 异步重读才能回来，等于流式加载。流式加载以后通过替换 `icicle.assetResidency` 来做。
- **驻留失败时把 Asset 标成 `failed`**：拒绝。理由见正文：会让 World 依赖显卡。
- **图集增量碎片整理**（逐块挪动）：拒绝。要维护空闲矩形，还要逐块决定挪不挪。按需整组重排只用一种机制，结果确定，代价只在"本来要扩容"的那次加载里出现。
- **按显卡推一个默认预算**：拒绝。WebGPU 无从得知显存大小，猜出来的数字只会让同一个 Game 在不同机器上悄悄降档。
- **Scene reload 后保留旧子树，或者逐字段 diff**：拒绝。子树是派生内容，它的运行期改动本来就不入档。diff 要定义"哪些改动算用户改的"，那就是 Prefab 覆盖了，范围太大。（覆盖后来以 Scene Overrides 实现，路径规则见 ADR-0079。）

## Consequences

- 驻留数量在一次运行里只增不减，除非显式 Release。页组和 Geometry Pool 的容量不会缩小：释放出的空间只给以后的加载复用，`render.residency` 分别报告已用量和容量。
- Geometry Pool 只做相邻空闲区段合并，不做压缩。碎片导致放不下时按拒绝处理，`render.residency` 报告最大的空闲区段，以后需要时再加压缩。
- 降档的纹理在空间腾出来后不会自动升回原档；`assets.reload` 会按当时的空间重新放置。
- 同一组输入、同样的预算和请求顺序，降档、拒绝和重排的结果都相同，所以黄金图像不受影响。测试如果要覆盖这些路径，就要显式设定预算。
- 如果有组件用 Entity 字段指向某个 Scene Instance 子树里的 Entity，子树重建后这个引用会失效，与改换 Scene 时一样。指向子树内部应使用 Scene Id。
- 设备丢失后，restore 只重读处于 ready 或 failed 的 Asset，已释放的 Asset 不会回来。降档按同样的规则重新判定。
