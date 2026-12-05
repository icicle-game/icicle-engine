using Icicle.Core;

namespace Icicle.Render.Materials;

/// <summary>A Material Pass that draws materials partitioned by Draw Bucket (e.g. prepass, shadow, opaque, outline).</summary>
public sealed record MaterialPass : IIdentified, IRegistrable
{
    public static readonly RegistryKind<MaterialPass> RegistryKind = new("icicle.materialPass", [Verb.Add]);

    public required string Id { get; init; }
    public IReadOnlyList<string>? Requires { get; init; }
    public bool PositionOnly { get; init; }

    public void Apply(IAppBuilder app) => app.Add(RegistryKind, this);
}

/// <summary>Structured key of the Draw Bucket a material belongs to inside a <see cref="MaterialPass"/>.</summary>
public sealed record DrawBucketSpec(
    string Key,
    string PassId,
    string ModelId,
    bool PositionOnly,
    IReadOnlyList<string> Switches,
    AlphaMode AlphaMode,
    bool DoubleSided)
{
    /// <summary>Computes the Draw Bucket spec for (<paramref name="pass"/>, <paramref name="model"/>, <paramref name="material"/>), or null if excluded.</summary>
    public static DrawBucketSpec? Of(MaterialPass pass, ShadingModelDefinition model, MaterialData material)
    {
        if (pass.Requires is not null)
        {
            for (var i = 0; i < pass.Requires.Count; i++)
            {
                if (!model.HasFunction(pass.Requires[i])) return null;
            }
        }
        if (model.Participates is not null && !model.Participates(pass.Id, material.Params))
            return null;

        var alphaMode = material.RenderState.AlphaMode;
        var doubleSided = material.RenderState.DoubleSided;
        var alphaStr = alphaMode.ToWireName();
        var rsKey = doubleSided ? $"{alphaStr},doubleSided" : alphaStr;
        var posOnly = pass.PositionOnly && alphaMode == AlphaMode.Opaque && !model.HasFunction("deform");
        var modelId = posOnly ? "icicle.positionOnly" : model.Id;

        string[] switches;
        if (posOnly || model.Switches.Count == 0)
        {
            switches = [];
        }
        else
        {
            var active = new List<string>(model.Switches.Count);
            foreach (var sw in model.Switches)
            {
                if (material.Switches.TryGetValue(sw, out var enabled) && enabled) active.Add(sw);
            }
            switches = [.. active];
        }

        var program = switches.Length == 0 ? modelId : $"{modelId}+{string.Join("+", switches)}";
        return new DrawBucketSpec(
            $"{pass.Id}/{program}/{rsKey}",
            pass.Id,
            modelId,
            posOnly,
            switches,
            alphaMode,
            doubleSided);
    }
}
