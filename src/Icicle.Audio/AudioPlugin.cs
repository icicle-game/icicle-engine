using Icicle.Core;

namespace Icicle.Audio;

/// <summary>Registers <c>icicle.audio</c> asset kind/importer, ECS components, mixer, runtime step system, and <c>audio.*</c> RPCs.</summary>
public static class AudioPlugin
{
    public const string PluginName = "icicle.audio";
    public const string AudioSetId = "icicle.audio";
    public const string StepSystemId = "icicle.audio.step";

    public static SystemSetDefinition AudioSet { get; } = new(AudioSetId);

    public static SystemDefinition StepSystem { get; } = SystemDefinition.Define(
        StepSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [AudioSetId],
        after: [TransformPlugin.TransformSetId],
        edit: EditPolicy.Skip,
        pinned: true,
        paramsMap: new()
        {
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["mixer"] = SystemParam.Res(AudioResources.AudioMixer),
            ["runtime"] = SystemParam.Res(AudioResources.AudioRuntime),
            ["assets"] = SystemParam.Res(CoreResources.Assets),
            ["assetEvents"] = SystemParam.ReadMessages(CoreMessages.AssetEvent),
            ["addedSources"] = SystemParam.ReadMessages(LifecycleMessage.Added(AudioComponents.AudioSource)),
            ["removedSources"] = SystemParam.ReadMessages(LifecycleMessage.Removed(AudioComponents.AudioSource)),
            ["sources"] = SystemParam.Query([QueryTerm.Write(AudioComponents.AudioSource), QueryTerm.Opt(CoreComponents.GlobalTransform)]),
            ["listeners"] = SystemParam.Query([QueryTerm.Read(AudioComponents.AudioListener), QueryTerm.Read(CoreComponents.GlobalTransform)]),
            ["audioVolumes"] = SystemParam.Query([QueryTerm.Read(AudioComponents.AudioVolume), QueryTerm.Read(VolumeComponents.Volume), QueryTerm.Read(CoreComponents.GlobalTransform)]),
            ["finished"] = SystemParam.WriteMessages(AudioMessages.AudioFinished),
        },
        run: static ctx =>
        {
            var runtime = ctx.Resource<AudioRuntime>("runtime");
            var store = ctx.Resource<AssetStore>("assets");
            var dt = (float)ctx.ReadResource("time")["dt"]!;
            var mixer = AudioMixerData.FromRecord(ctx.ReadResource("mixer"));
            var finished = ctx.MessagesWriter("finished");
            var listeners = ctx.Query("listeners");
            var sources = ctx.Query("sources");
            var audioVolumes = ctx.Query("audioVolumes");

            static IEnumerable<AudioAssetEvent> ReadAssetEvents(MessageReader reader)
            {
                foreach (var m in reader.Read())
                    yield return new AudioAssetEvent((string)m["event"]!, (uint)m["asset"]!);
            }

            static IEnumerable<Entity> ReadEntities(MessageReader reader)
            {
                foreach (var m in reader.Read())
                    yield return (Entity)m["entity"]!;
            }

            runtime.SyncStep(new AudioStepInputs(
                dt,
                mixer,
                store,
                ReadAssetEvents(ctx.MessagesReader("assetEvents")),
                ReadEntities(ctx.MessagesReader("addedSources")),
                ReadEntities(ctx.MessagesReader("removedSources")),
                visit => listeners.ForEach((e, row) =>
                {
                    var l = AudioListenerData.FromRecord(row.Read(AudioComponents.AudioListener)!);
                    var m = row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix");
                    visit(in l, m, e);
                }),
                visit => sources.ForEach((e, row) =>
                {
                    var src = AudioSourceData.FromRecord(row.Read(AudioComponents.AudioSource)!);
                    (float X, float Y, float Z)? worldPos = null;
                    if (row.Has(CoreComponents.GlobalTransform))
                    {
                        var m = row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix");
                        worldPos = (m[3], m[7], m[11]);
                    }
                    visit(
                        in src,
                        worldPos,
                        e,
                        s => row.SetField(AudioComponents.AudioSource, "state", s),
                        t => row.SetField(AudioComponents.AudioSource, "time", t));
                }),
                ev => finished.Write(("entity", ev.Entity), ("clip", ev.Clip)),
                pos => AudioVolumes.EvaluateEntries(pos, visit => audioVolumes.ForEach((e, row) =>
                {
                    var av = AudioVolumeData.FromRecord(row.Read(AudioComponents.AudioVolume)!);
                    var vol = VolumeData.FromRecord(row.Read(VolumeComponents.Volume)!);
                    var m = row.GetField<float[]>(CoreComponents.GlobalTransform, "matrix");
                    visit(in av, in vol, m, e);
                }))));
        });

    public static PluginDefinition Instance { get; } = new(
        PluginName,
        requires: [TransformPlugin.Instance, VolumePlugin.Instance],
        register:
        [
            AudioAssets.AssetKind,
            AudioAssets.Importer,
            AudioComponents.AudioSource,
            AudioComponents.AudioListener,
            AudioComponents.AudioVolume,
            AudioResources.AudioMixer,
            AudioResources.AudioRuntime,
            AudioMessages.AudioFinished,
            AudioSet,
            StepSystem,
            AudioInspectionMethods.Status,
            AudioInspectionMethods.SetBus,
            AudioInspectionMethods.Play,
            AudioInspectionMethods.Pause,
            AudioInspectionMethods.Resume,
            AudioInspectionMethods.Stop,
        ],
        startSync: static (ctx, _) =>
            ctx.World.InsertObjectResource(AudioResources.AudioRuntime, new AudioRuntime(ctx.Host.Audio ?? new NullAudioBackend())),
        disposeSync: static (ctx, _) =>
            ctx.World.GetObjectResource<AudioRuntime>(AudioResources.AudioRuntime)?.Dispose());
}
