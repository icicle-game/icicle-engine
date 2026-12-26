using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Extract;

namespace Icicle.Render.Tests;

/// <summary>What the methods of Icicle.Render make of their params.</summary>
public sealed class RenderParamsTests
{
    [Fact]
    public async Task ABurstNamesItsEmitterByAWholeNumberInAnyForm()
    {
        await using var app = App.Create(new AppOptions([RenderPlugins.Default, InspectionPlugin.Instance]));
        await app.StartAsync();
        var system = app.World.Spawn(ParticlePlugin.ParticleSystem.Init());
        var bursts = app.World.GetObjectResource<ParticleStepBuffer>(ParticleEcsPlugin.ParticleStepState)!;
        var rpc = app.Inspection!.CreateDirectTransport();

        JsonNode[] forms = [JsonNode.Parse("1")!, JsonNode.Parse("1.0")!, 1, 1L, 1.0];
        foreach (var form in forms)
            await rpc.CallNodeAsync("particles.burst", new JsonObject { ["entity"] = system.Raw, ["emitter"] = form, ["count"] = 3 });
        await rpc.CallNodeAsync("particles.burst", new JsonObject { ["entity"] = system.Raw, ["emitter"] = "core", ["count"] = 3 });
        await rpc.CallNodeAsync("particles.burst", new JsonObject { ["entity"] = system.Raw, ["count"] = 3 });

        Assert.Equal([1, 1, 1, 1, 1, "core", null], bursts.PendingBursts.Select(static b => b.Emitter));
    }
}
