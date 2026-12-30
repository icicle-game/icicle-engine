using System;
using System.Globalization;
using System.Numerics;
using Icicle.Core;

/// <summary>Carries its Entity along the road and back.</summary>
[IcicleComponent("gallery.Carrier")]
public partial struct CarrierComponent
{
    [IcicleField(Default = 18.0f)] public float Speed;
    [IcicleField(Default = -2.0f)] public float StartX;
    [IcicleField(Default = 72.0f)] public float EndX;
}

/// <summary>
/// A road past three districts, each a Scene of its own that is there only while the Streaming Source is near, and two
/// pavilions from one Scene: a Variant, and one with Overrides.
/// </summary>
public static class WorldStreaming
{
    public static IDefinedEntry[] Entries => [CarrierComponent.Definition, CarrySystem, StatusSystem];

    private static readonly SystemDefinition CarrySystem = SystemDefinition.Define(
        "gallery.carry",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["carriers"] = SystemParam.Query([QueryTerm.Read(CarrierComponent.Definition), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = ctx.Resource<TimeData>("time").Elapsed;
            ctx.Query("carriers").ForEach((_, row) =>
            {
                var (carrier, at) = (row.Get(CarrierComponent.Definition), row.Get(CoreComponents.Transform));
                var span = MathF.Max(1f, carrier.EndX - carrier.StartX);
                var travel = elapsed * carrier.Speed % (2f * span);
                var x = travel <= span ? carrier.StartX + travel : carrier.EndX - (travel - span);
                row.Set(CoreComponents.Transform, at with { Translation = new Vector3(x, 0.75f + 0.08f * MathF.Sin(elapsed * 3f), at.Translation.Z) });
            });
        });

    private static readonly SystemDefinition StatusSystem = SystemDefinition.Define(
        "gallery.streamingStatus",
        on: CoreSchedules.PostUpdate,
        after: [WorldStreamingPlugin.UpdateSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["districts"] = SystemParam.Query([QueryTerm.Read(WorldStreamingComponents.SubSceneState)]),
            ["screen"] = SystemParam.Screen(),
        },
        run: static ctx =>
        {
            var (loaded, total) = (0, 0);
            ctx.Query("districts").ForEach((_, row) =>
            {
                total++;
                if (row.GetField<string>(WorldStreamingComponents.SubSceneState, "state") == "loaded") loaded++;
            });
            if (total > 0) ctx.Screen.Print(string.Create(CultureInfo.InvariantCulture, $"Districts loaded: {loaded}/{total}"), Game.Line("gallery.status"));
        });
}
