# 声音：从哪里来，在什么地方响

在 `project.icicle` 里启用 `[plugins."icicle.audio"]`，游戏就有声音。

**放一个声音。** 给实体加 `icicle.AudioSource`，选好片段。在 `flags` 里勾上空间声（`Spatial`），声音就从实体所在的位置传来：分得出左右，越远越轻、越闷。`refDistance` 以内是原来的响度，到 `maxDistance` 就完全听不见。在编辑器里选中它，会看到这两个距离的球。`doppler` 填 1，飞驰而过的东西会先高后低。

**只响一次的声音**发一条消息，可以带位置。脚步、撞击、枪声都这样做，不需要为它们建实体：

```csharp
/// <summary>隔几秒响一次的钟。</summary>
[IcicleComponent("mygame.Bell")]
public partial struct Bell
{
    /// <summary>钟声。</summary>
    [IcicleField(AssetKind = "icicle.audio")]
    public AssetHandle Sound;

    /// <summary>离下一次响还有多久。</summary>
    [IcicleField(Unit = "s")]
    public float Wait;

    public static SystemDefinition Ring { get; } = SystemDefinition.Define(
        "mygame.ring",
        on: CoreSchedules.Update,
        run: static (TimeData time, MessageWriter<PlaySound> sounds, Query<Mut<Bell>, Transform> bells) =>
        {
            foreach (var (row, at) in bells)
            {
                var bell = row.Value;
                bell.Wait -= time.Dt;
                if (bell.Wait <= 0f)
                {
                    bell.Wait = 5f;
                    sounds.Write(new PlaySound(bell.Sound, at.Translation) { RefDistance = 3f });
                }
                row.Value = bell;
            }
        });
}
```

**耳朵在哪里。** 默认就在窗口的相机上，过场动画放镜头时跟着镜头走。想放在别处，比如第三人称的人物头上，给那个实体加 `icicle.AudioListener`。

**房间。** 用一个 `icicle.Volume` 框住房间，再加 `icicle.AudioVolume`：

```toml
[entities.components."icicle.Volume"]
halfExtents = [6.0, 2.0, 4.0]
blendRadius = 1.0        # 门口一米内慢慢过渡

[entities.components."icicle.AudioVolume"]
echo = 0.3               # 回声多响
echoTime = 0.0           # 响多久，单位秒；0 表示按房间大小算
echoBrightness = 0.3     # 有地毯的房间小一些，瓷砖的大一些
walls = 1.0              # 里外的声音互相隔开
```

人站在门口时，两边的回声同时听得到。只有带位置的声音才有回声，音乐和界面的声音照原样播放。

**墙。** 房间不规则、墙会动，或者想让柱子和箱子也挡声音，再启用 `[plugins."icicle.soundOcclusion"]`：碰撞体身后的声音会变轻变闷。加一个 `icicle.SoundOcclusion` 资源，用 `layerMask` 决定哪些层算数。声音贴着或刚碰到的那个碰撞体不算，所以脚步不会被地板挡住。没有实体的声音不知道是谁发出的，把角色所在的层从 `layerMask` 里去掉，角色就不会挡住自己的脚步。碰撞体只在游戏运行时挡声音，在编辑器里试听时不挡。

**耳机。** 在设置画面里问玩家戴没戴耳机，把答案写进 `AudioMixer.Headphones`。打开后，前后上下也听得出来。用音箱时要关掉，不然听起来不对；引擎和浏览器都不知道玩家用的是哪一种。

**在编辑器里听。** 视口右上角的声波按钮让场景出声，耳朵就是视口的相机；自动播放的声音都会响，场景不会被改动。片段旁边的三角按钮单独播放那个文件。

**不靠耳朵检查。** 协议方法 `audio.status` 给出每个声音在左右耳的响度、送进回声的量、从多少赫兹起发闷、被挡住多少，还有现在听得到的房间。写检查脚本时可以直接比对这些数。

要点：

- 这些都不会改变世界：戴不戴耳机、有没有声卡，World Hash 都一样。
- 浏览器在玩家第一次点击或按键之前不出声，见[发布](publish.md)。
- 挡在中间的墙再多，也只按一堵算。2D 碰撞体不挡声音。
