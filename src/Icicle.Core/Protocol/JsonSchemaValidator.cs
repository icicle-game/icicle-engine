using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Core.Protocol;

/// <summary>Location and description of a JSON Schema validation failure.</summary>
public sealed record SchemaMismatch(string Path, string Message);

/// <summary>
/// Lightweight, reflection-free, AOT-safe JSON Schema 2020-12 validator covering
/// <c>type</c>, <c>enum</c>, <c>const</c>, <c>minimum</c>, <c>maximum</c>,
/// <c>minItems</c>, <c>maxItems</c>, <c>minLength</c>, <c>maxLength</c>,
/// <c>required</c>, <c>additionalProperties</c>, <c>pattern</c>, <c>properties</c>,
/// <c>items</c>, <c>anyOf</c>, and <c>oneOf</c>.
/// </summary>
public static class JsonSchemaValidator
{
    public static SchemaMismatch? Validate(JsonNode? value, JsonObject? schema, string path = "")
    {
        if (schema is null || schema.Count == 0) return null;

        if (schema["anyOf"] is JsonArray anyBranches)
        {
            var misses = new List<string>(anyBranches.Count);
            foreach (var branch in anyBranches)
            {
                if (branch is not JsonObject bObj) continue;
                var m = Validate(value, bObj, path);
                if (m is null) return null;
                misses.Add(m.Message);
            }
            return new SchemaMismatch(path, $"must match one of: {string.Join("; ", misses)}");
        }

        if (schema["oneOf"] is JsonArray oneBranches)
        {
            var matched = 0;
            var misses = new List<string>(oneBranches.Count);
            foreach (var branch in oneBranches)
            {
                if (branch is not JsonObject bObj) continue;
                var m = Validate(value, bObj, path);
                if (m is null) matched++;
                else misses.Add(m.Message);
            }
            if (matched != 1)
            {
                return matched == 0
                    ? new SchemaMismatch(path, $"must match one of: {string.Join("; ", misses)}")
                    : new SchemaMismatch(path, "must match exactly one schema branch");
            }
        }

        if (schema.TryGetPropertyValue("const", out var constNode))
        {
            if (!NodesEqual(value, constNode))
                return new SchemaMismatch(path, $"must be {JsonUtil.ToCompactJson(constNode)}");
        }

        if (schema["enum"] is JsonArray enumArr)
        {
            var found = false;
            foreach (var item in enumArr)
            {
                if (NodesEqual(value, item)) { found = true; break; }
            }
            if (!found)
            {
                var allowed = string.Join(", ", enumArr.Select(JsonUtil.ToCompactJson));
                return new SchemaMismatch(path, $"must be one of {allowed}");
            }
        }

        if (schema.TryGetPropertyValue("type", out var typeNode) && typeNode is not null)
        {
            var expected = new List<string>(2);
            if (typeNode is JsonValue tv && tv.TryGetValue<string>(out var single))
            {
                expected.Add(single);
            }
            else if (typeNode is JsonArray tArr)
            {
                foreach (var tItem in tArr)
                {
                    if (tItem is JsonValue iv && iv.TryGetValue<string>(out var ts)) expected.Add(ts);
                }
            }
            if (expected.Count > 0 && !MatchesAnyType(value, expected))
            {
                return new SchemaMismatch(path, $"must be {string.Join(" or ", expected)}");
            }
        }

        if (TryGetString(value, out var str))
        {
            if (TryGetDouble(schema["minLength"], out var minLen) && str.Length < minLen)
                return new SchemaMismatch(path, $"must have length >= {(int)minLen}");
            if (TryGetDouble(schema["maxLength"], out var maxLen) && str.Length > maxLen)
                return new SchemaMismatch(path, $"must have length <= {(int)maxLen}");
            if (TryGetString(schema["pattern"], out var pat))
            {
                if (!Regex.IsMatch(str, pat, RegexOptions.CultureInvariant))
                    return new SchemaMismatch(path, $"must match pattern \"{pat}\"");
            }
            if (schema["x-icicle"] is JsonObject meta && TryGetDouble(meta["maxBytes"], out var maxBytes))
            {
                var byteCount = System.Text.Encoding.UTF8.GetByteCount(str);
                if (byteCount > maxBytes)
                    return new SchemaMismatch(path, $"is longer than {(int)maxBytes} UTF-8 bytes");
            }
            return null;
        }

        if (TryGetDouble(value, out var num))
        {
            if (!double.IsFinite(num))
                return new SchemaMismatch(path, "must be a finite number");
            if (TryGetDouble(schema["minimum"], out var min) && num < min)
                return new SchemaMismatch(path, $"must be >= {min.ToString(CultureInfo.InvariantCulture)}");
            if (TryGetDouble(schema["maximum"], out var max) && num > max)
                return new SchemaMismatch(path, $"must be <= {max.ToString(CultureInfo.InvariantCulture)}");
            return null;
        }

        if (value is JsonArray arr)
        {
            if (TryGetDouble(schema["minItems"], out var minItems) && arr.Count < (int)minItems)
                return new SchemaMismatch(path, $"must contain at least {(int)minItems} items");
            if (TryGetDouble(schema["maxItems"], out var maxItems) && arr.Count > (int)maxItems)
                return new SchemaMismatch(path, $"must contain at most {(int)maxItems} items");
            if (schema["items"] is JsonObject itemSchema)
            {
                for (var i = 0; i < arr.Count; i++)
                {
                    var m = Validate(arr[i], itemSchema, $"{path}[{i}]");
                    if (m is not null) return m;
                }
            }
            return null;
        }

        if (value is JsonObject obj)
        {
            var props = schema["properties"] as JsonObject;
            var hasAddProp = schema.TryGetPropertyValue("additionalProperties", out var addProp);
            var forbidAdditional = hasAddProp && addProp is JsonValue apv && apv.TryGetValue<bool>(out var apb) && !apb;
            var addSchema = addProp as JsonObject;

            foreach (var (key, child) in obj)
            {
                var childPath = Join(path, key);
                if (props is not null && props.TryGetPropertyValue(key, out var propNode))
                {
                    if (propNode is JsonObject propSchema)
                    {
                        var m = Validate(child, propSchema, childPath);
                        if (m is not null) return m;
                    }
                }
                else if (forbidAdditional)
                {
                    return new SchemaMismatch(childPath, "is not a known property");
                }
                else if (addSchema is not null)
                {
                    var m = Validate(child, addSchema, childPath);
                    if (m is not null) return m;
                }
            }

            if (schema["required"] is JsonArray reqArr)
            {
                foreach (var reqItem in reqArr)
                {
                    if (TryGetString(reqItem, out var reqKey) && !obj.ContainsKey(reqKey))
                    {
                        return new SchemaMismatch(Join(path, reqKey), "is required");
                    }
                }
            }
        }

        return null;
    }

    private static string Join(string path, string key) =>
        string.IsNullOrEmpty(path) ? key : $"{path}.{key}";

    private static bool MatchesAnyType(JsonNode? value, List<string> types)
    {
        foreach (var t in types)
        {
            var ok = t switch
            {
                "null" => value is null || (value is JsonValue nv && nv.GetValueKind() == JsonValueKind.Null),
                "boolean" => value is JsonValue bv && bv.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
                "string" => TryGetString(value, out _),
                "number" => TryGetDouble(value, out var d) && double.IsFinite(d),
                "integer" => IsInteger(value),
                "array" => value is JsonArray,
                "object" => value is JsonObject,
                _ => true,
            };
            if (ok) return true;
        }
        return false;
    }

    internal static bool TryGetString(JsonNode? node, out string result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) { result = s; return true; }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.String)
            {
                result = el.GetString()!;
                return true;
            }
        }
        result = string.Empty;
        return false;
    }

    internal static bool TryGetBool(JsonNode? node, out bool result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b)) { result = b; return true; }
            if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                result = el.GetBoolean();
                return true;
            }
        }
        result = false;
        return false;
    }

    internal static bool TryGetDouble(JsonNode? node, out double result)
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
        result = 0;
        return false;
    }

    internal static bool TryGetInt64(JsonNode? node, out long result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) { result = l; return true; }
            if (v.TryGetValue<int>(out var i)) { result = i; return true; }
            if (v.TryGetValue<uint>(out var u)) { result = u; return true; }
            if (v.TryGetValue<ulong>(out var ul) && ul <= (ulong)long.MaxValue) { result = (long)ul; return true; }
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

    internal static bool IsInteger(JsonNode? node)
    {
        if (node is not JsonValue v) return false;
        if (v.TryGetValue<long>(out _) || v.TryGetValue<int>(out _) || v.TryGetValue<uint>(out _) || v.TryGetValue<ulong>(out _))
            return true;
        if (v.TryGetValue<double>(out var d))
            return double.IsFinite(d) && Math.Truncate(d) == d && Math.Abs(d) <= 9007199254740991.0;
        if (v.TryGetValue<float>(out var f))
            return float.IsFinite(f) && MathF.Truncate(f) == f;
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number)
            return el.TryGetInt64(out _) || (el.TryGetDouble(out var ed) && double.IsFinite(ed) && Math.Truncate(ed) == ed);
        return false;
    }

    internal static bool NodesEqual(JsonNode? a, JsonNode? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (TryGetDouble(a, out var da) && TryGetDouble(b, out var db))
        {
            if (double.IsNaN(da) && double.IsNaN(db)) return true;
            return da == db;
        }
        return JsonNode.DeepEquals(a, b);
    }

    /// <summary>Compact JSON Schema object builder helpers for inspection methods and importers.</summary>
    public static JsonObject EmptyObjectSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject(),
        ["required"] = new JsonArray(),
        ["additionalProperties"] = false,
    };

    public static JsonObject ObjectSchema(
        IReadOnlyDictionary<string, JsonObject>? properties = null,
        IEnumerable<string>? required = null,
        bool additionalProperties = false)
    {
        var props = new JsonObject();
        if (properties is not null)
        {
            foreach (var (k, v) in properties) props[k] = v.DeepClone();
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = JsonUtil.StringArray(required ?? []),
            ["additionalProperties"] = additionalProperties,
        };
    }

    public static JsonObject OpenObjectSchema() => new() { ["type"] = "object" };
    public static JsonObject StringSchema() => new() { ["type"] = "string" };
    public static JsonObject BoolSchema() => new() { ["type"] = "boolean" };
    public static JsonObject NumberSchema() => new() { ["type"] = "number" };
    public static JsonObject IntegerSchema(long? min = null)
    {
        var obj = new JsonObject { ["type"] = "integer" };
        if (min.HasValue) obj["minimum"] = min.Value;
        return obj;
    }
    public static JsonObject EnumSchema(params string[] values) => new() { ["enum"] = JsonUtil.StringArray(values) };
    public static JsonObject ArraySchema(JsonObject items) => new() { ["type"] = "array", ["items"] = items.DeepClone() };
}
