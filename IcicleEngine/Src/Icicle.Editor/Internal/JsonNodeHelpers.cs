using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Editor;

/// <summary>Reads the answers of an App and the documents the Editor edits.</summary>
internal static class JsonNodeHelpers
{
    public static bool TryGetString(JsonNode? node, out string result) => JsonSchemaValidator.TryGetString(node, out result);

    public static bool TryGetBool(JsonNode? node, out bool result) => JsonSchemaValidator.TryGetBool(node, out result);

    public static bool TryGetDouble(JsonNode? node, out double result) => JsonSchemaValidator.TryGetDouble(node, out result);

    public static bool TryGetInt64(JsonNode? node, out long result) => JsonSchemaValidator.TryGetInt64(node, out result);

    /// <summary>The strings of a list; none when <paramref name="node"/> is no list.</summary>
    public static List<string> Strings(JsonNode? node) =>
        [.. (node as JsonArray ?? []).Select(static item => TryGetString(item, out var text) ? text : null).OfType<string>()];

    /// <summary>The first <paramref name="count"/> numbers of a list; null when it does not have as many.</summary>
    public static double[]? Doubles(JsonNode? node, int count)
    {
        if (node is not JsonArray list || list.Count < count) return null;
        var numbers = new double[count];
        for (var i = 0; i < count; i++)
        {
            if (!TryGetDouble(list[i], out numbers[i])) return null;
        }
        return numbers;
    }

    public static JsonArray ArrayOf(IEnumerable<double> numbers) => new([.. numbers.Select(static number => (JsonNode)number)]);

    public static string AsDisplayString(JsonNode? node)
    {
        if (node is null) return "null";
        if (TryGetString(node, out var s)) return s;
        if (TryGetBool(node, out var b)) return b ? "true" : "false";
        if (TryGetInt64(node, out var l)) return l.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (TryGetDouble(node, out var d)) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return JsonUtil.ToCompactJson(node);
    }
}
