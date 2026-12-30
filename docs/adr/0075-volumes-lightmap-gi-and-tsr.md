# 可组合 Volume 基底、零额外绑定 Lightmap GI 与默认 TSR 时域超分

> **Note (.NET 11):** Amended/superseded for the .NET 11 dual-target migration by [ADR-0076](0076-dotnet11-dual-target-migration.md).

为引擎补齐三项核心能力，同时严格守住包依赖边界、WebGPU Core 默认绑定上限、World Hash 确定性与 Agent-First 协议一致：

1. **TSR 作为 `auto` 一般默认**：新增跨平台纯 WGSL 计算时域超分后端 `"tsr"`（`packages/render/src/upscale/wgsl-tsr.ts`），仅使用两张 `rgba16float` 历史纹理（`icicle.tsrHistory` 与 `icicle.tsrMetadata`，2/4 storage textures）并复用现有 `createWgslRcas`。当 `upscaling.enabled` 开启且 `backend: "auto"` 时，桌面与纯 WebGPU 宿主优先选择真实外部厂商 SDK（DLSS / XeSS / FSR4 / 外部 FSR3 / DirectSR / MetalFX），**跳过内置 `builtin-vulkan-compute`**，在一般环境下默认解析为 `"tsr"`；显式指定 `--upscaler fsr3` / `wgsl-fsr` / `wgsl-fsr1` 仍原样生效。`upscaling.enabled` 默认保持 `false`，以免改变 1:1 未抖动场景与黄金图。
2. **Core 共享可组合 `Volume` 基底**：因为 `render`、`physics`、`audio` 为兄弟包、仅共同依赖 `core`（`test/package-graph.test.ts`），将 `Volume`（`box`/`sphere`/`capsule`、旋转/非均匀缩放世界米制 SDF、smoothstep `blendRadius`、`unbound`、`priority`）、`VolumeTarget`、`TriggerVolume`（`VolumeEntered`/`VolumeStayed`/`VolumeExited`）、`KillVolume`（`VolumeHazard`）与只读 `volume.*` 协议方法统一沉淀到 `packages/core/src/volume.ts`；各子系统只附着自己的领域组件，领域数据的收集、`(priority, entity)` 排序与按权重混合也只有 `VolumeMath.Collect` / `VolumeMath.Blend` 一份。Volume 的位置有两种问法：每帧的 System 用传播得到的 `GlobalTransform`；在两次 Step 之间提问的协议方法与烘焙、以及不能看到插值位姿的固定步进，用 Transform 当下算出的位置（`now`）：
   - **Render**：`PostProcess` 与 `SkyEnvironment` 实体挂载 `Volume` 后在 `extractLighting`（`after: ["icicle.views.extract"]`）按相机位置与 `(priority, entity)` 平滑混合在非体积全局基底之上，零重复字段。字段表只有 Component Schema 一份：默认值、混合（浮点数按权重线性，其余字段在权重过半时取上层，`envRotation` 转较近的方向）与 `render.lighting_info` 的汇报都由它推出，加一个字段只改 Schema、它的 C# 属性和使用它的 Feature。`FogVolume` 也附着在 Volume 上，但重叠时相加（见 ADR-0080）。
   - **Physics & Nav**：`PhysicsVolume` 仅修改 `Velocity` / `CharacterMove`，**绝不改写** `RigidBody.gravityScale` / `linearDamping`（二者在 Jolt `builtFrom` 指纹中，改动会销毁重建刚体），并通过 `PhysicsVolumeSet` 排在 `NavPlugin` 之后、`PhysicsSet` 之前以消除 `ambiguity: "error"` 冲突；`BlockingVolume` 仅在维度实际变化时同步静态 `Collider`，关闭（`Enabled` 清零）时没有刚体；`NavBoundsVolume` 对盒体执行 6 平面三角形裁剪，`NavModifierVolume` 支持高优先级 `include` 覆盖 `exclude`。
   - **Audio**：`AudioVolume` 在 `AudioRuntimeStore.syncStep` 按活跃 `AudioListener` 位置非破坏性乘入运行期总线倍率，**不改写**状态资源 `AudioMixer`，保持 World Hash 不变。
3. **零额外 WebGPU 绑定的 Lightmap GI**：Visibility Buffer `visResolve` 已达 WebGPU Core 默认上限（4/4 bind groups、8/8 storage buffers、16/16 sampled textures）。Lightmap GI 不提高 `requiredLimits`、不增设任何绑定：
   - 复用 `GeometryPool` Stream 9 已贯通的 `uv1`（补齐内置几何体非重叠 `uv1` 与通用 6 向 box-projection 打包器）。
   - 将 `InstancePool` 单条记录由 28 words（112 B）扩至 32 words（128 B，16 B 对齐），存放 `lightmap_texture`、`lightmap_params` 与 `lightmap_st`（动态物体复用 `lightmap_st.rgb` 存放三线性插值后的 `Light Probe` 辐照度）。
   - 烘焙图集以线性 RGBM HDR（`maxRange = 16.0`）编码并生成完整 mip 链，上传到现有 `TexturePages` 线性 `rgba8unorm` wrap 页组（支持设备丢失 `onSession` 自动重传）。
   - CPU 确定性 BVH 多弹射光追烘焙器（无墙钟调用、分层余弦采样、双边降噪、缝隙膨胀、由 `LightmapImportanceVolume` 划定密度与 3D 探针网格）经 `AssetStore.reread()` 按需读取 GPU 上传后释放的 CPU 网格与材质，零常驻内存膨胀；经 `icicle::gi` 的 `set_lightmap_irradiance` 统一服务 Forward+ 与 Visibility Buffer，保持 `specular_indirect` 仍读取 DDGI/半球光照。
   - 烘焙与绘制用同一份读法看 Scene：灯光与天空来自 `LightingComponents.ReadIllumination`，每段显示的材质来自 `MaterialOverridePairs.Shown`，材质对间接光的表面来自 `GiSurfaceMaterial.Of`（DDGI 的 Global SDF 也读它），衰减是 `SceneLight` 里的一份 WESL 与一份 C#。规则以屏幕为准：
     - `Blend` 材质既不挡光也不反弹，本身仍可接收光照贴图；按颜色或不透明度透射不做。
     - `castShadows = 0` 的灯在 `bakeDirect` 的直接光里不被遮挡；弹射点上的光照常被几何体遮挡，与 DDGI 相同。
     - 天空只取全局设置与不限范围（`Unbound`）的 Volume；有界 Volume 按相机位置混合，不进入烘焙。
     - 屏幕上不绘制的网格（某一段没有已加载的材质）不参与烘焙。
     - Mesh SDF 只存第一套 UV，所以第二套 UV 只有烘焙会读，DDGI 不读。
   - 编辑器完全通过 Inspection Protocol 接入（`volume.list` + `render.debug_draw` 视口线框、`entity.create` 预设、`lightmap.bake`/`lightmap.clear` 命令与 `lightmap`/`lightmapDensity` 视图模式）。

## Considered Options

- **TSR 默认策略**：曾考虑继续让 `builtin-vulkan-compute` 截获硬件 Vulkan 的 `auto`，或将 `wgsl-fsr` 保持为默认。跳过内置回退并默认 `"tsr"` 能让浏览器、无头、软件与无厂商 SDK 的桌面硬件获得一致的时域重建与抗闪烁行为，同时保留真实厂商 SDK 优先与显式 `fsr3` 路径。
- **Lightmap GI 绑定方式**：曾考虑为光照贴图新增独立 `@group` 或采样纹理并提高 `requestDevice` 的 `requiredLimits`。这会破坏 WebGPU Core 默认设备兼容性；复用 `TexturePages`（RGBM）与 `InstancePool`（128 B）以 16 B/实例的代价实现了零新绑定。
- **Volume 归属**：曾考虑在 `render`/`physics`/`audio` 各自实现独立体积组件，或依赖 Jolt `Sensor` 实现 `TriggerVolume`。前者会造成几何 math 与 gizmo 协议三份重复，后者无法覆盖 `CharacterController` 且强耦合 Jolt；`core` 共享基底最小且可组合。

## Consequences

- `InstancePool` 步长由 112 B 变为 128 B（+14.3% 实例缓冲占用），换取零额外绑定开销的静态光照贴图与动态探针支持。
- `lightmap.bake` 在 GPU 模式下通过 `assets.reread()` 重新解码网格/材质，烘焙阶段有一次性 IO/解码开销，但运行期零额外 CPU 网格驻留。
- `AudioPlugin`、`PhysicsPlugin`、`NavPlugin` 与 `LightingPlugin` 均声明依赖 `VolumePlugin`，使任意使用上述插件的 App 自动具备 `volume.*` 协议与编辑器线框可视化。
