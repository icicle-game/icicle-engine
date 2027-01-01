using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Render;
using Icicle.Render.ForwardPlus;

namespace Icicle.Nature;

/// <summary>Draws every <see cref="Water"/>, lets bodies float in it and characters swim; a Project turns it on with <c>[plugins."icicle.water"]</c> in <c>project.icicle</c>.</summary>
public static class WaterPlugin
{
    private sealed class Told : IResource<Told>
    {
        public static ResourceDefinition<Told> Definition { get; } = ResourceDefinition.DefineObject<Told>("icicle.water.told", state: false);
        public Dictionary<Entity, string> Refused { get; set; } = [];
    }

    private static SystemDefinition SurfaceSystem { get; } = SystemDefinition.Define(
        "icicle.water.surface",
        on: CoreSchedules.Extract,
        after: ["icicle.meshRenderer.extract", "icicle.views.extract"],
        pinned: true,
        run: static (World world, Told told, SystemLogger log) =>
        {
            var refused = new Dictionary<Entity, string>();
            var bodies = WaterBody.Collect(world, now: false, refused);
            foreach (var (entity, reason) in refused)
            {
                if (told.Refused.GetValueOrDefault(entity) != reason)
                    log.Warn($"The Water of an Entity is left out: {reason}.", new JsonObject { ["entity"] = ValueCodec.EncodeEntityId(entity) });
            }
            told.Refused = refused;

            if (world.GetObjectResource<WaterSurface>(WaterSurface.Definition) is not { } surface || world.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract) is not { } target) return;
            surface.Show(bodies, world.Resource<RenderViews>().Views);
            target.Instances.TellRefused(log);
            target.Instances.Upload(target.Session);
        });

    public static PluginDefinition Instance { get; } = new(
        "icicle.water",
        icon: "force-field",
        requires: [TransformPlugin.Instance, VolumePlugin.Instance, ForwardPlusPlugin.Plugin],
        register: [Water.Definition, WaterShader.Model, Told.Definition, WaterSurface.Definition, VolumesAtCamera.Definition, SurfaceSystem],
        finish: static (app, _) =>
        {
            if (app.Added(SystemSetDefinition.Kind).Any(static set => set.Id == PhysicsPlugin.PhysicsSetId)) app.Register(WaterLift.System);
        },
        start: static async (ctx, _, _) =>
        {
            ctx.World.SetResource(new Told());
            ctx.World.SetResource(new VolumesAtCamera { Find = WaterBody.AtCamera });
            if (ctx.World.GetObjectResource<Renderer>(Renderer.Resource) is not { } renderer) return;
            await renderer.OnSession(r =>
            {
                var target = ctx.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!;
                var residency = ctx.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)!;
                var materials = ctx.World.GetObjectResource<ForwardPlusRenderer>(ForwardPlusPlugin.Resource)!.Materials;
                r.Own(WaterSurface.Definition, new WaterSurface(target.Instances, materials, residency.Geometry.Add(WaterRings.Mesh())));
            }).ConfigureAwait(false);
        });
}
