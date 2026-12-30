using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Audio.Tests;

public sealed class AudioRuntimeAndProtocolTests
{
    private sealed class FakeAudioBackend : IHostAudio
    {
        private AudioBackendState _state;

        public FakeAudioBackend(AudioBackendState initialState = AudioBackendState.Running, int sampleRate = 48_000)
        {
            _state = initialState;
            SampleRate = sampleRate;
        }

        public Dictionary<int, (int ByteLength, AudioFormat Format)> Clips { get; } = [];
        public List<int> LoadClipCalls { get; } = [];
        public List<int> UnloadClipCalls { get; } = [];
        public List<(int VoiceId, AudioVoiceParams Params)> Played { get; } = [];
        public List<(int VoiceId, AudioVoiceUpdate Update)> Updated { get; } = [];
        public List<int> Stopped { get; } = [];
        public List<AudioListenerPose> Listeners { get; } = [];
        public bool IsDisposed { get; private set; }
        public int ResumeCalls { get; private set; }

        public string Backend => "fake";
        public AudioBackendState State => _state;
        public int SampleRate { get; }

        public bool Heard { get; set; } = true;
        public bool FailLoad { get; set; }
        public bool FailPlay { get; set; }
        public Queue<AudioClipFailure> LateFailures { get; } = [];
        public AudioClipFailure? TakeClipFailure() => LateFailures.TryDequeue(out var failure) ? failure : null;

        public void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format)
        {
            LoadClipCalls.Add(clipId);
            if (FailLoad) throw new InvalidOperationException($"cannot decode clip {clipId}");
            Clips[clipId] = (bytes.Length, format);
        }

        public void UnloadClip(int clipId)
        {
            Clips.Remove(clipId);
            UnloadClipCalls.Add(clipId);
        }

        public void PlayVoice(int voiceId, in AudioVoiceParams parameters)
        {
            if (FailPlay) throw new InvalidOperationException($"cannot start voice {voiceId}");
            Played.Add((voiceId, parameters));
        }
        public void UpdateVoice(int voiceId, in AudioVoiceUpdate update) => Updated.Add((voiceId, update));
        public void StopVoice(int voiceId) => Stopped.Add(voiceId);
        public void SetListener(in AudioListenerPose pose) => Listeners.Add(pose);

        public void Resume()
        {
            ResumeCalls++;
            if (_state == AudioBackendState.Suspended)
                _state = AudioBackendState.Running;
        }

        public void Dispose() => IsDisposed = true;
    }

    [Fact]
    public async Task GameClockPausesEntityAndTransientBackendVoicesOnceAndResumesAtFrozenOffsets()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        app.World.Spawn(AudioComponents.AudioSource.Init(("clip", clip), ("state", "playing")));
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        await client.CallAsync("audio.play", new JsonObject { ["clip"] = "a.wav" });
        app.Step(.25);
        Assert.Equal(2, fake.Played.Count);

        app.Clock.Paused = true;
        app.Step(5);
        app.Clock.Scale = 0;
        app.Clock.Paused = false;
        app.Step(5);
        Assert.Equal(2, fake.Stopped.Count);
        Assert.Equal(2, fake.Played.Count);
        app.Clock.Scale = 1;
        app.Step(.1);
        Assert.Equal(4, fake.Played.Count);
        Assert.All(fake.Played.Skip(2), voice => Assert.Equal(.25f, voice.Params.Offset, 4));
    }

    [Fact]
    public async Task WhatNobodyIsToHearGoesOnSilentlyAndStartsWhereItIsOnceSomebodyMay()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend { Heard = false };
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        var source = app.World.Spawn(AudioComponents.AudioSource.Init(("clip", clip), ("state", "playing")));
        await new ProtocolClient(app.Inspection.CreateHandler()).CallAsync("audio.play", new JsonObject { ["clip"] = "a.wav" });

        app.Step(.25);
        app.Step(.5);

        Assert.Empty(fake.LoadClipCalls);
        Assert.Empty(fake.Played);
        Assert.Equal(.75f, app.World.Get<AudioSource>(source).Time, 4);

        fake.Heard = true;
        app.Step(.1);
        Assert.Equal(2, fake.Played.Count);
        Assert.All(fake.Played, voice => Assert.Equal(.75f, voice.Params.Offset, 4));
    }

    [Fact]
    public async Task TheDevConsoleSetsAVolumeOverThatOfTheMixer()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance, DevConsolePlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        app.World.Spawn(AudioComponents.AudioSource.Init(("clip", clip), ("state", "playing")));
        app.Step(0.01);
        Assert.Equal(1f, Assert.Single(fake.Played).Params.Gain, 4);

        app.World.GetObjectResource(DevConsole.Resource)!.Run("audio.master 0.25");
        app.Step(0.01);
        Assert.Equal(0.25f, fake.Updated[^1].Update.Gain, 4);
        Assert.Equal(1f, app.World.Resource<AudioMixer>().Master);

        // A bit per bus: this one is the music.
        Assert.Equal("audio.muted = 2", app.World.GetObjectResource(DevConsole.Resource)!.Run("audio.muted 2")[0].Text);
    }

    [Fact]
    public async Task ASoundIsPlayedOnceBySendingAMessage()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();

        app.World.Send(new PlaySound(clip));
        app.World.Send(new PlaySound(clip) { Gain = 0.5f, Pitch = 2f });
        app.Step(0.1);
        app.Step(0.1);

        Assert.Equal([(1f, 1f, false), (0.5f, 2f, false)], fake.Played.Select(static voice => (voice.Params.Gain, voice.Params.Pitch, voice.Params.Loop)));
    }

    [Fact]
    public void AudioStatusAndPlaybackResultsKeepHighGenerationEntityIdsExact()
    {
        const ulong raw = 9_007_199_254_740_993UL;
        var listener = new AudioListenerStatus(raw, default, default, default, 0, 1).ToJson();
        var voice = new AudioVoiceInfo(7, raw, "clip", "music", "playing", 0, 1, 1, false, false).ToJson();
        Assert.Equal("9007199254740993", listener["entity"]!.GetValue<string>());
        Assert.Equal("9007199254740993", voice["entity"]!.GetValue<string>());
        var result = new JsonObject { ["entity"] = "9007199254740993", ["state"] = "paused" };
        Assert.Null(JsonSchemaValidator.Validate(result, AudioInspectionMethods.Pause.ResultSchema));
        result["state"] = "running";
        Assert.Null(JsonSchemaValidator.Validate(result, AudioInspectionMethods.Resume.ResultSchema));
    }

    [Fact]
    public async Task AudioSourceAdvancesDeterministicallyEmitsFinishedSyncsSpatialAndMatchesHeadlessWorldHash()
    {
        var wav = AudioTestFixtures.MakeWav(48_000, 1, 24_000); // 0.5 s clip

        async Task<string> RunOnce(IHostAudio? hostAudio)
        {
            var finishedEntities = new List<Entity>();
            var captureSystem = SystemDefinition.Define(
                "test.captureFinished",
                on: CoreSchedules.PostUpdate,
                after: [AudioPlugin.AudioSetId],
                paramsMap: new() { ["msgs"] = SystemParam.ReadMessages(AudioMessages.AudioFinished) },
                run: ctx =>
                {
                    foreach (var m in ctx.MessagesReader("msgs").Read())
                        finishedEntities.Add((Entity)m["entity"]!);
                });

            var filesPlugin = new PluginDefinition(
                "test.audioFiles",
                register:
                [
                    new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["sfx/ping.wav"] = wav }),
                    captureSystem,
                ]);

            await using var app = App.Create(new AppOptions(
                Plugins: [InspectionPlugin.Instance, filesPlugin, AudioPlugin.Instance],
                Host: hostAudio is null ? NoHost.Instance : new MultithreadedHost("test", coreBudget: 1, audio: hostAudio)));
            await app.StartAsync();

            var clip = app.Assets.Load("icicle.audio:sfx/ping.wav");

            var listener = app.World.Spawn(
                AudioComponents.AudioListener.Init(("gain", 0.8f), ("active", "active"), ("priority", 1)),
                CoreComponents.Transform.Init(
                    ("translation", new[] { 1f, 2f, 3f }),
                    ("rotation", new[] { 0f, 0f, 0f, 1f }),
                    ("scale", new[] { 1f, 1f, 1f })));
            _ = listener;

            var emitter = app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { 4f, 2f, 3f }),
                    ("rotation", new[] { 0f, 0f, 0f, 1f }),
                    ("scale", new[] { 1f, 1f, 1f })),
                AudioComponents.AudioSource.Init(
                    ("clip", clip),
                    ("bus", "sfx"),
                    ("state", "stopped"),
                    ("time", 0f),
                    ("gain", 0.5f),
                    ("pitch", 1f),
                    ("flags", (uint)(AudioSourceFlags.Autoplay | AudioSourceFlags.Spatial)),
                    ("refDistance", 1f),
                    ("maxDistance", 20f),
                    ("rolloff", 1f)));

            await app.Assets.SettledAsync();
            app.Step(0.25);

            var mid = app.World.Get<AudioSource>(emitter);
            Assert.Equal(AudioPlayState.Playing, mid.State);
            Assert.Equal(0.25f, mid.Time, 4);

            // Step past 0.5 s duration: stops and emits AudioFinished.
            app.Step(0.3);
            var end = app.World.Get<AudioSource>(emitter);
            Assert.Equal(AudioPlayState.Stopped, end.State);
            Assert.Equal(0f, end.Time);
            Assert.Equal([emitter], finishedEntities);

            return WorldHasher.Compute(app.World, h => app.Assets.GetInfo(h)?.Ref ?? string.Empty).Hash;
        }

        var fake = new FakeAudioBackend();
        var headlessHash = await RunOnce(null);
        var liveHash = await RunOnce(fake);

        Assert.Equal(headlessHash, liveHash);
        Assert.Single(fake.Clips);
        Assert.Single(fake.Played);
        Assert.True(fake.Played[0].Params.Spatial);
        Assert.Equal((4f, 2f, 3f), fake.Played[0].Params.Position);
        // Voice gain carries source * bus only (listener.gain is applied once by IHostAudio.SetListener).
        Assert.Equal(0.5f, fake.Played[0].Params.Gain, 5);
        Assert.Equal((1f, 2f, 3f), fake.Listeners[^1].Position);
        Assert.Equal(0.8f, fake.Listeners[^1].Gain, 5);
        Assert.Single(fake.Stopped);
        Assert.True(fake.IsDisposed);
    }

    [Fact]
    public async Task InspectionMethodsInspectStatusAdjustBusesPlayAndStopVoices()
    {
        var wav = AudioTestFixtures.MakeWav(48_000, 1, 48_000);
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins:
            [
                InspectionPlugin.Instance,
                new PluginDefinition("test.audioFiles", register: [new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["bgm/theme.wav"] = wav })]),
                AudioPlugin.Instance,
            ],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();

        var client = new ProtocolClient(new InspectionServer(app).CreateHandler());

        var bus = (await client.CallAsync("audio.set_bus", new JsonObject
        {
            ["bus"] = "music",
            ["gain"] = 0.5,
            ["muted"] = false,
        }))!.AsObject();
        Assert.Equal("music", bus["bus"]!.GetValue<string>());
        Assert.Equal(0.5, bus["gain"]!.GetValue<double>(), 5);
        Assert.False(bus["muted"]!.GetValue<bool>());
        Assert.Equal(0.5, bus["effectiveGain"]!.GetValue<double>(), 5);
        Assert.Equal(0.5f, app.World.Resource<AudioMixer>().Music, 5);

        var play = (await client.CallAsync("audio.play", new JsonObject
        {
            ["clip"] = "bgm/theme.wav",
            ["bus"] = "music",
            ["loop"] = true,
        }))!.AsObject();
        Assert.Equal("playing", play["state"]!.GetValue<string>());
        Assert.Null(play["entity"]);
        await app.Assets.SettledAsync();
        app.Step(0.1);

        var status = (await client.CallAsync("audio.status"))!.AsObject();
        Assert.Equal("fake", status["backend"]!.GetValue<string>());
        Assert.Equal("running", status["state"]!.GetValue<string>());
        Assert.Equal(48_000, status["sampleRate"]!.GetValue<int>());
        Assert.Equal(1, status["loadedClips"]!.GetValue<int>());
        var active = status["activeVoices"]!.AsArray();
        Assert.Single(active);
        Assert.Equal("music", active[0]!["bus"]!.GetValue<string>());
        Assert.True(active[0]!["loop"]!.GetValue<bool>());

        var stop = (await client.CallAsync("audio.stop", new JsonObject { ["bus"] = "music" }))!.AsObject();
        Assert.Equal(1, stop["stopped"]!.GetValue<int>());
        var afterStatus = (await client.CallAsync("audio.status"))!.AsObject();
        Assert.Empty(afterStatus["activeVoices"]!.AsArray());
    }

    [Fact]
    public async Task DeterministicListenerSelectionAndStopEntityZeroSparesTransientVoices()
    {
        var wav = AudioTestFixtures.MakeWav(48_000, 1, 48_000);
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins:
            [
                InspectionPlugin.Instance,
                new PluginDefinition("test.audioFiles", register: [new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["sfx/hit.wav"] = wav })]),
                AudioPlugin.Instance,
            ],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();

        var clip = app.Assets.Load("icicle.audio:sfx/hit.wav");
        var client = new ProtocolClient(new InspectionServer(app).CreateHandler());

        // Spawn Entity 0 with an AudioSource so entity === 0 is a real Entity.
        var entityZero = app.World.Spawn(
            AudioComponents.AudioSource.Init(
                ("clip", clip),
                ("bus", "sfx"),
                ("state", "playing"),
                ("time", 0f),
                ("gain", 1f),
                ("pitch", 1f),
                ("flags", (uint)AudioSourceFlags.Loop),
                ("refDistance", 1f),
                ("maxDistance", 50f),
                ("rolloff", 1f)));
        Assert.Equal(0UL, entityZero.Raw);

        // Two equal-priority listeners and an inactive higher-priority listener: lowest Entity id wins ties.
        var lLow = app.World.Spawn(
            AudioComponents.AudioListener.Init(("gain", 0.6f), ("active", "active"), ("priority", 5)),
            CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })));
        var lTie = app.World.Spawn(
            AudioComponents.AudioListener.Init(("gain", 0.3f), ("active", "active"), ("priority", 5)),
            CoreComponents.Transform.Init(("translation", new[] { 20f, 0f, 0f })));
        var lInactive = app.World.Spawn(
            AudioComponents.AudioListener.Init(("gain", 0.9f), ("active", "inactive"), ("priority", 99)),
            CoreComponents.Transform.Init(("translation", new[] { 30f, 0f, 0f })));
        _ = (lTie, lInactive);

        await app.Assets.SettledAsync();
        await client.CallAsync("audio.play", new JsonObject
        {
            ["clip"] = "sfx/hit.wav",
            ["bus"] = "sfx",
            ["gain"] = 0.7,
            ["loop"] = true,
        });
        fake.Listeners.Clear();

        app.Step(0.1);
        Assert.Single(fake.Listeners);
        Assert.Equal((10f, 0f, 0f), fake.Listeners[0].Position);
        Assert.Equal(0.6f, fake.Listeners[0].Gain, 5);
        var status = (await client.CallAsync("audio.status"))!.AsObject();
        Assert.Equal(lLow.Raw, status["listener"]!["entity"]!.GetValue<ulong>());

        // Transient voice gain stays consistent across playVoice (Step 1) and updateVoice (Step 2).
        app.Step(0.1);
        Assert.Equal(0.7f, fake.Played[^1].Params.Gain, 5);
        Assert.Equal(0.7f, fake.Updated[^1].Update.Gain, 5);

        // Stopping entity 0 stops ONLY entity 0, leaving the transient voice alive!
        var stoppedZero = (await client.CallAsync("audio.stop", new JsonObject { ["entity"] = 0 }))!.AsObject();
        Assert.Equal(1, stoppedZero["stopped"]!.GetValue<int>());
        var remaining = (await client.CallAsync("audio.status"))!["activeVoices"]!.AsArray();
        Assert.Single(remaining);
        Assert.Null(remaining[0]!["entity"]);

        // Removing all active listeners resets backend listener pose once.
        app.World.Despawn(lLow);
        app.World.Despawn(lTie);
        fake.Listeners.Clear();
        app.Step(0.1);
        Assert.Single(fake.Listeners);
        Assert.Equal((0f, 0f, 0f), fake.Listeners[0].Position);
        Assert.Equal((0f, 0f, -1f), fake.Listeners[0].Forward);
        Assert.Equal((0f, 1f, 0f), fake.Listeners[0].Up);
        Assert.Equal(1f, fake.Listeners[0].Gain);

        app.Step(0.1);
        Assert.Single(fake.Listeners); // not spammed when still absent
    }

    [Fact]
    public async Task PauseResumeSceneIdEntityRefAndListenerOrientation()
    {
        var wav = AudioTestFixtures.MakeWav(48_000, 1, 48_000);
        var fake = new FakeAudioBackend(initialState: AudioBackendState.Suspended);
        await using var app = App.Create(new AppOptions(
            Plugins:
            [
                InspectionPlugin.Instance,
                new PluginDefinition("test.audioFiles", register: [new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["sfx/beep.wav"] = wav })]),
                AudioPlugin.Instance,
            ],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();

        var client = new ProtocolClient(new InspectionServer(app).CreateHandler());

        var speaker = app.World.Spawn(
            new ComponentInit(CoreComponents.SceneId, "speaker-1"),
            AudioComponents.AudioSource.Init(("maxDistance", 20f)));
        var listener = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 1f, 2f, 3f })),
            AudioComponents.AudioListener.Init(("gain", 0.75f), ("active", "active"), ("priority", 3)));

        // Resume suspended backend via audio.resume (entity key omitted when not passed).
        var resumed = (await client.CallAsync("audio.resume"))!.AsObject();
        Assert.Equal("running", resumed["state"]!.GetValue<string>());
        Assert.False(resumed.ContainsKey("entity"));
        Assert.Equal(1, fake.ResumeCalls);

        // Play on entity referenced by SceneId string.
        var played = (await client.CallAsync("audio.play", new JsonObject
        {
            ["clip"] = "sfx/beep.wav",
            ["entity"] = "speaker-1",
            ["loop"] = true,
        }))!.AsObject();
        Assert.Equal(speaker.Raw, played["entity"]!.GetValue<ulong>());
        await app.Assets.SettledAsync();
        app.Step(0.2);

        var status = (await client.CallAsync("audio.status"))!.AsObject();
        var lObj = status["listener"]!.AsObject();
        Assert.Equal(listener.Raw, lObj["entity"]!.GetValue<ulong>());
        Assert.Equal([1.0, 2.0, 3.0], lObj["position"]!.AsArray().Select(static n => n!.GetValue<double>()).ToArray());
        Assert.Equal([0.0, 0.0, -1.0], lObj["forward"]!.AsArray().Select(static n => n!.GetValue<double>()).ToArray());
        Assert.Equal([0.0, 1.0, 0.0], lObj["up"]!.AsArray().Select(static n => n!.GetValue<double>()).ToArray());
        Assert.Equal(3, lObj["priority"]!.GetValue<int>());
        Assert.Equal(0.75, lObj["gain"]!.GetValue<double>(), 5);

        // Rotate listener +90 deg around Y: local -Z maps to world -X.
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f);
        app.World.Insert(listener, CoreComponents.Transform.Init(
            ("translation", new[] { 1f, 2f, 3f }),
            ("rotation", new[] { q.X, q.Y, q.Z, q.W })));
        app.Step(0.01);
        Assert.Equal(-1f, fake.Listeners[^1].Forward.X, 4);
        Assert.Equal(0f, fake.Listeners[^1].Forward.Z, 4);

        // Pause preserves playback position; stepping does not advance time.
        var paused = (await client.CallAsync("audio.pause", new JsonObject { ["entity"] = "speaker-1" }))!.AsObject();
        Assert.Equal(speaker.Raw, paused["entity"]!.GetValue<ulong>());
        Assert.Equal("paused", paused["state"]!.GetValue<string>());
        var pausedTime = app.World.Get<AudioSource>(speaker).Time;
        app.Step(0.2);
        Assert.Equal(pausedTime, app.World.Get<AudioSource>(speaker).Time, 5);

        // Resume restores playing state and advances time again.
        var resumedEntity = (await client.CallAsync("audio.resume", new JsonObject { ["entity"] = "speaker-1" }))!.AsObject();
        Assert.Equal("running", resumedEntity["state"]!.GetValue<string>());
        Assert.Equal(speaker.Raw, resumedEntity["entity"]!.GetValue<ulong>());
        app.Step(0.2);
        Assert.True(app.World.Get<AudioSource>(speaker).Time > pausedTime + 0.1f);

        // Stop by SceneId string.
        var stopped = (await client.CallAsync("audio.stop", new JsonObject { ["entity"] = "speaker-1" }))!.AsObject();
        Assert.Equal(1, stopped["stopped"]!.GetValue<int>());
        Assert.Equal(AudioPlayState.Stopped, app.World.Get<AudioSource>(speaker).State);
    }

    [Fact]
    public async Task HandlesLoopingPitchReloadReleaseClipSwapDespawnMuteAndTransientCompletion()
    {
        var wav1 = AudioTestFixtures.MakeWav(48_000, 1, 24_000); // 0.5 s
        var wav2 = AudioTestFixtures.MakeWav(48_000, 1, 48_000); // 1.0 s
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["a.wav"] = wav1,
            ["b.wav"] = wav2,
        });
        var fake = new FakeAudioBackend();

        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();

        var clipA = app.Assets.Load("icicle.audio:a.wav");
        var clipB = app.Assets.Load("icicle.audio:b.wav");
        await app.Assets.SettledAsync();

        var src = app.World.Spawn(AudioComponents.AudioSource.Init(
            ("clip", clipA),
            ("bus", "sfx"),
            ("state", "playing"),
            ("pitch", 2f),
            ("flags", (uint)AudioSourceFlags.Loop)));

        // Step 0.35s at pitch 2.0 => 0.7s mod 0.5s = 0.2s (loop wraps cleanly, no duplicate clip load).
        app.Step(0.35);
        Assert.Equal(0.2f, app.World.Get<AudioSource>(src).Time, 4);
        Assert.Single(fake.LoadClipCalls);

        // Muted source flag sends gain 0 while remaining active.
        var rec = app.World.Get(src, AudioComponents.AudioSource)!;
        rec["flags"] = (uint)(AudioSourceFlags.Loop | AudioSourceFlags.Muted);
        app.World.Insert(src, AudioComponents.AudioSource, rec);
        app.Step(0.05);
        Assert.Equal(0f, fake.Updated[^1].Update.Gain);

        // Bus mute & master mute.
        rec["flags"] = (uint)AudioSourceFlags.Loop;
        app.World.Insert(src, AudioComponents.AudioSource, rec);
        app.World.InsertResource(AudioResources.AudioMixer, ("master", 0.5f), ("sfx", 0.5f), ("muted", (uint)AudioBusMask.Sfx));
        app.Step(0.05);
        Assert.Equal(0f, fake.Updated[^1].Update.Gain);

        app.World.InsertResource(AudioResources.AudioMixer, ("master", 0.5f), ("sfx", 0.5f), ("muted", (uint)AudioBusMask.Master));
        app.Step(0.05);
        Assert.Equal(0f, fake.Updated[^1].Update.Gain);

        app.World.InsertResource(AudioResources.AudioMixer, ("master", 0.5f), ("sfx", 0.5f), ("muted", 0u));
        app.Step(0.05);
        Assert.Equal(0.25f, fake.Updated[^1].Update.Gain, 5);

        // Hot-reload clipA re-uploads clip on bumped generation.
        mem.SetBytes("a.wav", AudioTestFixtures.MakeWav(48_000, 1, 36_000));
        app.Assets.Reload("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        app.Step(0.01);
        Assert.Equal(2, fake.LoadClipCalls.Count);

        // Swap clip while playing stops previous voice and replays with new clip.
        var prevStopCount = fake.Stopped.Count;
        var prevPlayCount = fake.Played.Count;
        rec = app.World.Get(src, AudioComponents.AudioSource)!;
        rec["clip"] = clipB;
        app.World.Insert(src, AudioComponents.AudioSource, rec);
        app.Step(0.01);
        Assert.Equal(prevStopCount + 1, fake.Stopped.Count);
        Assert.Equal(prevPlayCount + 1, fake.Played.Count);
        Assert.Equal((int)clipB, fake.Played[^1].Params.ClipId);

        // Release clipA calls UnloadClip.
        app.Assets.Release("icicle.audio:a.wav");
        app.Step(0.01);
        Assert.Contains((int)clipA, fake.UnloadClipCalls);

        // Removing AudioSource stops its voice immediately.
        prevStopCount = fake.Stopped.Count;
        app.World.Remove(src, AudioComponents.AudioSource);
        app.Step(0.01);
        Assert.Equal(prevStopCount + 1, fake.Stopped.Count);

        // Non-looping transient one-shot completes automatically after clip duration.
        var client = new ProtocolClient(new InspectionServer(app).CreateHandler());
        var oneShot = (await client.CallAsync("audio.play", new JsonObject { ["clip"] = "b.wav" }))!.AsObject();
        var oneShotId = oneShot["voiceId"]!.GetValue<int>();
        app.Step(1.1);
        Assert.Contains(oneShotId, fake.Stopped);
        Assert.Empty((await client.CallAsync("audio.status"))!["activeVoices"]!.AsArray());
    }

    [Fact]
    public async Task StepFailsAndRetriesWhenTheBackendCannotLoadTheClipOrStartTheVoice()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend { FailLoad = true };
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        app.World.Spawn(AudioComponents.AudioSource.Init(("clip", clip), ("state", "playing"), ("flags", (uint)AudioSourceFlags.Loop)));
        var client = new ProtocolClient(new InspectionServer(app).CreateHandler());

        Assert.ThrowsAny<Exception>(() => app.Step(0.1));
        Assert.Equal(0, (await client.CallAsync("audio.status"))!["loadedClips"]!.GetValue<int>());

        fake.FailLoad = false;
        fake.FailPlay = true;
        Assert.ThrowsAny<Exception>(() => app.Step(0.1));
        Assert.Equal(2, fake.LoadClipCalls.Count);

        fake.FailPlay = false;
        app.Step(0.1);
        Assert.Single(fake.Played);
        Assert.Empty(fake.Updated);
    }

    [Fact]
    public async Task AClipThatFailsToDecodeAfterItsUploadFailsTheStepAndIsRetriedLikeOneThatFailsAtOnce()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        app.World.Spawn(AudioComponents.AudioSource.Init(("clip", clip), ("state", "playing"), ("flags", (uint)AudioSourceFlags.Loop)));
        var client = new ProtocolClient(new InspectionServer(app).CreateHandler());
        await client.CallAsync("audio.play", new JsonObject { ["clip"] = "a.wav", ["loop"] = true });
        app.Step(0.1);
        Assert.Equal(2, fake.Played.Count);

        fake.LateFailures.Enqueue(new AudioClipFailure(fake.LoadClipCalls.Single(), "EncodingError: no audio data"));
        var error = Assert.ThrowsAny<Exception>(() => app.Step(0.1)).ToString();
        Assert.Contains("a.wav", error, StringComparison.Ordinal);
        Assert.Contains("EncodingError: no audio data", error, StringComparison.Ordinal);
        Assert.Equal(0, (await client.CallAsync("audio.status"))!["loadedClips"]!.GetValue<int>());

        app.Step(0.1);
        Assert.Equal(2, fake.LoadClipCalls.Count);
        Assert.Equal(4, fake.Played.Count);

        // The backend may still hold the data from before the failure.
        fake.LateFailures.Enqueue(new AudioClipFailure(fake.LoadClipCalls[0], "EncodingError: no audio data"));
        Assert.ThrowsAny<Exception>(() => app.Step(0.1));
        Assert.Empty(fake.Clips);
    }

    [Theory]
    [InlineData("gain", float.NaN)]
    [InlineData("pitch", float.PositiveInfinity)]
    [InlineData("time", float.NaN)]
    [InlineData("maxDistance", float.PositiveInfinity)]
    [InlineData("position", float.NaN)]
    public async Task AnAudioSourceWithANumberThatIsNotFiniteStopsAndIsReportedOnce(string what, float value)
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [mem]), TransformPlugin.Instance, AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        Dictionary<string, object?> Source() => new() { ["clip"] = clip, ["state"] = "playing", ["flags"] = (uint)(AudioSourceFlags.Loop | AudioSourceFlags.Spatial) };
        var source = Source();
        if (what != "position") source[what] = value;
        var broken = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { what == "position" ? value : 0f, 0f, 0f })),
            new ComponentInit(AudioComponents.AudioSource, source));
        var sound = app.World.Spawn(CoreComponents.Transform.Init(), new ComponentInit(AudioComponents.AudioSource, Source()));

        var error = Assert.ThrowsAny<Exception>(() => app.Step(0.1)).ToString();
        Assert.Contains($"AudioSource on entity {broken} was stopped: its {what} is not a finite number", error, StringComparison.Ordinal);
        Assert.Equal("stopped", app.World.Get(broken, AudioComponents.AudioSource)!["state"]);
        Assert.Equal("playing", app.World.Get(sound, AudioComponents.AudioSource)!["state"]);
        app.Step(0.1);
        Assert.Single(fake.Played);
    }

    [Theory]
    [InlineData("gain", float.NaN)]
    [InlineData("position", float.NegativeInfinity)]
    public async Task AnAudioListenerWithANumberThatIsNotFiniteIsReportedAndNotUsed(string what, float value)
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [mem]), TransformPlugin.Instance, AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        ComponentInit Place(float x) => CoreComponents.Transform.Init(("translation", new[] { x, 0f, 0f }));
        var listener = app.World.Spawn(
            Place(what == "position" ? value : 3f),
            AudioComponents.AudioListener.Init(("gain", what == "gain" ? value : 1f)));
        app.World.Spawn(AudioComponents.AudioSource.Init(("clip", clip), ("flags", (uint)(AudioSourceFlags.Loop | AudioSourceFlags.Autoplay))));

        var error = Assert.ThrowsAny<Exception>(() => app.Step(0.1)).ToString();
        Assert.Contains($"AudioListener on entity {listener} is not used: its {what} is not a finite number", error, StringComparison.Ordinal);
        Assert.Empty(fake.Listeners);
        Assert.Single(fake.Played);

        app.World.Insert(listener, Place(3f));
        app.World.Insert(listener, AudioComponents.AudioListener.Init(("gain", 1f)));
        app.Step(0.1);
        Assert.Equal((3f, 0f, 0f), Assert.Single(fake.Listeners).Position);
    }

    [Theory]
    [InlineData("mixer", "sfx", float.NaN)]
    [InlineData("mixer", "master", float.PositiveInfinity)]
    [InlineData("volume", "sfx", float.PositiveInfinity)]
    [InlineData("volume", "master", float.NaN)]
    public async Task ABusWhoseGainIsNotFiniteIsSilentAndReportedUntilItIsCorrected(string where, string bus, float value)
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [mem]), TransformPlugin.Instance, VolumePlugin.Instance, AudioPlugin.Instance, InspectionPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        foreach (var on in new[] { "sfx", "music" })
            app.World.Spawn(AudioComponents.AudioSource.Init(("clip", clip), ("bus", on), ("flags", (uint)(AudioSourceFlags.Loop | AudioSourceFlags.Autoplay))));
        var volume = app.World.Spawn(VolumeComponents.Volume.Init(), AudioComponents.AudioVolume.Init());
        void Write(float gain)
        {
            if (where == "mixer") app.World.InsertResource(AudioResources.AudioMixer, (bus, gain));
            else app.World.Insert(volume, AudioComponents.AudioVolume.Init((bus, gain)));
        }

        Write(value);
        await client.CallAsync("audio.play", new JsonObject { ["clip"] = "icicle.audio:a.wav", ["bus"] = "sfx", ["loop"] = true });
        for (var i = 0; i < 2; i++)
        {
            var error = Assert.ThrowsAny<Exception>(() => app.Step(0.1)).ToString();
            Assert.Contains($"Audio bus \"{bus}\" is silent: its gain", error, StringComparison.Ordinal);
        }
        Assert.Equal(3, fake.Played.Count);
        float[] gains = [.. fake.Played.Select(static p => p.Params.Gain), .. fake.Updated.Select(static u => u.Update.Gain)];
        Assert.All(gains, static gain => Assert.True(gain is 0f or 1f, $"{gain}"));
        Assert.Equal(bus == "sfx", gains.Contains(1f));

        Write(1f);
        fake.Updated.Clear();
        app.Step(0.1);
        // The voices of the bus that was silent: two of them play on "sfx".
        Assert.Equal(Enumerable.Repeat(1f, bus == "sfx" ? 2 : 3), fake.Updated.Select(static u => u.Update.Gain));
    }

    private static async Task<(App App, FakeAudioBackend Voices, Entity Source)> PlayASource()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 96_000) });
        var fake = new FakeAudioBackend();
        var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [mem]), TransformPlugin.Instance, AudioPlugin.Instance, InspectionPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        var source = app.World.Spawn(new AudioSource { Clip = clip, State = AudioPlayState.Playing });
        app.Step(0.25);
        app.Step(0.25);
        return (app, fake, source);
    }

    [Theory]
    [InlineData(AudioPlayState.Stopped, 0f)]
    [InlineData(AudioPlayState.Paused, 0.5f)]
    public async Task AStoppedSourceStartsOverAndAPausedOneGoesOnWhereItWas(AudioPlayState silent, float startsAt)
    {
        var (app, voices, source) = await PlayASource();
        await using var _ = app;

        app.World.Set(source, app.World.Get<AudioSource>(source) with { State = silent });
        app.Step(0.25);
        Assert.Single(voices.Stopped);
        Assert.Equal(startsAt, app.World.Get<AudioSource>(source).Time, 4);

        app.World.Set(source, app.World.Get<AudioSource>(source) with { State = AudioPlayState.Playing });
        app.Step(0.25);
        Assert.Equal([0f, startsAt], voices.Played.Select(static voice => voice.Params.Offset));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATimeWrittenWhileTheClipPlaysMovesTheSound(bool byProtocol)
    {
        var (app, voices, source) = await PlayASource();
        await using var _ = app;

        if (byProtocol)
            await new ProtocolClient(app.Inspection.CreateHandler()).CallAsync("audio.play", new JsonObject { ["entity"] = source.Raw, ["offset"] = 1.25 });
        else
            app.World.Set(source, app.World.Get<AudioSource>(source) with { Time = 1.25f });
        app.Step(0.25);
        app.Step(0.25);

        Assert.Single(voices.Stopped);
        Assert.Equal([0f, 1.25f], voices.Played.Select(static voice => voice.Params.Offset));
        Assert.Equal(1.75f, app.World.Get<AudioSource>(source).Time, 4);
    }

    [Fact]
    public async Task AVoiceThatPlaysOnAsItIsNeedsNoUpdate()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [mem]), TransformPlugin.Instance, AudioPlugin.Instance, InspectionPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        var source = app.World.Spawn(AudioComponents.AudioSource.Init(("clip", clip), ("flags", (uint)(AudioSourceFlags.Loop | AudioSourceFlags.Autoplay))));
        await client.CallAsync("audio.play", new JsonObject { ["clip"] = "icicle.audio:a.wav", ["loop"] = true });
        for (var i = 0; i < 5; i++) app.Step(0.01);
        fake.Updated.Clear();

        app.Step(0.01);
        Assert.Empty(fake.Updated);

        app.World.Insert(source, AudioComponents.AudioSource.Init(("clip", clip), ("gain", 0.5f), ("state", "playing"), ("flags", (uint)AudioSourceFlags.Loop)));
        for (var i = 0; i < 3; i++) app.Step(0.01);
        Assert.Equal([0.5f], fake.Updated.Select(static u => u.Update.Gain));
    }

    [Fact]
    public async Task HotReloadedClipRestartsVoicesPlayingItAtTheirCurrentTime()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        app.World.Spawn(AudioComponents.AudioSource.Init(("clip", clip), ("state", "playing"), ("flags", (uint)AudioSourceFlags.Loop)));
        var client = new ProtocolClient(new InspectionServer(app).CreateHandler());
        var transient = (await client.CallAsync("audio.play", new JsonObject { ["clip"] = "a.wav", ["loop"] = true }))!["voiceId"]!.GetValue<int>();
        app.Step(0.25);
        var entityVoice = fake.Played[0].VoiceId;
        Assert.Equal(2, fake.Played.Count);

        mem.SetBytes("a.wav", AudioTestFixtures.MakeWav(48_000, 1, 36_000));
        app.Assets.Reload("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        app.Step(0.25);

        Assert.Equal(2, fake.LoadClipCalls.Count);
        Assert.Contains(entityVoice, fake.Stopped);
        Assert.Contains(transient, fake.Stopped);
        var restarted = fake.Played.Skip(2).ToDictionary(static p => p.VoiceId, static p => p.Params.Offset);
        Assert.Equal(0.25f, restarted[entityVoice], 4);
        Assert.Equal(0.25f, restarted[transient], 4);
    }

    [Fact]
    public async Task TransientVoiceOnAClipThatFailsToLoadIsRemovedAndReported()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["bad.wav"] = [1, 2, 3, 4] });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var client = new ProtocolClient(new InspectionServer(app).CreateHandler());

        await client.CallAsync("audio.play", new JsonObject { ["clip"] = "bad.wav" });
        await app.Assets.SettledAsync();
        var error = Assert.ThrowsAny<Exception>(() => app.Step(0.1));
        Assert.Contains("bad.wav", error.ToString(), StringComparison.Ordinal);
        app.Step(0.1);
        Assert.Empty((await client.CallAsync("audio.status"))!["activeVoices"]!.AsArray());
    }

    [Fact]
    public async Task EntityAudioSourceOnAClipThatFailedOrWasReleasedStopsAndIsReported()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["bad.wav"] = [1, 2, 3, 4],
            ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000),
        });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var client = new ProtocolClient(new InspectionServer(app).CreateHandler());
        var bad = app.Assets.Load("icicle.audio:bad.wav");
        var good = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();

        var failed = app.World.Spawn(AudioComponents.AudioSource.Init(("clip", bad), ("state", "playing"), ("flags", (uint)AudioSourceFlags.Loop)));
        var error = Assert.ThrowsAny<Exception>(() => app.Step(0.1));
        Assert.Contains("bad.wav", error.ToString(), StringComparison.Ordinal);
        var failedSrc = app.World.Get<AudioSource>(failed);
        Assert.Equal(AudioPlayState.Stopped, failedSrc.State);
        Assert.Equal(0f, failedSrc.Time);
        app.Step(0.1);
        Assert.Empty((await client.CallAsync("audio.status"))!["activeVoices"]!.AsArray());

        var released = app.World.Spawn(AudioComponents.AudioSource.Init(("clip", good), ("state", "playing"), ("flags", (uint)AudioSourceFlags.Loop)));
        app.Step(0.1);
        var voice = Assert.Single(fake.Played).VoiceId;
        app.Assets.Release("icicle.audio:a.wav");
        error = Assert.ThrowsAny<Exception>(() => app.Step(0.1));
        Assert.Contains("a.wav", error.ToString(), StringComparison.Ordinal);
        Assert.Contains(voice, fake.Stopped);
        Assert.Equal(AudioPlayState.Stopped, app.World.Get<AudioSource>(released).State);
        app.Step(0.1);
        Assert.Empty((await client.CallAsync("audio.status"))!["activeVoices"]!.AsArray());
    }

    [Fact]
    public async Task NullAudioBackendRecordsBoundedLiveStateAndEditModeSkipsAudioStep()
    {
        var nullBackend = new NullAudioBackend();
        var wav = AudioTestFixtures.MakeWav(48_000, 1, 48_000);
        Assert.Equal("null", nullBackend.Backend);
        Assert.Equal(AudioBackendState.Headless, nullBackend.State);
        Assert.Equal(0, nullBackend.SampleRate);

        nullBackend.LoadClip(1, wav, AudioFormat.Wav);
        Assert.Single(nullBackend.LoadedClips);
        Assert.Equal(1, nullBackend.LoadClipCount);

        nullBackend.PlayVoice(7, new AudioVoiceParams(1, 0.8f, 1f, true, 0f, true, (1f, 2f, 3f), 1f, 20f, 1f));
        Assert.True(nullBackend.ActiveVoices.ContainsKey(7));
        Assert.Equal(1, nullBackend.PlayVoiceCount);

        nullBackend.UpdateVoice(7, new AudioVoiceUpdate(0.4f, 1.5f, false, false));
        Assert.Equal(0.4f, nullBackend.ActiveVoices[7].Gain, 5);
        Assert.Equal(1.5f, nullBackend.ActiveVoices[7].Pitch, 5);
        Assert.Equal(1, nullBackend.UpdateVoiceCount);

        nullBackend.SetListener(new AudioListenerPose((1f, 0f, 0f), (0f, 0f, -1f), (0f, 1f, 0f), 0.5f));
        Assert.Equal(0.5f, nullBackend.Listener.Gain, 5);
        Assert.Equal(1, nullBackend.SetListenerCount);

        nullBackend.Resume();
        Assert.Equal(1, nullBackend.ResumeCount);

        nullBackend.StopVoice(7);
        Assert.Empty(nullBackend.ActiveVoices);
        Assert.Equal(1, nullBackend.StopVoiceCount);

        nullBackend.UnloadClip(1);
        Assert.Throws<InvalidOperationException>(() => nullBackend.PlayVoice(8, new AudioVoiceParams(1, 1f, 1f, false, 0f, false)));
        Assert.Empty(nullBackend.LoadedClips);
        Assert.Equal(1, nullBackend.UnloadClipCount);

        nullBackend.Dispose();
        Assert.True(nullBackend.IsDisposed);

        // Edit Mode skips icicle.audio.step.
        var editBackend = new FakeAudioBackend();
        await using var editApp = App.Create(new AppOptions(
            Plugins:
            [
                new PluginDefinition("test.files", register: [new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = wav })]),
                AudioPlugin.Instance,
            ],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: editBackend),
            Mode: AppMode.Edit));
        await editApp.StartAsync();
        var clip = editApp.Assets.Load("icicle.audio:a.wav");
        await editApp.Assets.SettledAsync();
        var e = editApp.World.Spawn(AudioComponents.AudioSource.Init(
            ("clip", clip),
            ("flags", (uint)AudioSourceFlags.Autoplay)));
        editApp.Step(0.25);
        Assert.Equal(AudioPlayState.Stopped, editApp.World.Get<AudioSource>(e).State);
        Assert.Empty(editBackend.Played);
    }

    [Fact]
    public async Task RpcValidationErrorsReadOnlyEnforcementAndDiscoverParity()
    {
        var wav = AudioTestFixtures.MakeWav(48_000, 1, 48_000);
        await using var app = App.Create(new AppOptions(
            Plugins:
            [
                InspectionPlugin.Instance,
                new PluginDefinition("test.files", register: [new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = wav })]),
                AudioPlugin.Instance,
            ]));
        await app.StartAsync();

        var server = new InspectionServer(app);
        var client = new ProtocolClient(server.CreateHandler());
        var roClient = new ProtocolClient(server.CreateHandler(new InspectionServeOptions(ReadOnly: true)));

        // All 6 audio.* RPC methods registered with expected effects.
        var discover = (await client.CallAsync("rpc.discover"))!.AsObject();
        var names = discover["methods"]!.AsArray()
            .Select(static m => m!["name"]!.GetValue<string>())
            .Where(static n => n.StartsWith("audio.", StringComparison.Ordinal))
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(["audio.pause", "audio.play", "audio.resume", "audio.set_bus", "audio.status", "audio.stop"], names);

        // Negative gain rejected.
        var negErr = await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("audio.set_bus", new JsonObject { ["bus"] = "sfx", ["gain"] = -0.1 }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, negErr.Code);

        // audio.play with neither entity nor clip rejected.
        var emptyPlay = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("audio.play", new JsonObject()));
        Assert.Equal(IcicleErrorCodes.InvalidParams, emptyPlay.Code);

        // audio.play with wrong asset kind rejected.
        var wrongKind = await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("audio.play", new JsonObject { ["clip"] = "icicle.scene:foo.scene" }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, wrongKind.Code);

        // Entity without AudioSource rejected with icicle.unknown_name.
        var bare = app.World.Spawn();
        var noSrcPlay = await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("audio.play", new JsonObject { ["entity"] = bare.Raw, ["clip"] = "a.wav" }));
        Assert.Equal(IcicleErrorCodes.UnknownName, noSrcPlay.Code);
        var noSrcPause = await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("audio.pause", new JsonObject { ["entity"] = bare.Raw }));
        Assert.Equal(IcicleErrorCodes.UnknownName, noSrcPause.Code);
        var noSrcResume = await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("audio.resume", new JsonObject { ["entity"] = bare.Raw }));
        Assert.Equal(IcicleErrorCodes.UnknownName, noSrcResume.Code);

        // Stop by specific voiceId and stop-all filter.
        var v1 = (await client.CallAsync("audio.play", new JsonObject { ["clip"] = "a.wav", ["bus"] = "sfx" }))!["voiceId"]!.GetValue<int>();
        await client.CallAsync("audio.play", new JsonObject { ["clip"] = "a.wav", ["bus"] = "voice" });
        Assert.Equal(1, (await client.CallAsync("audio.stop", new JsonObject { ["voiceId"] = v1 }))!["stopped"]!.GetValue<int>());
        Assert.Equal(1, (await client.CallAsync("audio.stop", new JsonObject()))!["stopped"]!.GetValue<int>());

        // Read-only client can read audio.status but cannot call audio.set_bus.
        var roStatus = (await roClient.CallAsync("audio.status"))!.AsObject();
        Assert.Equal("null", roStatus["backend"]!.GetValue<string>());
        Assert.Equal("headless", roStatus["state"]!.GetValue<string>());
        var forbidden = await Assert.ThrowsAsync<IcicleError>(() =>
            roClient.CallAsync("audio.set_bus", new JsonObject { ["bus"] = "master", ["gain"] = 0.5 }));
        Assert.Equal(IcicleErrorCodes.Forbidden, forbidden.Code);
    }

    [Fact]
    public void SpatialInverseAttenuationAndSchemaDefaultsMatchContract()
    {
        // Within refDistance -> 1.0
        Assert.Equal(1f, AudioMath.ComputeInverseAttenuation(0.5f, refDistance: 1f, maxDistance: 50f, rolloff: 1f), 6);
        Assert.Equal(1f, AudioMath.ComputeInverseAttenuation(1f, refDistance: 1f, maxDistance: 50f, rolloff: 1f), 6);
        // At d=3, ref=1, rolloff=1 -> 1 / (1 + 1 * 2) = 1/3
        Assert.Equal(1f / 3f, AudioMath.ComputeInverseAttenuation(Vector3.Zero, new Vector3(3f, 0f, 0f), 1f, 50f, 1f), 6);
        // Beyond maxDistance -> clamped at maxDistance (ref=2, max=10, rolloff=1 -> 2 / 10 = 0.2)
        Assert.Equal(0.2f, AudioMath.ComputeInverseAttenuation(100f, refDistance: 2f, maxDistance: 10f, rolloff: 1f), 6);
        // rolloff == 0 -> constant 1.0
        Assert.Equal(1f, AudioMath.ComputeInverseAttenuation(25f, refDistance: 1f, maxDistance: 50f, rolloff: 0f), 6);
        // Degenerate refDistance <= 0 clamped to 0.001
        Assert.Equal(1f, AudioMath.ComputeInverseAttenuation(0f, refDistance: 0f, maxDistance: 10f, rolloff: 1f), 6);

        // Component / Resource / Message versions and metadata.
        Assert.Equal("icicle.AudioSource", AudioComponents.AudioSource.Id);
        Assert.Equal(1, AudioComponents.AudioSource.Version);
        Assert.True(AudioComponents.AudioSource.Track);
        Assert.Equal("value", AudioComponents.AudioSource.Schema.GetField("gain").Field.AnimateMode);
        Assert.Equal("value", AudioComponents.AudioSource.Schema.GetField("pitch").Field.AnimateMode);

        Assert.Equal("icicle.AudioListener", AudioComponents.AudioListener.Id);
        Assert.Equal(1, AudioComponents.AudioListener.Version);
        Assert.Contains(CoreComponents.Transform, AudioComponents.AudioListener.Requires);

        Assert.Equal("icicle.AudioVolume", AudioComponents.AudioVolume.Id);
        Assert.Equal(1, AudioComponents.AudioVolume.Version);
        Assert.Contains(VolumeComponents.Volume, AudioComponents.AudioVolume.Requires);

        Assert.Equal("icicle.AudioMixer", AudioResources.AudioMixer.Id);
        Assert.Equal(1, AudioResources.AudioMixer.Version);
        Assert.True(AudioResources.AudioMixer.IsState);

        Assert.Equal("icicle.AudioRuntime", AudioResources.AudioRuntime.Id);
        Assert.True(AudioResources.AudioRuntime.IsObject);
        Assert.False(AudioResources.AudioRuntime.IsState);

        Assert.Equal("icicle.AudioFinished", AudioMessages.AudioFinished.Id);
    }

    [Fact]
    public async Task ASoundSentWhileTheListenerIsInAnAudioVolumeStartsAtTheGainOfThatVolume()
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 48_000) });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();
        app.World.Spawn(new AudioListener());
        app.World.Spawn(new AudioVolume { Sfx = 0.25f }, new Volume { HalfExtents = new System.Numerics.Vector3(5f) });
        app.Step(0.1);

        app.World.Send(new PlaySound(clip));
        app.Step(0.1);
        Assert.Equal(0.25f, Assert.Single(fake.Played).Params.Gain, 4);
    }

    [Theory]
    [InlineData(1f, 1f, false, "it needs a \"clip\"")]
    [InlineData(0f, 1f, true, "0 is below the Min 0.01 of \"pitch\"")]
    [InlineData(17f, 1f, true, "17 is above the Max 16 of \"pitch\"")]
    [InlineData(1f, -0.5f, true, "-0.5 is below the Min 0 of \"gain\"")]
    [InlineData(float.NaN, 1f, true, "\"pitch\" is not a finite number")]
    [InlineData(1f, float.PositiveInfinity, true, "\"gain\" is not a finite number")]
    public async Task ASoundThatCannotBePlayedIsRefusedWhereItIsSent(float pitch, float gain, bool hasClip, string why)
    {
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 4_800) });
        var sent = 0;
        var send = SystemDefinition.Define("test.send", on: CoreSchedules.Update, run: (MessageWriter<PlaySound> sounds, AssetStore assets) =>
        {
            sounds.Write(new PlaySound(hasClip ? assets.Load("icicle.audio:a.wav") : default) { Pitch = pitch, Gain = gain });
            sent++;
        });
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, new PluginDefinition("test.files", register: [mem, send]), AudioPlugin.Instance]));
        await app.StartAsync();

        var expected = $"\"icicle.PlaySound\" was not sent: {why}.";
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() => app.Step(0.1)).Message);
        Assert.Equal(0, sent);
        Assert.Equal(expected, Assert.Throws<ArgumentException>(() => app.World.Send(new PlaySound(hasClip ? app.Assets.Load("icicle.audio:a.wav") : default) { Pitch = pitch, Gain = gain })).Message);

        // The good one before it is not sent either, for the call failed.
        if (!float.IsFinite(pitch) || !float.IsFinite(gain)) return;
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        JsonObject Values(float p, float g, bool clip) => new() { ["clip"] = clip ? "icicle.audio:a.wav" : "", ["pitch"] = p, ["gain"] = g };
        var error = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("world.write_messages", new JsonObject
        {
            ["message"] = "icicle.PlaySound",
            ["values"] = new JsonArray(Values(1f, 1f, true), Values(pitch, gain, hasClip)),
        }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code);
        Assert.Contains("values[1]", error.Message, StringComparison.Ordinal);
        Assert.Equal((0L, 0L), app.World.Messages.Live(AudioMessages.PlaySound));
    }

    [Fact]
    public async Task ASoundEndsHoweverSlowlyItPlays()
    {
        const float pitch = 0.01f;
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]> { ["a.wav"] = AudioTestFixtures.MakeWav(48_000, 1, 4_800) });
        var fake = new FakeAudioBackend();
        await using var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("test.files", register: [mem]), AudioPlugin.Instance],
            Host: new MultithreadedHost("test", coreBudget: 1, audio: fake)));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.audio:a.wav");
        await app.Assets.SettledAsync();

        app.World.Send(new PlaySound(clip) { Pitch = pitch });
        app.Step(0.1);
        Assert.Equal(pitch, Assert.Single(fake.Played).Params.Pitch, 4);
        // A tenth of a second at a hundredth of its speed.
        for (var i = 0; i < 110; i++) app.Step(0.1);
        Assert.Empty(app.World.Resource<AudioRuntime>().Status(app.World, app.Assets, app.World.Resource<AudioMixer>()).ActiveVoices);
    }
}
