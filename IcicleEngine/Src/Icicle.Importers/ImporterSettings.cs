using System.Text.Json.Nodes;

namespace Icicle.Importers;

internal static class ImporterSettings
{
    public static JsonObject NumbersSchema(int count) => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject { ["type"] = "number" },
        ["minItems"] = count,
        ["maxItems"] = count,
    };

    public static string ReadString(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out string? s) ? s : string.Empty;

    public static double ReadNumber(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out double d)) return d;
            if (v.TryGetValue<long>(out long l)) return l;
            if (v.TryGetValue<int>(out int i)) return i;
        }
        return double.NaN;
    }

    public static (int Left, int Top, int Right, int Bottom)? ReadNineSlice(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count != 4)
            return null;
        return (
            (int)Math.Round(ReadNumber(arr[0])),
            (int)Math.Round(ReadNumber(arr[1])),
            (int)Math.Round(ReadNumber(arr[2])),
            (int)Math.Round(ReadNumber(arr[3])));
    }
}
