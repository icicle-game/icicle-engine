using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>AOT-safe helpers for working with <see cref="JsonNode"/> values without reflection.</summary>
public static class JsonUtil
{
    private const int InitialBufferCapacity = 256;
    private const int MaxRetainedBufferCapacity = 1024 * 1024;

    [ThreadStatic]
    private static ArrayBufferWriter<byte>? t_buffer;

    private static readonly JsonWriterOptions CompactWriterOptions = new()
    {
        Indented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonWriterOptions IndentedWriterOptions = CompactWriterOptions with { Indented = true };

    public static string ToCompactJson(JsonNode? node) => Write(node, CompactWriterOptions);

    public static string ToIndentedJson(JsonNode? node) => Write(node, IndentedWriterOptions);

    private static string Write(JsonNode? node, JsonWriterOptions options)
    {
        if (node is null) return "null";
        var buffer = t_buffer;
        t_buffer = null; // detach during write for re-entrancy safety
        buffer ??= new ArrayBufferWriter<byte>(InitialBufferCapacity);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer, options))
            {
                node.WriteTo(writer);
            }
            return Encoding.UTF8.GetString(buffer.WrittenSpan);
        }
        finally
        {
            if (buffer.Capacity <= MaxRetainedBufferCapacity)
            {
                buffer.ResetWrittenCount();
                t_buffer = buffer;
            }
        }
    }

    public static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

    public static JsonObject CloneObject(JsonObject? obj) =>
        obj is null ? new JsonObject() : (JsonObject)obj.DeepClone();

    public static JsonObject ShallowMerge(JsonObject? defaults, JsonObject? overrides)
    {
        var result = new JsonObject();
        if (defaults is not null)
        {
            foreach (var (key, value) in defaults)
            {
                result[key] = value?.DeepClone();
            }
        }
        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                result[key] = value?.DeepClone();
            }
        }
        return result;
    }

    public static bool DeepEquals(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    public static JsonArray StringArray(IEnumerable<string> values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create(v));
        return arr;
    }

    /// <summary>
    /// Validates that <paramref name="node"/> contains only pure finite JSON data (no NaN or Infinity).
    /// Returns a human-readable reason naming the offending path, or <see langword="null"/> when valid.
    /// </summary>
    public static string? ValidatePureJson(JsonNode? node, string path = "")
    {
        var at = string.IsNullOrEmpty(path) ? "it" : $"\"{path}\"";
        if (node is null) return null;
        if (node is JsonObject obj)
        {
            foreach (var (key, child) in obj)
            {
                var childPath = string.IsNullOrEmpty(path) ? key : $"{path}.{key}";
                var problem = ValidatePureJson(child, childPath);
                if (problem is not null) return problem;
            }
            return null;
        }
        if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                var problem = ValidatePureJson(arr[i], $"{path}[{i}]");
                if (problem is not null) return problem;
            }
            return null;
        }
        if (node is JsonValue val)
        {
            if (val.TryGetValue<double>(out var d))
                return double.IsFinite(d) ? null : $"{at} is {d}";
            if (val.TryGetValue<float>(out var f))
                return float.IsFinite(f) ? null : $"{at} is {f}";
            if (val.TryGetValue<Half>(out var h))
                return Half.IsFinite(h) ? null : $"{at} is {h}";
            if (val.TryGetValue<string>(out _) ||
                val.TryGetValue<bool>(out _) ||
                val.TryGetValue<int>(out _) ||
                val.TryGetValue<uint>(out _) ||
                val.TryGetValue<long>(out _) ||
                val.TryGetValue<ulong>(out _) ||
                val.TryGetValue<short>(out _) ||
                val.TryGetValue<ushort>(out _) ||
                val.TryGetValue<byte>(out _) ||
                val.TryGetValue<sbyte>(out _) ||
                val.TryGetValue<decimal>(out _))
            {
                return null;
            }
            if (val.TryGetValue<JsonElement>(out var el))
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var ed) && !double.IsFinite(ed))
                    return $"{at} is {ed}";
                return null;
            }
            return $"{at} is not a JSON primitive";
        }
        return $"{at} is not JSON data";
    }
}
