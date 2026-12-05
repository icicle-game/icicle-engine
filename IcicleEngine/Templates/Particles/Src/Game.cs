using System;
using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;

/// <summary>Gently oscillates a wind force field's direction to create organic swaying plumes.</summary>
[IcicleComponent("vfx.WindSway")]
public partial struct WindSwayComponent
{
    [IcicleField(Default = 0.75f)]
    public float Speed;

    [IcicleField(Default = 1.6f)]
    public float Strength;
}

public static class Game
{
    /// <summary>Gently oscillates a wind force field's direction to create organic swaying plumes.</summary>
    public static ComponentDefinition<WindSwayComponent> WindSway => WindSwayComponent.Definition;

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
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(WindSway, out var swayCol) ||
                    !chunk.TryGetColumn(ParticlePlugin.ParticleForceField, out var ffCol))
                {
                    return;
                }
                for (var i = from; i < to; i++)
                {
                    var sway = swayCol.Get<WindSwayComponent>(i);
                    var ff = ffCol.Get<ParticleForceFieldData>(i);
                    var angle = Math.Sin(t * sway.Speed) * 0.9;
                    ff.Direction = new Vector3((float)Math.Cos(angle), 0.12f, (float)Math.Sin(angle));
                    ff.Strength = (float)(sway.Strength * (0.7 + 0.3 * Math.Cos(t * sway.Speed * 1.5)));
                    ffCol.Set(i, in ff);
                }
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
