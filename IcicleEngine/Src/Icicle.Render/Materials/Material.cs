using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Render.Materials;

public enum AlphaMode
{
    Opaque,
    Mask,
    Blend,
}

public static class AlphaModeExtensions
{
    public static string ToWireName(this AlphaMode mode) => mode switch
    {
        AlphaMode.Opaque => "opaque",
        AlphaMode.Mask => "mask",
        AlphaMode.Blend => "blend",
        _ => throw new ArgumentOutOfRangeException(nameof(mode)),
    };

    public static AlphaMode Parse(string value) => value switch
    {
        "opaque" => AlphaMode.Opaque,
        "mask" => AlphaMode.Mask,
        "blend" => AlphaMode.Blend,
        _ => throw new ArgumentOutOfRangeException(nameof(value), $"Unknown alphaMode \"{value}\"."),
    };
}

/// <summary>Engine-defined fixed-function render state shared by every Material Pass.</summary>
public sealed record RenderState
{
    public static readonly RenderState Default = new();

    public AlphaMode AlphaMode { get; init; } = AlphaMode.Opaque;
    public float AlphaCutoff { get; init; } = 0.5f;
    public bool DoubleSided { get; init; }
    public bool Additive { get; init; }
    public bool Reactive { get; init; }
}

/// <summary>Validated material data with all defaults populated.</summary>
public sealed record MaterialData
{
    public required string ShadingModel { get; init; }
    public required IReadOnlyDictionary<string, JsonNode?> Params { get; init; }
    public required RenderState RenderState { get; init; }
    public required IReadOnlyDictionary<string, bool> Switches { get; init; }

    /// <summary>Creates a validated <see cref="MaterialData"/> filled with <paramref name="model"/>'s defaults.</summary>
    public static MaterialData Create(
        ShadingModelDefinition model,
        IReadOnlyDictionary<string, JsonNode?>? @params = null,
        RenderState? renderState = null,
        IReadOnlyDictionary<string, bool>? switches = null)
    {
        var filledParams = new Dictionary<string, JsonNode?>(model.Schema.Count, StringComparer.Ordinal);
        foreach (var (name, field) in model.Schema)
        {
            if (@params is not null && @params.TryGetValue(name, out var v))
                filledParams[name] = v?.DeepClone();
            else
                filledParams[name] = field.DefaultValue();
        }
        var filledSwitches = new Dictionary<string, bool>(model.Switches.Count, StringComparer.Ordinal);
        foreach (var sw in model.Switches)
            filledSwitches[sw] = switches is not null && switches.TryGetValue(sw, out var b) && b;

        return new MaterialData
        {
            ShadingModel = model.Id,
            Params = filledParams,
            RenderState = renderState ?? RenderState.Default,
            Switches = filledSwitches,
        };
    }

    public MaterialData WithParam(string name, JsonNode? value)
    {
        var copy = new Dictionary<string, JsonNode?>(Params.Count, StringComparer.Ordinal);
        foreach (var (k, v) in Params) copy[k] = v?.DeepClone();
        copy[name] = value?.DeepClone();
        return this with { Params = copy };
    }
}

public readonly record struct MaterialIssue(string Path, string Message);

/// <summary>Aggregates all validation issues discovered while reading a material document.</summary>
public sealed class MaterialException : Exception
{
    public IReadOnlyList<MaterialIssue> Issues { get; }

    public MaterialException(IReadOnlyList<MaterialIssue> issues)
        : base(string.Join("\n", issues.Select(i => $"{i.Path}: {i.Message}")))
    {
        Issues = issues;
    }
}

/// <summary>JSON Schema 2020-12 generator, validator, migrator, and reader/writer for <see cref="MaterialData"/>.</summary>
public static partial class MaterialCodec
{
    private static readonly ConditionalWeakTable<ShadingModelDefinition, JsonObject> SchemaCache = new();
    private static readonly Dictionary<string, Regex> PatternCache = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^(.+)@(\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ModelRefRegex();

    private static JsonObject StrictObject(JsonObject properties) => new()
    {
        ["type"] = "object",
        ["properties"] = properties,
        ["additionalProperties"] = false,
    };

    /// <summary>Generates the JSON Schema 2020-12 document describing materials of <paramref name="model"/>.</summary>
    public static JsonObject JsonSchemaOf(ShadingModelDefinition model)
    {
        var paramsProps = new JsonObject();
        foreach (var (name, field) in model.Schema)
        {
            var fs = field.JsonSchema;
            fs["default"] = field.DefaultValue();
            paramsProps[name] = fs;
        }
        var switchProps = new JsonObject();
        foreach (var sw in model.Switches)
            switchProps[sw] = new JsonObject { ["type"] = "boolean", ["default"] = false };

        var alphaModes = model.HasFunction("coverage")
            ? new JsonArray("opaque", "mask", "blend")
            : new JsonArray("opaque");
        var id = $"{model.Id}@{model.Version}";
        var migrates = new JsonArray();
        foreach (var v in model.Migrate.Keys.Order()) migrates.Add((JsonNode?)JsonValue.Create(v));

        return new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = id,
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["shadingModel"] = new JsonObject { ["const"] = id },
                ["params"] = StrictObject(paramsProps),
                ["renderState"] = StrictObject(new JsonObject
                {
                    ["alphaMode"] = new JsonObject { ["enum"] = alphaModes, ["default"] = "opaque" },
                    ["alphaCutoff"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1, ["default"] = 0.5 },
                    ["doubleSided"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
                    ["additive"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
                    ["reactive"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
                }),
                ["switches"] = StrictObject(switchProps),
            },
            ["required"] = new JsonArray("shadingModel"),
            ["additionalProperties"] = false,
            ["x-icicle"] = new JsonObject
            {
                ["version"] = model.Version,
                ["migratesFrom"] = migrates,
            },
        };
    }

    private static JsonObject CachedSchema(ShadingModelDefinition model) =>
        SchemaCache.GetValue(model, JsonSchemaOf);

    private static Regex CachedPattern(string pattern)
    {
        lock (PatternCache)
        {
            if (!PatternCache.TryGetValue(pattern, out var re))
            {
                re = new Regex(pattern, RegexOptions.CultureInvariant);
                PatternCache[pattern] = re;
            }
            return re;
        }
    }

    /// <summary>Validates material JSON against <paramref name="models"/>, runs version migrations, and fills defaults.</summary>
    public static MaterialData Read(JsonNode? json, IEnumerable<ShadingModelDefinition> models)
    {
        static MaterialException Reject(string path, string msg) => new([new MaterialIssue(path, msg)]);

        if (json is not JsonObject obj)
            throw Reject("", $"must be an object, got {json?.ToJsonString() ?? "null"}");

        var refStr = obj["shadingModel"] is JsonValue rv && rv.TryGetValue<string>(out var s) ? s : null;
        var match = refStr is not null ? ModelRefRegex().Match(refStr) : Match.Empty;
        if (!match.Success)
            throw Reject("shadingModel", $"must be \"<id>@<version>\", got {obj["shadingModel"]?.ToJsonString() ?? "undefined"}");

        var id = match.Groups[1].Value;
        var version = int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        var model = models.FirstOrDefault(m => m.Id == id)
            ?? throw Reject("shadingModel", $"no Shading Model \"{id}\" is registered");
        if (version > model.Version)
            throw Reject("shadingModel", $"{id} is at version {model.Version}, not {version}");

        JsonNode? paramsNode = obj.TryGetPropertyValue("params", out var rawParams) ? rawParams?.DeepClone() : null;
        for (var v = version; v < model.Version; v++)
        {
            if (!model.Migrate.TryGetValue(v, out var migration))
                throw Reject("shadingModel", $"{id} has no params migration from version {v}");
            var inputObj = paramsNode as JsonObject ?? new JsonObject();
            paramsNode = migration(inputObj);
        }

        var current = (JsonObject)obj.DeepClone();
        current["shadingModel"] = $"{id}@{model.Version}";
        if (paramsNode is not null) current["params"] = paramsNode;

        var schema = CachedSchema(model);
        var issues = new List<MaterialIssue>();
        Validate(current, schema, "", issues);
        if (issues.Count > 0) throw new MaterialException(issues);

        var filledParams = new Dictionary<string, JsonNode?>(model.Schema.Count, StringComparer.Ordinal);
        var givenParams = current["params"] as JsonObject;
        foreach (var (name, field) in model.Schema)
        {
            if (givenParams is not null && givenParams.TryGetPropertyValue(name, out var val))
                filledParams[name] = val?.DeepClone();
            else
                filledParams[name] = field.DefaultValue();
        }

        var givenRs = current["renderState"] as JsonObject;
        var rs = new RenderState
        {
            AlphaMode = givenRs?["alphaMode"] is JsonValue amv && amv.TryGetValue<string>(out var ams)
                ? AlphaModeExtensions.Parse(ams)
                : AlphaMode.Opaque,
            AlphaCutoff = givenRs?["alphaCutoff"] is JsonValue acv && acv.TryGetValue<double>(out var ac)
                ? (float)ac
                : 0.5f,
            DoubleSided = givenRs?["doubleSided"] is JsonValue dsv && dsv.TryGetValue<bool>(out var ds) && ds,
            Additive = givenRs?["additive"] is JsonValue adv && adv.TryGetValue<bool>(out var ad) && ad,
            Reactive = givenRs?["reactive"] is JsonValue rcv && rcv.TryGetValue<bool>(out var rc) && rc,
        };

        var givenSw = current["switches"] as JsonObject;
        var filledSwitches = new Dictionary<string, bool>(model.Switches.Count, StringComparer.Ordinal);
        foreach (var sw in model.Switches)
            filledSwitches[sw] = givenSw?[sw] is JsonValue swv && swv.TryGetValue<bool>(out var b) && b;

        return new MaterialData
        {
            ShadingModel = model.Id,
            Params = filledParams,
            RenderState = rs,
            Switches = filledSwitches,
        };
    }

    /// <summary>Serializes <paramref name="material"/> back to minimal JSON, omitting fields holding their default value.</summary>
    public static JsonObject Write(MaterialData material, IEnumerable<ShadingModelDefinition> models)
    {
        var model = models.FirstOrDefault(m => m.Id == material.ShadingModel)
            ?? throw new InvalidOperationException($"No Shading Model \"{material.ShadingModel}\" is registered.");

        var root = new JsonObject
        {
            ["shadingModel"] = $"{model.Id}@{model.Version}",
        };

        var paramsOut = new JsonObject();
        foreach (var (name, field) in model.Schema)
        {
            var given = material.Params.TryGetValue(name, out var v) ? v : field.DefaultValue();
            var def = field.DefaultValue();
            if (!JsonEquals(given, def))
                paramsOut[name] = given?.DeepClone();
        }
        if (paramsOut.Count > 0) root["params"] = paramsOut;

        var rsOut = new JsonObject();
        var rs = material.RenderState;
        if (rs.AlphaMode != AlphaMode.Opaque) rsOut["alphaMode"] = rs.AlphaMode.ToWireName();
        if (rs.AlphaCutoff != 0.5f) rsOut["alphaCutoff"] = rs.AlphaCutoff;
        if (rs.DoubleSided) rsOut["doubleSided"] = true;
        if (rs.Additive) rsOut["additive"] = true;
        if (rs.Reactive) rsOut["reactive"] = true;
        if (rsOut.Count > 0) root["renderState"] = rsOut;

        var swOut = new JsonObject();
        foreach (var sw in model.Switches)
        {
            if (material.Switches.TryGetValue(sw, out var b) && b) swOut[sw] = true;
        }
        if (swOut.Count > 0) root["switches"] = swOut;

        return root;
    }

    internal static bool JsonEquals(JsonNode? a, JsonNode? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (a is JsonValue va && b is JsonValue vb &&
            TryGetNumber(va, out var na) && TryGetNumber(vb, out var nb))
        {
            return Math.Abs(na - nb) <= 1e-6;
        }
        if (a is JsonArray aa && b is JsonArray ab)
        {
            if (aa.Count != ab.Count) return false;
            for (var i = 0; i < aa.Count; i++)
            {
                if (!JsonEquals(aa[i], ab[i])) return false;
            }
            return true;
        }
        return JsonNode.DeepEquals(a, b);
    }

    private static bool TryGetNumber(JsonValue v, out double number)
    {
        if (v.GetValueKind() == JsonValueKind.Number)
        {
            if (v.TryGetValue<double>(out number)) return double.IsFinite(number);
            if (v.TryGetValue<float>(out var f)) { number = f; return double.IsFinite(number); }
            if (v.TryGetValue<int>(out var i)) { number = i; return true; }
            if (v.TryGetValue<long>(out var l)) { number = l; return true; }
            if (v.TryGetValue<uint>(out var ui)) { number = ui; return true; }
            if (v.TryGetValue<ulong>(out var ul)) { number = ul; return true; }
            if (v.TryGetValue<decimal>(out var m)) { number = (double)m; return double.IsFinite(number); }
        }
        number = 0;
        return false;
    }

    private static bool MatchesType(string type, JsonNode? value) => type switch
    {
        "null" => value is null,
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue v && v.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "number" => value is JsonValue v && TryGetNumber(v, out _),
        "integer" => value is JsonValue v && TryGetNumber(v, out var d) && Math.Truncate(d) == d,
        _ => false,
    };

    private static string FriendlyType(string type) => type switch
    {
        "number" => "a number",
        "integer" => "an integer",
        "boolean" => "a boolean",
        "string" => "a string",
        "null" => "null",
        "array" => "an array",
        "object" => "an object",
        _ => type,
    };

    private static void Validate(JsonNode? value, JsonObject schema, string path, List<MaterialIssue> issues)
    {
        void Fail(string msg) =>
            issues.Add(new MaterialIssue(path, $"{msg}, got {value?.ToJsonString() ?? "null"}"));

        if (schema.TryGetPropertyValue("type", out var typeNode) && typeNode is not null)
        {
            var types = new List<string>();
            if (typeNode is JsonValue tv && tv.TryGetValue<string>(out var ts)) types.Add(ts);
            else if (typeNode is JsonArray ta)
            {
                foreach (var item in ta)
                {
                    if (item is JsonValue iv && iv.TryGetValue<string>(out var s)) types.Add(s);
                }
            }
            if (types.Count > 0 && !types.Any(t => MatchesType(t, value)))
            {
                Fail($"must be {string.Join(" or ", types.Select(FriendlyType))}");
                return;
            }
        }

        if (schema["enum"] is JsonArray enumArr)
        {
            if (!enumArr.Any(e => JsonEquals(e, value)))
            {
                Fail($"must be one of {string.Join(", ", enumArr.Select(e => e?.ToJsonString() ?? "null"))}");
                return;
            }
        }

        if (value is JsonValue numVal && TryGetNumber(numVal, out var num))
        {
            if (schema["minimum"] is JsonValue minV && TryGetNumber(minV, out var min) && num < min)
                Fail($"must be at least {min}");
            if (schema["maximum"] is JsonValue maxV && TryGetNumber(maxV, out var max) && num > max)
                Fail($"must be at most {max}");
        }

        if (value is JsonValue strVal && strVal.GetValueKind() == JsonValueKind.String &&
            strVal.TryGetValue<string>(out var str) &&
            schema["pattern"] is JsonValue patV && patV.TryGetValue<string>(out var pattern))
        {
            if (!CachedPattern(pattern).IsMatch(str))
                Fail($"must match {pattern}");
        }

        if (value is JsonArray arr)
        {
            if (schema["minItems"] is JsonValue miV && miV.TryGetValue<int>(out var expected) && arr.Count != expected)
            {
                issues.Add(new MaterialIssue(path, $"must have {expected} items, got {arr.Count}"));
                return;
            }
            if (schema["items"] is JsonObject itemSchema)
            {
                for (var i = 0; i < arr.Count; i++)
                    Validate(arr[i], itemSchema, $"{path}[{i}]", issues);
            }
        }

        if (value is JsonObject obj && schema["properties"] is JsonObject props)
        {
            foreach (var (key, item) in obj)
            {
                var at = string.IsNullOrEmpty(path) ? key : $"{path}.{key}";
                if (props.TryGetPropertyValue(key, out var propNode) && propNode is JsonObject propSchema)
                {
                    Validate(item, propSchema, at, issues);
                }
                else
                {
                    var known = props.Count > 0 ? string.Join(", ", props.Select(kv => kv.Key)) : "nothing";
                    issues.Add(new MaterialIssue(at, $"is not a field here; expected one of {known}"));
                }
            }
        }
    }
}
