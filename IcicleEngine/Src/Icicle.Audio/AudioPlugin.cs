using System.Runtime.ExceptionServices;
using Icicle.Core;

namespace Icicle.Audio;

/// <summary>Registers <c>icicle.audio</c> asset kind/importer, ECS components, mixer, runtime step system, and <c>audio.*</c> RPCs.</summary>
public static class AudioPlugin
{
    public const string PluginName = "icicle.audio";
    public const string AudioSetId = "icicle.audio";
    /// <summary>
    /// The System of <see cref="CoreSchedules.PostUpdate"/> that moves every <see cref="AudioSource"/> on: a <see cref="PlaySound"/>
    /// sent before it is heard in the same Step.
    /// </summary>
    public const string StepSystemId = "icicle.audio.step";

    public static SystemSetDefinition AudioSet { get; } = new(AudioSetId);

    private static readonly SystemDefinition SyncClock = SystemDefinition.Define(
        "icicle.audio.syncClock", on: CoreSchedules.First, edit: EditPolicy.Skip, pinned: true,
        paramsMap: new()
        {
            ["runtime"] = SystemParam.Res(AudioResources.AudioRuntime),
            ["clock"] = SystemParam.Res(CoreResources.Clock),
        },
        run: static ctx => ctx.Resource<AudioRuntime>("runtime").SetGamePaused(ctx.Resource<GameClock>("clock").Stopped));

    public static SystemDefinition StepSystem { get; } = SystemDefinition.Define(
        StepSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [AudioSetId],
        after: [TransformPlugin.TransformSetId, TransformPlugin.ViewSetId],
        edit: EditPolicy.Skip,
        pinned: true,
        paramsMap: new()
        {
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["runtime"] = SystemParam.Res(AudioResources.AudioRuntime),
            ["assets"] = SystemParam.Res(CoreResources.Assets),
            ["addedSources"] = SystemParam.ReadMessages(LifecycleMessage.Added(AudioComponents.AudioSource)),
            ["sources"] = SystemParam.Query([QueryTerm.Write(AudioComponents.AudioSource), QueryTerm.Opt(CoreComponents.GlobalTransform)]),
            ["finished"] = SystemParam.WriteMessages(AudioMessages.AudioFinished),
        },
        run: static ctx => ctx.Resource<AudioRuntime>("runtime").StepSources(ctx.Resource<TimeData>("time").Dt, ctx.Resource<AssetStore>("assets"), ctx.MessagesReader("addedSources"), ctx.Query("sources"), ctx.MessagesWriter("finished")));

    /// <summary>What the loudspeaker of this machine plays. In a game for several players each has another one, so it writes nothing into the World.</summary>
    private static readonly SystemDefinition HearSystem = SystemDefinition.Define(
        "icicle.audio.hear",
        on: CoreSchedules.PostUpdate,
        @in: [AudioSetId],
        after: [TransformPlugin.TransformSetId, TransformPlugin.ViewSetId, StepSystemId],
        edit: EditPolicy.Skip,
        pinned: true,
        paramsMap: new()
        {
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["mixer"] = SystemParam.Res(AudioResources.AudioMixer),
            ["console"] = SystemParam.Res(ConsoleValues.Resource),
            ["runtime"] = SystemParam.Res(AudioResources.AudioRuntime),
            ["assets"] = SystemParam.Res(CoreResources.Assets),
            ["assetEvents"] = SystemParam.ReadMessages(CoreMessages.AssetEvent),
            ["removedSources"] = SystemParam.ReadMessages(LifecycleMessage.Removed(AudioComponents.AudioSource)),
            ["finished"] = SystemParam.ReadMessages(AudioMessages.AudioFinished),
            ["sources"] = SystemParam.Query([QueryTerm.Read(AudioComponents.AudioSource), QueryTerm.Opt(CoreComponents.GlobalTransform)]),
            ["listeners"] = SystemParam.Query([QueryTerm.Read(AudioComponents.AudioListener), QueryTerm.Read(CoreComponents.GlobalTransform)]),
            ["audioVolumes"] = SystemParam.Query([QueryTerm.Read(AudioComponents.AudioVolume), QueryTerm.Read(VolumeComponents.Volume), QueryTerm.Read(CoreComponents.GlobalTransform), QueryTerm.Read(CoreComponents.Transform)]),
            ["hierarchy"] = SystemParam.Hierarchy(),
            ["player"] = SystemParam.Res(LocalPlayer.Definition),
            ["plays"] = SystemParam.ReadMessages(AudioMessages.PlaySound),
        },
        run: static ctx =>
        {
            var runtime = ctx.Resource<AudioRuntime>("runtime");
            var store = ctx.Resource<AssetStore>("assets");
            var dt = ctx.Resource<TimeData>("time").Dt;
            var mixer = AudioMixer.ReadRow(AudioResources.Console.Over(ctx.Resource<ConsoleValues>("console"), ctx.ReadResourceWords("mixer")), 0);

            // What is wrong is reported last: it can go on for many Steps, and what is sent meanwhile would all be heard at its end.
            ExceptionDispatchInfo? wrong = null;
            try
            {
                runtime.HearStep(
                    dt,
                    ctx.WentBack,
                    in mixer,
                    store,
                    ctx.MessagesReader("assetEvents"),
                    ctx.MessagesReader("removedSources"),
                    ctx.MessagesReader("finished"),
                    ctx.Query("listeners"),
                    ctx.Query("sources"),
                    ctx.Query("audioVolumes"),
                    ctx.Hierarchy,
                    ctx.Resource<LocalPlayer>("player"));
            }
            catch (Exception error)
            {
                wrong = ExceptionDispatchInfo.Capture(error);
            }
            foreach (var play in ctx.MessagesReader("plays").Read<PlaySound>())
            {
                try
                {
                    runtime.PlayTransient(new TransientPlayOptions(store, mixer, play.Clip, play.Bus, play.Gain, play.Pitch, Loop: false, Offset: 0f, play.Spatial ? play.Position : null, play.RefDistance, play.MaxDistance));
                }
                catch (Exception error)
                {
                    wrong ??= ExceptionDispatchInfo.Capture(error);
                }
            }
            wrong?.Throw();
        });

    /// <summary>
    /// Plays every <see cref="AudioSource"/> and <see cref="PlaySound"/>; a Project turns it on with
    /// <c>[plugins."icicle.audio"]</c> in <c>project.icicle</c>.
    /// </summary>
    public static PluginDefinition Instance { get; } = new(
        PluginName,
        icon: "audio",
        requires: [TransformPlugin.Instance, VolumePlugin.Instance],
        register:
        [
            AudioAssets.AssetKind,
            AudioAssets.Importer,
            AudioComponents.AudioSource,
            AudioComponents.AudioListener,
            AudioComponents.AudioVolume,
            AudioResources.AudioMixer,
            .. AudioResources.Console.Variables,
            AudioResources.AudioRuntime,
            AudioMessages.PlaySound,
            AudioMessages.AudioFinished,
            AudioSet,
            SyncClock,
            StepSystem,
            HearSystem,
            AudioInspectionMethods.Status,
            AudioInspectionMethods.SetBus,
            AudioInspectionMethods.Play,
            AudioInspectionMethods.Listen,
            AudioInspectionMethods.Pause,
            AudioInspectionMethods.Resume,
            AudioInspectionMethods.Stop,
        ],
        startSync: static (ctx, _) =>
        {
            var runtime = new AudioRuntime(ctx.Host.Audio ?? new NullAudioBackend());
            ctx.World.InsertObjectResource(AudioResources.AudioRuntime, runtime);
            ctx.OnStep(runtime.StepPreviews);
        },
        disposeSync: static (ctx, _) =>
            ctx.World.GetObjectResource<AudioRuntime>(AudioResources.AudioRuntime)?.Dispose());
}
