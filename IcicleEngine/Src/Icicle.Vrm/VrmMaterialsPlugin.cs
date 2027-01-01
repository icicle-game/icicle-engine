using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render;
using Icicle.Render.Materials;

namespace Icicle.Vrm;

/// <summary>
/// VRM Material color and texture transform binds, the latter moving <c>uvScale</c> and <c>uvOffset</c>:
/// once an Expression moves a Material of a VRM root, the root gets an anonymous clone
/// <c>icicle.material:#vrm/&lt;root&gt;/&lt;path&gt;</c> applied through <c>icicle.MaterialOverrides</c>;
/// the clone is released when the root is despawned. In Edit Mode the blend follows
/// <c>icicle.vrm.ExpressionPreview</c> on the derived subtree only.
/// </summary>
public static class VrmMaterialsPlugin
{
    private static readonly Dictionary<string, string> ColorParamMap = new(StringComparer.Ordinal)
    {
        ["color"] = "baseColorFactor",
        ["emissionColor"] = "emissiveFactor",
        ["shadeColor"] = "shadeColorFactor",
        ["matcapColor"] = "matcapFactor",
        ["rimColor"] = "parametricRimColorFactor",
        ["outlineColor"] = "outlineColorFactor",
    };

    private readonly record struct Move(string Material, string Name, float[] Target);
    private readonly record struct Bind(string Material, string Name, float[] Target, float Weight);

    private static readonly ConditionalWeakTable<AssetStore, Dictionary<Entity, Dictionary<uint, uint>>> ClonesOf = new();
    private static readonly ConditionalWeakTable<AssetStore, HashSet<Entity>> PreviewedOf = new();

    private static List<Move> MovesOf(VrmExpression expr)
    {
        var list = new List<Move>(expr.MaterialColorBinds.Count + expr.TextureTransformBinds.Count * 2);
        foreach (var b in expr.MaterialColorBinds)
        {
            if (ColorParamMap.TryGetValue(b.Type, out var paramName))
                list.Add(new Move(b.Material, paramName, b.TargetValue));
        }
        foreach (var b in expr.TextureTransformBinds)
        {
            list.Add(new Move(b.Material, "uvScale", b.Scale));
            list.Add(new Move(b.Material, "uvOffset", b.Offset));
        }
        return list;
    }

    private static float[]? TryToFloatArray(object? raw)
    {
        if (raw is float[] fa) return fa;
        if (raw is double[] da)
        {
            var r = new float[da.Length];
            for (var i = 0; i < da.Length; i++) r[i] = (float)da[i];
            return r;
        }
        if (raw is JsonArray ja)
        {
            var r = new float[ja.Count];
            for (var i = 0; i < ja.Count; i++)
                r[i] = JsonSchemaValidator.TryGetDouble(ja[i], out var d) ? (float)d : 0f;
            return r;
        }
        if (raw is object[] oa)
        {
            var r = new float[oa.Length];
            for (var i = 0; i < oa.Length; i++)
                r[i] = Convert.ToSingle(oa[i], CultureInfo.InvariantCulture);
            return r;
        }
        return null;
    }

    private static MaterialData Blend(MaterialData baseMat, IReadOnlyList<Bind> binds)
    {
        var nextParams = new Dictionary<string, JsonNode?>(baseMat.Params.Count, StringComparer.Ordinal);
        foreach (var (k, v) in baseMat.Params)
            nextParams[k] = v?.DeepClone();

        var accum = new Dictionary<string, float[]>(StringComparer.Ordinal);
        foreach (var bind in binds)
        {
            if (!baseMat.Params.TryGetValue(bind.Name, out var baseNode)) continue;
            var from = TryToFloatArray(baseNode);
            if (from is null) continue;
            if (!accum.TryGetValue(bind.Name, out var cur))
            {
                cur = (float[])from.Clone();
                accum[bind.Name] = cur;
            }
            var len = Math.Min(cur.Length, Math.Min(from.Length, bind.Target.Length));
            for (var i = 0; i < len; i++)
                cur[i] += (bind.Target[i] - from[i]) * bind.Weight;
        }
        foreach (var (k, vec) in accum)
            nextParams[k] = new JsonArray([.. vec.Select(static v => (JsonNode?)JsonValue.Create(v))]);
        return baseMat with { Params = nextParams };
    }

    private static bool MaterialsEqual(MaterialData a, MaterialData b)
    {
        if (a.ShadingModel != b.ShadingModel || a.RenderState != b.RenderState) return false;
        if (a.Switches.Count != b.Switches.Count || a.Params.Count != b.Params.Count) return false;
        foreach (var (k, v) in a.Switches)
        {
            if (!b.Switches.TryGetValue(k, out var bv) || bv != v) return false;
        }
        foreach (var (k, av) in a.Params)
        {
            if (!b.Params.TryGetValue(k, out var bv)) return false;
            var af = TryToFloatArray(av);
            var bf = TryToFloatArray(bv);
            if (af is not null && bf is not null)
            {
                if (af.Length != bf.Length) return false;
                for (var i = 0; i < af.Length; i++)
                {
                    if (BitConverter.SingleToInt32Bits(af[i]) != BitConverter.SingleToInt32Bits(bf[i]))
                        return false;
                }
            }
            else if (!JsonNode.DeepEquals(av, bv))
            {
                return false;
            }
        }
        return true;
    }

    private static Dictionary<Entity, Dictionary<uint, uint>> ClonesIn(AssetStore assets, Func<Entity, bool> isVrm)
    {
        var clones = ClonesOf.GetValue(assets, static _ => []);
        List<Entity>? gone = null;
        foreach (var (root, map) in clones)
        {
            if (isVrm(root)) continue;
            foreach (var clone in map.Values)
            {
                var info = assets.GetInfo(clone);
                if (info is not null) assets.Release(info.Ref);
            }
            (gone ??= []).Add(root);
        }
        if (gone is not null)
        {
            foreach (var r in gone) clones.Remove(r);
        }
        return clones;
    }

    private static void BlendRoot(
        Query renderers,
        Hierarchy hierarchy,
        AssetStore assets,
        Commands commands,
        Dictionary<Entity, Dictionary<uint, uint>> clones,
        Entity root,
        uint vrmHandle,
        float[] input,
        IEnumerable<Entity> fromEntities,
        bool changes)
    {
        if (BlendMaterials(assets, clones, root, vrmHandle, input, makes: true, changes) is not { Count: > 0 } of) return;

        void Visit(Entity e)
        {
            var row = renderers.Get(e);
            if (row is not null)
            {
                var mesh = row.GetField<uint>(MeshRendererComponents.MeshRenderer, "mesh");
                var material = row.GetField<uint>(MeshRendererComponents.MeshRenderer, "material");
                var uses = mesh == 0u ? [] : assets.DependsOn(mesh);
                var swaps = new List<(uint From, uint To)>();
                foreach (var (orig, cloned) in of)
                {
                    if (orig == material || uses.Contains(orig))
                        swaps.Add((orig, cloned));
                }
                if (swaps.Count > 0)
                {
                    var from = new object[MeshRendererComponents.MaxOverrides];
                    var to = new object[MeshRendererComponents.MaxOverrides];
                    for (var i = 0; i < MeshRendererComponents.MaxOverrides; i++)
                    {
                        from[i] = i < swaps.Count ? swaps[i].From : 0u;
                        to[i] = i < swaps.Count ? swaps[i].To : 0u;
                    }
                    var same = false;
                    if (row.Has(MeshRendererComponents.MaterialOverrides))
                    {
                        var curFrom = MaterialOverridePairs.Materials(row.GetField(MeshRendererComponents.MaterialOverrides, "from"));
                        var curTo = MaterialOverridePairs.Materials(row.GetField(MeshRendererComponents.MaterialOverrides, "to"));
                        if (curFrom.Length == MeshRendererComponents.MaxOverrides && curTo.Length == MeshRendererComponents.MaxOverrides)
                        {
                            same = true;
                            for (var i = 0; i < MeshRendererComponents.MaxOverrides; i++)
                            {
                                if (curFrom[i] != (uint)from[i] || curTo[i] != (uint)to[i])
                                {
                                    same = false;
                                    break;
                                }
                            }
                        }
                    }
                    if (!same)
                    {
                        commands.Insert(e, MeshRendererComponents.MaterialOverrides.Init(("from", from), ("to", to)));
                    }
                }
            }
            foreach (var child in hierarchy.Children(e)) Visit(child);
        }

        foreach (var e in fromEntities) Visit(e);
    }

    /// <summary>
    /// Gives a figure a material of its own for each that one of its expressions moves, and has those it has look as the expressions say.
    /// </summary>
    /// <param name="makes">Whether it does the first.</param>
    /// <param name="changes">Whether it does the second.</param>
    /// <returns>Its own materials by those they stand for.</returns>
    private static Dictionary<uint, uint>? BlendMaterials(AssetStore assets, Dictionary<Entity, Dictionary<uint, uint>> clones, Entity root, uint vrmHandle, float[] input, bool makes, bool changes)
    {
        if (vrmHandle == 0u) return null;
        var data = assets.GetData<VrmModelData>(vrmHandle);
        if (data is null) return null;

        var weights = VrmPlugin.EvaluateExpressions(data, input);
        var binds = new Dictionary<string, List<Bind>>(StringComparer.Ordinal);
        var allRefs = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < data.Expressions.Count; i++)
        {
            var moves = MovesOf(data.Expressions[i]);
            var w = i < weights.Length ? weights[i] : 0f;
            foreach (var m in moves)
            {
                allRefs.Add(m.Material);
                if (w == 0f) continue;
                if (!binds.TryGetValue(m.Material, out var list))
                {
                    list = [];
                    binds[m.Material] = list;
                }
                list.Add(new Bind(m.Material, m.Name, m.Target, w));
            }
        }

        if (!clones.TryGetValue(root, out var of)) of = [];
        foreach (var matRef in allRefs)
        {
            var matOpt = assets.Lookup(matRef);
            if (matOpt is not uint material || material == 0u) continue;
            var baseMat = assets.GetData<MaterialData>(material);
            if (baseMat is null) continue;

            var hasBinds = binds.TryGetValue(matRef, out var matBinds);
            var isMade = of.TryGetValue(material, out var clone);
            if (isMade && !changes) continue;
            var next = Blend(baseMat, hasBinds ? matBinds! : []);
            if (!isMade)
            {
                if (!hasBinds || !makes) continue;
                var colon = matRef.IndexOf(':');
                var name = (colon >= 0 ? matRef[(colon + 1)..] : matRef).Replace('#', '/');
                var created = assets.Create($"icicle.material:#vrm/{root.Raw}/{name}", next);
                of[material] = created;
                clones[root] = of;
                continue;
            }

            var now = assets.GetData<MaterialData>(clone);
            if (now is null || MaterialsEqual(now, next)) continue;
            var cloneInfo = assets.GetInfo(clone);
            if (cloneInfo is null) continue;
            assets.Replace(cloneInfo.Ref, next);
        }

        return of;
    }

    public static SystemDefinition MaterialsSystem { get; } = SystemDefinition.Define(
        "icicle.vrm.materials",
        on: CoreSchedules.PostUpdate,
        after: [TransformPlugin.PoseSetId],
        edit: EditPolicy.Skip,
        paramsMap: new()
        {
            ["roots"] = SystemParam.Query([QueryTerm.Read(VrmComponents.Model), QueryTerm.Read(VrmComponents.Expressions)]),
            ["renderers"] = SystemParam.Query([QueryTerm.Read(MeshRendererComponents.MeshRenderer), QueryTerm.Opt(MeshRendererComponents.MaterialOverrides)]),
            ["hierarchy"] = SystemParam.Hierarchy(),
            ["assets"] = SystemParam.ResMut(AssetStore.Resource),
            ["commands"] = SystemParam.Commands(),
        },
        run: ctx =>
        {
            var roots = ctx.Query("roots");
            var renderers = ctx.Query("renderers");
            var assets = ctx.Resource<AssetStore>("assets");
            var clones = ClonesIn(assets, roots.Has);
            roots.ForEach((root, row) =>
            {
                var vrm = row.GetField<uint>(VrmComponents.Model, "vrm");
                var weights = TryToFloatArray(row.GetField(VrmComponents.Expressions, "weights")) ?? [];
                BlendRoot(renderers, ctx.Hierarchy, assets, ctx.Commands, clones, root, vrm, weights, [root], changes: false);
            });
        });

    /// <summary>Changes the materials that <see cref="MaterialsSystem"/> has made. They are only seen, so in a game for several players nobody else has to know when.</summary>
    private static readonly SystemDefinition ShowSystem = SystemDefinition.Define(
        "icicle.vrm.materials.show",
        on: CoreSchedules.PostUpdate,
        after: [TransformPlugin.PoseSetId, MaterialsSystem.Id],
        edit: EditPolicy.Skip,
        local: true,
        paramsMap: new()
        {
            ["roots"] = SystemParam.Query([QueryTerm.Read(VrmComponents.Model), QueryTerm.Read(VrmComponents.Expressions)]),
            ["assets"] = SystemParam.ResMut(AssetStore.Resource),
        },
        run: static ctx =>
        {
            var assets = ctx.Resource<AssetStore>("assets");
            if (!ClonesOf.TryGetValue(assets, out var clones)) return;
            ctx.Query("roots").ForEach((root, row) =>
            {
                if (clones.ContainsKey(root)) BlendMaterials(assets, clones, root, row.GetField<uint>(VrmComponents.Model, "vrm"), TryToFloatArray(row.GetField(VrmComponents.Expressions, "weights")) ?? [], makes: false, changes: true);
            });
        });

    public static SystemDefinition PreviewSystem { get; } = SystemDefinition.Define(
        "icicle.vrm.materials.preview",
        on: CoreSchedules.PostUpdate,
        after: [TransformPlugin.PoseSetId],
        edit: EditPolicy.Run,
        paramsMap: new()
        {
            ["roots"] = SystemParam.Query([QueryTerm.Read(VrmComponents.Model), QueryTerm.Opt(VrmComponents.ExpressionPreview)]),
            ["renderers"] = SystemParam.Query([QueryTerm.Read(MeshRendererComponents.MeshRenderer), QueryTerm.Opt(MeshRendererComponents.MaterialOverrides)]),
            ["hierarchy"] = SystemParam.Hierarchy(),
            ["assets"] = SystemParam.ResMut(AssetStore.Resource),
            ["commands"] = SystemParam.Commands(),
        },
        run: ctx =>
        {
            var roots = ctx.Query("roots");
            var renderers = ctx.Query("renderers");
            var assets = ctx.Resource<AssetStore>("assets");
            var clones = ClonesIn(assets, roots.Has);
            var previewed = PreviewedOf.GetValue(assets, static _ => []);
            previewed.RemoveWhere(r => !roots.Has(r));
            roots.ForEach((root, row) =>
            {
                var hasPreview = row.Has(VrmComponents.ExpressionPreview);
                if (!hasPreview && !previewed.Contains(root)) return;
                var vrm = row.GetField<uint>(VrmComponents.Model, "vrm");
                var weights = hasPreview
                    ? TryToFloatArray(row.GetField(VrmComponents.ExpressionPreview, "weights")) ?? []
                    : [];
                BlendRoot(renderers, ctx.Hierarchy, assets, ctx.Commands, clones, root, vrm, weights, ctx.Hierarchy.Children(root), changes: true);
                if (hasPreview) previewed.Add(root);
                else previewed.Remove(root);
            });
        });

    public static PluginDefinition Plugin { get; } = new(
        "icicle.vrm.materials",
        icon: "avatar",
        requires: [VrmPlugin.Instance, MeshRendererPlugin.Plugin],
        register: [MaterialsSystem, ShowSystem, PreviewSystem]);
}
