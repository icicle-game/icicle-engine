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

/// <summary>
/// A part of a Shading Model that costs nothing where it is not used: it is compiled, as <c>@if(&lt;model&gt;_&lt;name&gt;)</c>, only for materials
/// that give one of <paramref name="UsedBy"/> another value than its default.
/// </summary>
public sealed record ShadingModelPart(string Name, params string[] UsedBy)
{
    /// <summary>The part of a model that shows the picture behind the surface: its blended materials are drawn with the function <c>transmission</c>.</summary>
    public const string Transmission = "transmission";
}

/// <summary>Input options for <see cref="ShadingModelDefinition.Define"/>.</summary>
public sealed record ShadingModelOptions
{
    /// <summary>The name that materials give as <c>shadingModel</c>, such as <c>star.metal</c>.</summary>
    public required string Id { get; init; }
    public int Version { get; init; } = 1;
    /// <summary>
    /// The library and the module in it that has <c>Surface</c> and the functions <c>surface</c>, <c>direct</c>, <c>indirect</c> and <c>resolve</c>.
    /// <c>resolve</c> returns the color and the alpha apart: what draws blended surfaces multiplies the one by the other, for every model.
    /// </summary>
    public required ShadingModelShader Shader { get; init; }
    /// <summary>What a material of the model can set, in the order the Inspector shows it. The shader reads it in snake case.</summary>
    public required IReadOnlyList<KeyValuePair<string, MaterialField>> Schema { get; init; }
    public IReadOnlyList<string>? Switches { get; init; }
    public IReadOnlyList<ShadingModelPart>? Parts { get; init; }
    /// <summary>The functions the module has that not every model needs, such as <c>coverage</c> for cut-out edges or <c>decal</c> to be painted on by decals.</summary>
    public IReadOnlyList<string>? Functions { get; init; }
    public Func<string, IReadOnlyDictionary<string, JsonNode?>, bool>? Participates { get; init; }
    public Func<IReadOnlyDictionary<string, JsonNode?>, OutlineReach>? OutlineReach { get; init; }
    /// <summary>
    /// How many meters the function <c>deform</c> may move a vertex of a material with these params. A material for which it is 0 is drawn without
    /// <c>deform</c>. Virtual shadow maps never move with it, so that they need not be drawn again in every frame.
    /// </summary>
    public Func<IReadOnlyDictionary<string, JsonNode?>, float>? DeformReach { get; init; }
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
    public ShadingModelShader Shader { get; }
    public IReadOnlyList<KeyValuePair<string, MaterialField>> Schema { get; }
    public IReadOnlyDictionary<string, MaterialField> SchemaByName { get; }
    public IReadOnlyList<string> Switches { get; }
    public IReadOnlyList<ShadingModelPart> Parts { get; }
    public IReadOnlyList<string> Functions { get; }
    public Func<string, IReadOnlyDictionary<string, JsonNode?>, bool>? Participates { get; }
    public Func<IReadOnlyDictionary<string, JsonNode?>, OutlineReach>? OutlineReach { get; }
    public Func<IReadOnlyDictionary<string, JsonNode?>, float>? DeformReach { get; }
    public Func<IReadOnlyDictionary<string, JsonNode?>, GiSurfaceMaterial?>? GiSurface { get; }
    public MaterialLayout Layout { get; }
    public ShaderLibrary ParamsLibrary { get; }

    public IRegistryKind Kind => RegistryKind;

    private ShadingModelDefinition(ShadingModelOptions options, MaterialLayout layout, ShaderLibrary paramsLibrary)
    {
        Id = options.Id;
        Version = options.Version;
        Shader = options.Shader;
        Schema = [.. options.Schema];
        var byName = new Dictionary<string, MaterialField>(Schema.Count, StringComparer.Ordinal);
        foreach (var (k, v) in Schema) byName[k] = v;
        SchemaByName = byName;
        Switches = options.Switches is null ? [] : [.. options.Switches];
        Parts = options.Parts is null ? [] : [.. options.Parts];
        Functions = options.Functions is null ? [] : [.. options.Functions];
        Participates = options.Participates;
        OutlineReach = options.OutlineReach;
        DeformReach = options.DeformReach;
        GiSurface = options.GiSurface;
        Layout = layout;
        ParamsLibrary = paramsLibrary;
    }

    /// <summary>The function that moves vertices, and what the shaders of a material that uses it are compiled with.</summary>
    internal const string Deform = "deform";
    internal const string DeformCondition = "icicle_deform";

    /// <summary>The function that says what a body shows of the picture behind it, and what the shaders of a model that has it are compiled with.</summary>
    internal const string Through = "through";
    internal const string ThroughCondition = "icicle_through";

    /// <summary>What the shaders of a model that asks where the camera is are compiled with.</summary>
    internal const string EyeCondition = "icicle_eye";

    // An import under a condition of its own does not count.
    [GeneratedRegex(@"^import icicle::shading::(\{[^}]*\beye\b|eye\b)", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex ImportsEyeRegex();

    private bool AsksForEye => _asksForEye ??= Shader.Library.Modules.Values.Any(static source => ImportsEyeRegex().IsMatch(source));

    private bool? _asksForEye;

    /// <summary>Whether the shader of the model asks for the time, so that a surface may change while nothing else does.</summary>
    internal bool AsksForTime => _asksForTime ??= Shader.Library.Modules.Values.Any(static source => source.Contains("icicle::frame", StringComparison.Ordinal));

    private bool? _asksForTime;

    public bool HasFunction(string name)
    {
        for (var i = 0; i < Functions.Count; i++)
        {
            if (Functions[i] == name) return true;
        }
        return false;
    }

    /// <summary>What the shaders of <paramref name="material"/> are compiled with: the switches that are on in it, the parts it uses, and <see cref="Deform"/> if it moves vertices.</summary>
    public string[] CompiledWith(MaterialData material)
    {
        if (Switches.Count + Parts.Count == 0 && DeformReach is null) return [];
        bool Uses(ShadingModelPart part) =>
            part.UsedBy.Any(name => material.Params.TryGetValue(name, out var value) && !MaterialCodec.JsonEquals(value, SchemaByName[name].DefaultValue()));
        string[] moves = DeformReach?.Invoke(material.Params) > 0f ? [Deform] : [];
        return [.. Switches.Where(sw => material.Switches.TryGetValue(sw, out var on) && on), .. Parts.Where(Uses).Select(static part => part.Name), .. moves];
    }

    /// <summary>The link conditions of the model's shaders compiled with what <see cref="CompiledWith"/> says.</summary>
    public IEnumerable<KeyValuePair<string, bool>> ConditionsOf(IReadOnlyList<string>? active)
    {
        var model = MaterialSchema.SnakeCase(Id);
        var moves = active is not null && active.Contains(Deform, StringComparer.Ordinal);
        return Switches.Concat(Parts.Select(static part => part.Name))
            .Select(name => KeyValuePair.Create($"{model}_{MaterialSchema.SnakeCase(name)}", active is not null && active.Contains(name, StringComparer.Ordinal)))
            .Append(KeyValuePair.Create(DeformCondition, moves))
            .Append(KeyValuePair.Create(EyeCondition, moves || AsksForEye))
            .Append(KeyValuePair.Create(ThroughCondition, HasFunction(Through)));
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
    public static ShadingModelDefinition Define(ShadingModelOptions options)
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

        foreach (var part in options.Parts ?? [])
        {
            if (options.Switches?.Contains(part.Name, StringComparer.Ordinal) == true)
                throw new InvalidOperationException($"\"{part.Name}\" is both a switch and a part of {options.Id}.");
            foreach (var param in part.UsedBy)
            {
                if (!options.Schema.Any(field => field.Key == param))
                    throw new InvalidOperationException($"Part \"{part.Name}\" of {options.Id} is used by \"{param}\", which is not one of its params.");
            }
        }

        if (options.Switches?.Contains(Deform, StringComparer.Ordinal) == true || options.Parts?.Any(static part => part.Name == Deform) == true)
            throw new InvalidOperationException($"{options.Id} has a switch or a part named \"{Deform}\", which is the name of a function.");
        if ((options.Functions?.Contains(Deform, StringComparer.Ordinal) == true) != (options.DeformReach is not null))
            throw new InvalidOperationException($"{options.Id} needs both the function \"{Deform}\" and {nameof(options.DeformReach)}, which says how far it moves vertices, or neither.");
        if (options.Functions?.Contains(Through, StringComparer.Ordinal) == true && options.Parts?.Any(static part => part.Name == ShadingModelPart.Transmission) != true)
            throw new InvalidOperationException($"{options.Id} has the function \"{Through}\" but no part \"{ShadingModelPart.Transmission}\", so nothing would call it.");

        var layout = MaterialLayout.Compute(options.Schema);
        var paramsLib = MaterialSchema.BuildParamsLibrary(options.Id, options.Schema, layout);
        return new ShadingModelDefinition(options, layout, paramsLib);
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
        return problems.Count > 0 ? string.Join("; ", problems) : null;
    }
}
