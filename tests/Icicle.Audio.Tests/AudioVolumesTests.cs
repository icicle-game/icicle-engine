using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Audio.Tests;

public sealed class AudioVolumesTests
{
    private sealed class GainRecorderBackend : IHostAudio
    {
        public List<float> Gains { get; } = [];
        public string Backend => "test";
        public AudioBackendState State => AudioBackendState.Running;
        public int SampleRate => 48_000;
        public void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format) { }
        public void UnloadClip(int clipId) { }
        public void SetListener(in AudioListenerPose pose) { }
        public void PlayVoice(int voiceId, in AudioVoiceParams parameters) => Gains.Add(parameters.Gain);
        public void UpdateVoice(int voiceId, in AudioVoiceUpdate update) => Gains.Add(update.Gain);
        public void StopVoice(int voiceId) { }
        public void Dispose() { }
    }

    [Fact]
    public async Task AppliesListenerRelativeSmoothBusMultipliersWithoutMutatingAudioMixer()
    {
        var backend = new GainRecorderBackend();
        var assets = new PluginDefinition(
            "test.audio_vol_assets",
            register: [new MemoryAssetSource("test.audioVolFiles", new Dictionary<string, byte[]>
            {
                ["tone.wav"] = AudioTestFixtures.MakeWav(8_000, 1, 100),
            })]);

        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, AudioPlugin.Instance, assets],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: backend)));
        await app.StartAsync();

        var client = new ProtocolClient(new InspectionServer(app).CreateHandler());
        var clip = app.Assets.Load("icicle.audio:tone.wav");
        await app.Assets.SettledAsync();

        var listener = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })),
            AudioComponents.AudioListener.Init(("active", "active"), ("priority", 0), ("gain", 1f)));

        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            AudioComponents.AudioSource.Init(
                ("clip", clip),
                ("bus", "sfx"),
                ("gain", 1f),
                ("state", "playing"),
                ("flags", (uint)AudioSourceFlags.Loop)));

        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(
                ("shape", "box"),
                ("halfExtents", new[] { 2f, 2f, 2f }),
                ("blendRadius", 2f),
                ("priority", 1)),
            AudioComponents.AudioVolume.Init(("master", 1f), ("sfx", 0.2f)));

        var mixerBefore = AudioMixerData.FromRecord(app.World.GetResource(AudioResources.AudioMixer));

        // Outside volume -> full gain 1.0.
        app.Step(1.0 / 60.0);
        Assert.Equal(1.0f, backend.Gains[^1], 5);

        // Halfway through blendRadius (x = 3 -> distance 1 -> smoothstep weight 0.5 -> sfx = 0.6).
        app.World.Insert(listener, CoreComponents.Transform.Init(("translation", new[] { 3f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        Assert.Equal(0.6f, backend.Gains[^1], 5);

        // Inside volume -> sfx = 0.2.
        app.World.Insert(listener, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        Assert.Equal(0.2f, backend.Gains[^1], 5);

        // AudioMixer state resource was NEVER mutated.
        var mixerAfter = AudioMixerData.FromRecord(app.World.GetResource(AudioResources.AudioMixer));
        Assert.Equal(mixerBefore, mixerAfter);

        // Deterministic world hash unaffected by runtime gain multiplier.
        var hashResp = await client.CallAsync("world.hash", new JsonObject()) as JsonObject;
        Assert.NotNull(hashResp);
        Assert.Equal(16, hashResp["hash"]!.GetValue<string>().Length);
    }

    [Fact]
    public async Task EvaluatesPriorityEntityTieBreakDisabledUnboundAndMasterComposition()
    {
        await using var app = App.Create(new AppOptions(Plugins: [AudioPlugin.Instance]));
        await app.StartAsync();

        // Lower entity id with priority 1 (half weight -> lerp(1, 0.2, 0.5) = 0.6)
        app.World.Spawn(
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(
                ("shape", "sphere"),
                ("radius", 10f),
                ("priority", 1),
                ("weight", 0.5f)),
            AudioComponents.AudioVolume.Init(("music", 0.2f), ("master", 0.5f)));

        // Higher entity id with same priority 1 (full weight -> overrides music to 0.8)
        app.World.Spawn(
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(
                ("shape", "sphere"),
                ("radius", 10f),
                ("priority", 1),
                ("weight", 1f)),
            AudioComponents.AudioVolume.Init(("music", 0.8f), ("master", 0.5f)));

        // Higher priority 5 with partial weight 0.5 -> lerp(0.8, 0.0, 0.5) = 0.4
        app.World.Spawn(
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(
                ("shape", "box"),
                ("halfExtents", new[] { 10f, 10f, 10f }),
                ("priority", 5),
                ("weight", 0.5f)),
            AudioComponents.AudioVolume.Init(("music", 0f), ("voice", 2f)));

        // Disabled volume must be ignored even at priority 100.
        app.World.Spawn(
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(
                ("shape", "box"),
                ("halfExtents", new[] { 10f, 10f, 10f }),
                ("priority", 100),
                ("flags", 0u)),
            AudioComponents.AudioVolume.Init(("music", 0f), ("master", 0f)));

        // Unbound volume at priority 0 affects far-away positions too.
        app.World.Spawn(
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(
                ("priority", 0),
                ("flags", (uint)(VolumeFlags.Enabled | VolumeFlags.Unbound))),
            AudioComponents.AudioVolume.Init(("ui", 0.3f)));

        app.Step(1.0 / 60.0);

        var atOrigin = AudioVolumes.EvaluateMultipliers(app.World, Vector3.Zero);
        Assert.Equal(0.4f, atOrigin.Music, 5);
        Assert.Equal(1.5f, atOrigin.Voice, 5);
        // Priority 0 sets ui=0.3; priority 1(low, w=0.5) -> lerp(0.3, 1, 0.5)=0.65; priority 1(high, w=1) -> 1; priority 5(w=0.5) -> 1.
        Assert.Equal(1.0f, atOrigin.Ui, 5);
        // Priority 0 sets master=1; p1(low, w=0.5)->0.75; p1(high, w=1)->0.5; p5(w=0.5, master=1)->0.75.
        Assert.Equal(0.75f, atOrigin.Master, 5);

        var farAway = AudioVolumes.EvaluateMultipliers(app.World, new Vector3(1_000f, 0f, 0f));
        Assert.Equal(0.3f, farAway.Ui, 5);
        Assert.Equal(1.0f, farAway.Music, 5);
    }

    [Fact]
    public async Task MasterAudioVolumeMultiplierScalesSubBusesOnceAndMasterOnce()
    {
        var backend = new GainRecorderBackend();
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["a.wav"] = AudioTestFixtures.MakeWav(8_000, 1, 8_000),
        });
        await using var app = App.Create(new AppOptions(
            Plugins: [AudioPlugin.Instance, new PluginDefinition("test.assets", register: [mem])],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: backend)));
        await app.StartAsync();

        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();

        // Mixer: master=0.5, music=0.8 (base music=0.4, base master=0.5).
        app.World.InsertResource(AudioResources.AudioMixer, ("master", 0.5f), ("music", 0.8f));

        app.World.Spawn(
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(("flags", (uint)(VolumeFlags.Enabled | VolumeFlags.Unbound))),
            AudioComponents.AudioVolume.Init(("master", 0.5f), ("music", 0.5f)));

        var masterSrc = app.World.Spawn(
            AudioComponents.AudioSource.Init(("clip", clip), ("bus", "master"), ("state", "playing"), ("flags", (uint)AudioSourceFlags.Loop)));
        var musicSrc = app.World.Spawn(
            AudioComponents.AudioSource.Init(("clip", clip), ("bus", "music"), ("state", "playing"), ("flags", (uint)AudioSourceFlags.Loop)));
        _ = (masterSrc, musicSrc);

        app.Step(1.0 / 60.0);
        Assert.Equal(2, backend.Gains.Count);
        // master: 0.5 * 0.5 = 0.25 (not 0.5 * 0.5 * 0.5)
        // music:  0.5 * 0.8 * 0.5 * 0.5 = 0.10
        Assert.Equal(0.25f, backend.Gains[0], 5);
        Assert.Equal(0.10f, backend.Gains[1], 5);
    }
}
