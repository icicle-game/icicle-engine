using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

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

    public PhysicsWorld CreateWorld(PhysicsWorldOptions? options = null) =>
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
        icon: "rigid-body",
        provides: PhysicsContracts.BackendContractId,
        requires: [PhysicsPlugin.Instance],
        config: JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
        {
            ["substeps"] = Count("Into how many parts each Step is split. More keeps fast bodies and tall stacks steady, and costs as many times the work.", 1),
            ["velocityIterations"] = Count("How often one Step works out the speeds of touching and joined bodies. More makes stacks and joints firmer, and a Step slower.", 8),
            ["interpolate"] = JsonSchemaValidator.BoolSchema().WithDefault(true).WithDescription("Draws bodies between their last two Steps, so that they move smoothly at every frame rate."),
            ["workerThreads"] = new JsonObject { ["anyOf"] = new JsonArray(new JsonObject { ["const"] = "auto" }, JsonSchemaValidator.IntegerSchema(0, int.MaxValue)), ["default"] = 0, ["description"] = "How many more threads a Step uses. auto takes as many as the CPU has to spare." },
            // The most that Jolt can count; IcicleJolt.cpp has the same numbers.
            ["maxBodies"] = Count("How many bodies there can be at once. Bodies beyond it are not simulated.", 10240, 8_388_608),
            ["maxBodyPairs"] = Count("How many pairs of bodies close to each other one Step can look at. Pairs beyond it pass through each other.", 65536, 107_374_182),
            ["maxContactConstraints"] = Count("How many touching pairs of bodies one Step can keep apart. Pairs beyond it pass through each other.", 10240, 8_521_760),
        }),
        registerFactory: static cfg =>
        {
            var list = new List<IRegistrable?> { JoltWorldResource };
            if (!new JsonFields(cfg).Bool("interpolate"))
            {
                list.Add(RegistryOverrides.Disable(SystemDefinition.Kind, PhysicsStep.RecordSystemId));
                list.Add(RegistryOverrides.Disable(SystemDefinition.Kind, PhysicsStep.InterpolateSystemId));
            }
            return list;
        },
        startSync: static (ctx, given) =>
        {
            var cfg = new JsonFields(given);
            var opts = new PhysicsWorldOptions(
                MaxBodies: cfg.Integer("maxBodies"),
                MaxBodyPairs: cfg.Integer("maxBodyPairs"),
                MaxContactConstraints: cfg.Integer("maxContactConstraints"),
                WorkerThreads: ResolveWorkers(cfg, ctx.Host),
                VelocityIterations: cfg.Integer("velocityIterations"),
                Substeps: cfg.Integer("substeps"));
            var pw = new JoltPhysicsWorld(opts);
            ctx.World.InsertObjectResource<IPhysicsBackend>(PhysicsResources.Backend, JoltPhysicsBackend.Shared);
            ctx.World.InsertObjectResource<PhysicsWorld>(PhysicsResources.World, pw);
            ctx.World.InsertObjectResource<PhysicsQueries>(PhysicsResources.Queries, pw);
            ctx.World.InsertObjectResource(JoltWorldResource, pw);
        },
        disposeSync: static (ctx, _) =>
        {
            ctx.World.GetObjectResource<JoltPhysicsWorld>(JoltWorldResource)?.Dispose();
        });

    private static JsonObject Count(string what, int usual, int most = int.MaxValue) => JsonSchemaValidator.IntegerSchema(1, most).WithDefault(usual).WithDescription(what);

    private static int ResolveWorkers(JsonFields cfg, IHost host) =>
        cfg.Json("workerThreads")!.GetValueKind() != JsonValueKind.String ? cfg.Integer("workerThreads")
        : host.SharedMemory && host.Threads ? Math.Min(15, Math.Max(0, host.CoreBudget - 2)) : 0;
}
