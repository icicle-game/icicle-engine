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
        bool? local)
    {
        _local = local;
        Id = id;
        Version = version;
        Schema = schema;
        IsObject = isObject;
        IsState = isState;
        ThreadSafe = threadSafe;
        Serializer = serializer;
    }

    public string Id { get; }
    public int Version { get; }
    public ComponentSchema Schema { get; }
    public bool IsObject { get; }
    public bool IsState { get; }
    public bool ThreadSafe { get; }
    /// <summary>Whether it is an object that goes back with the Steps of the game, as <see cref="IGoesBack"/> says.</summary>
    private protected virtual bool GoesBack => false;
    private readonly bool? _local;
    /// <summary>Whether it is another one at each player of a game for several. What is state, or goes back, is the same for all unless its definition says otherwise.</summary>
    internal bool IsLocal => _local ?? !(IsState || GoesBack);
    public IValueSerializer? Serializer { get; }

    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app) => app.Add(Kind, this);

    public static ResourceDefinition Define(
        string id,
        ComponentSchema schema,
        int version = 1,
        bool state = true) =>
        new(id, version, schema, isObject: false, isState: state, threadSafe: false, serializer: null, local: null);

    /// <summary>A Resource read as a <typeparamref name="T"/>. Without <paramref name="readRow"/> and <paramref name="writeRow"/> its fields have to lie as the schema's do.</summary>
    /// <param name="local"><inheritdoc cref="DefineObject{T}" path="/param[@name='local']"/></param>
    public static ResourceDefinition<T> Define<T>(
        string id,
        ComponentSchema schema,
        int version = 1,
        bool state = true,
        ReadRow<T>? readRow = null,
        WriteRow<T>? writeRow = null,
        bool? local = null)
        where T : unmanaged
    {
        if (readRow is null && (Unsafe.SizeOf<T>() != schema.Size || schema.Fields.Sum(static f => f.Field.Size) != schema.Size))
            throw new ArgumentException($"Resource \"{id}\" cannot be read as a {typeof(T).Name} of {Unsafe.SizeOf<T>()} bytes: its schema takes {schema.Size}, and its fields must lie in the type as they do there.", nameof(schema));
        var codec = new RowCodec<T>(schema, readRow, writeRow);
        return new(id, version, schema, isObject: false, state, threadSafe: false, serializer: null, local,
            (world, resource) => world.ReadResource(resource, codec),
            (world, resource, value) => world.WriteResource(resource, codec, in value));
    }

    /// <summary>A Resource that holds an object of the game, and nothing until someone inserts it.</summary>
    /// <param name="state">Whether the World Hash covers it, which tells whether two runs of the game went the same way; an
    /// object needs <paramref name="serializer"/> for that.</param>
    /// <param name="serializer">Turns the object into JSON and back.</param>
    /// <param name="threadSafe">Whether Systems on several threads may read the object at once; without it they all run on the main thread.</param>
    /// <param name="local">Whether it is another one at each player of a game for several, as the keys held are. Then it stays as it is
    /// when the game goes back, and no System may take it and write what all players have. Left out, it is the same for all when it is
    /// state or <see cref="IGoesBack"/>, and another one otherwise.</param>
    public static ResourceDefinition<T> DefineObject<T>(
        string id,
        int version = 1,
        bool state = true,
        IValueSerializer? serializer = null,
        bool threadSafe = false,
        bool? local = null)
        where T : class =>
        new(id, version, ComponentSchema.Empty, isObject: true, state, threadSafe, serializer, local,
            static (world, resource) => world.GetObjectResource<T>((ResourceDefinition)resource),
            static (world, resource, value) => world.InsertObjectResource((ResourceDefinition)resource, value));

    public override string ToString() => Id;
}

/// <summary>A <see cref="ResourceDefinition"/> that knows the type it holds: a plain value kept in the World's words, or an object.</summary>
public sealed class ResourceDefinition<T> : ResourceDefinition
{
    private readonly Func<World, ResourceDefinition<T>, T?> _of;
    private readonly Action<World, ResourceDefinition<T>, T> _put;

    internal ResourceDefinition(
        string id,
        int version,
        ComponentSchema schema,
        bool isObject,
        bool isState,
        bool threadSafe,
        IValueSerializer? serializer,
        bool? local,
        Func<World, ResourceDefinition<T>, T?> of,
        Action<World, ResourceDefinition<T>, T> put)
        : base(id, version, schema, isObject, isState, threadSafe, serializer, local)
    {
        _of = of;
        _put = put;
    }

    private protected override bool GoesBack => typeof(T).IsAssignableTo(typeof(IGoesBack));

    /// <summary>The value in <paramref name="world"/>; null for an object nobody inserted.</summary>
    internal T? Of(World world) => _of(world, this);

    internal void Put(World world, T value) => _put(world, this, value);
}
