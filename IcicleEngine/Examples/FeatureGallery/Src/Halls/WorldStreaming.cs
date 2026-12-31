using System;
using System.Numerics;
using Icicle.Core;

/// <summary>Carries its Entity along the road and back.</summary>
[IcicleComponent("gallery.Carrier")]
public partial struct Carrier
{
    public float Speed = 18f;
    public float StartX = -2f;
    public float EndX = 72f;
}

/// <summary>
/// A road past three districts, each a Scene of its own that is there only while the Streaming Source is near, and two
/// pavilions from one Scene: a Variant, and one with Overrides.
/// </summary>
public static class WorldStreaming
{
    public static IDefinedEntry[] Entries => [Carrier.Definition, CarrySystem, StatusSystem];

    private static readonly SystemDefinition CarrySystem = SystemDefinition.Define(
        "gallery.carry",
        on: CoreSchedules.Update,
        run: static (TimeData time, Query<Carrier, Mut<Transform>> carriers) =>
        {
            foreach (var (carrier, at) in carriers)
            {
                var span = MathF.Max(1f, carrier.EndX - carrier.StartX);
                var travel = time.Elapsed * carrier.Speed % (2f * span);
                var x = travel <= span ? carrier.StartX + travel : carrier.EndX - (travel - span);
                at.Value = at.Value with { Translation = new Vector3(x, 0.75f + 0.08f * SimMath.Sin(time.Elapsed * 3f), at.Value.Translation.Z) };
            }
        });

    private static readonly SystemDefinition StatusSystem = SystemDefinition.Define(
        "gallery.streamingStatus",
        on: CoreSchedules.PostUpdate,
        after: [WorldStreamingPlugin.UpdateSystemId],
        edit: EditPolicy.Skip,
        run: static (ScreenPrinter screen, Query<SubSceneState> districts) =>
        {
            var (loaded, total) = (0, 0);
            foreach (SubSceneState district in districts)
            {
                total++;
                if (district.State == SubScenePhase.Loaded) loaded++;
            }
            if (total > 0) screen.Print($"Districts loaded: {loaded}/{total}", key: "gallery.status", seconds: 0);
        });
}
