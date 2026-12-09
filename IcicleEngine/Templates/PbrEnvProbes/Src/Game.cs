using System;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;
using Icicle.Render.Gi;

/// <summary>Rotates <c>icicle.SkyEnvironment.envRotation</c> smoothly without re-baking the HDRI asset.</summary>
[IcicleComponent("probes.RotateSky")]
public partial struct RotateSkyComponent
{
    [IcicleField(Default = 0.28f)]
    public float Speed;
}

public static class Game
{
    private static readonly int EnvRotationOff =
        LightingComponents.SkyEnvironment.Schema.GetField("envRotation").WordOffset;

    private static readonly uint EnvRotationMask =
        LightingComponents.SkyEnvironment.Schema.GetField("envRotation").Field.Mask![0];

    /// <summary>Rotates <c>icicle.SkyEnvironment.envRotation</c> smoothly without re-baking the HDRI asset.</summary>
    public static ComponentDefinition<RotateSkyComponent> RotateSky => RotateSkyComponent.Definition;

    private static readonly SystemDefinition RotateSkySystem = SystemDefinition.Define(
        "probes.rotate_sky",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["q"] = SystemParam.Query([
                QueryTerm.Read(RotateSky),
                QueryTerm.Write(LightingComponents.SkyEnvironment),
            ]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var tSec = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[1]);
            const float twoPi = MathF.PI * 2f;
            ctx.Query("q").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(RotateSky, out var rotCol) ||
                    !chunk.TryGetColumn(LightingComponents.SkyEnvironment, out var skyCol))
                {
                    return;
                }
                var skyWords = skyCol.Words;
                var skyStride = skyCol.StrideWords;
                for (var i = from; i < to; i++)
                {
                    var rot = rotCol.Get<RotateSkyComponent>(i);
                    var raw = (tSec * rot.Speed) % twoPi;
                    if (raw > MathF.PI) raw -= twoPi;
                    else if (raw < -MathF.PI) raw += twoPi;
                    skyWords[i * skyStride + EnvRotationOff] =
                        BitConverter.SingleToUInt32Bits(raw) ^ EnvRotationMask;
                }
            });
        });

    /// <summary>
    /// PBR, HDRI &amp; Local Reflection Probes gallery: BC7 compressed KTX2 floor tiles, rotating
    /// Radiance HDRI sunset skybox, exterior metallic roughness progression, and a crimson/cobalt
    /// alcove with a box-projected local ReflectionProbe.
    /// </summary>
    public static IPlugin CreatePlugin()
    {
        IDisposable? startupBake = null;
        return new PluginDefinition(
            "probes",
            requires:
            [
                PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 320, ["height"] = 180 }),
                RenderPlugins.Default,
            ],
            register: [RotateSky, RotateSkySystem],
            startSync: (ctx, _) => startupBake = ReflectionProbeBaker.AttachStartupBake(ctx, faceSize: 64),
            disposeSync: (_, _) =>
            {
                startupBake?.Dispose();
                startupBake = null;
            });
    }
}
