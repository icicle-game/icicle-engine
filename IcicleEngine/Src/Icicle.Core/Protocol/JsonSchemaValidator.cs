using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Core.Protocol;

/// <summary>Location and description of a JSON Schema validation failure.</summary>
public sealed record SchemaMismatch(string Path, string Message);

/// <summary>
/// Lightweight, reflection-free, AOT-safe JSON Schema 2020-12 validator covering
/// <c>type</c>, <c>enum</c>, <c>const</c>, <c>minimum</c>, <c>exclusiveMinimum</c>, <c>maximum</c>,
/// <c>minItems</c>, <c>maxItems</c>, <c>minLength</c>, <c>maxLength</c>,
/// <c>required</c>, <c>additionalProperties</c>, <c>pattern</c>, <c>properties</c>,
/// <c>items</c>, <c>anyOf</c>, and <c>oneOf</c>.
/// </summary>
public static class JsonSchemaValidator
{
    private const double MinInt64AsDouble = -9_223_372_036_854_775_808.0; // -2^63
    private const double MaxInt64ExclusiveAsDouble = 9_223_372_036_854_775_808.0; // 2^63
    private const double MaxUInt64ExclusiveAsDouble = 18_446_744_073_709_551_616.0; // 2^64
    private const int MaxCachedRegexes = 256;
    private static readonly ConcurrentDictionary<string, Regex> RegexCache = new(StringComparer.Ordinal);

    private static Regex GetOrCompileRegex(string pattern)
    {
        if (RegexCache.TryGetValue(pattern, out var cached)) return cached;
        if (RegexCache.Count >= MaxCachedRegexes)
            return new Regex(pattern, RegexOptions.CultureInvariant);
        return RegexCache.GetOrAdd(pattern, static p => new Regex(p, RegexOptions.CultureInvariant | RegexOptions.Compiled));
    }

    public static SchemaMismatch? Validate(JsonNode? value, JsonObject? schema, string path = "") => Within(path, Check(value, schema));

    // The mismatch names its place in `value`. Only one that is found costs a path: every caller puts its own step in front.
    private static SchemaMismatch? Check(JsonNode? value, JsonObject? schema)
    {
        if (schema is null || schema.Count == 0) return null;

        if (schema["anyOf"] is JsonArray anyBranches)
        {
            var misses = new List<string>(anyBranches.Count);
            foreach (var branch in anyBranches)
            {
                if (branch is not JsonObject bObj) continue;
                var m = Check(value, bObj);
                if (m is null) return null;
                misses.Add(m.Message);
            }
            return new SchemaMismatch("", $"must match one of: {string.Join("; ", misses)}");
        }

        if (schema["oneOf"] is JsonArray oneBranches)
        {
            if (value is JsonObject tagged && TagOf(oneBranches) is { } tag)
            {
                if (!tagged.TryGetPropertyValue(tag, out var kind))
                    return new SchemaMismatch(tag, "is required");
                foreach (var branch in oneBranches)
                    if (NodesEqual(branch!["properties"]![tag]!["const"], kind)) return Check(value, (JsonObject)branch);
                return new SchemaMismatch(tag, $"must be one of {string.Join(", ", oneBranches.Select(b => JsonUtil.ToCompactJson(b!["properties"]![tag]!["const"])))}");
            }

            var matched = 0;
            var misses = new List<string>(oneBranches.Count);
            foreach (var branch in oneBranches)
            {
                if (branch is not JsonObject bObj) continue;
                var m = Check(value, bObj);
                if (m is null) matched++;
                else misses.Add(m.Message);
            }
            if (matched != 1)
            {
                return matched == 0
                    ? new SchemaMismatch("", $"must match one of: {string.Join("; ", misses)}")
                    : new SchemaMismatch("", "must match exactly one schema branch");
            }
        }

        if (schema.TryGetPropertyValue("const", out var constNode))
        {
            if (!NodesEqual(value, constNode))
                return new SchemaMismatch("", $"must be {JsonUtil.ToCompactJson(constNode)}");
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
                return new SchemaMismatch("", $"must be one of {allowed}");
            }
        }

        if (schema["type"] is { } type && !MatchesType(value, type))
            return new SchemaMismatch("", $"must be {(type is JsonArray several ? string.Join(" or ", several.AsEnumerable()) : type.ToString())}");

        if (TryGetString(value, out var str))
        {
            if (TryGetDouble(schema["minLength"], out var minLen) && str.Length < minLen)
                return new SchemaMismatch("", $"must have length >= {(int)minLen}");
            if (TryGetDouble(schema["maxLength"], out var maxLen) && str.Length > maxLen)
                return new SchemaMismatch("", $"must have length <= {(int)maxLen}");
            if (TryGetString(schema["pattern"], out var pat))
            {
                if (!GetOrCompileRegex(pat).IsMatch(str))
                    return new SchemaMismatch("", $"must match pattern \"{pat}\"");
            }
            if (schema["x-icicle"] is JsonObject meta && TryGetDouble(meta["maxBytes"], out var maxBytes))
            {
                var byteCount = System.Text.Encoding.UTF8.GetByteCount(str);
                if (byteCount > maxBytes)
                    return new SchemaMismatch("", $"is longer than {(int)maxBytes} UTF-8 bytes");
            }
            return null;
        }

        if (TryGetDouble(value, out var num))
        {
            if (!double.IsFinite(num))
                return new SchemaMismatch("", "must be a finite number");
            var minNode = schema["minimum"];
            if (TryGetDouble(minNode, out var min) && !double.IsNaN(min) && CompareNumbers(value, num, minNode, min) < 0)
                return new SchemaMismatch("", $"must be >= {FormatBound(minNode, min)}");
            var aboveNode = schema["exclusiveMinimum"];
            if (TryGetDouble(aboveNode, out var above) && !double.IsNaN(above) && CompareNumbers(value, num, aboveNode, above) <= 0)
                return new SchemaMismatch("", $"must be > {FormatBound(aboveNode, above)}");
            var maxNode = schema["maximum"];
            if (TryGetDouble(maxNode, out var max) && !double.IsNaN(max) && CompareNumbers(value, num, maxNode, max) > 0)
                return new SchemaMismatch("", $"must be <= {FormatBound(maxNode, max)}");
            return null;
        }

        if (value is JsonArray arr)
        {
            if (TryGetDouble(schema["minItems"], out var minItems) && arr.Count < (int)minItems)
                return new SchemaMismatch("", $"must contain at least {(int)minItems} items");
            if (TryGetDouble(schema["maxItems"], out var maxItems) && arr.Count > (int)maxItems)
                return new SchemaMismatch("", $"must contain at most {(int)maxItems} items");
            if (schema["items"] is JsonObject itemSchema)
            {
                for (var i = 0; i < arr.Count; i++)
                {
                    if (Check(arr[i], itemSchema) is { } m) return Within($"[{i}]", m);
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
                if (props is not null && props.TryGetPropertyValue(key, out var propNode))
                {
                    if (propNode is JsonObject propSchema)
                    {
                        if (Check(child, propSchema) is { } m) return Within(key, m);
                    }
                }
                else if (forbidAdditional)
                {
                    return new SchemaMismatch(key, "is not a known property");
                }
                else if (addSchema is not null)
                {
                    if (Check(child, addSchema) is { } m) return Within(key, m);
                }
            }

            if (schema["required"] is JsonArray reqArr)
            {
                foreach (var reqItem in reqArr)
                {
                    if (TryGetString(reqItem, out var reqKey) && !obj.ContainsKey(reqKey))
                    {
                        return new SchemaMismatch(reqKey, "is required");
                    }
                }
            }
        }

        return null;
    }

    // The first property, when its const tells the branches apart: the branch it names is the only one to check.
    private static string? TagOf(JsonArray branches)
    {
        string? tag = null;
        foreach (var branch in branches)
        {
            if (branch?["properties"] is not JsonObject { Count: > 0 } properties) return null;
            var (name, schema) = properties.GetAt(0);
            if (schema is not JsonObject property || !property.ContainsKey("const") || name != (tag ??= name)) return null;
        }
        return tag;
    }

    [return: NotNullIfNotNull(nameof(mismatch))]
    private static SchemaMismatch? Within(string outer, SchemaMismatch? mismatch) =>
        mismatch is null || outer.Length == 0 ? mismatch : mismatch with
        {
            Path = mismatch.Path is "" or ['[', ..] ? outer + mismatch.Path : $"{outer}.{mismatch.Path}",
        };

    private static bool MatchesType(JsonNode? value, JsonNode type)
    {
        if (type is JsonArray several)
        {
            foreach (var one in several)
                if (MatchesType(value, one!)) return true;
            return false;
        }
        return type.ToString() switch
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
    }

    /// <summary>The string of a JSON string, wherever the node came from.</summary>
    public static bool TryGetString(JsonNode? node, out string result)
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

    /// <summary>The value of a JSON true or false.</summary>
    public static bool TryGetBool(JsonNode? node, out bool result)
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

    /// <summary>The value of a JSON number, whichever CLR type it is held in; infinite when a double cannot hold it.</summary>
    public static bool TryGetDouble(JsonNode? node, out double result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) { result = d; return true; }
            if (v.TryGetValue<float>(out var f)) { result = f; return true; }
            if (TryGetHeldInt64(v, out var l)) { result = l; return true; }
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

    // A value made in this process holds the one CLR type it was made from: every integer type but ulong, here.
    private static bool TryGetHeldInt64(JsonValue v, out long result)
    {
        if (v.TryGetValue(out result)) return true;
        if (v.TryGetValue<int>(out var i)) { result = i; return true; }
        if (v.TryGetValue<uint>(out var u)) { result = u; return true; }
        if (v.TryGetValue<short>(out var s)) { result = s; return true; }
        if (v.TryGetValue<ushort>(out var us)) { result = us; return true; }
        if (v.TryGetValue<byte>(out var b)) { result = b; return true; }
        if (v.TryGetValue<sbyte>(out var sb)) { result = sb; return true; }
        return false;
    }

    private static bool TryGetNonUnderflowDecimal(JsonElement el, out decimal result)
    {
        if (el.TryGetDecimal(out var m) && (m != 0m || (el.TryGetDouble(out var d) && d == 0.0)))
        {
            result = m;
            return true;
        }
        result = 0m;
        return false;
    }

    private static bool TryGetExactInt64(JsonNode? node, out long result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<JsonElement>(out var el))
            {
                if (el.ValueKind == JsonValueKind.Number)
                {
                    if (el.TryGetInt64(out var elL)) { result = elL; return true; }
                    if (el.TryGetUInt64(out _)) { result = 0; return false; }
                    if (TryGetNonUnderflowDecimal(el, out var em) && decimal.Truncate(em) == em && em >= long.MinValue && em <= long.MaxValue)
                    {
                        result = (long)em;
                        return true;
                    }
                }
                result = 0;
                return false;
            }
            if (TryGetHeldInt64(v, out result)) return true;
            if (v.TryGetValue<ulong>(out var ul))
            {
                if (ul <= (ulong)long.MaxValue) { result = (long)ul; return true; }
                result = 0;
                return false;
            }
            if (v.TryGetValue<decimal>(out var m))
            {
                if (decimal.Truncate(m) == m && m >= long.MinValue && m <= long.MaxValue) { result = (long)m; return true; }
                result = 0;
                return false;
            }
        }
        result = 0;
        return false;
    }

    private static bool TryGetExactUInt64(JsonNode? node, out ulong result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<JsonElement>(out var el))
            {
                if (el.ValueKind == JsonValueKind.Number)
                {
                    if (el.TryGetUInt64(out var elU)) { result = elU; return true; }
                    if (TryGetNonUnderflowDecimal(el, out var em) && decimal.Truncate(em) == em && em >= 0m && em <= ulong.MaxValue)
                    {
                        result = (ulong)em;
                        return true;
                    }
                }
                result = 0;
                return false;
            }
            if (v.TryGetValue<ulong>(out var ul)) { result = ul; return true; }
            if (TryGetHeldInt64(v, out var l) && l >= 0) { result = (ulong)l; return true; }
            if (v.TryGetValue<decimal>(out var m) && decimal.Truncate(m) == m && m >= 0m && m <= ulong.MaxValue)
            {
                result = (ulong)m;
                return true;
            }
        }
        result = 0;
        return false;
    }

    private static bool TryGetExactDecimal(JsonNode? node, out decimal result)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<JsonElement>(out var el))
            {
                if (el.ValueKind == JsonValueKind.Number && TryGetNonUnderflowDecimal(el, out var em))
                {
                    result = em;
                    return true;
                }
                result = 0m;
                return false;
            }
            if (v.TryGetValue<decimal>(out var m)) { result = m; return true; }
            if (TryGetHeldInt64(v, out var l)) { result = l; return true; }
            if (v.TryGetValue<ulong>(out var ul)) { result = ul; return true; }
        }
        result = 0m;
        return false;
    }

    private static bool DoubleEqualsInt64(double d, long value) =>
        IsWhole(d) && d >= MinInt64AsDouble && d < MaxInt64ExclusiveAsDouble && (long)d == value;

    private static bool DoubleEqualsUInt64(double d, ulong value) =>
        IsWhole(d) && d >= 0.0 && d < MaxUInt64ExclusiveAsDouble && (ulong)d == value;

    private static int CompareDoubleToInt64(double d, long value)
    {
        if (d < MinInt64AsDouble) return -1;
        if (d >= MaxInt64ExclusiveAsDouble) return 1;
        var trunc = Math.Truncate(d);
        var ti = (long)trunc;
        if (ti != value) return ti.CompareTo(value);
        return d > trunc ? 1 : d < trunc ? -1 : 0;
    }

    private static int CompareDoubleToUInt64(double d, ulong value)
    {
        if (d < 0.0) return -1;
        if (d >= MaxUInt64ExclusiveAsDouble) return 1;
        var trunc = Math.Truncate(d);
        var tu = (ulong)trunc;
        if (tu != value) return tu.CompareTo(value);
        return d > trunc ? 1 : 0;
    }

    private static int CompareNumbers(JsonNode? a, double da, JsonNode? b, double db)
    {
        if (TryGetExactDecimal(a, out var ma) && TryGetExactDecimal(b, out var mb))
            return ma.CompareTo(mb);
        if (TryGetExactInt64(a, out var la))
            return -CompareDoubleToInt64(db, la);
        if (TryGetExactInt64(b, out var lb))
            return CompareDoubleToInt64(da, lb);
        if (TryGetExactUInt64(a, out var ua))
            return -CompareDoubleToUInt64(db, ua);
        if (TryGetExactUInt64(b, out var ub))
            return CompareDoubleToUInt64(da, ub);
        return da.CompareTo(db);
    }

    private static string FormatBound(JsonNode? node, double fallback) =>
        TryGetExactDecimal(node, out var m)
            ? m.ToString(CultureInfo.InvariantCulture)
            : fallback.ToString(CultureInfo.InvariantCulture);

    /// <summary>The value of a JSON number that is a whole number a long can hold, however it is written: 2 and 2.0 are the same.</summary>
    public static bool TryGetInt64(JsonNode? node, out long result)
    {
        if (TryGetExactInt64(node, out result)) return true;
        // A double or float is left, or a number written beyond what a decimal holds.
        if (TryGetExactDecimal(node, out _) || !TryGetDouble(node, out var d) || !IsWhole(d) || d < MinInt64AsDouble || d >= MaxInt64ExclusiveAsDouble)
            return false;
        result = (long)d;
        return true;
    }

    internal static bool IsInteger(JsonNode? node) =>
        TryGetExactDecimal(node, out var m) ? decimal.Truncate(m) == m : TryGetDouble(node, out var d) && IsWhole(d);

    private static bool IsWhole(double d) => double.IsFinite(d) && Math.Truncate(d) == d;

    internal static bool NodesEqual(JsonNode? a, JsonNode? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (TryGetString(a, out var sa)) return TryGetString(b, out var sb) && sa == sb;
        if (TryGetDouble(a, out var da) && TryGetDouble(b, out var db))
        {
            if (TryGetExactInt64(a, out var la))
                return TryGetExactInt64(b, out var lb) ? la == lb : !TryGetExactUInt64(b, out _) && !TryGetExactDecimal(b, out _) && DoubleEqualsInt64(db, la);
            if (TryGetExactInt64(b, out var lb2))
                return !TryGetExactUInt64(a, out _) && !TryGetExactDecimal(a, out _) && DoubleEqualsInt64(da, lb2);
            if (TryGetExactUInt64(a, out var ua))
                return TryGetExactUInt64(b, out var ub) ? ua == ub : !TryGetExactDecimal(b, out _) && DoubleEqualsUInt64(db, ua);
            if (TryGetExactUInt64(b, out var ub2))
                return !TryGetExactDecimal(a, out _) && DoubleEqualsUInt64(da, ub2);
            if (TryGetExactDecimal(a, out var ma) && TryGetExactDecimal(b, out var mb))
                return ma == mb;
            return (double.IsNaN(da) && double.IsNaN(db)) || da == db;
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

    /// <summary>The JSON Schema of an object with any fields, for a result that needs no list of them.</summary>
    public static JsonObject OpenObjectSchema() => new() { ["type"] = "object" };
    public static JsonObject StringSchema() => new() { ["type"] = "string" };
    public static JsonObject BoolSchema() => new() { ["type"] = "boolean" };
    public static JsonObject NumberSchema() => new() { ["type"] = "number" };
    public static JsonObject IntegerSchema(long? min = null, long? max = null)
    {
        var obj = new JsonObject { ["type"] = "integer" };
        if (min.HasValue) obj["minimum"] = min.Value;
        if (max.HasValue) obj["maximum"] = max.Value;
        return obj;
    }
    public static JsonObject EnumSchema(params string[] values) => new() { ["enum"] = JsonUtil.StringArray(values) };
    /// <summary>Gives <paramref name="schema"/> the value a property of it has when it is left out, as <see cref="JsonFields"/> reads it.</summary>
    public static JsonObject WithDefault(this JsonObject schema, JsonNode value)
    {
        schema["default"] = value;
        return schema;
    }

    /// <summary>Says in a sentence or two what the value is for: the tooltip of its field in the Editor, and its line in the manual.</summary>
    public static JsonObject WithDescription(this JsonObject schema, string text)
    {
        schema["description"] = text;
        return schema;
    }

    public static JsonObject ArraySchema(JsonObject items) => new() { ["type"] = "array", ["items"] = items.DeepClone() };
}
