using System.Numerics;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Render;
using Icicle.Render.ForwardPlus;

namespace Icicle.Nature;

/// <summary>Grows every <see cref="Plants"/> and moves it in the wind; a Project turns it on with <c>[plugins."icicle.plants"]</c> in <c>project.icicle</c>.</summary>
public static class PlantsPlugin
{
    private static SystemDefinition DrawSystem { get; } = SystemDefinition.Define(
        "icicle.plants.draw",
        on: CoreSchedules.Extract,
        after: ["icicle.meshRenderer.extract", "icicle.views.extract"],
        pinned: true,
        run: static (World world) =>
        {
            if (world.GetObjectResource<PlantDrawing>(PlantDrawing.Definition) is not { } drawing) return;
            drawing.Show(world, PlantedGround.Collect(world), world.Resource<RenderViews>().Views);
        });

    private static SystemDefinition WindSystem { get; } = SystemDefinition.Define(
        "icicle.plants.wind",
        on: CoreSchedules.Extract,
        after: ["icicle.views.extract"],
        pinned: true,
        run: static (World world, MovingAir air, Query<Wind> winds, Query<PlantPusher, GlobalTransform> pushers) =>
        {
            var wind = winds.TryFirst(out var blows) ? blows : new Wind { Speed = 0f };
            air.Wind = new Vector2(-SimMath.Sin(wind.Heading), -SimMath.Cos(wind.Heading)) * wind.Speed;
            air.Gusts = wind.Gusts;
            air.Pushers.Clear();
            foreach (var (entity, pusher, _) in pushers)
            {
                var at = TransformMath.CurrentGlobalMatrix(world, entity);
                air.Pushers.Add(new(at[3], at[7], at[11], pusher.Radius));
            }
            if (air.Pushers.Count <= MovingAir.MostPushers || world.Resource<RenderViews>().Views.FirstOrDefault() is not { } view) return;
            var eye = new Vector3(view.Transform[3], view.Transform[7], view.Transform[11]);
            air.Pushers.Sort((a, b) => Vector3.DistanceSquared(a.AsVector3(), eye).CompareTo(Vector3.DistanceSquared(b.AsVector3(), eye)));
        });

    public static PluginDefinition Instance { get; } = new(
        "icicle.plants",
        requires: [TerrainPlugin.Instance, ForwardPlusPlugin.Plugin],
        register:
        [
            PlantField.Kind, Plants.Definition, PlantTrunk.Definition, Wind.Definition, PlantPusher.Definition, PlantDrawing.Definition, PlantTrunks.Definition, MovingAir.Definition,
            PlantTrunks.UpdateSystem, DrawSystem, WindSystem,
        ],
        start: static async (ctx, _, _) =>
        {
            ctx.World.SetResource(new MovingAir());
            ctx.World.SetResource(new PlantTrunks(ctx.Registry.HasPhysics()));
            if (ctx.World.GetObjectResource<Renderer>(Renderer.Resource) is not { } renderer) return;
            await renderer.OnSession(r => r.Own(PlantDrawing.Definition, new PlantDrawing(ctx.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!))).ConfigureAwait(false);
        });
}
