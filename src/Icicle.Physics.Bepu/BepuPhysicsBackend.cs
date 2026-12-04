using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Physics.Bepu;

/// <summary>Factory backend creating pure managed SIMD <see cref="BepuPhysicsWorld"/> instances.</summary>
public sealed class BepuPhysicsBackend : IPhysicsBackend
{
    public static BepuPhysicsBackend Shared { get; } = new();

    public string Id => BepuPhysicsPlugin.Name;

    public IPhysicsWorld CreateWorld(PhysicsWorldOptions? options = null) =>
        new BepuPhysicsWorld(options);
}

/// <summary>
/// Pure C# SIMD physics backend Plugin (<c>icicle.physics.bepu</c>) providing
/// <see cref="PhysicsContracts.BackendContractId"/> via <c>BepuPhysics</c>.
/// </summary>
public static class BepuPhysicsPlugin
{
    public const string Name = "icicle.physics.bepu";

    public static ResourceDefinition BepuWorldResource { get; } =
        ResourceDefinition.DefineObject<BepuPhysicsWorld>("icicle.bepu.World", state: false);

    public static PluginDefinition Instance { get; } = new(
        Name,
        provides: PhysicsContracts.BackendContractId,
        requires: [PhysicsPlugin.Instance],
        defaults: new JsonObject
        {
            ["maxBodies"] = 10240,
            ["maxBodyPairs"] = 65536,
            ["maxContactConstraints"] = 10240,
            ["workerThreads"] = 0,
            ["velocityIterations"] = 8,
            ["substeps"] = 1,
            ["interpolate"] = true,
        },
        registerFactory: static cfg =>
        {
            var list = new List<IRegistrable?> { BepuWorldResource };
            if (cfg["interpolate"] is JsonValue iv && iv.TryGetValue<bool>(out var interp) && !interp)
            {
                list.Add(RegistryOverrides.Disable(SystemDefinition.Kind, PhysicsStep.RecordSystemId));
                list.Add(RegistryOverrides.Disable(SystemDefinition.Kind, PhysicsStep.InterpolateSystemId));
            }
            return list;
        },
        startSync: static (ctx, cfg) =>
        {
            var opts = new PhysicsWorldOptions(
                MaxBodies: ReadInt(cfg, "maxBodies", 10240, 1),
                MaxBodyPairs: ReadInt(cfg, "maxBodyPairs", 65536, 1),
                MaxContactConstraints: ReadInt(cfg, "maxContactConstraints", 10240, 1),
                WorkerThreads: ResolveWorkers(cfg, ctx.Host),
                VelocityIterations: ReadInt(cfg, "velocityIterations", 8, 1),
                Substeps: ReadInt(cfg, "substeps", 1, 1));
            var pw = new BepuPhysicsWorld(opts);
            ctx.World.InsertObjectResource<IPhysicsBackend>(PhysicsResources.Backend, BepuPhysicsBackend.Shared);
            ctx.World.InsertObjectResource<IPhysicsWorld>(PhysicsResources.World, pw);
            ctx.World.InsertObjectResource<IPhysicsQueries>(PhysicsResources.Queries, pw);
            ctx.World.InsertObjectResource(BepuWorldResource, pw);
        },
        disposeSync: static (ctx, _) =>
        {
            ctx.World.GetObjectResource<BepuPhysicsWorld>(BepuWorldResource)?.Dispose();
        });

    private static int ResolveWorkers(JsonObject cfg, IHost host)
    {
        if (cfg["workerThreads"] is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s) && string.Equals(s, "auto", StringComparison.Ordinal))
            {
                return host.SharedMemory && host.Threads ? Math.Min(15, Math.Max(0, host.CoreBudget - 2)) : 0;
            }
            if (v.TryGetValue<int>(out var i)) return Math.Max(0, i);
            if (v.TryGetValue<long>(out var l)) return (int)Math.Max(0, l);
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)Math.Max(0, d);
        }
        return 0;
    }

    private static int ReadInt(JsonObject cfg, string key, int fallback, int min)
    {
        if (cfg[key] is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return Math.Max(min, i);
            if (v.TryGetValue<long>(out var l)) return (int)Math.Max(min, l);
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)Math.Max(min, d);
        }
        return fallback;
    }
}
