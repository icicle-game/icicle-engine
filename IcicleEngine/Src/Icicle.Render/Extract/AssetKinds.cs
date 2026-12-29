using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Features;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.Particles;
using Icicle.Render.Pools;
using Icicle.Render.Textures;

namespace Icicle.Render.Extract;

/// <summary>Core render asset kinds: <c>icicle.mesh</c> (v4), <c>icicle.texture</c>, and <c>icicle.material</c>.</summary>
public static class RenderAssets
{
    public const string MaterialSuffix = AssetSuffixes.Material;

    public static IReadOnlyList<ShadingModelDefinition> ShadingModelsOf(IRegistry registry)
    {
        var entries = registry.GetEntries(ShadingModelDefinition.RegistryKind);
        var list = new List<ShadingModelDefinition>(entries.Count);
        foreach (var e in entries)
        {
            if (e.Enabled) list.Add(e.Value);
        }
        return list;
    }

    public static AssetKindDefinition Mesh { get; } = AssetKindDefinition.DefineSync<BakedMesh>(
        "icicle.mesh",
        decode: static (bytes, ctx) =>
        {
            var mesh = BakedMeshCodec.Decode(bytes);
            foreach (var s in mesh.BakedSections)
            {
                if (!string.IsNullOrEmpty(s.Material)) ctx.Load(s.Material);
            }
            return mesh;
        },
        look: new AssetLook("Mesh", "mesh", "mesh"),
        bakedVersion: 4,
        describe: static mesh =>
        {
            var obj = new JsonObject();
            if (mesh.MorphTargets is not null)
            {
                var arr = new JsonArray();
                foreach (var mt in mesh.MorphTargets)
                    arr.Add((JsonNode?)new JsonObject { ["name"] = mt.Name, ["weight"] = mt.Weight });
                obj["morphTargets"] = arr;
            }
            return obj;
        },
        encode: static mesh => BakedMeshCodec.Encode(mesh));

    public static AssetKindDefinition Texture { get; } = AssetKindDefinition.DefineSync<BakedTexture>(
        "icicle.texture",
        decode: static (bytes, _) => BakedTextureCodec.Decode(bytes),
        look: new AssetLook("Texture", "texture", "texture"),
        bakedVersion: 2,
        describe: static tex => new JsonObject { ["width"] = tex.SourceSize.Width, ["height"] = tex.SourceSize.Height },
        encode: static tex => BakedTextureCodec.Encode(tex));

    public static AssetKindDefinition EnvMap { get; } = AssetKindDefinition.DefineSync<BakedEnvMap>(
        "icicle.envMap",
        decode: static (bytes, _) => BakedEnvMapCodec.Decode(bytes),
        look: new AssetLook("Environment", "texture", "texture"),
        bakedVersion: 1,
        encode: static env => BakedEnvMapCodec.Encode(env));

    public static AssetKindDefinition ColorLut { get; } = AssetKindDefinition.DefineSync<ColorLut>(
        "icicle.colorLut",
        decode: static (bytes, _) => Features.ColorLut.Decode(bytes),
        look: new AssetLook("Color LUT", "texture", "texture"),
        bakedVersion: 1,
        describe: static lut => new JsonObject { ["size"] = lut.Size },
        encode: static lut => lut.Encode());

    public static AssetKindDefinition Material { get; } = AssetKindDefinition.DefineSync<MaterialData>(
        "icicle.material",
        decode: static (bytes, ctx) =>
        {
            var models = ShadingModelsOf(ctx.Registry);
            var text = AssetId.WithoutAssetId(Encoding.UTF8.GetString(bytes));
            JsonNode? parsed = text.TrimStart().StartsWith('{')
                ? JsonNode.Parse(text)
                : TomlCodec.Parse(text);
            var material = MaterialCodec.Read(parsed, models);
            var model = models.FirstOrDefault(m => m.Id == material.ShadingModel);
            if (model is null) return material;

            var unevaluated = new List<string>();
            foreach (var (name, field) in model.Schema)
            {
                material.Params.TryGetValue(name, out var val);
                if (field.IsTexture && val is JsonValue jv && jv.TryGetValue<string>(out var r) &&
                    r.StartsWith("icicle.texture:", StringComparison.Ordinal))
                {
                    ctx.Load(r);
                }
                if (field.JsonSchema["x-icicle"] is JsonObject meta &&
                    meta["evaluated"] is JsonValue ev && ev.TryGetValue<bool>(out var isEval) && !isEval)
                {
                    var def = field.DefaultValue();
                    if (!JsonNode.DeepEquals(val, def)) unevaluated.Add($"params.{name}");
                }
            }
            if (unevaluated.Count > 0)
            {
                ctx.Warn($"{model.Id}@{model.Version} does not evaluate {string.Join(", ", unevaluated)} yet; they are kept but change nothing.");
            }
            return material;
        },
        extensions: [MaterialSuffix],
        look: new AssetLook("Material", "material", "material"),
        inline: static (mat, reg) => MaterialCodec.Write(mat, ShadingModelsOf(reg)),
        author: static (json, reg) =>
        {
            var obj = json as JsonObject ?? new JsonObject();
            var smRef = obj["shadingModel"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var id = smRef?.Split('@')[0];
            var model = id is not null ? ShadingModelsOf(reg).FirstOrDefault(m => m.Id == id) : null;
            var schema = model is not null ? MaterialCodec.JsonSchemaOf(model) : null;
            return Encoding.UTF8.GetBytes(TomlCodec.Emit(obj, schema));
        });

    public static AssetKindDefinition Vfx { get; } = AssetKindDefinition.DefineSync<VfxEffect>(
        "icicle.vfx",
        decode: static (bytes, ctx) =>
        {
            var effect = VfxAsset.ParseToml(Encoding.UTF8.GetString(bytes));
            foreach (var em in effect.Emitters)
            {
                if (em.Render.Texture is { } t && t.StartsWith("icicle.texture:", StringComparison.Ordinal))
                    ctx.Load(t);
                if (em.Render.Mesh is { } m && m.StartsWith("icicle.mesh:", StringComparison.Ordinal))
                    ctx.Load(m);
            }
            return effect;
        },
        extensions: [VfxAsset.Suffix],
        look: new AssetLook("VFX Effect", "vfx", "vfx"),
        inline: static (effect, _) => VfxAsset.Write(effect),
        describe: static effect => VfxAsset.Write(effect),
        author: static (json, _) => Encoding.UTF8.GetBytes(VfxAsset.EmitToml(VfxAsset.Read(json))));
}

public static class RenderAssetsPlugin
{
    public static PluginDefinition Plugin { get; } = new(
        "icicle.renderAssets",
        register:
        [
            RenderAssets.Mesh,
            RenderAssets.Texture,
            RenderAssets.EnvMap,
            RenderAssets.ColorLut,
            RenderAssets.Material,
            RenderAssets.Vfx,
            Thumbnailers.TextureThumbnailer,
            Thumbnailers.EnvMapThumbnailer,
            BuiltInShadingModels.Pbr,
            BuiltInShadingModels.Unlit,
        ]);
}
