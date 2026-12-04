namespace Icicle.Core;

/// <summary>Definition of a global singleton ECS Resource (POD in aligned unmanaged memory, or App-thread Object).</summary>
public sealed class ResourceDefinition : IDefinedEntry
{
    public static RegistryKind<ResourceDefinition> Kind { get; } = new(
        "icicle.resource",
        [Verb.Add],
        check: r => r.Version >= 1 ? null : $"its version must be a positive integer, not {r.Version}");

    private ResourceDefinition(
        string id,
        int version,
        ComponentSchema schema,
        bool isObject,
        bool isState,
        IValueSerializer? serializer)
    {
        Id = id;
        Version = version;
        Schema = schema;
        IsObject = isObject;
        IsState = isState;
        Serializer = serializer;
    }

    public string Id { get; }
    public int Version { get; }
    public ComponentSchema Schema { get; }
    public bool IsObject { get; }
    public bool IsState { get; }
    public IValueSerializer? Serializer { get; }

    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app) => app.Add(Kind, this);

    public static ResourceDefinition Define(
        string id,
        ComponentSchema schema,
        int version = 1,
        bool state = true) =>
        new(id, version, schema, isObject: false, isState: state, serializer: null);

    public static ResourceDefinition DefineObject<T>(
        string id,
        int version = 1,
        bool state = true,
        IValueSerializer? serializer = null) =>
        new(id, version, ComponentSchema.Empty, isObject: true, isState: state, serializer: serializer);

    public override string ToString() => Id;
}
