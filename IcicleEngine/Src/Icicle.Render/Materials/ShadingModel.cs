using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Render.Gi;
using Icicle.Render.Shaders;

namespace Icicle.Render.Materials;

/// <summary>Maximum distance a hull outline extends past its mesh: <c>World</c> in meters, <c>Screen</c> in screen heights.</summary>
public readonly record struct OutlineReach(float World, float Screen);

/// <summary>Reference to the WESL module implementing a Shading Model.</summary>
public readonly record struct ShadingModelShader(ShaderLibrary Library, string Module);

/// <summary>Migrates material params JSON from version <c>v</c> to <c>v + 1</c>.</summary>
public delegate JsonObject MaterialParamsMigration(JsonObject oldParams);

/// <summary>Input options for <see cref="ShadingModelDefinition.Define"/>.</summary>
public sealed record ShadingModelOptions
{
    public required string Id { get; init; }
    public int Version { get; init; } = 1;
    public IReadOnlyDictionary<int, MaterialParamsMigration>? Migrate { get; init; }
    public required ShadingModelShader Shader { get; init; }
    public required IReadOnlyList<KeyValuePair<string, MaterialField>> Schema { get; init; }
    public IReadOnlyList<string>? Switches { get; init; }
    public IReadOnlyList<string>? Functions { get; init; }
    public Func<string, IReadOnlyDictionary<string, JsonNode?>, bool>? Participates { get; init; }
    public Func<IReadOnlyDictionary<string, JsonNode?>, OutlineReach>? OutlineReach { get; init; }
    public Func<IReadOnlyDictionary<string, JsonNode?>, GiSurfaceMaterial?>? GiSurface { get; init; }
}

/// <summary>A registered Shading Model (<c>icicle.shadingModel</c>), supporting <see cref="Verb.Add"/> and <see cref="Verb.Replace"/>.</summary>
public sealed partial class ShadingModelDefinition : IDefinedEntry
{
    public const int MaxSwitchCombinations = 8;

    [GeneratedRegex(@"@(group|binding)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex BindingAttrRegex();

    public static readonly RegistryKind<ShadingModelDefinition> RegistryKind = new(
        "icicle.shadingModel",
        [Verb.Add, Verb.Replace],
        check: m => m.Version >= 1 ? null : $"its version must be a positive integer, not {m.Version}",
        checkReplace: CheckReplacement);

    public string Id { get; }
    public int Version { get; }
    public IReadOnlyDictionary<int, MaterialParamsMigration> Migrate { get; }
    public ShadingModelShader Shader { get; }
    public IReadOnlyList<KeyValuePair<string, MaterialField>> Schema { get; }
    public IReadOnlyDictionary<string, MaterialField> SchemaByName { get; }
    public IReadOnlyList<string> Switches { get; }
    public IReadOnlyList<string> Functions { get; }
    public Func<string, IReadOnlyDictionary<string, JsonNode?>, bool>? Participates { get; }
    public Func<IReadOnlyDictionary<string, JsonNode?>, OutlineReach>? OutlineReach { get; }
    public Func<IReadOnlyDictionary<string, JsonNode?>, GiSurfaceMaterial?>? GiSurface { get; }
    public MaterialLayout Layout { get; }
    public ShaderLibrary ParamsLibrary { get; }
    internal bool IsTrusted { get; }

    public IRegistryKind Kind => RegistryKind;

    private ShadingModelDefinition(ShadingModelOptions options, MaterialLayout layout, ShaderLibrary paramsLibrary, bool trusted)
    {
        Id = options.Id;
        Version = options.Version;
        Migrate = options.Migrate ?? new Dictionary<int, MaterialParamsMigration>();
        Shader = options.Shader;
        Schema = [.. options.Schema];
        var byName = new Dictionary<string, MaterialField>(Schema.Count, StringComparer.Ordinal);
        foreach (var (k, v) in Schema) byName[k] = v;
        SchemaByName = byName;
        Switches = options.Switches is null ? [] : [.. options.Switches];
        Functions = options.Functions is null ? [] : [.. options.Functions];
        Participates = options.Participates;
        OutlineReach = options.OutlineReach;
        GiSurface = options.GiSurface;
        Layout = layout;
        ParamsLibrary = paramsLibrary;
        IsTrusted = trusted;
    }

    public bool HasFunction(string name)
    {
        for (var i = 0; i < Functions.Count; i++)
        {
            if (Functions[i] == name) return true;
        }
        return false;
    }

    public void Apply(IAppBuilder app) => app.Add(RegistryKind, this);

    /// <summary>Throws if the model's WESL module declares <c>@group</c> or <c>@binding</c>.</summary>
    public static void CheckBindings(string id, ShadingModelShader shader)
    {
        var parts = shader.Module.Split("::");
        var rel = parts.Length > 1 ? string.Join("/", parts.Skip(1)) : "lib";
        if (shader.Library.Modules.TryGetValue($"./{rel}.wesl", out var code) && BindingAttrRegex().IsMatch(code))
        {
            throw new InvalidOperationException(
                $"Shading Model {id} declares a binding in {shader.Module}; it may only read its params and textures through icicle_texture.");
        }
    }

    /// <summary>Validates and defines a new <see cref="ShadingModelDefinition"/>.</summary>
    public static ShadingModelDefinition Define(ShadingModelOptions options) =>
        DefineCore(options, trusted: false);

    internal static ShadingModelDefinition DefineBuiltIn(ShadingModelOptions options) =>
        DefineCore(options, trusted: true);

    private static ShadingModelDefinition DefineCore(ShadingModelOptions options, bool trusted)
    {
        ArgumentNullException.ThrowIfNull(options);
        CheckBindings(options.Id, options.Shader);

        var byWgsl = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, _) in options.Schema)
        {
            var snake = MaterialSchema.SnakeCase(name);
            if (byWgsl.TryGetValue(snake, out var other))
            {
                throw new InvalidOperationException(
                    $"Params \"{other}\" and \"{name}\" of {options.Id} both become \"{snake}\" in WGSL.");
            }
            byWgsl[snake] = name;
        }

        var switchCount = options.Switches?.Count ?? 0;
        if (switchCount > 3 || (1 << switchCount) > MaxSwitchCombinations)
        {
            throw new InvalidOperationException(
                $"{options.Id} declares {switchCount} switches, which make {(switchCount < 31 ? 1 << switchCount : int.MaxValue)} combinations; at most {MaxSwitchCombinations} are allowed.");
        }

        var layout = MaterialLayout.Compute(options.Schema);
        var isTrusted = trusted && options.Shader.Library.Trusted;
        var paramsLib = MaterialSchema.BuildParamsLibrary(options.Id, options.Schema, layout, isTrusted);
        return new ShadingModelDefinition(options, layout, paramsLib, isTrusted);
    }

    private static string? CheckReplacement(ShadingModelDefinition old, ShadingModelDefinition next)
    {
        var problems = new List<string>();
        if (next.Version != old.Version)
            problems.Add($"it is version {next.Version}, not {old.Version}");
        foreach (var (name, field) in old.Schema)
        {
            if (!next.SchemaByName.TryGetValue(name, out var repl))
                problems.Add($"it lacks param \"{name}\"");
            else if (repl.WgslType != field.WgslType)
                problems.Add($"param \"{name}\" is {repl.WgslType} instead of {field.WgslType}");
            else if (repl.BaseJsonKey != field.BaseJsonKey)
                problems.Add($"param \"{name}\" changes its enum values");
        }
        foreach (var sw in old.Switches)
        {
            if (!next.Switches.Contains(sw, StringComparer.Ordinal))
                problems.Add($"it lacks switch \"{sw}\"");
        }
        foreach (var fn in old.Functions)
        {
            if (!next.HasFunction(fn))
                problems.Add($"it lacks shading function \"{fn}\"");
        }
        foreach (var from in old.Migrate.Keys)
        {
            if (!next.Migrate.ContainsKey(from))
                problems.Add($"it lacks the params migration from version {from}");
        }
        return problems.Count > 0 ? string.Join("; ", problems) : null;
    }
}
