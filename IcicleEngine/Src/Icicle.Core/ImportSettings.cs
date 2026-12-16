using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>
/// Typed read of Import Settings that already passed the Importer's settings schema, with Importer defaults merged in.
/// Each read returns the value when the key holds that schema type, returns null when the key is missing, and throws
/// naming the key, the type read and the type held when the key holds another type. Reads use the same type rules as
/// the schema validation.
/// </summary>
public sealed class ImportSettings
{
    private readonly JsonObject _json;

    internal ImportSettings(JsonObject json) => _json = json;

    public double? Number(string key) =>
        _json[key] is { } node ? AsNumber(node) ?? throw Mismatch(key, "number", node) : null;

    public int? Integer(string key) =>
        _json[key] is not { } node ? null
        : JsonSchemaValidator.IsInteger(node) && JsonSchemaValidator.TryGetDouble(node, out var d) ? checked((int)d)
        : throw Mismatch(key, "integer", node);

    public string? String(string key) =>
        _json[key] is not { } node ? null
        : JsonSchemaValidator.TryGetString(node, out var s) ? s
        : throw Mismatch(key, "string", node);

    public bool? Bool(string key) =>
        _json[key] is not { } node ? null
        : JsonSchemaValidator.TryGetBool(node, out var b) ? b
        : throw Mismatch(key, "boolean", node);

    public double[]? Numbers(string key)
    {
        if (_json[key] is not { } node) return null;
        if (node is not JsonArray arr) throw Mismatch(key, "array", node);
        var values = new double[arr.Count];
        for (var i = 0; i < values.Length; i++)
            values[i] = AsNumber(arr[i]) ?? throw Mismatch($"{key}[{i}]", "number", arr[i]);
        return values;
    }

    /// <summary>The number the schema or the Importer's defaults guarantee for <paramref name="key"/>; throws naming the key when there is none.</summary>
    public double RequiredNumber(string key) => Number(key) ?? throw Missing(key);

    /// <summary>The string the schema or the Importer's defaults guarantee for <paramref name="key"/>; throws naming the key when there is none.</summary>
    public string RequiredString(string key) => String(key) ?? throw Missing(key);

    /// <summary>The numbers the schema or the Importer's defaults guarantee for <paramref name="key"/>; throws naming the key when there are none.</summary>
    public double[] RequiredNumbers(string key) => Numbers(key) ?? throw Missing(key);

    public ImportSettings? Object(string key) => _json[key] switch
    {
        null => null,
        JsonObject obj => new ImportSettings(obj),
        var node => throw Mismatch(key, "object", node),
    };

    public IReadOnlyList<ImportSettings>? Objects(string key)
    {
        if (_json[key] is not { } node) return null;
        if (node is not JsonArray arr) throw Mismatch(key, "array", node);
        var items = new ImportSettings[arr.Count];
        for (var i = 0; i < items.Length; i++)
            items[i] = arr[i] is JsonObject obj ? new ImportSettings(obj) : throw Mismatch($"{key}[{i}]", "object", arr[i]);
        return items;
    }

    private static InvalidOperationException Missing(string key) =>
        new($"Import Setting \"{key}\" has no value of the type the Importer requires.");

    private static InvalidOperationException Mismatch(string key, string expected, JsonNode? node) =>
        new($"Import Setting \"{key}\" holds {TypeOf(node)}, but the Importer reads it as {expected}.");

    private static string TypeOf(JsonNode? node) => node?.GetValueKind() switch
    {
        JsonValueKind.Object => "object",
        JsonValueKind.Array => "array",
        JsonValueKind.String => "string",
        JsonValueKind.Number => AsNumber(node) is null ? "non-finite number" : "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => "null",
    };

    private static double? AsNumber(JsonNode? node) =>
        JsonSchemaValidator.TryGetDouble(node, out var d) && double.IsFinite(d) ? d : null;
}
