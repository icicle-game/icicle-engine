using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Audio;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render;

namespace Icicle.Cutscenes;

/// <summary>
/// Plays <c>.cutscene</c> files: what happens in one stays, and what it only shows (the camera, poses, sounds, texts, fades) is worked
/// out anew in every Step and gone when it is over.
/// </summary>
public static class CutscenePlugin
{
    /// <summary>The System of <see cref="CoreSchedules.Update"/> that moves Cutscenes on and sends their events.</summary>
    public const string StepSystemId = "icicle.cutscene.step";
    /// <summary>The System of <see cref="CoreSchedules.PostUpdate"/> that lays Animation Clips over figures, before these are posed, and has the sounds played.</summary>
    public const string FiguresSystemId = "icicle.cutscene.figures";
    /// <summary>The System of <see cref="CoreSchedules.PostUpdate"/> that puts figures at their marks and writes keys, after Animation Clips and before the places in the world are known.</summary>
    public const string KeysSystemId = "icicle.cutscene.keys";

    /// <summary>The System of <see cref="CoreSchedules.PostUpdate"/> that lays the shot over the place of the Camera.</summary>
    public const string CameraSystemId = "icicle.cutscene.camera";

    private static readonly ResourceDefinition<CutsceneRunner> Runner =
        ResourceDefinition.DefineObject<CutsceneRunner>("icicle.Cutscenes", state: false);

    internal static CutsceneRunner Of(World world) => world.GetObjectResource(Runner)!;

    private static readonly SystemDefinition Step = SystemDefinition.Define(
        StepSystemId, on: CoreSchedules.Update, edit: EditPolicy.Skip,
        run: static (World world, TimeData time, MessageReader<PlayCutscene> plays, MessageReader<SkipCutscene> skips) =>
            Of(world).Step(world, time.Dt, plays, skips));

    private static readonly SystemDefinition Figures = SystemDefinition.Define(
        FiguresSystemId, on: CoreSchedules.PostUpdate, before: [AnimationPlugin.AnimationSetId], edit: EditPolicy.Run,
        paramsMap: new() { ["world"] = SystemParam.World(), ["time"] = SystemParam.Res(CoreResources.Time) },
        run: static ctx => Of(ctx.World).PoseFigures(ctx.World, ctx.Resource<TimeData>("time").Dt, ctx.IsEditMode));

    private static readonly SystemDefinition Keys = SystemDefinition.Define(
        KeysSystemId, on: CoreSchedules.PostUpdate, after: [AnimationPlugin.AnimationSetId], before: [TransformPlugin.TransformSetId], edit: EditPolicy.Run,
        run: static (World world) => Of(world).WriteKeys(world));

    private static readonly SystemDefinition Cameras = SystemDefinition.Define(
        CameraSystemId, on: CoreSchedules.PostUpdate, @in: [TransformPlugin.ViewSetId], edit: EditPolicy.Run,
        run: static (World world) => Of(world).ShowCameras(world));

    private static readonly InspectionMethodDefinition PreviewMethod = InspectionMethodDefinition.DefineSync(
        "cutscene.preview",
        "In Edit Mode, shows the Cutscene of an Entity as it is at a time in seconds, clamped to its length: shots, places, poses, keys, fade and bars. It is there only for the picture; between Steps the World is as authored, and sounds and events stay away.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = ValueCodec.EntityRefSchema, ["time"] = JsonSchemaValidator.NumberSchema() },
            required: ["entity", "time"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            PosePreview.RequireEditMode(ctx.App);
            var world = ctx.App.World;
            var entity = p.Entity(world, "entity");
            if (!world.Has<Cutscene>(entity)) throw IcicleError.InvalidParams("entity", $"has no {Cutscene.Definition.Id}");
            var data = Of(world).Look(world, entity, p.Float("time"));
            Refresh(world, entity);
            return new JsonObject
            {
                ["entity"] = ValueCodec.EncodeEntityId(entity),
                ["time"] = ValueCodec.ShortestF32(Of(world).Preview.Time),
                ["duration"] = ValueCodec.ShortestF32(data.Duration),
            };
        });

    private static readonly InspectionMethodDefinition ClearPreviewMethod = InspectionMethodDefinition.DefineSync(
        "cutscene.clear_preview",
        "Ends cutscene.preview: from the next Step on the picture shows the World as authored.",
        InspectionEffect.Write,
        JsonSchemaValidator.EmptyObjectSchema(),
        JsonSchemaValidator.OpenObjectSchema(),
        static (_, ctx) =>
        {
            PosePreview.RequireEditMode(ctx.App);
            var runner = Of(ctx.App.World);
            var entity = runner.Preview.Entity;
            runner.Preview = default;
            Refresh(ctx.App.World, entity);
            return new JsonObject { ["cleared"] = true };
        });

    private static readonly InspectionMethodDefinition StateMethod = InspectionMethodDefinition.DefineSync(
        "cutscene.state",
        "Reads the Cutscene of an Entity, null when it has none: state, whether it is previewed, time and duration in seconds, the index of the shot it shows (null for the Camera of the game before the first), the indices of the clips, sounds and texts that are on, problem, which tells why it cannot be played (null when it can), and blocks, which names each block of the file that this is about by its list and its index there. With the cursor of an earlier read as since, only when it changed (subscribable via since).",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = ValueCodec.EntityRefSchema, ["since"] = JsonSchemaValidator.StringSchema() },
            required: ["entity"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            return PosePreview.StateSince(ValueCodec.FindEntity(world, p.Json("entity")) is { } entity ? Of(world).StateOf(world, entity) : null, p.StringOrNull("since"));
        });

    /// <summary>Has the next frame drawn as a new one, though nothing that the author made is another.</summary>
    private static void Refresh(World world, Entity entity)
    {
        if (world.TryGet(entity, out Cutscene cutscene)) world.Set(entity, cutscene);
    }

    /// <summary>Plays Cutscenes; a Project turns it on with <c>[plugins."icicle.cutscene"]</c> in <c>project.icicle</c>.</summary>
    public static PluginDefinition Instance { get; } = new(
        "icicle.cutscene",
        icon: "keyframe",
        requires: [TransformPlugin.Instance, CameraPlugin.Plugin, AnimationPlugin.Instance],
        register:
        [
            CutsceneData.Kind, Cutscene.Definition, Shot.Definition, CutsceneSoundSource.Definition, PlayCutscene.Definition, SkipCutscene.Definition, CutsceneEvent.Definition, CutsceneFinished.Definition,
            CutsceneNow.Definition, Runner, Step, Figures, Keys, Cameras, PreviewMethod, ClearPreviewMethod, StateMethod,
        ],
        startSync: static (ctx, _) =>
        {
            var runner = new CutsceneRunner();
            ctx.World.InsertObjectResource(Runner, runner);
            ctx.OnSystemsRun(() => runner.TakeBack(ctx.World));
            ctx.World.SetResource(new CutsceneNow());
        });
}
