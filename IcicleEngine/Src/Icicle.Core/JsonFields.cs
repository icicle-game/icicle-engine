using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>
/// The fields of a JSON object, read as values: the params of an Inspection Method, the Import Settings of a source file, an
/// input event. Reads go by the type rules of <see cref="JsonSchemaValidator"/>, so a number reads the same written as 2 or as
/// 2.0, parsed or made in this process. A field that is left out has the default its Schema gives it. A read of a field
/// without a value fails, or gives null where its name says so; one of a value of another type or out of range always fails.
/// Every failure names the path of the field.
/// </summary>
public sealed class JsonFields
{
    private delegate bool TryRead<T>(JsonNode? node, out T value);

    private readonly JsonObject _json;
    private readonly JsonObject? _schema;
    private readonly string _path;
    private readonly Func<string, string, Exception> _error;

    /// <param name="schema">The JSON Schema of the object, for the defaults of its properties.</param>
    /// <param name="path">Where the object is, as failures name it; empty for the outermost one.</param>
    /// <param name="error">Makes the exception for a path and what is wrong there; <see cref="IcicleError.InvalidParams"/> when left out.</param>
    public JsonFields(JsonObject json, JsonObject? schema = null, string path = "", Func<string, string, Exception>? error = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        _json = json;
        _schema = schema;
        _path = path;
        _error = error ?? (static (at, why) => IcicleError.InvalidParams(at, why));
    }

    /// <summary>The object as it was given, without defaults.</summary>
    internal JsonObject Given => _json;

    /// <summary>The names of the fields that were given.</summary>
    public IEnumerable<string> Names => _json.Select(static pair => pair.Key);

    /// <summary>Whether the field has a value; null is none.</summary>
    public bool Has(string name) => Json(name) is not null;

    /// <summary>The field as JSON, still part of the object it was given in.</summary>
    public JsonNode? Json(string name) => _json.TryGetPropertyValue(name, out var given) ? given : SchemaOf(name)?["default"];

    /// <summary>The failure of a field for a reason only the caller can tell, such as "must be left out".</summary>
    public Exception Invalid(string name, string why) => _error(PathOf(name), why);

    public string String(string name) => StringOrNull(name) ?? throw Missing(name);

    public string? StringOrNull(string name) =>
        Json(name) is not { } node ? null
        : JsonSchemaValidator.TryGetString(node, out var value) ? value
        : throw Invalid(name, "must be a string");

    /// <summary>The string as <paramref name="parse"/> reads it. When that throws an ArgumentException or a FormatException, the field is invalid for its reason.</summary>
    public T Parsed<T>(string name, Func<string, T> parse)
    {
        ArgumentNullException.ThrowIfNull(parse);
        try { return parse(String(name)); }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { throw Invalid(name, $"is invalid: {ex.Message}"); }
    }

    public bool Bool(string name) => BoolOrNull(name) ?? throw Missing(name);

    public bool? BoolOrNull(string name) =>
        Json(name) is not { } node ? null
        : JsonSchemaValidator.TryGetBool(node, out var value) ? value
        : throw Invalid(name, "must be true or false");

    public double Number(string name) => NumberOrNull(name) ?? throw Missing(name);

    public double? NumberOrNull(string name) =>
        Json(name) is not { } node ? null
        : TryGetFinite(node, out double value) ? value
        : throw Invalid(name, "must be a finite number");

    /// <summary>A number a <see cref="float"/> holds, to its precision.</summary>
    public float Float(string name) => FloatOrNull(name) ?? throw Missing(name);

    /// <inheritdoc cref="Float"/>
    public float? FloatOrNull(string name) =>
        Json(name) is not { } node ? null
        : TryGetFinite(node, out float value) ? value
        : throw Invalid(name, NoFloat);

    /// <summary>A whole number an <see cref="int"/> holds.</summary>
    public int Integer(string name) => IntegerOrNull(name) ?? throw Missing(name);

    /// <inheritdoc cref="Integer"/>
    public int? IntegerOrNull(string name) =>
        Json(name) is not { } node ? null
        : JsonSchemaValidator.TryGetInt64(node, out var value) && value is >= int.MinValue and <= int.MaxValue ? (int)value
        : throw Invalid(name, "must be a 32-bit integer");

    /// <summary>A whole number a <see cref="long"/> holds, such as a cursor.</summary>
    public long Long(string name) => LongOrNull(name) ?? throw Missing(name);

    /// <inheritdoc cref="Long"/>
    public long? LongOrNull(string name) =>
        Json(name) is not { } node ? null
        : JsonSchemaValidator.TryGetInt64(node, out var value) ? value
        : throw Invalid(name, "must be a 64-bit integer");

    public string[] Strings(string name) => StringsOrNull(name) ?? throw Missing(name);

    public string[]? StringsOrNull(string name) => Items<string>(name, JsonSchemaValidator.TryGetString, "must be a string");

    public double[] Numbers(string name) => NumbersOrNull(name) ?? throw Missing(name);

    public double[]? NumbersOrNull(string name) => Items<double>(name, TryGetFinite, "must be a finite number");

    /// <summary>A list of <paramref name="count"/> numbers, such as the parts of a vector.</summary>
    public float[] Floats(string name, int count) => FloatsOrNull(name, count) ?? throw Missing(name);

    /// <inheritdoc cref="Floats"/>
    public float[]? FloatsOrNull(string name, int count) => Json(name) is { } node ? FloatsAt(node, name, count) : null;

    /// <summary>A list of lists of <paramref name="count"/> numbers each, such as points.</summary>
    public float[][] FloatRows(string name, int count) =>
        (Json(name) ?? throw Missing(name)) is JsonArray rows ? [.. rows.Select((row, i) => FloatsAt(row, $"{name}[{i}]", count))]
        : throw Invalid(name, "must be an array");

    public JsonFields Object(string name) => ObjectOrNull(name) ?? throw Missing(name);

    public JsonFields? ObjectOrNull(string name) =>
        Json(name) is not { } node ? null
        : node is JsonObject value ? new JsonFields(value, SchemaOf(name), PathOf(name), _error)
        : throw Invalid(name, "must be an object");

    public JsonFields[] Objects(string name) => ObjectsOrNull(name) ?? throw Missing(name);

    public JsonFields[]? ObjectsOrNull(string name)
    {
        var values = Items(name, static (JsonNode? node, out JsonObject value) => (value = (node as JsonObject)!) is not null, "must be an object");
        return values is null ? null : [.. values.Select((value, i) => new JsonFields(value, SchemaOf(name)?["items"] as JsonObject, $"{PathOf(name)}[{i}]", _error))];
    }

    /// <summary>The live Entity the field names by its id or Scene Id.</summary>
    public Entity Entity(World world, string name) => EntityOrNull(world, name) ?? throw Missing(name);

    /// <inheritdoc cref="Entity"/>
    public Entity? EntityOrNull(World world, string name) =>
        Json(name) is { } node ? ValueCodec.ResolveEntity(world, node, PathOf(name)) : null;

    /// <summary>The live Entities the field lists by their ids or Scene Ids.</summary>
    public Entity[] Entities(World world, string name) => EntitiesOrNull(world, name) ?? throw Missing(name);

    /// <inheritdoc cref="Entities"/>
    public Entity[]? EntitiesOrNull(World world, string name) =>
        Json(name) is not { } node ? null
        : node is JsonArray items ? [.. items.Select((item, i) => ValueCodec.ResolveEntity(world, item, $"{PathOf(name)}[{i}]"))]
        : throw Invalid(name, "must be an array");

    private float[] FloatsAt(JsonNode? node, string name, int count) =>
        node is JsonArray items && items.Count != count ? throw Invalid(name, $"must have {count} numbers") : Items<float>(node, name, TryGetFinite, NoFloat);

    private T[]? Items<T>(string name, TryRead<T> tryRead, string why) => Json(name) is { } node ? Items(node, name, tryRead, why) : null;

    private T[] Items<T>(JsonNode? node, string name, TryRead<T> tryRead, string why)
    {
        if (node is not JsonArray items) throw Invalid(name, "must be an array");
        var values = new T[items.Count];
        for (var i = 0; i < values.Length; i++)
            values[i] = tryRead(items[i], out var value) ? value : throw Invalid($"{name}[{i}]", why);
        return values;
    }

    private const string NoFloat = "must be a finite 32-bit number";

    private static bool TryGetFinite(JsonNode? node, out double value) => JsonSchemaValidator.TryGetDouble(node, out value) && double.IsFinite(value);

    private static bool TryGetFinite(JsonNode? node, out float value)
    {
        value = JsonSchemaValidator.TryGetDouble(node, out var number) ? (float)number : float.NaN;
        return float.IsFinite(value);
    }

    private Exception Missing(string name) => Invalid(name, "is required");

    private string PathOf(string name) => _path.Length == 0 ? name : $"{_path}.{name}";

    private JsonObject? SchemaOf(string name) => _schema?["properties"]?[name] as JsonObject;
}
