using System.Text.Json.Nodes;

namespace Icicle.Core;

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
public sealed class ComponentDefinition : IDefinedEntry
{
    public static RegistryKind<ComponentDefinition> Kind { get; } = new(
        "icicle.component",
        [Verb.Add],
        check: c => c.Version >= 1 ? null : $"its version must be a positive integer, not {c.Version}");

    private ComponentDefinition(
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

    public static ComponentDefinition DefineTag(
        string id,
        int version = 1,
        bool derived = false,
        bool sceneInstance = false,
        bool track = false,
        IReadOnlyList<ComponentDefinition>? requires = null) =>
        Define(id, ComponentSchema.Empty, version, derived, sceneInstance, track, requires);

    public static ComponentDefinition DefineObject<T>(
        string id,
        int version = 1,
        bool derived = false,
        bool sceneInstance = false,
        bool track = false,
        IReadOnlyList<ComponentDefinition>? requires = null,
        IReadOnlyDictionary<int, Func<JsonNode?, JsonNode?>>? migrations = null,
        IValueSerializer? serializer = null) =>
        new(
            id,
            version,
            ComponentSchema.Empty,
            isObject: true,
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
