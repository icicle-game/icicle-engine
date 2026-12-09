using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

public enum AnimationParameterType
{
    Float,
    Bool,
    Trigger,
}

public enum AnimationStateKind
{
    Clip,
    Blend1D,
    Blend2D,
}

public enum AnimationStateMode
{
    Loop,
    Once,
    Clamp,
}

public enum AnimationConditionOp
{
    Eq,
    Neq,
    Gt,
    Gte,
    Lt,
    Lte,
    Set,
}

public enum AnimationLayerBlendMode
{
    Override,
    Additive,
}

public static class AnimationGraphWireNames
{
    public static string ToWireName(this AnimationLayerBlendMode mode) => mode switch
    {
        AnimationLayerBlendMode.Override => "override",
        AnimationLayerBlendMode.Additive => "additive",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    public static AnimationLayerBlendMode ParseBlendMode(string? text, string path) => text switch
    {
        null or "" or "override" => AnimationLayerBlendMode.Override,
        "additive" => AnimationLayerBlendMode.Additive,
        _ => throw new FormatException($"\"{path}\" has unknown layer blendMode \"{text}\"."),
    };
    public static string ToWireName(this AnimationParameterType type) => type switch
    {
        AnimationParameterType.Float => "float",
        AnimationParameterType.Bool => "bool",
        AnimationParameterType.Trigger => "trigger",
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, null),
    };

    public static AnimationParameterType ParseParameterType(string? text, string path) => text switch
    {
        "float" => AnimationParameterType.Float,
        "bool" => AnimationParameterType.Bool,
        "trigger" => AnimationParameterType.Trigger,
        _ => throw new FormatException($"\"{path}\" has unknown parameter type \"{text}\"."),
    };

    public static string ToWireName(this AnimationStateMode mode) => mode switch
    {
        AnimationStateMode.Loop => "loop",
        AnimationStateMode.Once => "once",
        AnimationStateMode.Clamp => "clamp",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, null),
    };

    public static AnimationStateMode ParseStateMode(string? text, string path) => text switch
    {
        null or "" or "loop" => AnimationStateMode.Loop,
        "once" => AnimationStateMode.Once,
        "clamp" => AnimationStateMode.Clamp,
        _ => throw new FormatException($"\"{path}\" has unknown animation state mode \"{text}\"."),
    };

    public static string ToWireName(this AnimationConditionOp op) => op switch
    {
        AnimationConditionOp.Eq => "eq",
        AnimationConditionOp.Neq => "neq",
        AnimationConditionOp.Gt => "gt",
        AnimationConditionOp.Gte => "gte",
        AnimationConditionOp.Lt => "lt",
        AnimationConditionOp.Lte => "lte",
        AnimationConditionOp.Set => "set",
        _ => throw new ArgumentOutOfRangeException(nameof(op), op, null),
    };

    public static AnimationConditionOp ParseConditionOp(string? text, string path) => text switch
    {
        "eq" => AnimationConditionOp.Eq,
        "neq" => AnimationConditionOp.Neq,
        "gt" => AnimationConditionOp.Gt,
        "gte" => AnimationConditionOp.Gte,
        "lt" => AnimationConditionOp.Lt,
        "lte" => AnimationConditionOp.Lte,
        "set" => AnimationConditionOp.Set,
        _ => throw new FormatException($"\"{path}\" has unknown transition condition op \"{text}\"."),
    };
}

/// <summary>Named parameter definition inside an <see cref="AnimationGraphData"/>.</summary>
public sealed record AnimationParameterData(
    string Name,
    AnimationParameterType Type,
    float DefaultValue = 0f);

/// <summary>Child motion entry inside a 1D or 2D BlendTree state.</summary>
public sealed record AnimationBlendChildData(
    string Clip,
    float Threshold = 0f,
    float X = 0f,
    float Y = 0f,
    float Speed = 1f);

/// <summary>Authored state definition (single clip, 1D BlendTree, or 2D BlendTree).</summary>
public sealed record AnimationStateData(
    string Name,
    AnimationStateKind Kind,
    string? Clip = null,
    float Speed = 1f,
    AnimationStateMode Mode = AnimationStateMode.Loop,
    string? Param = null,
    string? ParamX = null,
    string? ParamY = null,
    IReadOnlyList<AnimationBlendChildData>? Children = null)
{
    public IReadOnlyList<AnimationBlendChildData> Children { get; } = Children ?? [];
}

/// <summary>Authored parameter predicate gating a state transition.</summary>
public sealed record AnimationConditionData(
    string Param,
    AnimationConditionOp Op,
    float Value = 1f);

/// <summary>Authored state transition definition (<c>From == "*"</c> denotes any-state).</summary>
public sealed record AnimationTransitionData(
    string From,
    string To,
    float Duration = 0f,
    float? ExitTime = null,
    IReadOnlyList<AnimationConditionData>? Conditions = null)
{
    public IReadOnlyList<AnimationConditionData> Conditions { get; } = Conditions ?? [];
}

/// <summary>Authored bone/target glob mask restricting which Animation Targets a layer affects.</summary>
public sealed record AnimationGraphMaskData(
    IReadOnlyList<string>? Include = null,
    IReadOnlyList<string>? Exclude = null)
{
    public IReadOnlyList<string> Include { get; } = Include ?? [];
    public IReadOnlyList<string> Exclude { get; } = Exclude ?? [];
    public bool IsEmpty => Include.Count == 0 && Exclude.Count == 0;
}

/// <summary>Authored overlay animation layer inside an <see cref="AnimationGraphData"/>.</summary>
public sealed record AnimationGraphLayerData(
    string Name,
    string DefaultState,
    IReadOnlyList<AnimationStateData> States,
    IReadOnlyList<AnimationTransitionData>? Transitions = null,
    AnimationLayerBlendMode BlendMode = AnimationLayerBlendMode.Override,
    float Weight = 1f,
    string? WeightParam = null,
    AnimationGraphMaskData? Mask = null)
{
    public IReadOnlyList<AnimationTransitionData> Transitions { get; } = Transitions ?? [];
}

/// <summary>Validated authoring model for an <c>.animgraph</c> (<c>icicle.animationGraph@1</c>) asset.</summary>
public sealed record AnimationGraphData(
    string DefaultState,
    IReadOnlyList<AnimationParameterData> Parameters,
    IReadOnlyList<AnimationStateData> States,
    IReadOnlyList<AnimationTransitionData> Transitions,
    IReadOnlyList<AnimationGraphLayerData>? Layers = null)
{
    public IReadOnlyList<AnimationGraphLayerData> Layers { get; } = Layers ?? [];
}

/// <summary>Compiled zero-regex Avatar Mask supporting <c>*</c> path globs and exact Target Id hash fallback.</summary>
public sealed class AnimationGraphMask
{
    private readonly string[] _includeGlobs;
    private readonly string[] _includeExact;
    private readonly uint[] _includeHashes;
    private readonly string[] _excludeGlobs;
    private readonly string[] _excludeExact;
    private readonly uint[] _excludeHashes;

    public AnimationGraphMask(AnimationGraphMaskData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        Include = data.Include;
        Exclude = data.Exclude;
        SplitPatterns(data.Include, out _includeGlobs, out _includeExact, out _includeHashes);
        SplitPatterns(data.Exclude, out _excludeGlobs, out _excludeExact, out _excludeHashes);
    }

    public IReadOnlyList<string> Include { get; }
    public IReadOnlyList<string> Exclude { get; }
    public bool IsEmpty => Include.Count == 0 && Exclude.Count == 0;

    public bool Matches(uint targetId, string? targetPath)
    {
        if (Include.Count > 0 && !MatchesAny(targetId, targetPath, _includeGlobs, _includeExact, _includeHashes))
            return false;
        if (Exclude.Count > 0 && MatchesAny(targetId, targetPath, _excludeGlobs, _excludeExact, _excludeHashes))
            return false;
        return true;
    }

    private static void SplitPatterns(
        IReadOnlyList<string> patterns,
        out string[] globs,
        out string[] exact,
        out uint[] hashes)
    {
        var g = new List<string>();
        var e = new List<string>();
        var h = new List<uint>();
        for (var i = 0; i < patterns.Count; i++)
        {
            var pat = patterns[i];
            if (pat.Contains('*', StringComparison.Ordinal))
            {
                g.Add(pat);
            }
            else
            {
                e.Add(pat);
                h.Add(AnimationCodec.TargetId(pat));
            }
        }
        globs = [.. g];
        exact = [.. e];
        hashes = [.. h];
    }

    private static bool MatchesAny(
        uint targetId,
        string? targetPath,
        string[] globs,
        string[] exact,
        uint[] hashes)
    {
        for (var i = 0; i < hashes.Length; i++)
        {
            if (hashes[i] == targetId) return true;
            if (targetPath is not null && string.Equals(targetPath, exact[i], StringComparison.Ordinal))
                return true;
        }
        if (targetPath is not null)
        {
            var textSpan = targetPath.AsSpan();
            for (var i = 0; i < globs.Length; i++)
            {
                if (GlobMatch(globs[i].AsSpan(), textSpan)) return true;
            }
        }
        return false;
    }

    internal static bool GlobMatch(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text)
    {
        int pi = 0, ti = 0, starPi = -1, starTi = 0;
        while (ti < text.Length)
        {
            if (pi < pattern.Length && pattern[pi] == text[ti])
            {
                pi++;
                ti++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                starPi = pi++;
                starTi = ti;
            }
            else if (starPi >= 0)
            {
                pi = starPi + 1;
                ti = ++starTi;
            }
            else
            {
                return false;
            }
        }
        while (pi < pattern.Length && pattern[pi] == '*') pi++;
        return pi == pattern.Length;
    }
}

/// <summary>Resolved overlay animation layer inside a loaded <see cref="AnimationGraph"/>.</summary>
public sealed class AnimationGraphLayer
{
    private readonly Dictionary<string, int> _stateIndexByName;

    public AnimationGraphLayer(
        string name,
        AnimationLayerBlendMode blendMode,
        float weight,
        int weightParamIndex,
        AnimationGraphMask? mask,
        int defaultStateIndex,
        IReadOnlyList<AnimationGraphState> states,
        IReadOnlyList<AnimationGraphTransition> transitions)
    {
        Name = name;
        BlendMode = blendMode;
        Weight = weight;
        WeightParamIndex = weightParamIndex;
        Mask = mask;
        DefaultStateIndex = defaultStateIndex;
        States = states;
        Transitions = transitions;
        _stateIndexByName = new Dictionary<string, int>(States.Count, StringComparer.Ordinal);
        for (var i = 0; i < States.Count; i++) _stateIndexByName[States[i].Name] = i;
    }

    public string Name { get; }
    public AnimationLayerBlendMode BlendMode { get; }
    public float Weight { get; }
    public int WeightParamIndex { get; }
    public AnimationGraphMask? Mask { get; }
    public int DefaultStateIndex { get; }
    public IReadOnlyList<AnimationGraphState> States { get; }
    public IReadOnlyList<AnimationGraphTransition> Transitions { get; }

    public bool TryGetStateIndex(string name, out int index) => _stateIndexByName.TryGetValue(name, out index);
}

/// <summary>Resolved child clip entry inside a loaded <see cref="AnimationGraphState"/>.</summary>
public sealed record AnimationBlendChild(
    string ClipRef,
    uint ClipHandle,
    float Threshold,
    float X,
    float Y,
    float Speed);

/// <summary>Resolved state inside a loaded <see cref="AnimationGraph"/>.</summary>
public sealed record AnimationGraphState(
    string Name,
    AnimationStateKind Kind,
    string? ClipRef,
    uint ClipHandle,
    float Speed,
    AnimationStateMode Mode,
    int ParamIndex,
    int ParamXIndex,
    int ParamYIndex,
    IReadOnlyList<AnimationBlendChild> Children,
    int[] Sorted1DOrder);

/// <summary>Resolved condition inside a loaded <see cref="AnimationGraphTransition"/>.</summary>
public sealed record AnimationGraphCondition(
    int ParamIndex,
    AnimationParameterType ParamType,
    AnimationConditionOp Op,
    float Value);

/// <summary>Resolved transition inside a loaded <see cref="AnimationGraph"/> (<c>FromIndex == -1</c> for any-state).</summary>
public sealed record AnimationGraphTransition(
    int FromIndex,
    int ToIndex,
    float Duration,
    float? ExitTime,
    IReadOnlyList<AnimationGraphCondition> Conditions);

/// <summary>Decoded <c>icicle.animationGraph</c> asset with resolved clip handles and indexed lookups.</summary>
public sealed class AnimationGraph
{
    private readonly Dictionary<string, int> _paramIndexByName;
    private readonly Dictionary<string, int> _stateIndexByName;

    public AnimationGraph(
        AnimationGraphData data,
        int defaultStateIndex,
        IReadOnlyList<AnimationGraphState> states,
        IReadOnlyList<AnimationGraphTransition> transitions,
        IReadOnlyList<string> dependencies,
        IReadOnlyList<AnimationGraphLayer>? overlayLayers = null)
    {
        Data = data;
        DefaultStateIndex = defaultStateIndex;
        Parameters = data.Parameters;
        States = states;
        Transitions = transitions;
        Dependencies = dependencies;
        OverlayLayers = overlayLayers ?? [];

        _paramIndexByName = new Dictionary<string, int>(Parameters.Count, StringComparer.Ordinal);
        for (var i = 0; i < Parameters.Count; i++) _paramIndexByName[Parameters[i].Name] = i;

        _stateIndexByName = new Dictionary<string, int>(States.Count, StringComparer.Ordinal);
        for (var i = 0; i < States.Count; i++) _stateIndexByName[States[i].Name] = i;
    }

    public AnimationGraphData Data { get; }
    public int DefaultStateIndex { get; }
    public IReadOnlyList<AnimationParameterData> Parameters { get; }
    public IReadOnlyList<AnimationGraphState> States { get; }
    public IReadOnlyList<AnimationGraphTransition> Transitions { get; }
    public IReadOnlyList<string> Dependencies { get; }
    public IReadOnlyList<AnimationGraphLayer> OverlayLayers { get; }

    public bool TryGetParameterIndex(string name, out int index) => _paramIndexByName.TryGetValue(name, out index);
    public bool TryGetStateIndex(string name, out int index) => _stateIndexByName.TryGetValue(name, out index);
}

/// <summary>TOML/JSON codec, fail-closed validator, and <see cref="AssetKindDefinition"/> for <c>icicle.animationGraph</c>.</summary>
public static class AnimationGraphCodec
{
    public const string KindId = "icicle.animationGraph";
    public const string FormatV1 = "icicle.animationGraph@1";
    public const int MaxParameters = 8;
    public const int MaxOverlayLayers = AnimationComponents.MaxOverlayLayers;

    private static JsonObject BuildStatesTomlSchema() => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string" },
                ["clip"] = new JsonObject { ["type"] = "string" },
                ["blendType"] = new JsonObject { ["type"] = "string" },
                ["param"] = new JsonObject { ["type"] = "string" },
                ["paramX"] = new JsonObject { ["type"] = "string" },
                ["paramY"] = new JsonObject { ["type"] = "string" },
                ["speed"] = new JsonObject { ["type"] = "number" },
                ["mode"] = new JsonObject { ["type"] = "string" },
                ["children"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["clip"] = new JsonObject { ["type"] = "string" },
                            ["threshold"] = new JsonObject { ["type"] = "number" },
                            ["x"] = new JsonObject { ["type"] = "number" },
                            ["y"] = new JsonObject { ["type"] = "number" },
                            ["speed"] = new JsonObject { ["type"] = "number" },
                        },
                    },
                },
            },
        },
    };

    private static JsonObject BuildTransitionsTomlSchema() => new()
    {
        ["type"] = "array",
        ["items"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["from"] = new JsonObject { ["type"] = "string" },
                ["to"] = new JsonObject { ["type"] = "string" },
                ["duration"] = new JsonObject { ["type"] = "number" },
                ["exitTime"] = new JsonObject { ["type"] = "number" },
                ["conditions"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["param"] = new JsonObject { ["type"] = "string" },
                            ["op"] = new JsonObject { ["type"] = "string" },
                            ["value"] = new JsonObject { ["type"] = "number" },
                        },
                    },
                },
            },
        },
    };

    private static readonly JsonObject GraphTomlSchema = new()
    {
        ["properties"] = new JsonObject
        {
            ["format"] = new JsonObject { ["type"] = "string" },
            ["defaultState"] = new JsonObject { ["type"] = "string" },
            ["parameters"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string" },
                        ["type"] = new JsonObject { ["type"] = "string" },
                        ["default"] = new JsonObject { ["type"] = "number" },
                    },
                },
            },
            ["states"] = BuildStatesTomlSchema(),
            ["transitions"] = BuildTransitionsTomlSchema(),
            ["layers"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["name"] = new JsonObject { ["type"] = "string" },
                        ["blendMode"] = new JsonObject { ["type"] = "string" },
                        ["weight"] = new JsonObject { ["type"] = "number" },
                        ["weightParam"] = new JsonObject { ["type"] = "string" },
                        ["defaultState"] = new JsonObject { ["type"] = "string" },
                        ["mask"] = new JsonObject
                        {
                            ["type"] = "object",
                            ["properties"] = new JsonObject
                            {
                                ["include"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                                ["exclude"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                            },
                        },
                        ["states"] = BuildStatesTomlSchema(),
                        ["transitions"] = BuildTransitionsTomlSchema(),
                    },
                },
            },
        },
    };

    public static string NormalizeClipRef(string? raw, string path)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new FormatException($"\"{path}\" contains an empty animation clip reference.");
        var trimmed = raw.Trim();
        if (trimmed.Contains(':', StringComparison.Ordinal))
        {
            var (kind, target) = AssetReference.Parse(trimmed);
            if (!string.Equals(kind, AnimationCodec.ClipKind.Id, StringComparison.Ordinal))
                throw new FormatException($"\"{path}\" clip reference \"{trimmed}\" must have kind \"{AnimationCodec.ClipKind.Id}\".");
            if (string.IsNullOrWhiteSpace(target))
                throw new FormatException($"\"{path}\" clip reference \"{trimmed}\" has an empty target.");
            return trimmed;
        }
        return $"{AnimationCodec.ClipKind.Id}:{trimmed}";
    }

    public static AnimationGraphData FromToml(string text, string path = "<animgraph>")
    {
        var doc = TomlParser.Parse(AssetId.WithoutAssetId(text));
        return FromJson(doc, path);
    }

    public static AnimationGraphData FromJson(JsonObject doc, string path = "<animgraph>")
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (!JsonSchemaValidator.TryGetString(doc["format"], out var format) ||
            !string.Equals(format, FormatV1, StringComparison.Ordinal))
        {
            throw new FormatException($"\"{path}\" must declare format = \"{FormatV1}\".");
        }

        if (!JsonSchemaValidator.TryGetString(doc["defaultState"], out var defaultState) || string.IsNullOrWhiteSpace(defaultState))
            throw new FormatException($"\"{path}\" must declare a non-empty defaultState.");

        var parameters = new List<AnimationParameterData>();
        var paramTypes = new Dictionary<string, AnimationParameterType>(StringComparer.Ordinal);
        if (doc.TryGetPropertyValue("parameters", out var paramsNode) && paramsNode is not null)
        {
            if (paramsNode is not JsonArray paramArr)
                throw new FormatException($"\"{path}\" parameters must be an array.");
            if (paramArr.Count > MaxParameters)
                throw new FormatException($"\"{path}\" defines {paramArr.Count} parameters; maximum is {MaxParameters}.");

            foreach (var item in paramArr)
            {
                if (item is not JsonObject po)
                    throw new FormatException($"\"{path}\" parameter entry must be a table.");
                if (!JsonSchemaValidator.TryGetString(po["name"], out var pName) || string.IsNullOrWhiteSpace(pName))
                    throw new FormatException($"\"{path}\" parameter must have a non-empty name.");
                if (!paramTypes.TryAdd(pName, default))
                    throw new FormatException($"\"{path}\" defines duplicate parameter \"{pName}\".");
                if (!JsonSchemaValidator.TryGetString(po["type"], out var pTypeStr))
                    throw new FormatException($"\"{path}\" parameter \"{pName}\" must specify type.");
                var pType = AnimationGraphWireNames.ParseParameterType(pTypeStr, path);
                paramTypes[pName] = pType;

                var defVal = 0f;
                if (po.TryGetPropertyValue("default", out var defNode) && defNode is not null)
                {
                    defVal = ParseParameterValue(defNode, pType, path, $"parameter \"{pName}\" default");
                }
                parameters.Add(new AnimationParameterData(pName, pType, defVal));
            }
        }

        var (states, transitions) = ParseStatesAndTransitions(doc, defaultState, paramTypes, path);

        List<AnimationGraphLayerData>? layers = null;
        if (doc.TryGetPropertyValue("layers", out var layersNode) && layersNode is not null)
        {
            if (layersNode is not JsonArray layerArr)
                throw new FormatException($"\"{path}\" layers must be an array.");
            if (layerArr.Count > MaxOverlayLayers)
                throw new FormatException($"\"{path}\" defines {layerArr.Count} overlay layers; maximum is {MaxOverlayLayers}.");
            if (layerArr.Count > 0)
            {
                layers = new List<AnimationGraphLayerData>(layerArr.Count);
                var layerNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in layerArr)
                {
                    if (item is not JsonObject lo)
                        throw new FormatException($"\"{path}\" layer entry must be a table.");
                    if (!JsonSchemaValidator.TryGetString(lo["name"], out var lName) || string.IsNullOrWhiteSpace(lName))
                        throw new FormatException($"\"{path}\" layer must have a non-empty name.");
                    if (string.Equals(lName, "base", StringComparison.OrdinalIgnoreCase))
                        throw new FormatException($"\"{path}\" overlay layer name \"base\" is reserved for the base layer.");
                    if (!layerNames.Add(lName))
                        throw new FormatException($"\"{path}\" defines duplicate layer \"{lName}\".");

                    var blendModeStr = JsonSchemaValidator.TryGetString(lo["blendMode"], out var bm) ? bm : null;
                    var blendMode = AnimationGraphWireNames.ParseBlendMode(blendModeStr, path);

                    var weight = 1f;
                    if (lo.TryGetPropertyValue("weight", out var wNode) && wNode is not null)
                    {
                        weight = ParseFiniteFloat(wNode, path, $"layer \"{lName}\" weight");
                        if (weight < 0f || weight > 1f)
                            throw new FormatException($"\"{path}\" layer \"{lName}\" weight must be within [0, 1].");
                    }

                    string? weightParam = null;
                    if (lo.TryGetPropertyValue("weightParam", out var wpNode) && wpNode is not null)
                    {
                        if (!JsonSchemaValidator.TryGetString(wpNode, out var wp) || string.IsNullOrWhiteSpace(wp))
                            throw new FormatException($"\"{path}\" layer \"{lName}\" weightParam must be a non-empty string.");
                        if (!paramTypes.TryGetValue(wp, out var wpType) || wpType != AnimationParameterType.Float)
                            throw new FormatException($"\"{path}\" layer \"{lName}\" weightParam \"{wp}\" must reference a float parameter.");
                        weightParam = wp;
                    }

                    AnimationGraphMaskData? mask = null;
                    if (lo.TryGetPropertyValue("mask", out var mNode) && mNode is not null)
                    {
                        if (mNode is not JsonObject mo)
                            throw new FormatException($"\"{path}\" layer \"{lName}\" mask must be a table.");
                        var include = ParseMaskPatterns(mo["include"], path, lName, "include");
                        var exclude = ParseMaskPatterns(mo["exclude"], path, lName, "exclude");
                        if (include.Count > 0 || exclude.Count > 0)
                            mask = new AnimationGraphMaskData(include, exclude);
                    }

                    if (!JsonSchemaValidator.TryGetString(lo["defaultState"], out var lDef) || string.IsNullOrWhiteSpace(lDef))
                        throw new FormatException($"\"{path}\" layer \"{lName}\" must declare a non-empty defaultState.");

                    var (lStates, lTransitions) = ParseStatesAndTransitions(lo, lDef, paramTypes, $"{path} (layer \"{lName}\")");
                    layers.Add(new AnimationGraphLayerData(lName, lDef, lStates, lTransitions, blendMode, weight, weightParam, mask));
                }
            }
        }

        return new AnimationGraphData(defaultState, parameters, states, transitions, layers);
    }

    private static List<string> ParseMaskPatterns(JsonNode? node, string path, string layerName, string fieldName)
    {
        var result = new List<string>();
        if (node is null) return result;
        if (node is not JsonArray arr)
            throw new FormatException($"\"{path}\" layer \"{layerName}\" mask.{fieldName} must be an array.");
        foreach (var item in arr)
        {
            if (!JsonSchemaValidator.TryGetString(item, out var pat) || string.IsNullOrWhiteSpace(pat))
                throw new FormatException($"\"{path}\" layer \"{layerName}\" mask.{fieldName} entries must be non-empty strings.");
            result.Add(pat);
        }
        return result;
    }

    private static (List<AnimationStateData> States, List<AnimationTransitionData> Transitions) ParseStatesAndTransitions(
        JsonObject container,
        string defaultState,
        Dictionary<string, AnimationParameterType> paramTypes,
        string path)
    {
        if (container["states"] is not JsonArray stateArr || stateArr.Count == 0)
            throw new FormatException($"\"{path}\" must define at least one state.");

        var states = new List<AnimationStateData>(stateArr.Count);
        var stateNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in stateArr)
        {
            if (item is not JsonObject so)
                throw new FormatException($"\"{path}\" state entry must be a table.");
            if (!JsonSchemaValidator.TryGetString(so["name"], out var sName) || string.IsNullOrWhiteSpace(sName))
                throw new FormatException($"\"{path}\" state must have a non-empty name.");
            if (string.Equals(sName, "*", StringComparison.Ordinal))
                throw new FormatException($"\"{path}\" state name \"*\" is reserved for any-state transitions.");
            if (!stateNames.Add(sName))
                throw new FormatException($"\"{path}\" defines duplicate state \"{sName}\".");

            var speed = 1f;
            if (so.TryGetPropertyValue("speed", out var speedNode) && speedNode is not null)
                speed = ParseFiniteFloat(speedNode, path, $"state \"{sName}\" speed");

            var modeStr = JsonSchemaValidator.TryGetString(so["mode"], out var ms) ? ms : null;
            var mode = AnimationGraphWireNames.ParseStateMode(modeStr, path);

            var blendType = JsonSchemaValidator.TryGetString(so["blendType"], out var bt) ? bt : null;
            if (string.IsNullOrEmpty(blendType) || string.Equals(blendType, "clip", StringComparison.Ordinal))
            {
                if (so.ContainsKey("children"))
                    throw new FormatException($"\"{path}\" clip state \"{sName}\" cannot define BlendTree children.");
                var clipRaw = JsonSchemaValidator.TryGetString(so["clip"], out var cr) ? cr : null;
                var clipRef = NormalizeClipRef(clipRaw, path);
                states.Add(new AnimationStateData(sName, AnimationStateKind.Clip, Clip: clipRef, Speed: speed, Mode: mode));
            }
            else if (string.Equals(blendType, "1d", StringComparison.Ordinal))
            {
                if (!JsonSchemaValidator.TryGetString(so["param"], out var pName) || !paramTypes.ContainsKey(pName))
                    throw new FormatException($"\"{path}\" 1D BlendTree state \"{sName}\" references unknown parameter \"{pName}\".");
                var children = ParseBlendChildren(so["children"], is2D: false, path, sName);
                states.Add(new AnimationStateData(sName, AnimationStateKind.Blend1D, Speed: speed, Mode: mode, Param: pName, Children: children));
            }
            else if (string.Equals(blendType, "2d", StringComparison.Ordinal))
            {
                if (!JsonSchemaValidator.TryGetString(so["paramX"], out var pxName) || !paramTypes.ContainsKey(pxName))
                    throw new FormatException($"\"{path}\" 2D BlendTree state \"{sName}\" references unknown paramX \"{pxName}\".");
                if (!JsonSchemaValidator.TryGetString(so["paramY"], out var pyName) || !paramTypes.ContainsKey(pyName))
                    throw new FormatException($"\"{path}\" 2D BlendTree state \"{sName}\" references unknown paramY \"{pyName}\".");
                var children = ParseBlendChildren(so["children"], is2D: true, path, sName);
                states.Add(new AnimationStateData(sName, AnimationStateKind.Blend2D, Speed: speed, Mode: mode, ParamX: pxName, ParamY: pyName, Children: children));
            }
            else
            {
                throw new FormatException($"\"{path}\" state \"{sName}\" has unknown blendType \"{blendType}\".");
            }
        }

        if (!stateNames.Contains(defaultState))
            throw new FormatException($"\"{path}\" defaultState \"{defaultState}\" does not match any defined state.");

        var transitions = new List<AnimationTransitionData>();
        if (container.TryGetPropertyValue("transitions", out var transNode) && transNode is not null)
        {
            if (transNode is not JsonArray transArr)
                throw new FormatException($"\"{path}\" transitions must be an array.");
            foreach (var item in transArr)
            {
                if (item is not JsonObject to)
                    throw new FormatException($"\"{path}\" transition entry must be a table.");
                if (!JsonSchemaValidator.TryGetString(to["from"], out var fromState) || string.IsNullOrWhiteSpace(fromState))
                    throw new FormatException($"\"{path}\" transition must specify from.");
                if (!string.Equals(fromState, "*", StringComparison.Ordinal) && !stateNames.Contains(fromState))
                    throw new FormatException($"\"{path}\" transition references unknown from state \"{fromState}\".");
                if (!JsonSchemaValidator.TryGetString(to["to"], out var toState) || !stateNames.Contains(toState))
                    throw new FormatException($"\"{path}\" transition references unknown to state \"{toState}\".");

                var duration = 0f;
                if (to.TryGetPropertyValue("duration", out var durNode) && durNode is not null)
                {
                    duration = ParseFiniteFloat(durNode, path, "transition duration");
                    if (duration < 0f)
                        throw new FormatException($"\"{path}\" transition duration must be non-negative.");
                }

                float? exitTime = null;
                if (to.TryGetPropertyValue("exitTime", out var exitNode) && exitNode is not null)
                {
                    var et = ParseFiniteFloat(exitNode, path, "transition exitTime");
                    if (et < 0f || et > 1f)
                        throw new FormatException($"\"{path}\" transition exitTime must be within [0, 1].");
                    exitTime = et;
                }

                var conditions = new List<AnimationConditionData>();
                if (to.TryGetPropertyValue("conditions", out var condNode) && condNode is not null)
                {
                    if (condNode is not JsonArray condArr)
                        throw new FormatException($"\"{path}\" transition conditions must be an array.");
                    foreach (var cItem in condArr)
                    {
                        if (cItem is not JsonObject co)
                            throw new FormatException($"\"{path}\" condition entry must be a table.");
                        if (!JsonSchemaValidator.TryGetString(co["param"], out var cParam) || !paramTypes.TryGetValue(cParam, out var cType))
                            throw new FormatException($"\"{path}\" transition condition references unknown parameter \"{cParam}\".");
                        if (!JsonSchemaValidator.TryGetString(co["op"], out var opStr))
                            throw new FormatException($"\"{path}\" transition condition must specify op.");
                        var op = AnimationGraphWireNames.ParseConditionOp(opStr, path);

                        var val = 1f;
                        if (co.TryGetPropertyValue("value", out var valNode) && valNode is not null)
                        {
                            val = ParseParameterValue(valNode, cType, path, $"condition on \"{cParam}\" value");
                        }
                        else if (op != AnimationConditionOp.Set)
                        {
                            throw new FormatException($"\"{path}\" transition condition op \"{opStr}\" on \"{cParam}\" requires value.");
                        }
                        conditions.Add(new AnimationConditionData(cParam, op, val));
                    }
                }

                transitions.Add(new AnimationTransitionData(fromState, toState, duration, exitTime, conditions));
            }
        }

        return (states, transitions);
    }

    public static JsonObject ToJson(AnimationGraphData graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var doc = new JsonObject
        {
            ["format"] = FormatV1,
            ["defaultState"] = graph.DefaultState,
        };

        if (graph.Parameters.Count > 0)
        {
            var pArr = new JsonArray();
            foreach (var p in graph.Parameters)
            {
                var po = new JsonObject
                {
                    ["name"] = p.Name,
                    ["type"] = p.Type.ToWireName(),
                };
                if (p.DefaultValue != 0f)
                    po["default"] = ValueCodec.ShortestF32(p.DefaultValue);
                pArr.Add((JsonNode?)po);
            }
            doc["parameters"] = pArr;
        }

        SerializeStatesAndTransitions(doc, graph.States, graph.Transitions);

        if (graph.Layers.Count > 0)
        {
            var lArr = new JsonArray();
            foreach (var layer in graph.Layers)
            {
                var lo = new JsonObject
                {
                    ["name"] = layer.Name,
                };
                if (layer.BlendMode != AnimationLayerBlendMode.Override)
                    lo["blendMode"] = layer.BlendMode.ToWireName();
                if (layer.Weight != 1f)
                    lo["weight"] = ValueCodec.ShortestF32(layer.Weight);
                if (!string.IsNullOrEmpty(layer.WeightParam))
                    lo["weightParam"] = layer.WeightParam;
                lo["defaultState"] = layer.DefaultState;
                if (layer.Mask is { IsEmpty: false })
                {
                    var mo = new JsonObject();
                    if (layer.Mask.Include.Count > 0) mo["include"] = JsonUtil.StringArray(layer.Mask.Include);
                    if (layer.Mask.Exclude.Count > 0) mo["exclude"] = JsonUtil.StringArray(layer.Mask.Exclude);
                    lo["mask"] = mo;
                }
                SerializeStatesAndTransitions(lo, layer.States, layer.Transitions);
                lArr.Add((JsonNode?)lo);
            }
            doc["layers"] = lArr;
        }

        return doc;
    }

    private static void SerializeStatesAndTransitions(
        JsonObject doc,
        IReadOnlyList<AnimationStateData> states,
        IReadOnlyList<AnimationTransitionData> transitions)
    {
        var sArr = new JsonArray();
        foreach (var s in states)
        {
            var so = new JsonObject { ["name"] = s.Name };
            if (s.Kind == AnimationStateKind.Clip)
            {
                so["clip"] = s.Clip;
            }
            else if (s.Kind == AnimationStateKind.Blend1D)
            {
                so["blendType"] = "1d";
                so["param"] = s.Param;
            }
            else
            {
                so["blendType"] = "2d";
                so["paramX"] = s.ParamX;
                so["paramY"] = s.ParamY;
            }

            if (s.Speed != 1f) so["speed"] = ValueCodec.ShortestF32(s.Speed);
            if (s.Mode != AnimationStateMode.Loop) so["mode"] = s.Mode.ToWireName();

            if (s.Kind != AnimationStateKind.Clip)
            {
                var cArr = new JsonArray();
                foreach (var c in s.Children)
                {
                    var co = new JsonObject { ["clip"] = c.Clip };
                    if (s.Kind == AnimationStateKind.Blend1D)
                    {
                        co["threshold"] = ValueCodec.ShortestF32(c.Threshold);
                    }
                    else
                    {
                        co["x"] = ValueCodec.ShortestF32(c.X);
                        co["y"] = ValueCodec.ShortestF32(c.Y);
                    }
                    if (c.Speed != 1f) co["speed"] = ValueCodec.ShortestF32(c.Speed);
                    cArr.Add((JsonNode?)co);
                }
                so["children"] = cArr;
            }
            sArr.Add((JsonNode?)so);
        }
        doc["states"] = sArr;

        if (transitions.Count > 0)
        {
            var tArr = new JsonArray();
            foreach (var t in transitions)
            {
                var to = new JsonObject
                {
                    ["from"] = t.From,
                    ["to"] = t.To,
                };
                if (t.Duration != 0f) to["duration"] = ValueCodec.ShortestF32(t.Duration);
                if (t.ExitTime.HasValue) to["exitTime"] = ValueCodec.ShortestF32(t.ExitTime.Value);
                if (t.Conditions.Count > 0)
                {
                    var cArr = new JsonArray();
                    foreach (var c in t.Conditions)
                    {
                        var co = new JsonObject
                        {
                            ["param"] = c.Param,
                            ["op"] = c.Op.ToWireName(),
                        };
                        if (c.Op != AnimationConditionOp.Set)
                            co["value"] = ValueCodec.ShortestF32(c.Value);
                        cArr.Add((JsonNode?)co);
                    }
                    to["conditions"] = cArr;
                }
                tArr.Add((JsonNode?)to);
            }
            doc["transitions"] = tArr;
        }
    }

    public static string ToToml(AnimationGraphData graph) =>
        TomlEmitter.Emit(ToJson(graph), GraphTomlSchema);

    public static AnimationGraph Resolve(AnimationGraphData data, Func<string, uint> loadClip)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(loadClip);

        var paramIdx = new Dictionary<string, int>(data.Parameters.Count, StringComparer.Ordinal);
        for (var i = 0; i < data.Parameters.Count; i++) paramIdx[data.Parameters[i].Name] = i;

        var deps = new List<string>();
        var depSeen = new HashSet<string>(StringComparer.Ordinal);
        uint LoadRef(string clipRef)
        {
            if (depSeen.Add(clipRef)) deps.Add(clipRef);
            return loadClip(clipRef);
        }

        var (defaultIdx, states, transitions) = ResolveStatesAndTransitions(
            data.DefaultState, data.States, data.Transitions, data.Parameters, paramIdx, LoadRef);

        List<AnimationGraphLayer>? overlayLayers = null;
        if (data.Layers.Count > 0)
        {
            overlayLayers = new List<AnimationGraphLayer>(data.Layers.Count);
            foreach (var layer in data.Layers)
            {
                var (lDefIdx, lStates, lTransitions) = ResolveStatesAndTransitions(
                    layer.DefaultState, layer.States, layer.Transitions, data.Parameters, paramIdx, LoadRef);
                var wpIdx = !string.IsNullOrEmpty(layer.WeightParam) ? paramIdx[layer.WeightParam] : -1;
                var mask = layer.Mask is { IsEmpty: false } ? new AnimationGraphMask(layer.Mask) : null;
                overlayLayers.Add(new AnimationGraphLayer(
                    layer.Name, layer.BlendMode, layer.Weight, wpIdx, mask, lDefIdx, lStates, lTransitions));
            }
        }

        return new AnimationGraph(data, defaultIdx, states, transitions, deps, overlayLayers);
    }

    private static (int DefaultIdx, List<AnimationGraphState> States, List<AnimationGraphTransition> Transitions) ResolveStatesAndTransitions(
        string defaultState,
        IReadOnlyList<AnimationStateData> stateData,
        IReadOnlyList<AnimationTransitionData> transitionData,
        IReadOnlyList<AnimationParameterData> parameters,
        Dictionary<string, int> paramIdx,
        Func<string, uint> loadRef)
    {
        var stateIdx = new Dictionary<string, int>(stateData.Count, StringComparer.Ordinal);
        for (var i = 0; i < stateData.Count; i++) stateIdx[stateData[i].Name] = i;

        var states = new List<AnimationGraphState>(stateData.Count);
        foreach (var s in stateData)
        {
            if (s.Kind == AnimationStateKind.Clip)
            {
                var h = loadRef(s.Clip!);
                states.Add(new AnimationGraphState(
                    s.Name, s.Kind, s.Clip, h, s.Speed, s.Mode,
                    ParamIndex: -1, ParamXIndex: -1, ParamYIndex: -1,
                    Children: [], Sorted1DOrder: []));
            }
            else
            {
                var children = new List<AnimationBlendChild>(s.Children.Count);
                foreach (var c in s.Children)
                {
                    var h = loadRef(c.Clip);
                    children.Add(new AnimationBlendChild(c.Clip, h, c.Threshold, c.X, c.Y, c.Speed));
                }

                var sorted = Array.Empty<int>();
                if (s.Kind == AnimationStateKind.Blend1D)
                {
                    sorted = new int[children.Count];
                    for (var i = 0; i < sorted.Length; i++) sorted[i] = i;
                    Array.Sort(sorted, (a, b) =>
                    {
                        var cmp = children[a].Threshold.CompareTo(children[b].Threshold);
                        return cmp != 0 ? cmp : a.CompareTo(b);
                    });
                }

                states.Add(new AnimationGraphState(
                    s.Name, s.Kind, ClipRef: null, ClipHandle: 0u, s.Speed, s.Mode,
                    ParamIndex: s.Kind == AnimationStateKind.Blend1D ? paramIdx[s.Param!] : -1,
                    ParamXIndex: s.Kind == AnimationStateKind.Blend2D ? paramIdx[s.ParamX!] : -1,
                    ParamYIndex: s.Kind == AnimationStateKind.Blend2D ? paramIdx[s.ParamY!] : -1,
                    Children: children,
                    Sorted1DOrder: sorted));
            }
        }

        var transitions = new List<AnimationGraphTransition>(transitionData.Count);
        foreach (var t in transitionData)
        {
            var fromIndex = string.Equals(t.From, "*", StringComparison.Ordinal) ? -1 : stateIdx[t.From];
            var toIndex = stateIdx[t.To];
            var conds = new List<AnimationGraphCondition>(t.Conditions.Count);
            foreach (var c in t.Conditions)
            {
                var pIndex = paramIdx[c.Param];
                conds.Add(new AnimationGraphCondition(pIndex, parameters[pIndex].Type, c.Op, c.Value));
            }
            transitions.Add(new AnimationGraphTransition(fromIndex, toIndex, t.Duration, t.ExitTime, conds));
        }

        return (stateIdx[defaultState], states, transitions);
    }

    public static AssetKindDefinition GraphKind { get; } = AssetKindDefinition.DefineSync<AnimationGraph>(
        KindId,
        static (source, ctx) =>
        {
            var data = FromToml(Encoding.UTF8.GetString(source), ctx.Path);
            return Resolve(data, ctx.Load);
        },
        extensions: [AssetSuffixes.AnimGraph],
        look: new AssetLook("Animation Graph", "animation", "animation"),
        author: static (json, _) => Encoding.UTF8.GetBytes(ToToml(FromJson(json as JsonObject ?? new JsonObject()))),
        describe: static graph => ToJson(graph.Data),
        dependencies: static graph => graph.Dependencies);

    private static List<AnimationBlendChildData> ParseBlendChildren(JsonNode? node, bool is2D, string path, string stateName)
    {
        if (node is not JsonArray arr || arr.Count == 0)
            throw new FormatException($"\"{path}\" BlendTree state \"{stateName}\" must define at least one child.");
        var result = new List<AnimationBlendChildData>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject co)
                throw new FormatException($"\"{path}\" BlendTree child in \"{stateName}\" must be a table.");
            var clipRaw = JsonSchemaValidator.TryGetString(co["clip"], out var cr) ? cr : null;
            var clipRef = NormalizeClipRef(clipRaw, path);
            var speed = 1f;
            if (co.TryGetPropertyValue("speed", out var sn) && sn is not null)
                speed = ParseFiniteFloat(sn, path, $"state \"{stateName}\" child speed");
            if (!is2D)
            {
                var threshold = ParseFiniteFloat(co["threshold"], path, $"state \"{stateName}\" child threshold");
                result.Add(new AnimationBlendChildData(clipRef, Threshold: threshold, Speed: speed));
            }
            else
            {
                var x = ParseFiniteFloat(co["x"], path, $"state \"{stateName}\" child x");
                var y = ParseFiniteFloat(co["y"], path, $"state \"{stateName}\" child y");
                result.Add(new AnimationBlendChildData(clipRef, X: x, Y: y, Speed: speed));
            }
        }
        return result;
    }

    private static float ParseFiniteFloat(JsonNode? node, string path, string fieldLabel)
    {
        if (!JsonSchemaValidator.TryGetDouble(node, out var d))
            throw new FormatException($"\"{path}\" {fieldLabel} must be a finite number.");
        var f = (float)d;
        if (!float.IsFinite(f))
            throw new FormatException($"\"{path}\" {fieldLabel} must be a finite number.");
        return f;
    }

    private static float ParseParameterValue(JsonNode? node, AnimationParameterType type, string path, string fieldLabel)
    {
        if (type is AnimationParameterType.Bool or AnimationParameterType.Trigger &&
            JsonSchemaValidator.TryGetBool(node, out var b))
        {
            return b ? 1f : 0f;
        }
        var f = ParseFiniteFloat(node, path, fieldLabel);
        return type == AnimationParameterType.Float ? f : (f != 0f ? 1f : 0f);
    }
}

/// <summary>Deterministic state machine and BlendTree evaluator driving <c>icicle.AnimationPlayer</c>.</summary>
public static class AnimationGraphRuntime
{
    internal readonly record struct DesiredSlot(uint ClipHandle, float Weight, float Speed, uint PlayerMode);

    internal static SystemDefinition CreateEnsureLayersSystem() => SystemDefinition.Define(
        AnimationPlugin.EnsureLayersSystemId,
        on: CoreSchedules.First,
        after: [AssetStore.ApplySystemId, SceneCodec.SpawnSceneInstancesSystemId, AnimationPlugin.EndInvalidPreviewSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["controllers"] = SystemParam.Query(
                [QueryTerm.Read(AnimationComponents.AnimationController)],
                new QueryFilter(Without: [AnimationComponents.AnimationLayers])),
            ["assets"] = SystemParam.Res(AssetStore.Resource),
            ["commands"] = SystemParam.Commands(),
        },
        run: static ctx =>
        {
            var assets = ctx.Resource<AssetStore>("assets");
            var cmds = ctx.Commands;
            ctx.Query("controllers").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AnimationComponents.AnimationController, out var cCol)) return;
                var entities = chunk.Entities;
                for (var row = from; row < to; row++)
                {
                    var ctrl = cCol.Get<AnimationControllerData>(row);
                    if (ctrl.Graph == 0u) continue;
                    var graph = assets.GetData<AnimationGraph>(ctrl.Graph);
                    if (graph is { OverlayLayers.Count: > 0 })
                        cmds.Insert(entities[row], AnimationComponents.AnimationLayers.Init());
                }
            });
        });

    internal static SystemDefinition CreateControllerSystem() => SystemDefinition.Define(
        AnimationPlugin.ControllerSystemId,
        on: CoreSchedules.PostUpdate,
        @in: [AnimationPlugin.AnimationSetId],
        after: [AnimationPlugin.BindSystemId],
        before: [AnimationPlugin.AdvanceSystemId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["controllers"] = SystemParam.Query([
                QueryTerm.Write(AnimationComponents.AnimationController),
                QueryTerm.Write(AnimationComponents.AnimationPlayer),
            ]),
            ["layers"] = SystemParam.Query([QueryTerm.Write(AnimationComponents.AnimationLayers)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
            ["assets"] = SystemParam.Res(AssetStore.Resource),
        },
        run: static ctx =>
        {
            var dt = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[0]);
            var assets = ctx.Resource<AssetStore>("assets");
            var layersQuery = ctx.Query("layers");

            ctx.Query("controllers").ForEachChunk((chunk, from, to) =>
            {
                if (!chunk.TryGetColumn(AnimationComponents.AnimationController, out var cCol) ||
                    !chunk.TryGetColumn(AnimationComponents.AnimationPlayer, out var pCol))
                    return;

                var entities = chunk.Entities;
                var lLoc = new RowLocation();
                Span<float> p = stackalloc float[AnimationGraphCodec.MaxParameters];
                Span<DesiredSlot> desired = stackalloc DesiredSlot[AnimationComponents.PlayerSlots];

                for (var row = from; row < to; row++)
                {
                    var ctrl = cCol.Get<AnimationControllerData>(row);
                    if (ctrl.Enabled == 0u || ctrl.Graph == 0u) continue;

                    var graph = assets.GetData<AnimationGraph>(ctrl.Graph);
                    if (graph is null || graph.States.Count == 0) continue;

                    p[0] = ctrl.Param0; p[1] = ctrl.Param1; p[2] = ctrl.Param2; p[3] = ctrl.Param3;
                    p[4] = ctrl.Param4; p[5] = ctrl.Param5; p[6] = ctrl.Param6; p[7] = ctrl.Param7;

                    if (ctrl.StateIndex < 0 || ctrl.StateIndex >= graph.States.Count)
                    {
                        for (var i = 0; i < graph.Parameters.Count; i++)
                        {
                            if (p[i] == 0f) p[i] = graph.Parameters[i].DefaultValue;
                        }
                    }

                    var consumedTriggers = 0u;

                    var stateIdx = ctrl.StateIndex;
                    var nextStateIdx = ctrl.NextStateIndex;
                    var stateTime = ctrl.StateTime;
                    var transTime = ctrl.TransitionTime;
                    var transDur = ctrl.TransitionDuration;
                    var desiredCount = StepStateMachine(
                        graph.States,
                        graph.Transitions,
                        graph.DefaultStateIndex,
                        assets,
                        p,
                        dt,
                        ref stateIdx,
                        ref nextStateIdx,
                        ref stateTime,
                        ref transTime,
                        ref transDur,
                        ref consumedTriggers,
                        desired,
                        out var resetTimesOnSwitch);

                    var player = pCol.Get<AnimationPlayerData>(row);
                    var nextPlayer = ReconcilePlayer(player, desired[..desiredCount], resetTimesOnSwitch);
                    pCol.Set(row, in nextPlayer);

                    if (layersQuery.Locate(entities[row], ref lLoc) &&
                        lLoc.Chunk is not null &&
                        lLoc.Chunk.TryGetColumn(AnimationComponents.AnimationLayers, out var lCol))
                    {
                        StepOverlayLayers(graph, assets, p, dt, lCol.Words, lCol.Floats, lLoc.Row * lCol.StrideWords, ref consumedTriggers);
                    }

                    if (consumedTriggers != 0u)
                    {
                        for (var i = 0; i < AnimationGraphCodec.MaxParameters; i++)
                        {
                            if ((consumedTriggers & (1u << i)) != 0u) p[i] = 0f;
                        }
                    }

                    var next = new AnimationControllerData(
                        ctrl.Graph,
                        ctrl.Enabled,
                        stateIdx,
                        nextStateIdx,
                        stateTime,
                        transTime,
                        transDur,
                        p[0], p[1], p[2], p[3], p[4], p[5], p[6], p[7]);
                    cCol.Set(row, in next);
                }
            });
        });

    private static int StepStateMachine(
        IReadOnlyList<AnimationGraphState> states,
        IReadOnlyList<AnimationGraphTransition> transitions,
        int defaultStateIndex,
        AssetStore assets,
        ReadOnlySpan<float> p,
        float dt,
        ref int stateIdx,
        ref int nextStateIdx,
        ref float stateTime,
        ref float transTime,
        ref float transDur,
        ref uint consumedTriggers,
        Span<DesiredSlot> desired,
        out bool resetTimesOnSwitch)
    {
        resetTimesOnSwitch = false;
        var stateTimeAlreadyAdvanced = false;

        if (stateIdx < 0 || stateIdx >= states.Count)
        {
            stateIdx = defaultStateIndex;
            nextStateIdx = -1;
            stateTime = 0f;
            transTime = 0f;
            transDur = 0f;
        }

        if (nextStateIdx >= states.Count)
        {
            nextStateIdx = -1;
            transTime = 0f;
            transDur = 0f;
        }

        if (nextStateIdx < 0)
        {
            var curState = states[stateIdx];
            var (hasDuration, stateDuration) = ComputeStateDuration(curState, p, assets);
            var matched = FindMatchingTransition(transitions, stateIdx, stateTime, hasDuration, stateDuration, p);
            if (matched is not null)
            {
                CollectConsumedTriggers(matched, ref consumedTriggers);
                if (matched.Duration <= 0f)
                {
                    stateIdx = matched.ToIndex;
                    stateTime = 0f;
                    transTime = 0f;
                    transDur = 0f;
                    resetTimesOnSwitch = true;
                }
                else
                {
                    nextStateIdx = matched.ToIndex;
                    transDur = matched.Duration;
                    transTime = dt;
                    if (transTime >= transDur)
                    {
                        var destEffSpeed = ComputeEffectiveSpeed(states[nextStateIdx], p);
                        stateIdx = nextStateIdx;
                        nextStateIdx = -1;
                        stateTime = transTime * destEffSpeed;
                        transTime = 0f;
                        transDur = 0f;
                        resetTimesOnSwitch = true;
                        stateTimeAlreadyAdvanced = true;
                    }
                }
            }
        }
        else
        {
            transTime += dt;
            if (transTime >= transDur)
            {
                var destEffSpeed = ComputeEffectiveSpeed(states[nextStateIdx], p);
                stateIdx = nextStateIdx;
                nextStateIdx = -1;
                stateTime = transTime * destEffSpeed;
                transTime = 0f;
                transDur = 0f;
                stateTimeAlreadyAdvanced = true;
            }
        }

        int desiredCount;
        if (nextStateIdx < 0)
        {
            desiredCount = EvaluateState(states[stateIdx], p, maxSlots: AnimationComponents.PlayerSlots, scale: 1f, desired);
            if (!stateTimeAlreadyAdvanced)
            {
                var effSpeed = ComputeEffectiveSpeed(states[stateIdx], p);
                stateTime += effSpeed * dt;
            }
        }
        else
        {
            var alpha = transDur > 0f ? Math.Clamp(transTime / transDur, 0f, 1f) : 1f;
            var fromState = states[stateIdx];
            var toState = states[nextStateIdx];
            ComputeTransitionBudgets(fromState, toState, out var fromBudget, out var toBudget);

            Span<DesiredSlot> fromSlots = stackalloc DesiredSlot[AnimationComponents.PlayerSlots];
            Span<DesiredSlot> toSlots = stackalloc DesiredSlot[AnimationComponents.PlayerSlots];
            var fromCount = EvaluateState(fromState, p, fromBudget, 1f - alpha, fromSlots);
            var toCount = EvaluateState(toState, p, toBudget, alpha, toSlots);
            desiredCount = MergeDesiredSlots(fromSlots[..fromCount], toSlots[..toCount], desired);

            var srcEffSpeed = ComputeEffectiveSpeed(fromState, p);
            stateTime += srcEffSpeed * dt;
        }
        return desiredCount;
    }

    private static void StepOverlayLayers(
        AnimationGraph graph,
        AssetStore assets,
        ReadOnlySpan<float> p,
        float dt,
        Span<uint> words,
        Span<float> floats,
        int baseW,
        ref uint consumedTriggers)
    {
        Span<DesiredSlot> desired = stackalloc DesiredSlot[AnimationComponents.OverlaySlotsPerLayer];
        Span<uint> prevClips = stackalloc uint[AnimationComponents.OverlaySlotsPerLayer];
        Span<float> prevTimes = stackalloc float[AnimationComponents.OverlaySlotsPerLayer];

        var layerCount = Math.Min(graph.OverlayLayers.Count, AnimationComponents.MaxOverlayLayers);
        for (var l = 0; l < AnimationComponents.MaxOverlayLayers; l++)
        {
            var slotStart = l * AnimationComponents.OverlaySlotsPerLayer;
            if (l >= layerCount)
            {
                words[baseW + AnimationComponents.AlStateIndexOff + l] =
                    unchecked((uint)-1) ^ AnimationComponents.AlStateIndexMask[l];
                words[baseW + AnimationComponents.AlNextStateIndexOff + l] =
                    unchecked((uint)-1) ^ AnimationComponents.AlNextStateIndexMask[l];
                words[baseW + AnimationComponents.AlStateTimeOff + l] = 0u;
                words[baseW + AnimationComponents.AlTransTimeOff + l] = 0u;
                words[baseW + AnimationComponents.AlTransDurOff + l] = 0u;
                words[baseW + AnimationComponents.AlLayerWeightOff + l] =
                    FieldSchema.FloatToCanonicalBits(0f) ^ AnimationComponents.AlLayerWeightMask[l];
                for (var s = 0; s < AnimationComponents.OverlaySlotsPerLayer; s++)
                {
                    words[baseW + AnimationComponents.AlClipOff + slotStart + s] = 0u;
                    words[baseW + AnimationComponents.AlTimeOff + slotStart + s] = 0u;
                    words[baseW + AnimationComponents.AlWeightOff + slotStart + s] = 0u;
                }
                continue;
            }

            var layerDef = graph.OverlayLayers[l];
            var stateIdx = unchecked((int)(words[baseW + AnimationComponents.AlStateIndexOff + l] ^ AnimationComponents.AlStateIndexMask[l]));
            var nextStateIdx = unchecked((int)(words[baseW + AnimationComponents.AlNextStateIndexOff + l] ^ AnimationComponents.AlNextStateIndexMask[l]));
            var stateTime = floats[baseW + AnimationComponents.AlStateTimeOff + l];
            var transTime = floats[baseW + AnimationComponents.AlTransTimeOff + l];
            var transDur = floats[baseW + AnimationComponents.AlTransDurOff + l];

            var desiredCount = StepStateMachine(
                layerDef.States,
                layerDef.Transitions,
                layerDef.DefaultStateIndex,
                assets,
                p,
                dt,
                ref stateIdx,
                ref nextStateIdx,
                ref stateTime,
                ref transTime,
                ref transDur,
                ref consumedTriggers,
                desired,
                out var resetTimes);

            words[baseW + AnimationComponents.AlStateIndexOff + l] =
                unchecked((uint)stateIdx) ^ AnimationComponents.AlStateIndexMask[l];
            words[baseW + AnimationComponents.AlNextStateIndexOff + l] =
                unchecked((uint)nextStateIdx) ^ AnimationComponents.AlNextStateIndexMask[l];
            words[baseW + AnimationComponents.AlStateTimeOff + l] = FieldSchema.FloatToCanonicalBits(stateTime);
            words[baseW + AnimationComponents.AlTransTimeOff + l] = FieldSchema.FloatToCanonicalBits(transTime);
            words[baseW + AnimationComponents.AlTransDurOff + l] = FieldSchema.FloatToCanonicalBits(transDur);

            var rawLw = layerDef.WeightParamIndex >= 0
                ? p[layerDef.WeightParamIndex]
                : layerDef.Weight;
            var lw = float.IsFinite(rawLw) ? Math.Clamp(rawLw, 0f, 1f) : 0f;
            words[baseW + AnimationComponents.AlLayerWeightOff + l] =
                FieldSchema.FloatToCanonicalBits(lw) ^ AnimationComponents.AlLayerWeightMask[l];
            words[baseW + AnimationComponents.AlBlendModeOff + l] = (uint)layerDef.BlendMode;

            for (var s = 0; s < AnimationComponents.OverlaySlotsPerLayer; s++)
            {
                prevClips[s] = words[baseW + AnimationComponents.AlClipOff + slotStart + s];
                prevTimes[s] = floats[baseW + AnimationComponents.AlTimeOff + slotStart + s];
            }

            for (var s = 0; s < AnimationComponents.OverlaySlotsPerLayer; s++)
            {
                var idx = slotStart + s;
                if (s < desiredCount)
                {
                    var d = desired[s];
                    var time = 0f;
                    if (!resetTimes)
                    {
                        for (var prevIdx = 0; prevIdx < AnimationComponents.OverlaySlotsPerLayer; prevIdx++)
                        {
                            if (prevClips[prevIdx] == d.ClipHandle)
                            {
                                time = prevTimes[prevIdx];
                                break;
                            }
                        }
                    }
                    words[baseW + AnimationComponents.AlClipOff + idx] = d.ClipHandle;
                    words[baseW + AnimationComponents.AlTimeOff + idx] = FieldSchema.FloatToCanonicalBits(time);
                    words[baseW + AnimationComponents.AlSpeedOff + idx] =
                        FieldSchema.FloatToCanonicalBits(d.Speed) ^ AnimationComponents.AlSpeedMask[idx];
                    words[baseW + AnimationComponents.AlWeightOff + idx] = FieldSchema.FloatToCanonicalBits(d.Weight);
                    words[baseW + AnimationComponents.AlModeOff + idx] = d.PlayerMode;
                }
                else
                {
                    words[baseW + AnimationComponents.AlClipOff + idx] = 0u;
                    words[baseW + AnimationComponents.AlTimeOff + idx] = 0u;
                    words[baseW + AnimationComponents.AlSpeedOff + idx] =
                        FieldSchema.FloatToCanonicalBits(1f) ^ AnimationComponents.AlSpeedMask[idx];
                    words[baseW + AnimationComponents.AlWeightOff + idx] = 0u;
                    words[baseW + AnimationComponents.AlModeOff + idx] = 0u;
                }
            }
        }
    }

    private static AnimationGraphTransition? FindMatchingTransition(
        IReadOnlyList<AnimationGraphTransition> transitions,
        int currentState,
        float stateTime,
        bool hasDuration,
        float duration,
        ReadOnlySpan<float> p)
    {
        for (var pass = 0; pass < 2; pass++)
        {
            var matchFrom = pass == 0 ? currentState : -1;
            for (var i = 0; i < transitions.Count; i++)
            {
                var t = transitions[i];
                if (t.FromIndex != matchFrom) continue;
                if (pass == 1 && t.ToIndex == currentState) continue;

                if (t.ExitTime.HasValue)
                {
                    var req = t.ExitTime.Value;
                    if (req > 0f)
                    {
                        if (!hasDuration) continue;
                        var normalized = duration > 0f ? stateTime / duration : 1f;
                        if (normalized + 1e-6f < req) continue;
                    }
                }

                if (ConditionsMatch(t.Conditions, p))
                    return t;
            }
        }
        return null;
    }

    private static bool ConditionsMatch(IReadOnlyList<AnimationGraphCondition> conditions, ReadOnlySpan<float> p)
    {
        for (var i = 0; i < conditions.Count; i++)
        {
            var c = conditions[i];
            var val = p[c.ParamIndex];
            var ok = c.Op switch
            {
                AnimationConditionOp.Eq => c.ParamType == AnimationParameterType.Float
                    ? MathF.Abs(val - c.Value) <= 1e-6f
                    : (val != 0f) == (c.Value != 0f),
                AnimationConditionOp.Neq => c.ParamType == AnimationParameterType.Float
                    ? MathF.Abs(val - c.Value) > 1e-6f
                    : (val != 0f) != (c.Value != 0f),
                AnimationConditionOp.Gt => val > c.Value,
                AnimationConditionOp.Gte => val >= c.Value,
                AnimationConditionOp.Lt => val < c.Value,
                AnimationConditionOp.Lte => val <= c.Value,
                AnimationConditionOp.Set => val != 0f,
                _ => false,
            };
            if (!ok) return false;
        }
        return true;
    }

    private static void CollectConsumedTriggers(AnimationGraphTransition transition, ref uint consumedTriggers)
    {
        for (var i = 0; i < transition.Conditions.Count; i++)
        {
            var c = transition.Conditions[i];
            if (c.ParamType == AnimationParameterType.Trigger)
                consumedTriggers |= 1u << c.ParamIndex;
        }
    }

    private static uint PlayerModeOf(AnimationStateMode mode) =>
        mode == AnimationStateMode.Loop ? 0u : 1u;

    internal static int EvaluateState(
        AnimationGraphState state,
        ReadOnlySpan<float> p,
        int maxSlots,
        float scale,
        Span<DesiredSlot> output)
    {
        if (maxSlots <= 0 || scale <= 0f) return 0;
        var mode = PlayerModeOf(state.Mode);
        if (state.Kind == AnimationStateKind.Clip)
        {
            if (state.ClipHandle == 0u) return 0;
            output[0] = new DesiredSlot(state.ClipHandle, scale, state.Speed, mode);
            return 1;
        }
        if (state.Kind == AnimationStateKind.Blend1D)
            return EvaluateBlend1D(state, p[state.ParamIndex], maxSlots, scale, mode, output);
        return EvaluateBlend2D(state, p[state.ParamXIndex], p[state.ParamYIndex], maxSlots, scale, mode, output);
    }

    private static int EvaluateBlend1D(
        AnimationGraphState state,
        float paramValue,
        int maxSlots,
        float scale,
        uint mode,
        Span<DesiredSlot> output)
    {
        var order = state.Sorted1DOrder;
        var children = state.Children;
        if (order.Length == 0) return 0;

        var first = children[order[0]];
        if (order.Length == 1 || paramValue <= first.Threshold)
        {
            output[0] = new DesiredSlot(first.ClipHandle, scale, state.Speed * first.Speed, mode);
            return 1;
        }

        var last = children[order[^1]];
        if (paramValue >= last.Threshold)
        {
            output[0] = new DesiredSlot(last.ClipHandle, scale, state.Speed * last.Speed, mode);
            return 1;
        }

        for (var i = 0; i < order.Length - 1; i++)
        {
            var lo = children[order[i]];
            var hi = children[order[i + 1]];
            if (paramValue > hi.Threshold) continue;

            var span = hi.Threshold - lo.Threshold;
            var t = span > 1e-6f ? Math.Clamp((paramValue - lo.Threshold) / span, 0f, 1f) : 0f;
            if (t <= 1e-6f)
            {
                output[0] = new DesiredSlot(lo.ClipHandle, scale, state.Speed * lo.Speed, mode);
                return 1;
            }
            if (t >= 1f - 1e-6f || maxSlots == 1)
            {
                var pick = t >= 0.5f ? hi : lo;
                output[0] = new DesiredSlot(pick.ClipHandle, scale, state.Speed * pick.Speed, mode);
                return 1;
            }

            var w0 = (1f - t) * scale;
            var w1 = t * scale;
            var s0 = state.Speed * lo.Speed;
            var s1 = state.Speed * hi.Speed;
            if (lo.ClipHandle == hi.ClipHandle)
            {
                var wSum = w0 + w1;
                var blendedSpeed = wSum > 0f ? (s0 * w0 + s1 * w1) / wSum : s0;
                output[0] = new DesiredSlot(lo.ClipHandle, wSum, blendedSpeed, mode);
                return 1;
            }

            output[0] = new DesiredSlot(lo.ClipHandle, w0, s0, mode);
            output[1] = new DesiredSlot(hi.ClipHandle, w1, s1, mode);
            return 2;
        }

        output[0] = new DesiredSlot(last.ClipHandle, scale, state.Speed * last.Speed, mode);
        return 1;
    }

    private static int EvaluateBlend2D(
        AnimationGraphState state,
        float px,
        float py,
        int maxSlots,
        float scale,
        uint mode,
        Span<DesiredSlot> output)
    {
        var children = state.Children;
        var n = children.Count;
        if (n == 0) return 0;
        if (n == 1)
        {
            var only = children[0];
            output[0] = new DesiredSlot(only.ClipHandle, scale, state.Speed * only.Speed, mode);
            return 1;
        }

        var k = Math.Min(maxSlots, Math.Min(n, AnimationComponents.PlayerSlots));
        Span<int> topIdx = stackalloc int[AnimationComponents.PlayerSlots];
        Span<double> topW = stackalloc double[AnimationComponents.PlayerSlots];
        var topCount = 0;

        for (var i = 0; i < n; i++)
        {
            var c = children[i];
            var dx = (double)px - c.X;
            var dy = (double)py - c.Y;
            var distSq = dx * dx + dy * dy;
            if (distSq <= 1e-12)
            {
                output[0] = new DesiredSlot(c.ClipHandle, scale, state.Speed * c.Speed, mode);
                return 1;
            }

            var w = 1.0 / distSq;
            var insertAt = topCount;
            while (insertAt > 0 && w > topW[insertAt - 1])
            {
                if (insertAt < k)
                {
                    topIdx[insertAt] = topIdx[insertAt - 1];
                    topW[insertAt] = topW[insertAt - 1];
                }
                insertAt--;
            }
            if (insertAt < k)
            {
                topIdx[insertAt] = i;
                topW[insertAt] = w;
                if (topCount < k) topCount++;
            }
        }

        var sum = 0.0;
        for (var i = 0; i < topCount; i++) sum += topW[i];
        if (sum <= 0.0) return 0;

        var invSum = scale / sum;
        var outCount = 0;
        for (var i = 0; i < topCount; i++)
        {
            var c = children[topIdx[i]];
            var w = (float)(topW[i] * invSum);
            var sp = state.Speed * c.Speed;
            var existing = -1;
            for (var j = 0; j < outCount; j++)
            {
                if (output[j].ClipHandle == c.ClipHandle)
                {
                    existing = j;
                    break;
                }
            }
            if (existing >= 0)
            {
                var prev = output[existing];
                var newW = prev.Weight + w;
                var blendedSpeed = newW > 0f ? (prev.Speed * prev.Weight + sp * w) / newW : prev.Speed;
                output[existing] = new DesiredSlot(c.ClipHandle, newW, blendedSpeed, mode);
            }
            else
            {
                output[outCount++] = new DesiredSlot(c.ClipHandle, w, sp, mode);
            }
        }
        return outCount;
    }

    private static (bool HasDuration, float Duration) ComputeStateDuration(
        AnimationGraphState state,
        ReadOnlySpan<float> p,
        AssetStore assets)
    {
        Span<DesiredSlot> slots = stackalloc DesiredSlot[AnimationComponents.PlayerSlots];
        var count = EvaluateState(state, p, AnimationComponents.PlayerSlots, 1f, slots);
        if (count == 0) return (false, 0f);
        var weightedDur = 0f;
        var weightSum = 0f;
        for (var i = 0; i < count; i++)
        {
            var clip = assets.GetData<AnimationClip>(slots[i].ClipHandle);
            if (clip is null) return (false, 0f);
            weightedDur += clip.Duration * slots[i].Weight;
            weightSum += slots[i].Weight;
        }
        return (true, weightSum > 0f ? weightedDur / weightSum : 0f);
    }

    private static float ComputeEffectiveSpeed(AnimationGraphState state, ReadOnlySpan<float> p)
    {
        Span<DesiredSlot> slots = stackalloc DesiredSlot[AnimationComponents.PlayerSlots];
        var count = EvaluateState(state, p, AnimationComponents.PlayerSlots, 1f, slots);
        if (count == 0) return MathF.Abs(state.Speed);
        var weighted = 0f;
        var weightSum = 0f;
        for (var i = 0; i < count; i++)
        {
            weighted += MathF.Abs(slots[i].Speed) * slots[i].Weight;
            weightSum += slots[i].Weight;
        }
        return weightSum > 0f ? weighted / weightSum : MathF.Abs(state.Speed);
    }

    private static void ComputeTransitionBudgets(
        AnimationGraphState fromState,
        AnimationGraphState toState,
        out int fromBudget,
        out int toBudget)
    {
        var fromNeed = fromState.Kind == AnimationStateKind.Clip ? 1 : Math.Min(fromState.Children.Count, AnimationComponents.PlayerSlots);
        var toNeed = toState.Kind == AnimationStateKind.Clip ? 1 : Math.Min(toState.Children.Count, AnimationComponents.PlayerSlots);
        if (fromNeed + toNeed <= AnimationComponents.PlayerSlots)
        {
            fromBudget = fromNeed;
            toBudget = toNeed;
        }
        else if (toNeed == 1)
        {
            fromBudget = AnimationComponents.PlayerSlots - 1;
            toBudget = 1;
        }
        else if (fromNeed == 1)
        {
            fromBudget = 1;
            toBudget = AnimationComponents.PlayerSlots - 1;
        }
        else
        {
            fromBudget = 2;
            toBudget = 2;
        }
    }

    private static int MergeDesiredSlots(
        ReadOnlySpan<DesiredSlot> fromSlots,
        ReadOnlySpan<DesiredSlot> toSlots,
        Span<DesiredSlot> output)
    {
        var count = 0;
        static void AddOrMerge(DesiredSlot s, Span<DesiredSlot> dst, ref int n)
        {
            if (s.ClipHandle == 0u || !(s.Weight > 0f) || !float.IsFinite(s.Weight)) return;
            for (var i = 0; i < n; i++)
            {
                if (dst[i].ClipHandle == s.ClipHandle)
                {
                    var newW = dst[i].Weight + s.Weight;
                    var keepNew = s.Weight > dst[i].Weight;
                    var speed = newW > 0f
                        ? (dst[i].Speed * dst[i].Weight + s.Speed * s.Weight) / newW
                        : dst[i].Speed;
                    dst[i] = new DesiredSlot(
                        s.ClipHandle,
                        newW,
                        speed,
                        keepNew ? s.PlayerMode : dst[i].PlayerMode);
                    return;
                }
            }
            if (n < dst.Length) dst[n++] = s;
        }

        for (var i = 0; i < fromSlots.Length; i++) AddOrMerge(fromSlots[i], output, ref count);
        for (var i = 0; i < toSlots.Length; i++) AddOrMerge(toSlots[i], output, ref count);
        return count;
    }

    private static AnimationPlayerData ReconcilePlayer(
        in AnimationPlayerData prev,
        ReadOnlySpan<DesiredSlot> desired,
        bool resetTimes)
    {
        Span<uint> prevClips = [prev.Clip0, prev.Clip1, prev.Clip2, prev.Clip3];
        Span<float> prevTimes = [prev.Time.X, prev.Time.Y, prev.Time.Z, prev.Time.W];

        Span<uint> clips = stackalloc uint[4];
        Span<float> times = stackalloc float[4];
        Span<float> speeds = [1f, 1f, 1f, 1f];
        Span<float> weights = stackalloc float[4];
        Span<uint> modes = stackalloc uint[4];

        var outCount = 0;
        for (var i = 0; i < desired.Length; i++)
        {
            var d = desired[i];
            if (d.ClipHandle == 0u || !(d.Weight > 0f) || !float.IsFinite(d.Weight)) continue;

            var existing = -1;
            for (var j = 0; j < outCount; j++)
            {
                if (clips[j] == d.ClipHandle)
                {
                    existing = j;
                    break;
                }
            }

            if (existing >= 0)
            {
                var prevW = weights[existing];
                var newW = prevW + d.Weight;
                speeds[existing] = newW > 0f ? (speeds[existing] * prevW + d.Speed * d.Weight) / newW : speeds[existing];
                weights[existing] = newW;
                if (d.Weight > prevW) modes[existing] = d.PlayerMode;
                continue;
            }

            if (outCount >= 4) break;
            clips[outCount] = d.ClipHandle;
            speeds[outCount] = d.Speed;
            weights[outCount] = d.Weight;
            modes[outCount] = d.PlayerMode;

            var time = 0f;
            if (!resetTimes)
            {
                for (var prevIdx = 0; prevIdx < 4; prevIdx++)
                {
                    if (prevClips[prevIdx] == d.ClipHandle)
                    {
                        time = prevTimes[prevIdx];
                        break;
                    }
                }
            }
            times[outCount] = time;
            outCount++;
        }

        return new AnimationPlayerData(
            clips[0], clips[1], clips[2], clips[3],
            new Vector4(times[0], times[1], times[2], times[3]),
            new Vector4(speeds[0], speeds[1], speeds[2], speeds[3]),
            new Vector4(weights[0], weights[1], weights[2], weights[3]),
            Vector4.Zero,
            modes[0], modes[1], modes[2], modes[3]);
    }

    private static JsonObject EntityRefSchema => new()
    {
        ["anyOf"] = new JsonArray(
            new JsonObject { ["type"] = "integer", ["minimum"] = 0 },
            new JsonObject { ["type"] = "string" }),
    };

    private static JsonObject ParamValueSchema => new()
    {
        ["anyOf"] = new JsonArray(
            new JsonObject { ["type"] = "number" },
            new JsonObject { ["type"] = "boolean" }),
    };

    public static InspectionMethodDefinition ControllerSetParamMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.controller_set_param",
        "Sets a named float, bool, or trigger parameter on an Entity's icicle.AnimationController.",
        InspectionEffect.Write,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject>
            {
                ["entity"] = EntityRefSchema,
                ["name"] = JsonSchemaValidator.StringSchema(),
                ["value"] = ParamValueSchema,
            },
            required: ["entity", "name"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var e = ValueCodec.ResolveEntity(world, p["entity"], "entity");
            if (!world.TryGet(e, AnimationComponents.AnimationController, out var ctrl))
                throw new IcicleError(IcicleErrorCodes.UnknownName, $"Entity {e.Raw} has no icicle.AnimationController.");
            if (ctrl.Graph == 0u)
                throw new IcicleError(IcicleErrorCodes.BadState, $"Entity {e.Raw} AnimationController has no graph assigned.");
            var graph = ctx.App.Assets.GetData<AnimationGraph>(ctrl.Graph)
                ?? throw new IcicleError(IcicleErrorCodes.BadState, $"Animation Graph on Entity {e.Raw} is not ready.");

            var paramName = p["name"]!.GetValue<string>();
            if (!graph.TryGetParameterIndex(paramName, out var paramIdx))
                throw IcicleError.InvalidParams("name", $"unknown parameter \"{paramName}\"");

            var paramDef = graph.Parameters[paramIdx];
            var hasValue = p.TryGetPropertyValue("value", out var valueNode) && valueNode is not null;
            float written;
            if (paramDef.Type == AnimationParameterType.Float)
            {
                if (!hasValue || !JsonSchemaValidator.TryGetDouble(valueNode, out var d))
                    throw IcicleError.InvalidParams("value", $"float parameter \"{paramName}\" requires a finite number");
                var f = (float)d;
                if (!float.IsFinite(f))
                    throw IcicleError.InvalidParams("value", $"float parameter \"{paramName}\" requires a finite number");
                written = f;
            }
            else if (paramDef.Type == AnimationParameterType.Bool)
            {
                if (!hasValue)
                    throw IcicleError.InvalidParams("value", $"bool parameter \"{paramName}\" requires a boolean or number");
                if (JsonSchemaValidator.TryGetBool(valueNode, out var b)) written = b ? 1f : 0f;
                else if (JsonSchemaValidator.TryGetDouble(valueNode, out var d) && double.IsFinite(d)) written = d != 0.0 ? 1f : 0f;
                else throw IcicleError.InvalidParams("value", $"bool parameter \"{paramName}\" requires a boolean or number");
            }
            else
            {
                if (!hasValue) written = 1f;
                else if (JsonSchemaValidator.TryGetBool(valueNode, out var b)) written = b ? 1f : 0f;
                else if (JsonSchemaValidator.TryGetDouble(valueNode, out var d) && double.IsFinite(d)) written = d != 0.0 ? 1f : 0f;
                else throw IcicleError.InvalidParams("value", $"trigger parameter \"{paramName}\" requires a boolean or number");
            }

            if (ctrl.StateIndex < 0 || ctrl.StateIndex >= graph.States.Count)
            {
                ctrl = ctrl with { StateIndex = graph.DefaultStateIndex, NextStateIndex = -1 };
                for (var i = 0; i < graph.Parameters.Count; i++)
                {
                    if (ctrl.GetParam(i) == 0f) ctrl = ctrl.WithParam(i, graph.Parameters[i].DefaultValue);
                }
            }

            var updated = ctrl.WithParam(paramIdx, written);
            world.Insert(e, AnimationComponents.AnimationController.Init(updated));

            return new JsonObject
            {
                ["entity"] = e.Raw,
                ["name"] = paramName,
                ["type"] = paramDef.Type.ToWireName(),
                ["value"] = paramDef.Type == AnimationParameterType.Float
                    ? JsonValue.Create((double)written)
                    : JsonValue.Create(written != 0f),
            };
        });

    public static InspectionMethodDefinition ControllerStateMethod { get; } = InspectionMethodDefinition.DefineSync(
        "animation.controller_state",
        "Inspects the resolved active state, transition progress, and named parameters of an Entity's icicle.AnimationController.",
        InspectionEffect.Read,
        JsonSchemaValidator.ObjectSchema(
            new Dictionary<string, JsonObject> { ["entity"] = EntityRefSchema },
            required: ["entity"]),
        JsonSchemaValidator.OpenObjectSchema(),
        static (p, ctx) =>
        {
            var world = ctx.App.World;
            var e = ValueCodec.ResolveEntity(world, p["entity"], "entity");
            if (!world.TryGet(e, AnimationComponents.AnimationController, out var ctrl))
                throw new IcicleError(IcicleErrorCodes.UnknownName, $"Entity {e.Raw} has no icicle.AnimationController.");

            var graphRef = ctrl.Graph == 0u ? null : ctx.App.Assets.GetInfo(ctrl.Graph)?.Ref;
            var graph = ctrl.Graph == 0u ? null : ctx.App.Assets.GetData<AnimationGraph>(ctrl.Graph);

            string? stateName = null;
            string? nextStateName = null;
            var paramObj = new JsonObject();
            if (graph is not null)
            {
                var effIdx = ctrl.StateIndex >= 0 && ctrl.StateIndex < graph.States.Count
                    ? ctrl.StateIndex
                    : graph.DefaultStateIndex;
                stateName = graph.States[effIdx].Name;
                if (ctrl.NextStateIndex >= 0 && ctrl.NextStateIndex < graph.States.Count)
                    nextStateName = graph.States[ctrl.NextStateIndex].Name;

                for (var i = 0; i < graph.Parameters.Count; i++)
                {
                    var pd = graph.Parameters[i];
                    var rawVal = ctrl.StateIndex < 0 && ctrl.GetParam(i) == 0f ? pd.DefaultValue : ctrl.GetParam(i);
                    paramObj[pd.Name] = pd.Type == AnimationParameterType.Float
                        ? JsonValue.Create((double)rawVal)
                        : JsonValue.Create(rawVal != 0f);
                }
            }

            var transitioning = ctrl.NextStateIndex >= 0 && nextStateName is not null;
            var progress = transitioning && ctrl.TransitionDuration > 0f
                ? Math.Clamp((double)ctrl.TransitionTime / ctrl.TransitionDuration, 0.0, 1.0)
                : 0.0;

            var result = new JsonObject
            {
                ["entity"] = e.Raw,
                ["graph"] = graphRef is not null ? JsonValue.Create(graphRef) : null,
                ["ready"] = graph is not null,
                ["enabled"] = ctrl.Enabled != 0u,
                ["state"] = stateName is not null ? JsonValue.Create(stateName) : null,
                ["stateIndex"] = ctrl.StateIndex,
                ["stateTime"] = (double)ctrl.StateTime,
                ["nextState"] = nextStateName is not null ? JsonValue.Create(nextStateName) : null,
                ["nextStateIndex"] = ctrl.NextStateIndex,
                ["transitioning"] = transitioning,
                ["transitionTime"] = (double)ctrl.TransitionTime,
                ["transitionDuration"] = (double)ctrl.TransitionDuration,
                ["transitionProgress"] = progress,
                ["parameters"] = paramObj,
            };

            if (graph is { OverlayLayers.Count: > 0 })
            {
                var layerRec = world.Get(e, AnimationComponents.AnimationLayers);
                var lStates = layerRec is not null ? AnimationCodec.ToIntArray(layerRec["stateIndex"]!) : null;
                var lNextStates = layerRec is not null ? AnimationCodec.ToIntArray(layerRec["nextStateIndex"]!) : null;
                var lStateTimes = layerRec is not null ? AnimationCodec.ToFloatArray(layerRec["stateTime"]!) : null;
                var lTransTimes = layerRec is not null ? AnimationCodec.ToFloatArray(layerRec["transitionTime"]!) : null;
                var lTransDurs = layerRec is not null ? AnimationCodec.ToFloatArray(layerRec["transitionDuration"]!) : null;
                var lWeights = layerRec is not null ? AnimationCodec.ToFloatArray(layerRec["layerWeight"]!) : null;
                var lModes = layerRec is not null ? AnimationCodec.ToStringArray(layerRec["blendMode"]!) : null;

                var layersArr = new JsonArray();
                for (var l = 0; l < graph.OverlayLayers.Count; l++)
                {
                    var lDef = graph.OverlayLayers[l];
                    var sIdx = lStates is not null ? lStates[l] : -1;
                    var nsIdx = lNextStates is not null ? lNextStates[l] : -1;
                    var effSIdx = sIdx >= 0 && sIdx < lDef.States.Count ? sIdx : lDef.DefaultStateIndex;
                    var lStateName = lDef.States[effSIdx].Name;
                    var lNextName = nsIdx >= 0 && nsIdx < lDef.States.Count ? lDef.States[nsIdx].Name : null;
                    var lTrans = nsIdx >= 0 && lNextName is not null;
                    var lTransT = lTransTimes is not null ? lTransTimes[l] : 0f;
                    var lTransD = lTransDurs is not null ? lTransDurs[l] : 0f;
                    var lProg = lTrans && lTransD > 0f ? Math.Clamp((double)lTransT / lTransD, 0.0, 1.0) : 0.0;
                    var lWeight = lWeights is not null
                        ? lWeights[l]
                        : (lDef.WeightParamIndex >= 0
                            ? Math.Clamp(ctrl.StateIndex < 0 && ctrl.GetParam(lDef.WeightParamIndex) == 0f
                                ? graph.Parameters[lDef.WeightParamIndex].DefaultValue
                                : ctrl.GetParam(lDef.WeightParamIndex), 0f, 1f)
                            : lDef.Weight);
                    var lBlendMode = lModes is not null ? lModes[l] : lDef.BlendMode.ToWireName();

                    layersArr.Add((JsonNode?)new JsonObject
                    {
                        ["index"] = l,
                        ["name"] = lDef.Name,
                        ["blendMode"] = lBlendMode,
                        ["weight"] = (double)lWeight,
                        ["state"] = lStateName,
                        ["stateIndex"] = sIdx,
                        ["stateTime"] = (double)(lStateTimes is not null ? lStateTimes[l] : 0f),
                        ["nextState"] = lNextName is not null ? JsonValue.Create(lNextName) : null,
                        ["nextStateIndex"] = nsIdx,
                        ["transitioning"] = lTrans,
                        ["transitionTime"] = (double)lTransT,
                        ["transitionDuration"] = (double)lTransD,
                        ["transitionProgress"] = lProg,
                    });
                }
                result["layers"] = layersArr;
            }

            return result;
        });
}
