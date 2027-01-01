# Shading Model 是签名固定的一组 WESL 函数加一份 Material Schema；所有 Material 的参数放在同一个按字读取的 Material Table 里

> 除了开关，Shading Model 还可以声明部件：Material 用到才编译的一段，见 ADR-0084。
>
> **Note:** Draw Bucket 的键里不再有纹理页集号：纹理按页驻留，见 [ADR-0083](0083-texture-page-cache-and-streaming.md)。

一个 Shading Model 由三样东西组成：带命名空间的注册名加版本号（如 `icicle.pbr` v1）；一份用 TS 声明的 Material Schema；一个 Shader Library 里的模块，导出签名固定的几个函数。必需的函数有四个：`surface(params, input) -> Surface` 采样纹理，得到这个模型自己的 Surface 结构；`direct(surface, light, v) -> vec3f` 算单个光源的贡献；`indirect(surface, v) -> vec3f` 算环境光和 GI；`resolve(surface, lit, v) -> vec4f` 给出最终颜色和 alpha，自发光、rim、MatCap 等不按光源累加的项在这里加。颜色不乘 alpha：画半透明物体的入口只有一个，由它统一相乘，引擎自带的和游戏的模型都一样，所以转用 `icicle::pbr` 的模型不必另外处理。`icicle::pbr` 的反光不随透明变淡，它自己先把有效 alpha 除掉。另有可选的函数：`coverage(params, input) -> f32` 给 alpha 测试用，`deform(params, vertex) -> vec3f` 是顶点位置偏移，输出要标 `@invariant`；透光的模型还能用 `transmission`、`mirror` 和 `through` 说明背后的画面怎样透过来、照出什么。光源循环归 Material Pass 的入口着色器所有，Shading Model 只提供被它调用的函数。这样，前向片元着色器和以后 visibility buffer 的 compute 解算可以调用同一组函数（ADR-0006）。

输入契约由引擎的 `icicle::shading` 模块定义：

- `SurfaceInput`：世界位置及其屏幕空间梯度、插值法线与切线、各套 UV 及其屏幕空间梯度、顶点色、实例槽位、是否正面、`MeshRenderer` 上的编号（`number`，0 到 65535）。编号让同一个 Material 的几个物体各有不同，例如第几块屏幕；它放在实例记录 `flags` 的高 16 位，不占新的位置。
- `eye()`：相机的位置。只有导入它的模型才编译进去。
- `LightSample`：指向光源的方向；颜色，已经乘上强度和距离衰减；阴影可见性，作为单独的标量给出，不乘进颜色；光源类型。
- GI 不作为输入值传入，而是一个可以对任意方向求值的函数 `icicle::gi::irradiance(dir)`。MToon 的 `giEqualizationFactor` 需要分别对上、下方向求值。

Shading Model 的函数里不能使用导数运算，不能 `discard`，也不能自己声明绑定。纹理只能通过 `icicle::texture` 采样，而且必须传入显式梯度（内部用 `textureSampleGrad`）。原因有二：T1 要在纹理页之间做非 uniform 的 `switch`，Dawn 的 uniformity 分析会拒绝放在里面的 `textureSample`，已实测；而且 compute 解算阶段本来就没有导数，只能用解析梯度。

Material Schema 和 Component Schema 用同一套字段类型（标量、`vecN`、`enum`，ADR-0011），另外多一个 `texture`，存成 Texture Handle。它是参数的 GPU 布局、TS 类型（通过声明合并给出类型化的 `create`）和 JSON Schema 的唯一来源。引擎根据它生成一个虚拟 WESL 模块，提供 `Params` 结构体和一个从 Material Table 解码出 `Params` 的函数；Shading Model 的模块 import 这个生成模块，不手写参数结构体。

Material Table 只有一个 storage buffer，以 16 字节为一个字，所有 Shading Model 共用，各 Material 的记录按 Shading Model 分区分配。每个 Material 在其中占一个生命周期内不变的槽位。槽位对应的头部记录三项：参数在表里的偏移、alpha 阈值、这个 Material 在每个 Material Pass 里落入的 Draw Bucket。剔除内核查头部就能分桶，改 Material 时只重写这一条记录，不用动 Instance Pool。因为所有 Shading Model 的绑定布局都一样，切换 Draw Bucket 只换 pipeline，第三方 Shading Model 也不需要任何新的绑定。

Draw Bucket 的键由四部分组成：Material Pass；Shading Model 加上它声明的开关取值；Render State；纹理页集号，只在页集溢出时才有。在 prepass 和阴影这两个 Material Pass 里，没有 `deform`、也不是 alpha 测试的 Material，共用一个只读位置的程序。控制 Shader Variant 数量靠三条规则：能用数据分支的就用数据分支（例如纹理句柄为 0 时不采样）；Shading Model 声明的开关组合有上限，默认不超过 8 种，超出时注册报错；Render State 的取值只由引擎枚举。

## Considered Options

- **让 Shading Model 自由写片元着色器**：拒绝。visibility buffer 的解算没法复用；光源循环散落到各个模型里，换成 clustered 光源时每个模型都要改。
- **只给一个 `shade(surface, lights)` 函数**：拒绝。WGSL 没有函数指针，光源列表的表示又随 Render Path 变化，引擎必须自己掌握循环。
- **用 WGSL 手写 `Params` 结构体，再反射出 TS 布局**：拒绝。这样就有两个来源，还要引入 `wgsl_reflect`。agent 写 Material JSON 时，需要的是带默认值、取值范围和说明的 schema，这些只能在 TS 里声明。
- **每个 Shading Model 用一个类型化的 `array<Params>` 绑定**：拒绝。绑定布局会随模型变化，visibility buffer 的统一解算需要 N 个绑定。按字解码的代价只是 `bitcast` 的 ALU 开销。
- **按 Material 的属性做编译期变体（Unity keyword）**：拒绝。变体数会指数增长，Draw Bucket 数也会随 Material 增长。
- **把 Material 做成 Entity 或 Component**：拒绝。Material 是被许多实体共享的资产，不是 gameplay 状态，而渲染侧只能在 Extract 里读 World（ADR-0007）。实体在 Component 字段里用一个 u32 引用 Material。

## Consequences

- Shading Model 在 App 构建时注册，之后冻结，和 Plugin 一样。按 id 替换引擎自带的模型（例如换掉 `icicle.pbr` 的 BRDF）时，新模型的 Material Schema 必须兼容旧的，已有的 Material 数据才能继续用。Material Schema 的布局变化必须升版本，并提供参数迁移函数，规则与 Component 相同。
- 每个片元都要从 Material Table 解码一次参数。如果 timestamp-query 实测显示这里是热点，可以改成只解码用到的字段，契约不变。
- 生成的参数模块按 Shading Model 的 id 命名（`icicle.pbr` 对应 `icicle_pbr_params`）。转换后重名的 id 在注册时就会被拒绝。
