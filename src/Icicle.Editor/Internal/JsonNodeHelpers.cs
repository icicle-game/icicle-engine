using System.Text.Json;
using System.Text.Json.Nodes;

namespace Icicle.Editor;

/// <summary>Reflection-free helpers for extracting primitive values from <see cref="JsonNode"/>.</summary>
internal static class JsonNodeHelpers
{
    public static bool TryGetString(JsonNode? node, out string result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s))
            {
                result = s;
                return true;
            }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.String)
            {
                result = el.GetString()!;
                return true;
            }
        }
        result = string.Empty;
        return false;
    }

    public static bool TryGetBool(JsonNode? node, out bool result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b))
            {
                result = b;
                return true;
            }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                result = el.GetBoolean();
                return true;
            }
        }
        result = false;
        return false;
    }

    public static bool TryGetDouble(JsonNode? node, out double result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) { result = d; return true; }
            if (v.TryGetValue<float>(out var f)) { result = f; return true; }
            if (v.TryGetValue<long>(out var l)) { result = l; return true; }
            if (v.TryGetValue<int>(out var i)) { result = i; return true; }
            if (v.TryGetValue<uint>(out var u)) { result = u; return true; }
            if (v.TryGetValue<ulong>(out var ul)) { result = ul; return true; }
            if (v.TryGetValue<decimal>(out var m)) { result = (double)m; return true; }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var ed))
            {
                result = ed;
                return true;
            }
        }
        result = 0.0;
        return false;
    }

    public static bool TryGetInt64(JsonNode? node, out long result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) { result = l; return true; }
            if (v.TryGetValue<int>(out var i)) { result = i; return true; }
            if (v.TryGetValue<uint>(out var u)) { result = u; return true; }
            if (v.TryGetValue<ulong>(out var ul) && ul <= long.MaxValue) { result = (long)ul; return true; }
            if (v.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Truncate(d) == d && d >= long.MinValue && d <= long.MaxValue)
            {
                result = (long)d;
                return true;
            }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
            {
                if (el.TryGetInt64(out var elL)) { result = elL; return true; }
                if (el.TryGetDouble(out var ed) && double.IsFinite(ed) && Math.Truncate(ed) == ed && ed >= long.MinValue && ed <= long.MaxValue)
                {
                    result = (long)ed;
                    return true;
                }
            }
        }
        result = 0;
        return false;
    }

    public static string AsDisplayString(JsonNode? node)
    {
        if (node is null) return "null";
        if (TryGetString(node, out var s)) return s;
        if (TryGetBool(node, out var b)) return b ? "true" : "false";
        if (TryGetInt64(node, out var l)) return l.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (TryGetDouble(node, out var d)) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Icicle.Core.JsonUtil.ToCompactJson(node);
    }
}
