using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace Icicle.Core;

public delegate T ReadRow<T>(ReadOnlySpan<uint> words, int baseWord);
public delegate void WriteRow<T>(Span<uint> words, int baseWord, in T value);

/// <summary>How the words of a schema and a <typeparamref name="T"/> become each other: by the two methods, or word for word.</summary>
internal readonly struct RowCodec<T>(ComponentSchema schema, ReadRow<T>? read, WriteRow<T>? write) where T : unmanaged
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Read(ReadOnlySpan<uint> words, int baseWord) => read is not null ? read(words, baseWord) : schema.ReadBlittable<T>(words, baseWord);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Write(Span<uint> words, int baseWord, in T value)
    {
        if (write is not null) write(words, baseWord, in value);
        else schema.WriteBlittable(words, baseWord, in value);
    }
}

internal interface ITypedComponentInit
{
    void WriteTo(Span<uint> words, int baseWord);
}

internal sealed class RawWordsComponentInit(uint[] words) : ITypedComponentInit
{
    public void WriteTo(Span<uint> dst, int baseWord) => words.AsSpan().CopyTo(dst.Slice(baseWord, words.Length));
}

/// <summary>Serializer for state Object Components and Object Resources.</summary>
public interface IValueSerializer
{
    JsonNode? Save(object value);
    object Load(JsonNode? json);
}

public sealed class ValueSerializer<T>(Func<T, JsonNode?> save, Func<JsonNode?, T> load) : IValueSerializer
{
    public JsonNode? Save(object value) => save((T)value);
    public object Load(JsonNode? json) => load(json)!;
}

/// <summary>A component initializer passed to <see cref="World.Spawn"/>, <see cref="World.Insert"/>, or <see cref="Commands"/>.</summary>
public readonly record struct ComponentInit(ComponentDefinition Component, object? Value = null);

/// <summary>Definition and data contract of an ECS Component (POD, Tag, or App-thread Object).</summary>
public class ComponentDefinition : IDefinedEntry
{
    public static RegistryKind<ComponentDefinition> Kind { get; } = new(
        "icicle.component",
        [Verb.Add],
        check: c => c.Version >= 1 ? null : $"its version must be a positive integer, not {c.Version}");

    private protected ComponentDefinition(
        string id,
        int version,
        ComponentSchema schema,
        bool isObject,
        bool isDerived,
        bool isSceneInstance,
        bool track,
        IReadOnlyList<ComponentDefinition> requires,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>> migrations,
        IValueSerializer? serializer)
    {
        Id = id;
        Version = version;
        Schema = schema;
        IsObject = isObject;
        IsTag = !isObject && schema.IsEmpty;
        IsDerived = isDerived;
        IsSceneInstance = isSceneInstance;
        Track = track;
        Requires = requires;
        Migrations = migrations;
        Serializer = serializer;
    }

    public string Id { get; }
    public int Version { get; }
    public ComponentSchema Schema { get; }
    public bool IsTag { get; }
    public bool IsObject { get; }
    public bool IsDerived { get; }
    public bool IsSceneInstance { get; }
    public bool Track { get; }
    public IReadOnlyList<ComponentDefinition> Requires { get; }
    public IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>> Migrations { get; }
    public IValueSerializer? Serializer { get; }

    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app) => app.Add(Kind, this);

    public static ComponentDefinition Define(
        string id,
        ComponentSchema schema,
        int version = 1,
        bool derived = false,
        bool sceneInstance = false,
        bool track = false,
        IReadOnlyList<ComponentDefinition>? requires = null,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>>? migrations = null) =>
        new(
            id,
            version,
            schema,
            isObject: false,
            isDerived: derived,
            isSceneInstance: sceneInstance,
            track: track,
            requires: requires is null ? [] : [.. requires],
            migrations: migrations ?? new Dictionary<int, Func<JsonNode?, JsonNode?>>(),
            serializer: null);

    public static ComponentDefinition<T> Define<T>(
        string id,
        ComponentSchema schema,
        ReadRow<T>? readRow = null,
        WriteRow<T>? writeRow = null,
        bool isDirectBlittable = false,
        int version = 1,
        bool derived = false,
        bool sceneInstance = false,
        bool track = false,
        IReadOnlyList<ComponentDefinition>? requires = null,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>>? migrations = null)
        where T : unmanaged =>
        new(
            id,
            version,
            schema,
            isDerived: derived,
            isSceneInstance: sceneInstance,
            track: track,
            requires: requires is null ? [] : [.. requires],
            migrations: migrations ?? new Dictionary<int, Func<JsonNode?, JsonNode?>>(),
            readRow: readRow,
            writeRow: writeRow,
            isDirectBlittable: readRow is null && writeRow is null
                ? (schema.FullMask is null && Unsafe.SizeOf<T>() == schema.Size)
                : (isDirectBlittable && schema.FullMask is null && Unsafe.SizeOf<T>() == schema.Size));

    public static ComponentDefinition DefineTag(
        string id,
        int version = 1,
        bool derived = false,
        bool sceneInstance = false,
        bool track = false,
        IReadOnlyList<ComponentDefinition>? requires = null) =>
        Define(id, ComponentSchema.Empty, version, derived, sceneInstance, track, requires);

    public static ObjectComponentDefinition<T> DefineObject<T>(
        string id,
        int version = 1,
        bool derived = false,
        bool sceneInstance = false,
        bool track = false,
        IReadOnlyList<ComponentDefinition>? requires = null,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>>? migrations = null,
        IValueSerializer? serializer = null)
        where T : class =>
        new(
            id,
            version,
            isDerived: derived,
            isSceneInstance: sceneInstance,
            track: track,
            requires: requires is null ? [] : [.. requires],
            migrations: migrations ?? new Dictionary<int, Func<JsonNode?, JsonNode?>>(),
            serializer: serializer);

    public ComponentInit Init() => new(this, null);

    public ComponentInit Init(object? value) => new(this, value);

    public ComponentInit Init(params (string Name, object? Value)[] fields)
    {
        var map = new Dictionary<string, object?>(fields.Length, StringComparer.Ordinal);
        foreach (var (name, value) in fields) map[name] = value;
        return new ComponentInit(this, map);
    }

    public JsonObject ToJsonSchema()
    {
        var meta = new JsonObject
        {
            ["version"] = Version,
            ["object"] = IsObject,
            ["derived"] = IsDerived,
            ["tag"] = IsTag,
            ["requires"] = JsonUtil.StringArray(Requires.Select(r => r.Id)),
        };
        if (IsObject)
        {
            return new JsonObject
            {
                ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
                ["title"] = Id,
                ["x-icicle"] = meta,
            };
        }
        var doc = Schema.ToJsonSchema(Id);
        doc["x-icicle"] = meta;
        return doc;
    }

    public override string ToString() => Id;
}

/// <summary>Strongly-typed unmanaged POD <see cref="ComponentDefinition"/> with transparent XOR default mask handling.</summary>
public sealed class ComponentDefinition<T> : ComponentDefinition where T : unmanaged
{
    private sealed class TypedInit(ComponentDefinition<T> owner, T value) : ITypedComponentInit
    {
        public void WriteTo(Span<uint> words, int baseWord) => owner.WriteRow(words, baseWord, in value);
    }

    private readonly RowCodec<T> _codec;

    internal ComponentDefinition(
        string id,
        int version,
        ComponentSchema schema,
        bool isDerived,
        bool isSceneInstance,
        bool track,
        IReadOnlyList<ComponentDefinition> requires,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>> migrations,
        ReadRow<T>? readRow,
        WriteRow<T>? writeRow,
        bool isDirectBlittable)
        : base(id, version, schema, isObject: false, isDerived, isSceneInstance, track, requires, migrations, serializer: null)
    {
        _codec = new(schema, readRow, writeRow);
        IsDirectBlittable = isDirectBlittable;
    }

    public bool HasDefaultMask => Schema.FullMask is not null;
    public bool IsDirectBlittable { get; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T ReadRow(ReadOnlySpan<uint> words, int baseWord) => _codec.Read(words, baseWord);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void WriteRow(Span<uint> words, int baseWord, in T value) => _codec.Write(words, baseWord, in value);

    public ComponentInit Init(in T value) => new(this, new TypedInit(this, value));
}

/// <summary>Strongly-typed reference <see cref="ComponentDefinition"/> for App-thread Object Components.</summary>
public sealed class ObjectComponentDefinition<T> : ComponentDefinition where T : class
{
    internal ObjectComponentDefinition(
        string id,
        int version,
        bool isDerived,
        bool isSceneInstance,
        bool track,
        IReadOnlyList<ComponentDefinition> requires,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>> migrations,
        IValueSerializer? serializer)
        : base(id, version, ComponentSchema.Empty, isObject: true, isDerived, isSceneInstance, track, requires, migrations, serializer)
    {
    }

    public ComponentInit Init(T? value) => new(this, value);
}
