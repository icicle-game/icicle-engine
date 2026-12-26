using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>Definition of a global singleton ECS Resource (POD in aligned unmanaged memory, or App-thread Object).</summary>
public class ResourceDefinition : IDefinedEntry
{
    public static RegistryKind<ResourceDefinition> Kind { get; } = new(
        "icicle.resource",
        [Verb.Add],
        check: r => r.Version >= 1 ? null : $"its version must be a positive integer, not {r.Version}");

    private protected ResourceDefinition(
        string id,
        int version,
        ComponentSchema schema,
        bool isObject,
        bool isState,
        bool threadSafe,
        IValueSerializer? serializer,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>>? migrations)
    {
        Id = id;
        Version = version;
        Schema = schema;
        IsObject = isObject;
        IsState = isState;
        ThreadSafe = threadSafe;
        Serializer = serializer;
        Migrations = migrations ?? new Dictionary<int, Func<JsonNode?, JsonNode?>>();
    }

    public string Id { get; }
    public int Version { get; }
    public ComponentSchema Schema { get; }
    public bool IsObject { get; }
    public bool IsState { get; }
    public bool ThreadSafe { get; }
    public IValueSerializer? Serializer { get; }
    public IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>> Migrations { get; }

    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app) => app.Add(Kind, this);

    public static ResourceDefinition Define(
        string id,
        ComponentSchema schema,
        int version = 1,
        bool state = true,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>>? migrations = null) =>
        new(id, version, schema, isObject: false, isState: state, threadSafe: false, serializer: null, migrations);

    public static ResourceDefinition<T> Define<T>(
        string id,
        ComponentSchema schema,
        int version = 1,
        bool state = true,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>>? migrations = null)
        where T : unmanaged =>
        new(id, version, schema, state, migrations);

    public static ObjectResourceDefinition<T> DefineObject<T>(
        string id,
        int version = 1,
        bool state = true,
        IValueSerializer? serializer = null,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>>? migrations = null,
        bool threadSafe = false)
        where T : class =>
        new(id, version, state, threadSafe, serializer, migrations);

    public override string ToString() => Id;
}

/// <summary>A Resource that a System reads as a <typeparamref name="T"/>. Without a constraint, so that one method reads every kind of Resource.</summary>
internal interface IResourceOf<T>
{
    T Of(World world);
}

/// <summary>Strongly-typed unmanaged POD <see cref="ResourceDefinition"/>.</summary>
public sealed class ResourceDefinition<T> : ResourceDefinition, IResourceOf<T> where T : unmanaged
{
    T IResourceOf<T>.Of(World world) => world.GetResource(this);

    internal ResourceDefinition(
        string id,
        int version,
        ComponentSchema schema,
        bool isState,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>>? migrations)
        : base(id, version, schema, isObject: false, isState, threadSafe: false, serializer: null, migrations)
    {
        if (Unsafe.SizeOf<T>() != schema.Size || schema.Fields.Sum(static f => f.Field.Size) != schema.Size)
            throw new ArgumentException($"Resource \"{id}\" cannot be read as a {typeof(T).Name} of {Unsafe.SizeOf<T>()} bytes: its schema takes {schema.Size}, and its fields must follow each other without a gap, which a vec2, vec3 or vec4 can leave.", nameof(schema));
    }
}

/// <summary>Strongly-typed reference <see cref="ResourceDefinition"/> for Object Resources.</summary>
public sealed class ObjectResourceDefinition<T> : ResourceDefinition where T : class
{
    internal ObjectResourceDefinition(
        string id,
        int version,
        bool isState,
        bool threadSafe,
        IValueSerializer? serializer,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>>? migrations)
        : base(id, version, ComponentSchema.Empty, isObject: true, isState, threadSafe, serializer, migrations)
    {
    }
}
