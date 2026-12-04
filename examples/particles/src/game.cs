using System;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;

public static class Game
{
    /// <summary>Gently oscillates a wind force field's direction to create organic swaying plumes.</summary>
    public static ComponentDefinition WindSway { get; } = ComponentDefinition.Define(
        "vfx.WindSway",
        ComponentSchema.Create(
            ("speed", FieldSchema.F32.Default(0.75f)),
            ("strength", FieldSchema.F32.Default(1.6f))));

    private static readonly SystemDefinition WindSwaySystem = SystemDefinition.Define(
        "vfx.windSway",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["q"] = SystemParam.Query([QueryTerm.Read(WindSway), QueryTerm.Write(ParticlePlugin.ParticleForceField)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var t = (double)BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            ctx.Query("q").ForEach((_, row) =>
            {
                var speed = (double)row.GetField<float>(WindSway, "speed");
                var strength = (double)row.GetField<float>(WindSway, "strength");
                var angle = Math.Sin(t * speed) * 0.9;
                row.SetField(ParticlePlugin.ParticleForceField, "direction", new float[]
                {
                    (float)Math.Cos(angle),
                    0.12f,
                    (float)Math.Sin(angle),
                });
                row.SetField(
                    ParticlePlugin.ParticleForceField,
                    "strength",
                    (float)(strength * (0.7 + 0.3 * Math.Cos(t * speed * 1.5))));
            });
        });

    /// <summary>
    /// GPU Particle &amp; VFX stage: multi-emitter spark fountain with Global SDF collision bounce,
    /// onCollision/onDeath sub-emitters, soft GI-lit smoke, 3D curl-noise vortex with ribbon trail,
    /// instanced mesh debris, and animated ECS particle force fields.
    /// </summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "vfx",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 320, ["height"] = 180 }),
            RenderPlugins.Default,
        ],
        register: [WindSway, WindSwaySystem],
        startSync: static (ctx, _) =>
        {
            ctx.World.InsertObjectResource(
                SceneLightingResources.SceneLighting,
                new Lighting(
                    [0.6f, 1.0f, 0.45f],
                    [2.8f, 2.6f, 2.35f],
                    [0.24f, 0.3f, 0.42f],
                    [0.1f, 0.09f, 0.08f]));
        });
}
