using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Physics.Jolt;

/// <summary>Factory backend creating Jolt-backed <see cref="JoltPhysicsWorld"/> instances.</summary>
public sealed class JoltPhysicsBackend : IPhysicsBackend
{
    private static IJoltBridge? s_defaultBridge;

    public static JoltPhysicsBackend Shared { get; } = new();

    public string Id => JoltPhysicsPlugin.Name;

    /// <summary>Registers the default <see cref="IJoltBridge"/> used by newly created worlds (required on browser WebAssembly).</summary>
    public static void RegisterDefaultBridge(IJoltBridge bridge)
    {
        ArgumentNullException.ThrowIfNull(bridge);
        Volatile.Write(ref s_defaultBridge, bridge);
    }

    internal static IJoltBridge ResolveDefaultBridge()
    {
        var registered = Volatile.Read(ref s_defaultBridge);
        if (registered is not null)
            return registered;
        if (OperatingSystem.IsBrowser())
            throw new InvalidOperationException("Browser Jolt bridge not loaded. Call BrowserJoltBridge.LoadAsync and JoltPhysicsBackend.RegisterDefaultBridge before starting JoltPhysicsPlugin.");
        return NativeJoltBridge.Shared;
    }

    public IPhysicsWorld CreateWorld(PhysicsWorldOptions? options = null) =>
        new JoltPhysicsWorld(options);
}

/// <summary>
/// Jolt Physics backend Plugin (<c>icicle.physics.jolt</c>) providing
/// <see cref="PhysicsContracts.BackendContractId"/> across native and WebAssembly hosts.
/// </summary>
public static class JoltPhysicsPlugin
{
    public const string Name = "icicle.physics.jolt";

    public static ResourceDefinition JoltWorldResource { get; } =
        ResourceDefinition.DefineObject<JoltPhysicsWorld>("icicle.jolt.World", state: false);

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
            var list = new List<IRegistrable?> { JoltWorldResource };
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
            var pw = new JoltPhysicsWorld(opts);
            ctx.World.InsertObjectResource<IPhysicsBackend>(PhysicsResources.Backend, JoltPhysicsBackend.Shared);
            ctx.World.InsertObjectResource<IPhysicsWorld>(PhysicsResources.World, pw);
            ctx.World.InsertObjectResource<IPhysicsQueries>(PhysicsResources.Queries, pw);
            ctx.World.InsertObjectResource(JoltWorldResource, pw);
        },
        disposeSync: static (ctx, _) =>
        {
            ctx.World.GetObjectResource<JoltPhysicsWorld>(JoltWorldResource)?.Dispose();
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
            if (v.TryGetValue<long>(out var l)) return (int)Math.Clamp(l, 0L, int.MaxValue);
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)Math.Clamp(d, 0.0, int.MaxValue);
        }
        return 0;
    }

    private static int ReadInt(JsonObject cfg, string key, int fallback, int min)
    {
        if (cfg[key] is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return Math.Max(min, i);
            if (v.TryGetValue<long>(out var l)) return (int)Math.Clamp(l, min, int.MaxValue);
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d)) return (int)Math.Clamp(d, min, int.MaxValue);
        }
        return fallback;
    }
}
