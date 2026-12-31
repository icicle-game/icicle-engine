using Icicle.Animation;
using Icicle.Audio;
using Icicle.Core;

namespace Icicle.Cutscenes.Tests;

/// <summary>What a game of these tests animates.</summary>
[IcicleComponent("game.Lamp")]
public partial struct Lamp
{
    [IcicleField(Animatable = true)]
    public float Power;
}

/// <summary>A World with one Cutscene in it, <c>alarm</c>, and a note of every Message that it sent.</summary>
internal sealed class Stage : IAsyncDisposable
{
    public const string Head = "format = \"icicle.cutscene@1\"\n";
    private const string File = "Alarm.cutscene";

    private readonly MemoryAssetSource _files;
    private readonly List<string> _told = [];
    private readonly Speaker _speaker = new();

    public App App { get; }
    public World World => App.World;
    public Entity Alarm { get; set; }
    public AssetHandle Asset { get; private set; }

    /// <summary>The voices that are heard.</summary>
    public IReadOnlyCollection<(float Offset, AudioVoiceMix Mix)> Voices => _speaker.Voices.Values;

    /// <summary>How many voices have begun, also those that are over.</summary>
    public int VoicesBegun => _speaker.Begun;

    /// <summary>What was sent, in order: <c>name</c>, <c>(name)</c> for a skipped one, and the same with <c>end</c>.</summary>
    public string Told => string.Join(" ", _told);

    private Stage(MemoryAssetSource files, IReadOnlyList<PluginRef> more, AppMode mode)
    {
        _files = files;
        App = App.Create(new AppOptions(
            [
                AnimationPlugin.Instance, AudioPlugin.Instance, CutscenePlugin.Instance,
                new PluginDefinition("game", register:
                [
                    Lamp.Definition, files,
                    SystemDefinition.Define("game.note", on: CoreSchedules.Update, after: [CutscenePlugin.StepSystemId],
                        run: (MessageReader<CutsceneEvent> events, MessageReader<CutsceneFinished> ends) =>
                        {
                            foreach (var e in events) _told.Add($"{(e.Skipped ? $"({e.Name})" : e.Name)}");
                            foreach (var e in ends) _told.Add(e.Skipped ? "(end)" : "end");
                        }),
                ]),
                .. more,
            ],
            Mode: mode,
            Host: new MultithreadedHost("stage", coreBudget: 1, audio: _speaker)));
    }

    /// <param name="cutscene">The file without its format.</param>
    /// <param name="spawn">Puts in who takes part.</param>
    public static async Task<Stage> StartAsync(string cutscene, Action<World>? spawn = null, IReadOnlyDictionary<string, string>? files = null, IReadOnlyList<PluginRef>? more = null, AppMode mode = AppMode.Play)
    {
        var texts = new Dictionary<string, string>(files ?? new Dictionary<string, string>()) { [File] = Head + cutscene };
        var all = MemoryAssetSource.FromText("game.files", texts);
        all.SetBytes("Bell.wav", TwoQuietSeconds());
        var stage = new Stage(all, more ?? [], mode);
        await stage.App.StartAsync();
        stage.Asset = stage.App.Assets.Load($"{CutsceneData.KindId}:{File}");
        await stage.App.Assets.SettledAsync();
        spawn?.Invoke(stage.World);
        stage.App.Step(0);
        Assert.True(stage.App.Assets.GetState(stage.Asset) == AssetState.Ready, stage.Errors);
        stage.Alarm = stage.World.Spawn(CoreComponents.SceneId.Init("alarm"), new Cutscene { Asset = stage.Asset });
        return stage;
    }

    private static byte[] TwoQuietSeconds()
    {
        const int rate = 8000, bytes = 2 * rate;
        using var stream = new MemoryStream();
        using var wav = new BinaryWriter(stream);
        wav.Write("RIFF"u8);
        wav.Write(36 + bytes);
        wav.Write("WAVEfmt "u8);
        wav.Write(16);
        wav.Write((short)1);
        wav.Write((short)1);
        wav.Write(rate);
        wav.Write(rate);
        wav.Write((short)1);
        wav.Write((short)8);
        wav.Write("data"u8);
        wav.Write(bytes);
        wav.Write(Enumerable.Repeat((byte)128, bytes).ToArray());
        return stream.ToArray();
    }

    public string Errors => string.Join("\n", App.Log.Read().Records.Where(static r => r.Level == LogLevel.Error).Select(static r => r.Message));

    /// <summary>Another text for the file.</summary>
    public async Task RewriteAsync(string cutscene)
    {
        _files.SetText(File, Head + cutscene);
        App.Assets.Reload($"{CutsceneData.KindId}:{File}");
        await App.Assets.SettledAsync();
    }

    public Cutscene Now => World.Get<Cutscene>(Alarm);
    public Entity Find(string id) => World.FindBySceneId(id) ?? throw new InvalidOperationException($"There is no {id}.");

    public static ComponentInit[] Named(string id, params ComponentInit[] components) => [CoreComponents.SceneId.Init(id), .. components];

    public void Play() => World.Send(new PlayCutscene { Cutscene = Alarm });

    /// <summary>So many Steps of an eighth of a second, which a float adds up without error.</summary>
    public void Steps(int count)
    {
        for (var i = 0; i < count; i++) App.Step(0.125);
    }

    public ValueTask DisposeAsync() => App.DisposeAsync();
}

/// <summary>Notes what it is told to play.</summary>
internal sealed class Speaker : IHostAudio
{
    public Dictionary<int, (float Offset, AudioVoiceMix Mix)> Voices { get; } = [];
    public int Begun { get; private set; }
    public string Backend => "speaker";
    public AudioBackendState State => AudioBackendState.Running;
    public int SampleRate => 48000;
    public void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format) { }
    public void UnloadClip(int clipId) { }
    public void PlayVoice(int voiceId, int clipId, float offset, in AudioVoiceMix mix) => (Voices[voiceId], Begun) = ((offset, mix), Begun + 1);
    public void UpdateVoices(ReadOnlySpan<AudioVoiceChange> changes)
    {
        foreach (var (voice, mix) in changes) Voices[voice] = Voices[voice] with { Mix = mix };
    }
    public void StopVoice(int voiceId) => Voices.Remove(voiceId);
    public void SetRoom(int room, float[] left, float[] right) { }
    public void SetOutput(in AudioOutput output) { }
    public void Dispose() { }
}
