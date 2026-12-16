using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>
/// Typed read of Import Settings that already passed the Importer's settings schema, with Importer defaults merged in.
/// Each read returns the value when the key holds that schema type, and null when the key is missing or holds
/// another type (an <c>anyOf</c> alternative). Reads use the same type rules as the schema validation.
/// </summary>
public sealed class ImportSettings
{
    private readonly JsonObject _json;

    internal ImportSettings(JsonObject json) => _json = json;

    public double? Number(string key) => AsNumber(_json[key]);

    public int? Integer(string key) =>
        JsonSchemaValidator.IsInteger(_json[key]) && JsonSchemaValidator.TryGetDouble(_json[key], out var d)
            ? checked((int)d)
            : null;

    public string? String(string key) => JsonSchemaValidator.TryGetString(_json[key], out var s) ? s : null;

    public bool? Bool(string key) => JsonSchemaValidator.TryGetBool(_json[key], out var b) ? b : null;

    public double[]? Numbers(string key)
    {
        if (_json[key] is not JsonArray arr) return null;
        var values = new double[arr.Count];
        for (var i = 0; i < values.Length; i++)
        {
            if (AsNumber(arr[i]) is not double v) return null;
            values[i] = v;
        }
        return values;
    }

    /// <summary>The number the schema or the Importer's defaults guarantee for <paramref name="key"/>; throws naming the key when there is none.</summary>
    public double RequiredNumber(string key) => Number(key) ?? throw Missing(key);

    /// <summary>The string the schema or the Importer's defaults guarantee for <paramref name="key"/>; throws naming the key when there is none.</summary>
    public string RequiredString(string key) => String(key) ?? throw Missing(key);

    /// <summary>The numbers the schema or the Importer's defaults guarantee for <paramref name="key"/>; throws naming the key when there are none.</summary>
    public double[] RequiredNumbers(string key) => Numbers(key) ?? throw Missing(key);

    public ImportSettings? Object(string key) => _json[key] is JsonObject obj ? new ImportSettings(obj) : null;

    public IReadOnlyList<ImportSettings>? Objects(string key)
    {
        if (_json[key] is not JsonArray arr) return null;
        var items = new ImportSettings[arr.Count];
        for (var i = 0; i < items.Length; i++)
        {
            if (arr[i] is not JsonObject obj) return null;
            items[i] = new ImportSettings(obj);
        }
        return items;
    }

    private static InvalidOperationException Missing(string key) =>
        new($"Import Setting \"{key}\" has no value of the type the Importer requires.");

    private static double? AsNumber(JsonNode? node) =>
        JsonSchemaValidator.TryGetDouble(node, out var d) && double.IsFinite(d) ? d : null;
}
