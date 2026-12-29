using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Materials;

namespace Icicle.Importers.Tests;

public sealed class MaterialMappersTests
{
    [Fact]
    public void PbrMapperMapsMetallicRoughnessEmissiveStrengthAndRenderState()
    {
        var raw = JsonNode.Parse("""
        {
          "pbrMetallicRoughness": {
            "baseColorFactor": [0.8, 0.4, 0.2, 1.0],
            "baseColorTexture": { "index": 0, "texCoord": 1 },
            "metallicFactor": 0.75,
            "roughnessFactor": 0.25,
            "metallicRoughnessTexture": { "index": 1 }
          },
          "normalTexture": { "index": 2, "scale": 1.5, "texCoord": 0 },
          "occlusionTexture": { "index": 3, "strength": 0.6, "texCoord": 1 },
          "emissiveFactor": [0.5, 0.25, 0.1],
          "emissiveTexture": { "index": 4 },
          "alphaMode": "MASK",
          "alphaCutoff": 0.35,
          "doubleSided": true,
          "extensions": {
            "KHR_materials_emissive_strength": { "emissiveStrength": 4.0 }
          }
        }
        """)!.AsObject();

        var calls = new List<(int Index, string ColorSpace)>();
        var warnings = new List<string>();
        var ctx = new MaterialMapContext(
            (src, cs) =>
            {
                if (src is JsonObject o && o["index"] is JsonValue iv && iv.TryGetValue<int>(out int idx))
                {
                    calls.Add((idx, cs));
                    return $"icicle.texture:model.glb#texture/{idx}";
                }
                return null;
            },
            warnings.Add);

        JsonObject mapped = MaterialMappers.PbrMaterialMapper.Map(raw, ctx);
        Assert.Empty(warnings);
        Assert.Equal("icicle.pbr@2", mapped["shadingModel"]!.GetValue<string>());

        MaterialData validated = MaterialCodec.Read(mapped, [BuiltInShadingModels.Pbr]);
        Assert.Equal("icicle.pbr", validated.ShadingModel);
        Assert.Equal(AlphaMode.Mask, validated.RenderState.AlphaMode);
        Assert.Equal(0.35f, validated.RenderState.AlphaCutoff, 4);
        Assert.True(validated.RenderState.DoubleSided);

        var emissive = validated.Params["emissiveFactor"]!.AsArray();
        Assert.Equal(2.0, emissive[0]!.GetValue<double>(), 5);
        Assert.Equal(1.0, emissive[1]!.GetValue<double>(), 5);
        Assert.Equal(0.4, emissive[2]!.GetValue<double>(), 5);

        Assert.Equal(1, validated.Params["baseColorTextureTexCoord"]!.GetValue<int>());
        Assert.Equal(0, validated.Params["normalTextureTexCoord"]!.GetValue<int>());
        Assert.Equal(1, validated.Params["occlusionTextureTexCoord"]!.GetValue<int>());

        Assert.Contains((0, "srgb"), calls);
        Assert.Contains((1, "linear"), calls);
        Assert.Contains((2, "linear"), calls);
        Assert.Contains((3, "linear"), calls);
        Assert.Contains((4, "srgb"), calls);
    }

    [Fact]
    public void PbrMapperMapsCoatSheenAnisotropyAndReflectionStrength()
    {
        var raw = JsonNode.Parse("""
        {
          "extensions": {
            "KHR_materials_clearcoat": {
              "clearcoatFactor": 0.9, "clearcoatTexture": { "index": 0 },
              "clearcoatRoughnessFactor": 0.1, "clearcoatRoughnessTexture": { "index": 0, "texCoord": 1 },
              "clearcoatNormalTexture": { "index": 1, "scale": 0.5 }
            },
            "KHR_materials_sheen": {
              "sheenColorFactor": [0.1, 0.2, 0.3], "sheenColorTexture": { "index": 2 },
              "sheenRoughnessFactor": 0.4, "sheenRoughnessTexture": { "index": 2 }
            },
            "KHR_materials_anisotropy": { "anisotropyStrength": 0.6, "anisotropyRotation": 1.5, "anisotropyTexture": { "index": 3 } },
            "KHR_materials_specular": {
              "specularFactor": 0.7, "specularTexture": { "index": 4 },
              "specularColorFactor": [2.0, 1.0, 0.5], "specularColorTexture": { "index": 4 }
            },
            "KHR_materials_ior": { "ior": 1.8 }
          }
        }
        """)!.AsObject();
        var warnings = new List<string>();
        var ctx = new MaterialMapContext(static (src, cs) => src is null ? null : $"icicle.texture:model.glb#texture/{src["index"]}/{cs}", warnings.Add);

        var read = MaterialCodec.Read(MaterialMappers.PbrMaterialMapper.Map(raw, ctx), [BuiltInShadingModels.Pbr]).Params;
        Assert.Empty(warnings);
        string Of(string name) => read[name]!.ToJsonString().Trim('"').Replace("icicle.texture:model.glb#texture/", "", StringComparison.Ordinal);
        Assert.Equal(("0.9", "0.1", "0.5"), (Of("clearcoatFactor"), Of("clearcoatRoughnessFactor"), Of("clearcoatNormalTextureScale")));
        Assert.Equal(("0/linear", "0/linear", "1/linear"), (Of("clearcoatTexture"), Of("clearcoatRoughnessTexture"), Of("clearcoatNormalTexture")));
        Assert.Equal(("0", "1"), (Of("clearcoatTextureTexCoord"), Of("clearcoatRoughnessTextureTexCoord")));
        Assert.Equal(("[0.1,0.2,0.3]", "0.4"), (Of("sheenColorFactor"), Of("sheenRoughnessFactor")));
        // The roughness of the sheen is in the alpha of what is usually the same image: one Texture serves both.
        Assert.Equal(("2/srgb", "2/srgb"), (Of("sheenColorTexture"), Of("sheenRoughnessTexture")));
        Assert.Equal(("0.6", "1.5", "3/linear"), (Of("anisotropyStrength"), Of("anisotropyRotation"), Of("anisotropyTexture")));
        Assert.Equal(("0.7", "[2.0,1.0,0.5]", "1.8"), (Of("specularFactor"), Of("specularColorFactor"), Of("ior")));
        Assert.Equal(("4/srgb", "4/srgb"), (Of("specularTexture"), Of("specularColorTexture")));
    }

    [Theory]
    [InlineData("OPAQUE", 0)]
    [InlineData("BLEND", 0)]
    [InlineData("MASK", 1)]
    public void PbrMapperBlendsWhatLightGoesThrough(string alphaMode, int warned)
    {
        var raw = JsonNode.Parse("""
        {
          "pbrMetallicRoughness": { "baseColorFactor": [0.5, 0.6, 0.7, 0.4] },
          "extensions": {
            "KHR_materials_transmission": { "transmissionFactor": 0.9, "transmissionTexture": { "index": 0 } },
            "KHR_materials_volume": {
              "thicknessFactor": 0.2, "thicknessTexture": { "index": 1 }, "attenuationDistance": 3.0, "attenuationColor": [0.1, 0.2, 0.3]
            }
          }
        }
        """)!.AsObject();
        raw["alphaMode"] = alphaMode;
        var warnings = new List<string>();
        var ctx = new MaterialMapContext(static (src, cs) => src is null ? null : $"icicle.texture:model.glb#texture/{src["index"]}/{cs}", warnings.Add);

        var read = MaterialCodec.Read(MaterialMappers.PbrMaterialMapper.Map(raw, ctx), [BuiltInShadingModels.Pbr]);
        Assert.Equal(warned, warnings.Count);
        Assert.Equal(AlphaMode.Blend, read.RenderState.AlphaMode);
        string Of(string name) => read.Params[name]!.ToJsonString().Trim('"').Replace("icicle.texture:model.glb#texture/", "", StringComparison.Ordinal);
        Assert.Equal(("0.9", "0/linear", "0.2", "1/linear"), (Of("transmissionFactor"), Of("transmissionTexture"), Of("thicknessFactor"), Of("thicknessTexture")));
        Assert.Equal(("3.0", "[0.1,0.2,0.3]"), (Of("attenuationDistance"), Of("attenuationColor")));
        // Opaque glTF materials ignore their alpha.
        Assert.Equal(alphaMode == "OPAQUE" ? 1.0 : 0.4, read.Params["baseColorFactor"]![3]!.GetValue<double>());

        // That of a texture cannot be left out.
        warnings.Clear();
        raw["pbrMetallicRoughness"]!["baseColorTexture"] = JsonNode.Parse("""{ "index": 2 }""");
        MaterialMappers.PbrMaterialMapper.Map(raw, ctx);
        Assert.Equal(alphaMode == "OPAQUE", warnings.Any(static w => w.Contains("base color texture", StringComparison.Ordinal)));

        raw["extensions"]!["KHR_materials_transmission"]!["transmissionFactor"] = 0.0;
        raw["alphaMode"] = "OPAQUE";
        Assert.Equal(AlphaMode.Opaque, MaterialCodec.Read(MaterialMappers.PbrMaterialMapper.Map(raw, ctx), [BuiltInShadingModels.Pbr]).RenderState.AlphaMode);
    }

    [Fact]
    public void PbrMapperMapsBlendAlphaModeWithZeroWarnings()
    {
        var raw = new JsonObject { ["alphaMode"] = "BLEND" };
        var warnings = new List<string>();
        var ctx = new MaterialMapContext(static (_, _) => null, warnings.Add);

        JsonObject mapped = MaterialMappers.PbrMaterialMapper.Map(raw, ctx);
        Assert.Empty(warnings);
        MaterialData validated = MaterialCodec.Read(mapped, [BuiltInShadingModels.Pbr]);
        Assert.Equal(AlphaMode.Blend, validated.RenderState.AlphaMode);
    }

    [Fact]
    public void PbrMapperWarnsAndFallsBackToOpaqueOnUnknownAlphaMode()
    {
        var raw = new JsonObject { ["alphaMode"] = "CUSTOM_UNKNOWN" };
        var warnings = new List<string>();
        var ctx = new MaterialMapContext(static (_, _) => null, warnings.Add);

        JsonObject mapped = MaterialMappers.PbrMaterialMapper.Map(raw, ctx);
        Assert.Single(warnings);
        Assert.Contains("CUSTOM_UNKNOWN", warnings[0], StringComparison.Ordinal);
        MaterialData validated = MaterialCodec.Read(mapped, [BuiltInShadingModels.Pbr]);
        Assert.Equal(AlphaMode.Opaque, validated.RenderState.AlphaMode);
    }

    [Fact]
    public void MToonMapperMapsVrm0TransparentRenderTypeToBlendWithZeroWarnings()
    {
        var vrm0Prop = JsonNode.Parse("""
        {
          "name": "Glass",
          "shader": "VRM/MToon",
          "vectorProperties": { "_Color": [0.8, 0.9, 1.0, 0.35] },
          "tagMap": { "RenderType": "Transparent" }
        }
        """)!.AsObject();

        JsonObject converted = MaterialMappers.ConvertVrm0MToonToGltfMaterial(new JsonObject(), vrm0Prop);
        var warnings = new List<string>();
        var ctx = new MaterialMapContext(static (_, _) => null, warnings.Add);

        JsonObject mapped = MaterialMappers.MToonMaterialMapper.Map(converted, ctx);
        Assert.Empty(warnings);
        MaterialData validated = MaterialCodec.Read(mapped, [BuiltInShadingModels.Toon]);
        Assert.Equal(AlphaMode.Blend, validated.RenderState.AlphaMode);
    }

    [Fact]
    public void UnlitMapperTargetsUnlitV2AndOnlyMapsBaseColor()
    {
        var raw = JsonNode.Parse("""
        {
          "pbrMetallicRoughness": {
            "baseColorFactor": [0.2, 0.9, 0.4, 1.0],
            "baseColorTexture": { "index": 0, "texCoord": 1 },
            "metallicFactor": 1.0
          },
          "extensions": { "KHR_materials_unlit": {} }
        }
        """)!.AsObject();

        var ctx = new MaterialMapContext(
            static (src, _) => src is JsonObject o && o["index"] is JsonValue v ? $"icicle.texture:a.glb#texture/{v.GetValue<int>()}" : null,
            static _ => { });

        JsonObject mapped = MaterialMappers.UnlitMaterialMapper.Map(raw, ctx);
        Assert.Equal("icicle.unlit@2", mapped["shadingModel"]!.GetValue<string>());
        Assert.False(mapped["params"]!.AsObject().ContainsKey("metallicFactor"));

        MaterialData validated = MaterialCodec.Read(mapped, [BuiltInShadingModels.Unlit]);
        Assert.Equal("icicle.unlit", validated.ShadingModel);
        Assert.Equal(1, validated.Params["baseColorTextureTexCoord"]!.GetValue<int>());
    }

    [Fact]
    public void MToonMapperMapsVrm1ExtensionAndWarnsOnUnsupportedQueueSettings()
    {
        var raw = JsonNode.Parse("""
        {
          "pbrMetallicRoughness": {
            "baseColorFactor": [0.9, 0.8, 0.7, 1.0],
            "baseColorTexture": { "index": 0 }
          },
          "extensions": {
            "VRMC_materials_mtoon": {
              "specVersion": "1.0",
              "transparentWithZWrite": true,
              "renderQueueOffsetNumber": 2,
              "shadeColorFactor": [0.3, 0.25, 0.4],
              "shadeMultiplyTexture": { "index": 1, "texCoord": 1 },
              "shadingShiftFactor": -0.1,
              "shadingShiftTexture": { "index": 2, "scale": 0.5 },
              "shadingToonyFactor": 0.85,
              "giEqualizationFactor": 0.6,
              "matcapFactor": [0.5, 0.5, 0.5],
              "matcapTexture": { "index": 3 },
              "parametricRimColorFactor": [0.8, 0.9, 1.0],
              "parametricRimFresnelPowerFactor": 4.0,
              "parametricRimLiftFactor": 0.1,
              "rimMultiplyTexture": { "index": 4 },
              "rimLightingMixFactor": 0.5,
              "outlineWidthMode": "worldCoordinates",
              "outlineWidthFactor": 0.005,
              "outlineWidthMultiplyTexture": { "index": 5 },
              "outlineColorFactor": [0.1, 0.05, 0.15],
              "outlineLightingMixFactor": 0.4,
              "uvAnimationMaskTexture": { "index": 6 },
              "uvAnimationScrollXSpeedFactor": 0.2,
              "uvAnimationScrollYSpeedFactor": -0.1,
              "uvAnimationRotationSpeedFactor": 0.3
            }
          }
        }
        """)!.AsObject();

        var colorSpaces = new Dictionary<int, string>();
        var warnings = new List<string>();
        var ctx = new MaterialMapContext(
            (src, cs) =>
            {
                if (src is JsonObject o && o["index"] is JsonValue v && v.TryGetValue<int>(out int idx))
                {
                    colorSpaces[idx] = cs;
                    return $"icicle.texture:avatar.vrm#texture/{idx}";
                }
                return null;
            },
            warnings.Add);

        JsonObject mapped = MaterialMappers.MToonMaterialMapper.Map(raw, ctx);
        Assert.Equal("icicle.toon@2", mapped["shadingModel"]!.GetValue<string>());
        Assert.Single(warnings);
        Assert.Contains("transparentWithZWrite", warnings[0], StringComparison.Ordinal);

        MaterialData validated = MaterialCodec.Read(mapped, [BuiltInShadingModels.Toon]);
        Assert.Equal("icicle.toon", validated.ShadingModel);
        Assert.Equal("worldCoordinates", validated.Params["outlineWidthMode"]!.GetValue<string>());
        Assert.Equal(0.005, validated.Params["outlineWidthFactor"]!.GetValue<double>(), 6);
        Assert.Equal(0.5, validated.Params["shadingShiftTextureScale"]!.GetValue<double>(), 6);
        Assert.Equal(1, validated.Params["shadeMultiplyTextureTexCoord"]!.GetValue<int>());
        Assert.Equal("srgb", colorSpaces[1]);
        Assert.Equal("linear", colorSpaces[2]);
        Assert.Equal("srgb", colorSpaces[3]);
        Assert.Equal("srgb", colorSpaces[4]);
        Assert.Equal("linear", colorSpaces[5]);
        Assert.Equal("linear", colorSpaces[6]);
    }

    [Fact]
    public void MToonMapperConvertsVrm0MToonMaterialPropertiesToToonV2()
    {
        var vrm0Prop = JsonNode.Parse("""
        {
          "name": "Hair",
          "shader": "VRM/MToon",
          "floatProperties": {
            "_Cutoff": 0.4,
            "_CullMode": 0,
            "_ShadeShift": -0.2,
            "_ShadeToony": 0.8,
            "_IndirectLightIntensity": 0.3,
            "_RimFresnelPower": 3.5,
            "_RimLift": 0.15,
            "_RimLightingMix": 0.6,
            "_OutlineWidthMode": 1,
            "_OutlineWidth": 0.5,
            "_OutlineColorMode": 1,
            "_OutlineLightingMix": 0.7,
            "_BumpScale": 1.2
          },
          "vectorProperties": {
            "_Color": [0.9, 0.7, 0.5, 1.0],
            "_ShadeColor": [0.4, 0.3, 0.25, 1.0],
            "_EmissionColor": [0.1, 0.1, 0.2, 1.0],
            "_RimColor": [0.6, 0.7, 0.8, 1.0],
            "_OutlineColor": [0.1, 0.1, 0.1, 1.0]
          },
          "textureProperties": {
            "_MainTex": 0,
            "_ShadeTexture": 1,
            "_BumpMap": 2,
            "_SphereAdd": 3
          },
          "tagMap": { "RenderType": "TransparentCutout" }
        }
        """)!.AsObject();

        JsonObject converted = MaterialMappers.ConvertVrm0MToonToGltfMaterial(new JsonObject(), vrm0Prop);
        var ctx = new MaterialMapContext(
            static (src, _) => src is JsonObject o && o["index"] is JsonValue v ? $"icicle.texture:v0.vrm#texture/{v.GetValue<int>()}" : null,
            static _ => { });

        JsonObject mapped = MaterialMappers.MToonMaterialMapper.Map(converted, ctx);
        MaterialData validated = MaterialCodec.Read(mapped, [BuiltInShadingModels.Toon]);
        Assert.Equal("icicle.toon", validated.ShadingModel);
        Assert.Equal(AlphaMode.Mask, validated.RenderState.AlphaMode);
        Assert.Equal(0.4f, validated.RenderState.AlphaCutoff, 4);
        Assert.True(validated.RenderState.DoubleSided);
        Assert.Equal("worldCoordinates", validated.Params["outlineWidthMode"]!.GetValue<string>());
        Assert.Equal(0.005, validated.Params["outlineWidthFactor"]!.GetValue<double>(), 6);
        Assert.Equal(0.7, validated.Params["giEqualizationFactor"]!.GetValue<double>(), 6);
        Assert.Equal("icicle.texture:v0.vrm#texture/3", validated.Params["matcapTexture"]!.GetValue<string>());
    }
}
