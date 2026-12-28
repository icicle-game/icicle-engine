# 主流引擎的雾、SSR 和体积类型（2026-12-28）

来源是引擎源码的默认值（Unity HDRP `master`、Flax `master`、Godot `4.8-stable`、Bevy `v0.20.1`）和 Unreal 官方文档。Unreal 源码不公开，它的默认值只写文档里能查到的；Flax 的高度雾与 Unreal 同一套公式和字段，可作旁证。

## 指数高度雾

| 引擎 | 密度 | 高度衰减 | 不透明度上限 | 朝太阳变亮 | 作用于天空 |
|---|---|---|---|---|---|
| Unreal | 界面范围 0–0.05 | 界面范围 0.001–2 | 有 | 单独的颜色和指数 | 有 |
| Flax | 0.02 | 0.2 | 1.0 | 单独的颜色，指数 4 | 有 |
| HDRP | 平均自由程 400 m | 由 `baseHeight` 0、`maximumHeight` 50 决定 | 无 | 由体积光照和 `anisotropy` 决定 | 有，最远 5000 m |
| Godot | 0.01 | `fog_height_density` 0 | 无 | `fog_sun_scatter` 0 | `fog_sky_affect` 1 |
| Bevy | 只有按距离的雾 | – | – | 有 | 无 |

共同点：密度随高度按指数衰减，沿视线的积分有闭合解；雾盖住天空；朝太阳方向更亮。

## 体积雾

| 引擎 | 范围 | 切片 | 屏幕分辨率 | 各向异性 | 去噪 |
|---|---|---|---|---|---|
| Flax | 60 m | 50–128，高档 64 | 每格 10–24 像素 | 0.2 | 时间重投影 |
| HDRP | 64 m | 64 | 12.5% | 0 | 默认是高斯滤波，不用时间历史 |
| Godot | 64 m | 64 | – | 0.2 | 时间重投影 0.9 |
| Bevy | – | 逐像素步进 64 步 | 全分辨率 | 0.5 | 可选抖动 |

共同点：视锥体素格，先算每格的散射和消光，再沿深度积分；方向光用阴影贴图；点光和聚光也参与；范围之外接解析的高度雾。

## 局部雾体积

| 引擎 | 名字 | 默认密度 | 颜色 | 边缘 | 负密度 |
|---|---|---|---|---|---|
| Unreal | Local Fog Volume | – | 反照率、自发光 | 径向淡出 | 无 |
| HDRP | Local Volumetric Fog | 平均自由程 10 m，即 0.1 | 反照率 | 每面淡出距离 | 无，另有混合模式 |
| Godot | FogVolume + FogMaterial | 1.0 | 反照率、自发光 | `edge_fade` 0.1 | 有，用来去雾 |
| Bevy | FogVolume | 0.1 | 颜色 | – | 无 |

## SSR

| 引擎 | 粗糙度上限 | 步数 | 厚度 | 屏幕边缘淡出 | 粗糙反射 | 没命中时 |
|---|---|---|---|---|---|---|
| Unreal | 文档建议 0.8 | 由质量决定 | – | 有 | 随机采样加时间滤波 | 反射捕获 |
| HDRP | 光滑度 0.9 以上 | 64 | 深度的 1% | 0.1 | 颜色模糊链（近似模式）或随机采样 | 反射探针和天空 |
| Godot | – | 64 | 0.2 m | 有 | 颜色模糊链 | 环境反射 |
| Bevy | 0.1 | 16 + 二分 4 步 | 0.25 m | – | 无 | 环境反射 |
| Flax | 0.45 | – | – | 0.1 | 颜色模糊链加时间滤波 | 环境反射 |

共同点：深度缓冲里步进；命中取场景颜色，粗糙的取更模糊的一级；没命中保留探针反射；默认只对光滑表面有效。

## 其他屏幕空间效果

| 效果 | Unreal | HDRP | Godot |
|---|---|---|---|
| 接触阴影 | 有，每盏灯可开 | 有 | 4.x 没有 |
| 屏幕空间间接光 | SSGI | SSGI | SSIL |

## 体积类型

| 用途 | Unreal | Unity | Godot | Flax | Bevy | Icicle |
|---|---|---|---|---|---|---|
| 触发 | 有 | 有 | 有 | 有 | – | 有 |
| 后处理 | 有 | 有 | – | 有 | – | 有 |
| 声音 | 有 | 有 | 有 | – | – | 有 |
| 物理参数 | 有 | – | 有 | – | – | 有 |
| 导航范围、修改 | 有 | 有 | 有 | 有 | – | 有 |
| 反射探针 | 有 | 有 | 有 | 有 | 有 | 有 |
| 局部雾 | 有 | 有 | 有 | – | 有 | **缺** |
| 间接光探针体积 | 有 | 有 | 有 | – | 有 | 有：DDGI，和光照贴图的 `probeSpacing` |
| 遮挡剔除用的体积 | 有 | 有 | 有 | – | – | 不需要：剔除在 GPU 上用深度层级做 |
| 剔除距离、HLOD、摄像机阻挡 | 有 | – | – | – | – | 没有 |

五家里至少三家有而 Icicle 没有的，只有局部雾。

## 出处

- Unity HDRP：<https://github.com/Unity-Technologies/Graphics> 的 `Fog.cs`、`LocalVolumetricFog.cs`、`ScreenSpaceReflection.cs`、`ContactShadows.cs`
- Flax：<https://github.com/FlaxEngine/FlaxEngine> 的 `ExponentialHeightFog.h`、`ExponentialHeightFog.hlsl`、`VolumetricFogPass.cpp`、`PostProcessSettings.h`
- Godot：<https://github.com/godotengine/godot> 的 `Environment.xml`、`FogVolume.xml`、`FogMaterial.xml`
- Bevy：<https://github.com/bevyengine/bevy> 的体积雾和 SSR 模块
- Unreal：[高度雾](https://dev.epicgames.com/documentation/en-us/unreal-engine/exponential-height-fog-in-unreal-engine)、[局部雾体积](https://dev.epicgames.com/documentation/unreal-engine/local-fog-volumes-in-unreal-engine)、[体积 Actor](https://dev.epicgames.com/documentation/en-us/unreal-engine/volume-actors-in-unreal-engine)、[接触阴影](https://dev.epicgames.com/documentation/unreal-engine/contact-shadows-in-unreal-engine?lang=en-US)
