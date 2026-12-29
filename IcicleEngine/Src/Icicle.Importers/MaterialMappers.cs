using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Importers;

/// <summary>
/// Built-in <see cref="MaterialMapperDefinition"/> entries translating glTF 2.0 metallic-roughness,
/// <c>KHR_materials_unlit</c>, and VRM 1.0/0.x MToon materials into engine Material JSON.
/// </summary>
public static class MaterialMappers
{
    private static readonly string[] MToonScalarAndColorFields =
    [
        "shadeColorFactor",
        "shadingShiftFactor",
        "shadingToonyFactor",
        "giEqualizationFactor",
        "matcapFactor",
        "parametricRimColorFactor",
        "parametricRimFresnelPowerFactor",
        "parametricRimLiftFactor",
        "rimLightingMixFactor",
        "outlineWidthMode",
        "outlineWidthFactor",
        "outlineColorFactor",
        "outlineLightingMixFactor",
        "uvAnimationScrollXSpeedFactor",
        "uvAnimationScrollYSpeedFactor",
        "uvAnimationRotationSpeedFactor",
    ];

    private static readonly (string Name, string ColorSpace)[] MToonTextureFields =
    [
        ("shadeMultiplyTexture", "srgb"),
        ("shadingShiftTexture", "linear"),
        ("matcapTexture", "srgb"),
        ("rimMultiplyTexture", "srgb"),
        ("outlineWidthMultiplyTexture", "linear"),
        ("uvAnimationMaskTexture", "linear"),
    ];

    // An extension names its params as the Shading Model does. A texture of which only the alpha is read is asked for as the color it
    // usually shares an image with: one Texture then serves both, and alpha is linear either way.
    private static readonly (string Extension, string[] Values, (string Name, string ColorSpace)[] Textures)[] PbrExtensions =
    [
        ("KHR_materials_clearcoat", ["clearcoatFactor", "clearcoatRoughnessFactor"],
            [("clearcoatTexture", "linear"), ("clearcoatRoughnessTexture", "linear"), ("clearcoatNormalTexture", "linear")]),
        ("KHR_materials_sheen", ["sheenColorFactor", "sheenRoughnessFactor"], [("sheenColorTexture", "srgb"), ("sheenRoughnessTexture", "srgb")]),
        ("KHR_materials_anisotropy", ["anisotropyStrength", "anisotropyRotation"], [("anisotropyTexture", "linear")]),
        ("KHR_materials_specular", ["specularFactor", "specularColorFactor"], [("specularTexture", "srgb"), ("specularColorTexture", "srgb")]),
        ("KHR_materials_ior", ["ior"], []),
        ("KHR_materials_transmission", ["transmissionFactor"], [("transmissionTexture", "linear")]),
        ("KHR_materials_volume", ["thicknessFactor", "attenuationDistance", "attenuationColor"], [("thicknessTexture", "linear")]),
    ];

    /// <summary>
    /// Default fallback mapper translating glTF metallic-roughness materials to <c>icicle.pbr@2</c>, with their clear coat, sheen, anisotropy,
    /// specular, IOR, transmission and volume extensions.
    /// </summary>
    public static MaterialMapperDefinition PbrMaterialMapper { get; } = new(
        id: "icicle.gltf.pbr",
        version: 2,
        extension: "",
        map: static (m, ctx) =>
        {
            var pbr = ObjOf(m["pbrMetallicRoughness"]);
            var @params = BaseParams(m, ctx);
            SetIfPresent(@params, "metallicFactor", pbr?["metallicFactor"]);
            SetIfPresent(@params, "roughnessFactor", pbr?["roughnessFactor"]);
            SetStringIfPresent(@params, "metallicRoughnessTexture", ctx.Texture(pbr?["metallicRoughnessTexture"], "linear"));
            SetTexCoordIfOne(@params, "metallicRoughnessTextureTexCoord", pbr?["metallicRoughnessTexture"]);
            SetStringIfPresent(@params, "occlusionTexture", ctx.Texture(m["occlusionTexture"], "linear"));
            SetTexCoordIfOne(@params, "occlusionTextureTexCoord", m["occlusionTexture"]);
            SetIfPresent(@params, "occlusionStrength", ObjOf(m["occlusionTexture"])?["strength"]);
            foreach (var (name, values, textures) in PbrExtensions)
            {
                if (ObjOf(ObjOf(m["extensions"])?[name]) is not { } extension) continue;
                foreach (var value in values) SetIfPresent(@params, value, extension[value]);
                foreach (var (texture, colorSpace) in textures)
                {
                    SetStringIfPresent(@params, texture, ctx.Texture(extension[texture], colorSpace));
                    SetTexCoordIfOne(@params, $"{texture}TexCoord", extension[texture]);
                }
                SetIfPresent(@params, "clearcoatNormalTextureScale", ObjOf(extension["clearcoatNormalTexture"])?["scale"]);
            }
            var renderState = RenderStateOf(m, ctx);
            if (TryGetNumber(@params["transmissionFactor"], out double transmission) && transmission > 0.0)
                BlendTransmitting(@params, renderState, ctx);
            return new JsonObject
            {
                ["shadingModel"] = "icicle.pbr@2",
                ["params"] = @params,
                ["renderState"] = renderState,
            };
        });

    /// <summary>Translates <c>KHR_materials_unlit</c> materials to <c>icicle.unlit@2</c>.</summary>
    public static MaterialMapperDefinition UnlitMaterialMapper { get; } = new(
        id: "icicle.gltf.unlit",
        version: 1,
        extension: "KHR_materials_unlit",
        map: static (m, ctx) =>
        {
            var pbr = ObjOf(m["pbrMetallicRoughness"]);
            var @params = new JsonObject();
            SetIfPresent(@params, "baseColorFactor", pbr?["baseColorFactor"]);
            SetStringIfPresent(@params, "baseColorTexture", ctx.Texture(pbr?["baseColorTexture"], "srgb"));
            SetTexCoordIfOne(@params, "baseColorTextureTexCoord", pbr?["baseColorTexture"]);
            return new JsonObject
            {
                ["shadingModel"] = "icicle.unlit@2",
                ["params"] = @params,
                ["renderState"] = RenderStateOf(m, ctx),
            };
        });

    /// <summary>Translates VRM 1.0 <c>VRMC_materials_mtoon</c> (and normalized VRM 0.x MToon) to <c>icicle.toon@2</c>.</summary>
    public static MaterialMapperDefinition MToonMaterialMapper { get; } = new(
        id: "icicle.vrm.mtoon",
        version: 1,
        extension: "VRMC_materials_mtoon",
        map: static (m, ctx) =>
        {
            var mtoon = ObjOf(ObjOf(m["extensions"])?["VRMC_materials_mtoon"]);
            var @params = BaseParams(m, ctx);
            if (mtoon is not null)
            {
                foreach (string name in MToonScalarAndColorFields)
                    SetIfPresent(@params, name, mtoon[name]);
                foreach (var (name, colorSpace) in MToonTextureFields)
                    SetStringIfPresent(@params, name, ctx.Texture(mtoon[name], colorSpace));
                SetTexCoordIfOne(@params, "shadeMultiplyTextureTexCoord", mtoon["shadeMultiplyTexture"]);
                SetIfPresent(@params, "shadingShiftTextureScale", ObjOf(mtoon["shadingShiftTexture"])?["scale"]);

                bool transparentWithZWrite = JsonSchemaValidator.TryGetBool(mtoon["transparentWithZWrite"], out bool tzv) && tzv;
                double queueOffset = TryGetNumber(mtoon["renderQueueOffsetNumber"], out double q) ? q : 0.0;
                if (transparentWithZWrite || queueOffset != 0.0)
                    ctx.Warn("transparentWithZWrite and renderQueueOffsetNumber are not supported; ignored.");
            }

            return new JsonObject
            {
                ["shadingModel"] = "icicle.toon@2",
                ["params"] = @params,
                ["renderState"] = RenderStateOf(m, ctx),
            };
        });

    /// <summary>All built-in default material mappers.</summary>
    public static IReadOnlyList<MaterialMapperDefinition> All { get; } =
    [
        PbrMaterialMapper,
        UnlitMaterialMapper,
        MToonMaterialMapper,
    ];

    /// <summary>
    /// Converts a VRM 0.x <c>VRM.materialProperties[i]</c> entry (<c>shader == "VRM/MToon"</c>) merged over
    /// its base glTF material into a glTF material carrying <c>extensions.VRMC_materials_mtoon</c>.
    /// </summary>
    public static JsonObject ConvertVrm0MToonToGltfMaterial(JsonObject baseMaterial, JsonObject vrm0Prop)
    {
        ArgumentNullException.ThrowIfNull(baseMaterial);
        ArgumentNullException.ThrowIfNull(vrm0Prop);

        var result = (JsonObject)baseMaterial.DeepClone();
        var floats = ObjOf(vrm0Prop["floatProperties"]);
        var vectors = ObjOf(vrm0Prop["vectorProperties"]);
        var textures = ObjOf(vrm0Prop["textureProperties"]);
        var tagMap = ObjOf(vrm0Prop["tagMap"]);

        var pbr = ObjOf(result["pbrMetallicRoughness"]) ?? new JsonObject();
        result["pbrMetallicRoughness"] = pbr;

        if (TryReadVec(vectors?["_Color"], 4, out double[]? color))
            pbr["baseColorFactor"] = VecClamped(color, 4, 0.0, 1.0);
        if (TryTexRef(textures?["_MainTex"], out JsonObject? mainTex))
            pbr["baseColorTexture"] = mainTex;

        if (TryTexRef(textures?["_BumpMap"], out JsonObject? bumpTex))
        {
            if (TryGetNumber(floats?["_BumpScale"], out double bumpScale))
                bumpTex["scale"] = bumpScale;
            result["normalTexture"] = bumpTex;
        }
        if (TryReadVec(vectors?["_EmissionColor"], 3, out double[]? emission))
            result["emissiveFactor"] = VecClamped(emission, 3, 0.0, double.PositiveInfinity);
        if (TryTexRef(textures?["_EmissionMap"], out JsonObject? emissiveTex))
            result["emissiveTexture"] = emissiveTex;

        if (JsonSchemaValidator.TryGetString(tagMap?["RenderType"], out string? renderType))
        {
            result["alphaMode"] = renderType switch
            {
                "TransparentCutout" => "MASK",
                "Transparent" => "BLEND",
                _ => "OPAQUE",
            };
        }
        if (TryGetNumber(floats?["_Cutoff"], out double cutoff))
            result["alphaCutoff"] = Math.Clamp(cutoff, 0.0, 1.0);
        if (TryGetNumber(floats?["_CullMode"], out double cullMode))
            result["doubleSided"] = (int)Math.Round(cullMode) == 0;

        var mtoon = new JsonObject { ["specVersion"] = "1.0" };
        if (TryReadVec(vectors?["_ShadeColor"], 3, out double[]? shadeColor))
            mtoon["shadeColorFactor"] = VecClamped(shadeColor, 3, 0.0, 1.0);
        if (TryTexRef(textures?["_ShadeTexture"], out JsonObject? shadeTex))
            mtoon["shadeMultiplyTexture"] = shadeTex;
        if (TryGetNumber(floats?["_ShadeShift"], out double shift))
            mtoon["shadingShiftFactor"] = shift;
        if (TryGetNumber(floats?["_ShadeToony"], out double toony))
            mtoon["shadingToonyFactor"] = Math.Clamp(toony, 0.0, 1.0);
        if (TryGetNumber(floats?["_IndirectLightIntensity"], out double indirect))
            mtoon["giEqualizationFactor"] = Math.Clamp(1.0 - indirect, 0.0, 1.0);
        if (TryTexRef(textures?["_SphereAdd"], out JsonObject? matcapTex))
            mtoon["matcapTexture"] = matcapTex;
        if (TryReadVec(vectors?["_RimColor"], 3, out double[]? rimColor))
            mtoon["parametricRimColorFactor"] = VecClamped(rimColor, 3, 0.0, 1.0);
        if (TryGetNumber(floats?["_RimFresnelPower"], out double rimPower))
            mtoon["parametricRimFresnelPowerFactor"] = Math.Max(0.0, rimPower);
        if (TryGetNumber(floats?["_RimLift"], out double rimLift))
            mtoon["parametricRimLiftFactor"] = rimLift;
        if (TryTexRef(textures?["_RimTexture"], out JsonObject? rimTex))
            mtoon["rimMultiplyTexture"] = rimTex;
        if (TryGetNumber(floats?["_RimLightingMix"], out double rimMix))
            mtoon["rimLightingMixFactor"] = Math.Clamp(rimMix, 0.0, 1.0);

        if (TryGetNumber(floats?["_OutlineWidthMode"], out double owModeRaw))
        {
            int owMode = (int)Math.Round(owModeRaw);
            mtoon["outlineWidthMode"] = owMode switch
            {
                1 => "worldCoordinates",
                2 => "screenCoordinates",
                _ => "none",
            };
            if (owMode != 0 && TryGetNumber(floats?["_OutlineWidth"], out double ow))
                mtoon["outlineWidthFactor"] = Math.Max(0.0, ow * 0.01);
        }
        if (TryTexRef(textures?["_OutlineWidthTexture"], out JsonObject? owTex))
            mtoon["outlineWidthMultiplyTexture"] = owTex;
        if (TryReadVec(vectors?["_OutlineColor"], 3, out double[]? outlineColor))
            mtoon["outlineColorFactor"] = VecClamped(outlineColor, 3, 0.0, 1.0);
        if (TryGetNumber(floats?["_OutlineColorMode"], out double ocModeRaw) && (int)Math.Round(ocModeRaw) == 0)
            mtoon["outlineLightingMixFactor"] = 0.0;
        else if (TryGetNumber(floats?["_OutlineLightingMix"], out double olMix))
            mtoon["outlineLightingMixFactor"] = Math.Clamp(olMix, 0.0, 1.0);

        if (TryTexRef(textures?["_UvAnimMaskTexture"], out JsonObject? uvMask))
            mtoon["uvAnimationMaskTexture"] = uvMask;
        if (TryGetNumber(floats?["_UvAnimScrollX"], out double sx))
            mtoon["uvAnimationScrollXSpeedFactor"] = sx;
        if (TryGetNumber(floats?["_UvAnimScrollY"], out double sy))
            mtoon["uvAnimationScrollYSpeedFactor"] = sy;
        if (TryGetNumber(floats?["_UvAnimRotation"], out double sr))
            mtoon["uvAnimationRotationSpeedFactor"] = sr;

        if (TryGetNumber(vrm0Prop["renderQueue"], out double rq))
        {
            int baseQueue = JsonSchemaValidator.TryGetString(tagMap?["RenderType"], out string rt) ? rt switch
            {
                "TransparentCutout" => 2450,
                "Transparent" => 3000,
                _ => 2000,
            } : 2000;
            int offset = (int)Math.Round(rq) - baseQueue;
            if (offset != 0)
                mtoon["renderQueueOffsetNumber"] = offset;
        }

        var exts = ObjOf(result["extensions"]) ?? new JsonObject();
        exts["VRMC_materials_mtoon"] = mtoon;
        result["extensions"] = exts;
        return result;
    }

    private static JsonObject BaseParams(JsonObject m, MaterialMapContext ctx)
    {
        var pbr = ObjOf(m["pbrMetallicRoughness"]);
        var @params = new JsonObject();
        SetIfPresent(@params, "baseColorFactor", pbr?["baseColorFactor"]);
        SetStringIfPresent(@params, "baseColorTexture", ctx.Texture(pbr?["baseColorTexture"], "srgb"));
        SetTexCoordIfOne(@params, "baseColorTextureTexCoord", pbr?["baseColorTexture"]);
        SetStringIfPresent(@params, "normalTexture", ctx.Texture(m["normalTexture"], "linear"));
        SetTexCoordIfOne(@params, "normalTextureTexCoord", m["normalTexture"]);
        SetIfPresent(@params, "normalTextureScale", ObjOf(m["normalTexture"])?["scale"]);

        var strengthNode = ObjOf(ObjOf(m["extensions"])?["KHR_materials_emissive_strength"])?["emissiveStrength"];
        if (m["emissiveFactor"] is JsonArray emissive)
        {
            if (TryGetNumber(strengthNode, out double strength))
            {
                var scaled = new JsonArray();
                foreach (var item in emissive)
                {
                    double c = TryGetNumber(item, out double v) ? v : 0.0;
                    scaled.Add((JsonNode?)JsonValue.Create(c * strength));
                }
                @params["emissiveFactor"] = scaled;
            }
            else
            {
                @params["emissiveFactor"] = emissive.DeepClone();
            }
        }

        SetStringIfPresent(@params, "emissiveTexture", ctx.Texture(m["emissiveTexture"], "srgb"));
        SetTexCoordIfOne(@params, "emissiveTextureTexCoord", m["emissiveTexture"]);
        return @params;
    }

    // Only what is blended shows the picture behind it.
    private static void BlendTransmitting(JsonObject @params, JsonObject renderState, MaterialMapContext ctx)
    {
        if ((string?)renderState["alphaMode"] == "mask") ctx.Warn("a material that light goes through is blended; its alphaCutoff is ignored.");
        // An opaque material ignores its alpha; a blended one does not.
        if ((string?)renderState["alphaMode"] == "opaque")
        {
            if (@params["baseColorFactor"] is JsonArray { Count: 4 } color) color[3] = 1.0;
            if (@params.ContainsKey("baseColorTexture")) ctx.Warn("a material that light goes through is blended; the alpha of its base color texture counts, though it is opaque.");
        }
        renderState["alphaMode"] = "blend";
    }

    private static JsonObject RenderStateOf(JsonObject m, MaterialMapContext ctx)
    {
        string rawMode = JsonSchemaValidator.TryGetString(m["alphaMode"], out string? modeStr) ? modeStr : "OPAQUE";
        string mappedMode = rawMode switch
        {
            "OPAQUE" => "opaque",
            "MASK" => "mask",
            "BLEND" => "blend",
            _ => EmitUnsupportedAlpha(rawMode, ctx),
        };
        double cutoff = TryGetNumber(m["alphaCutoff"], out double c) ? c : 0.5;
        bool doubleSided = JsonSchemaValidator.TryGetBool(m["doubleSided"], out bool ds) && ds;
        return new JsonObject
        {
            ["alphaMode"] = mappedMode,
            ["alphaCutoff"] = cutoff,
            ["doubleSided"] = doubleSided,
        };
    }

    private static string EmitUnsupportedAlpha(string mode, MaterialMapContext ctx)
    {
        ctx.Warn($"alphaMode {mode} is not supported; drawn as opaque.");
        return "opaque";
    }

    private static JsonObject? ObjOf(JsonNode? node) => node as JsonObject;

    private static void SetIfPresent(JsonObject target, string key, JsonNode? value)
    {
        if (value is not null)
            target[key] = value.DeepClone();
    }

    private static void SetStringIfPresent(JsonObject target, string key, string? value)
    {
        if (value is not null)
            target[key] = value;
    }

    private static void SetTexCoordIfOne(JsonObject target, string key, JsonNode? info)
    {
        if (TryGetNumber(ObjOf(info)?["texCoord"], out double tc) && tc == 1.0)
            target[key] = JsonNode.Parse("1");
    }

    private static bool TryTexRef(JsonNode? node, [NotNullWhen(true)] out JsonObject? texRef)
    {
        if (TryGetNumber(node, out double idx) && idx >= 0 && Math.Truncate(idx) == idx)
        {
            texRef = new JsonObject { ["index"] = (int)idx };
            return true;
        }
        texRef = null;
        return false;
    }

    private static bool TryReadVec(JsonNode? node, int minLen, [NotNullWhen(true)] out double[]? values)
    {
        if (node is JsonArray arr && arr.Count >= minLen)
        {
            values = new double[minLen];
            for (int i = 0; i < minLen; i++)
            {
                if (!TryGetNumber(arr[i], out values[i]))
                {
                    values = null;
                    return false;
                }
            }
            return true;
        }
        values = null;
        return false;
    }

    private static JsonArray VecClamped(double[]? values, int count, double min, double max)
    {
        var arr = new JsonArray();
        for (int i = 0; i < count; i++)
        {
            double v = values![i];
            if (v < min) v = min;
            if (v > max) v = max;
            arr.Add((JsonNode?)JsonValue.Create(v));
        }
        return arr;
    }

    private static bool TryGetNumber(JsonNode? node, out double value) =>
        JsonSchemaValidator.TryGetDouble(node, out value) && double.IsFinite(value);
}
