using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Editor.Commands;

/// <summary>Schemas and validators shared by the arguments of Editor Commands.</summary>
public static class CommandArgs
{
    /// <summary>The schema of a point: exactly three numbers.</summary>
    public static JsonObject PointSchema() => new()
    {
        ["type"] = "array",
        ["items"] = JsonSchemaValidator.NumberSchema(),
        ["minItems"] = 3,
        ["maxItems"] = 3,
    };

    /// <summary>Validates a string identifier using <paramref name="why"/>, which returns null when valid.</summary>
    public static Func<JsonNode?, string, SchemaMismatch?> CheckedId(Func<string, string?> why)
    {
        ArgumentNullException.ThrowIfNull(why);
        return (value, path) =>
        {
            var problem = JsonNodeHelpers.TryGetString(value, out var id)
                ? why(id)
                : "must be a string";
            return problem is null ? null : new SchemaMismatch(path, problem);
        };
    }

    /// <summary>Validates property <paramref name="property"/> inside an argument object when present (or required).</summary>
    public static Func<JsonNode?, SchemaMismatch?> CheckedProperty(
        string property,
        Func<string, string?> why,
        bool optional = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(property);
        var check = CheckedId(why);
        return args =>
        {
            if (args is not JsonObject obj) return null;
            if (!obj.TryGetPropertyValue(property, out var value) || value is null)
                return optional ? null : new SchemaMismatch($"args.{property}", "must be a string");
            return check(value, $"args.{property}");
        };
    }
}
