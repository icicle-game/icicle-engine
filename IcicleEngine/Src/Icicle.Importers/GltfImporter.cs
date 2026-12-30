using System.Buffers;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Render.Gi;
using Icicle.Render.Pools;
using Icicle.Render.Textures;

namespace Icicle.Importers;

/// <summary>
/// Pure managed glTF 2.0 / GLB / VRM importer (<c>icicle.gltf</c>) producing
/// <c>icicle.mesh</c> (with optional cluster DAG streaming pages and mesh SDFs),
/// <c>icicle.material</c>, <c>icicle.texture</c>, <c>icicle.scene</c>, <c>icicle.vrm</c>,
/// and <c>icicle.animationClip</c> sub-assets.
/// </summary>
public static partial class GltfImporter
{
    public const string Id = "icicle.gltf";
    public const int Version = 21;
    public const int MaxMorphTargets = 128;

    // Path ids grow with name length times depth; this bounds their memory and the Scene file they are written to.
    private const long MaxSceneIdChars = 1L << 25;

    private const int ModeTriangles = 4;
    private const int ModeTriangleStrip = 5;
    private const int ModeTriangleFan = 6;
    private const int FilterNearest = 9728;
    private const int WrapClampToEdge = 33071;

    private static readonly char[] ForbiddenAssetNameChars = ['#', ':', '\\'];

    private static readonly float[] IdentityMat4 =
    [
        1f, 0f, 0f, 0f,
        0f, 1f, 0f, 0f,
        0f, 0f, 1f, 0f,
        0f, 0f, 0f, 1f,
    ];

    private static readonly JsonWriterOptions IndentedWriterOptions = new()
    {
        Indented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [GeneratedRegex(@"^JOINTS_(\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex JointsSemanticRegex();

    [GeneratedRegex(@"[^A-Za-z0-9_.:-]", RegexOptions.CultureInvariant)]
    private static partial Regex InvalidSceneIdCharRegex();

    private static JsonObject BuildSettingsSchema() => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["streaming"] = new JsonObject { ["type"] = "boolean" },
            ["outlineNormals"] = new JsonObject { ["type"] = "boolean" },
            ["lightmapUvs"] = new JsonObject { ["type"] = "boolean" },
            ["sdfResolution"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 64 },
            ["rootMotion"] = RootTrackExtractor.Schema,
            ["materials"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = new JsonObject
                {
                    ["type"] = "string",
                    ["pattern"] = @"^(icicle\.material:|$)",
                },
            },
        },
        ["additionalProperties"] = false,
    };

    public static ImporterDefinition Definition { get; } = new(
        id: Id,
        version: Version,
        extensions: [".gltf", ".glb", ".vrm"],
        produces:
        [
            "icicle.mesh",
            "icicle.material",
            "icicle.texture",
            "icicle.scene",
            "icicle.vrm",
            "icicle.animationClip",
        ],
        importAsync: ImportAsync,
        settingsSchema: BuildSettingsSchema(),
        defaults: new JsonObject(),
        look: new AssetLook("Model", "model", "mesh"),
        kindOf: static name => name.StartsWith("animation/", StringComparison.Ordinal)
            ? "icicle.animationClip"
            : $"icicle.{name.Split('/', 2)[0]}",
        remap: static (name, reference) => name.StartsWith("material/", StringComparison.Ordinal)
            ? new JsonObject { ["materials"] = new JsonObject { [name["material/".Length..]] = reference } }
            : null);

    private sealed class VertexStreams(int vertexCount)
    {
        public readonly float[] Positions = new float[vertexCount * 3];
        public readonly float[] Normals = new float[vertexCount * 7];
        public readonly float[] Uvs = new float[vertexCount * 2];
        public readonly float[] Uv1 = new float[vertexCount * 2];
        public readonly uint[] Colors = FilledColors(vertexCount);
        public readonly ushort[] Joints = new ushort[vertexCount * 4];
        public readonly ushort[] Weights = new ushort[vertexCount * 4];

        public int VertexCount => Colors.Length;

        private static uint[] FilledColors(int count)
        {
            uint[] arr = new uint[count];
            Array.Fill(arr, 0xffffffffu);
            return arr;
        }
    }

    private sealed class MorphDeltaBuilder
    {
        public readonly List<uint> Offsets = [0u];
        public readonly List<byte> Targets = [];
        public readonly List<float> Positions = [];
        public readonly List<float> Normals = [];
    }

    private static async Task<IReadOnlyDictionary<string, byte[]>> ImportAsync(ImportContext ctx)
    {
        var warned = new HashSet<string>(StringComparer.Ordinal);
        void Warn(string message)
        {
            if (warned.Add(message))
                ctx.Warn(message);
        }

        byte[] sourceBytes = await ctx.ReadAsync(ctx.Path).ConfigureAwait(false);
        GltfDocument doc = await GltfDocument.ParseAsync(sourceBytes, ctx.Path, ctx.ReadAsync).ConfigureAwait(false);
        bool isVrm = doc.Vrm is not null;

        string RefOf(string kind, string name) => $"{kind}:{ctx.Path}#{name}";

        var matOverrides = ctx.Settings.ObjectOrNull("materials");
        string MaterialRef(string name) =>
            matOverrides?.StringOrNull(name["material/".Length..]) is { Length: > 0 } remapped
                ? remapped
                : RefOf("icicle.material", name);

        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var requestedTextures = new Dictionary<(int Index, string ColorSpace), string>();
        var textureOrder = new List<(int Index, string ColorSpace, string Name)>();
        var takenTextureNames = new HashSet<string>(StringComparer.Ordinal);

        // Prepare effective material JSON (converting VRM 0.x VRM/MToon materialProperties when present).
        var effectiveMaterials = new JsonObject[doc.Materials.Count];
        var materialNames = AssignNames(doc.Materials.Select(static m => m.Name).ToArray(), "material");
        var vrm0Props = doc.Vrm?.Version == GltfVrmVersion.Vrm0 ? doc.Vrm.Vrm0MaterialProperties : null;

        for (int i = 0; i < doc.Materials.Count; i++)
        {
            JsonObject raw = doc.Materials[i].RawJson;
            if (vrm0Props is not null &&
                i < vrm0Props.Count &&
                vrm0Props[i]["shader"] is JsonValue sv &&
                sv.TryGetValue<string>(out string? shader) &&
                string.Equals(shader, "VRM/MToon", StringComparison.Ordinal))
            {
                raw = MaterialMappers.ConvertVrm0MToonToGltfMaterial(raw, vrm0Props[i]);
            }
            effectiveMaterials[i] = raw;
        }

        void MapMaterial(JsonObject m, string name)
        {
            void Where(string msg) => Warn($"{name}: {msg}");

            var claimed = new List<string>();
            if (m["extensions"] is JsonObject exts)
            {
                foreach (var (extKey, _) in exts)
                {
                    if (ctx.MaterialMappers.Any(x => string.Equals(x.Extension, extKey, StringComparison.Ordinal)))
                        claimed.Add(extKey);
                }
            }
            // Vendor extensions (such as VRMC_materials_mtoon) take priority over KHR_* fallbacks.
            claimed.Sort(static (a, b) =>
            {
                int ka = a.StartsWith("KHR_", StringComparison.Ordinal) ? 1 : 0;
                int kb = b.StartsWith("KHR_", StringComparison.Ordinal) ? 1 : 0;
                return ka != kb ? ka.CompareTo(kb) : string.CompareOrdinal(a, b);
            });

            string chosenExt = claimed.Count > 0 ? claimed[0] : string.Empty;
            var matching = ctx.MaterialMappers
                .Where(x => string.Equals(x.Extension, chosenExt, StringComparison.Ordinal))
                .ToArray();
            if (matching.Length == 0)
                throw new InvalidOperationException($"No Material Mapper takes {name}.");
            if (matching.Length > 1)
            {
                string what = chosenExt.Length > 0 ? $"{chosenExt} materials" : "materials without a claimed extension";
                throw new InvalidOperationException(
                    $"Material Mappers \"{matching[0].Id}\" and \"{matching[1].Id}\" both take {what}; disable or replace one.");
            }

            var mapCtx = new MaterialMapContext(
                (source, colorSpace) =>
                {
                    if (source is not JsonObject info) return null;
                    if (!TryGetInt(info["index"], out int texIdx) || texIdx < 0) return null;
                    if (TryGetInt(info["texCoord"], out int tc) && tc > 1)
                        Where($"a texture reads texCoord {tc}; only texCoord 0 and 1 are read.");
                    if ((info["extensions"] as JsonObject)?.ContainsKey("KHR_texture_transform") == true)
                        Where("KHR_texture_transform is not supported; ignored.");

                    var key = (texIdx, colorSpace);
                    if (!requestedTextures.TryGetValue(key, out string? texName))
                    {
                        texName = $"texture/{texIdx}";
                        if (takenTextureNames.Contains(texName))
                            texName = $"{texName}/{colorSpace}";
                        takenTextureNames.Add(texName);
                        requestedTextures[key] = texName;
                        textureOrder.Add((texIdx, colorSpace, texName));
                    }
                    return RefOf("icicle.texture", texName);
                },
                Where);

            JsonObject mapped = matching[0].Map(m, mapCtx);
            assets[name] = Encoding.UTF8.GetBytes(JsonUtil.ToCompactJson(mapped));
        }

        for (int i = 0; i < effectiveMaterials.Length; i++)
            MapMaterial(effectiveMaterials[i], materialNames[i]);

        string? defaultMaterial = null;
        string MaterialOf(GltfPrimitive p)
        {
            if (p.Material is int mi)
                return MaterialRef(materialNames[mi]);
            if (defaultMaterial is null)
            {
                defaultMaterial = materialNames.Contains("material/default", StringComparer.Ordinal)
                    ? $"material/{doc.Materials.Count}"
                    : "material/default";
                MapMaterial(new JsonObject(), defaultMaterial);
            }
            return MaterialRef(defaultMaterial);
        }

        // The UV set that the tangents of a primitive follow, or null when its material reads no tangents.
        int? TangentUvOf(GltfPrimitive p)
        {
            if (p.Material is not int mi) return null;
            var extensions = effectiveMaterials[mi]["extensions"] as JsonObject;
            var anisotropy = extensions?["KHR_materials_anisotropy"] as JsonObject;
            foreach (var texture in (JsonNode?[])
                [effectiveMaterials[mi]["normalTexture"], extensions?["KHR_materials_clearcoat"]?["clearcoatNormalTexture"], anisotropy?["anisotropyTexture"]])
            {
                if (texture is JsonObject info && TryGetInt(info["index"], out _)) return TryGetInt(info["texCoord"], out int set) ? set : 0;
            }
            return anisotropy is null ? null : 0;
        }

        // Bake requested PNG/JPEG textures as wrapped mipmapped textures (parallelized when multiple).
        if (textureOrder.Count > 0)
        {
            var bakedTextures = new byte[]?[textureOrder.Count];
            var invalidTexture = new bool[textureOrder.Count];
            ImporterParallel.For(0, textureOrder.Count, ti =>
            {
                var (index, colorSpaceStr, texName) = textureOrder[ti];
                GltfTexture? tex = index >= 0 && index < doc.Textures.Count ? doc.Textures[index] : null;
                GltfImage? img = tex?.Source is int si && si >= 0 && si < doc.Images.Count ? doc.Images[si] : null;
                if (img?.Bytes is not ReadOnlyMemory<byte> imgBytes || (img.MimeType != "image/png" && img.MimeType != "image/jpeg"))
                {
                    invalidTexture[ti] = true;
                    return;
                }
                GltfSampler? samp = tex?.Sampler is int smi && smi >= 0 && smi < doc.Samplers.Count ? doc.Samplers[smi] : null;
                bool clamp = samp is not null && samp.WrapS == WrapClampToEdge && samp.WrapT == WrapClampToEdge;
                bool nearest = samp?.MagFilter == FilterNearest;
                SamplerKind samplerKind = (nearest, clamp) switch
                {
                    (true, true) => SamplerKind.NearestClamp,
                    (true, false) => SamplerKind.NearestRepeat,
                    (false, true) => SamplerKind.LinearClamp,
                    (false, false) => SamplerKind.LinearRepeat,
                };
                TextureColorSpace cs = BakedTextureCodec.ParseColorSpace(colorSpaceStr);
                bakedTextures[ti] = ImageImporter.BakeWrappedTexture(texName, imgBytes.Span, cs, samplerKind, ImporterSettings.TilesOf(ctx));
            });
            for (int ti = 0; ti < textureOrder.Count; ti++)
            {
                var (index, _, texName) = textureOrder[ti];
                if (invalidTexture[ti])
                    Warn($"texture/{index} is not a PNG or JPEG image; not imported.");
                else if (bakedTextures[ti] is byte[] baked)
                    assets[texName] = baked;
            }
        }

        var (orderedSceneNodes, ids) = BuildSceneIds(doc);
        var jointIndices = CollectSkeletonJoints(doc, orderedSceneNodes, ids);
        var targets = BuildAnimationTargets(orderedSceneNodes, ids);

        var meshNames = AssignNames(doc.Meshes.Select(static m => m.Name).ToArray(), "mesh");
        var takenMeshNames = new HashSet<string>(meshNames, StringComparer.Ordinal);
        var meshNodes = new List<int>[doc.Meshes.Count];
        for (int i = 0; i < meshNodes.Length; i++) meshNodes[i] = [];
        foreach (var node in doc.Nodes)
        {
            if (node.Mesh is int mi)
                meshNodes[mi].Add(node.Index);
        }

        bool bakeOutlineNormals = ctx.Settings.BoolOrNull("outlineNormals") ?? isVrm;
        // Off by default: it adds 8 bytes to each vertex, for nothing in a Game without lightmaps.
        bool lightmapUvs = ctx.Settings.BoolOrNull("lightmapUvs") ?? false;
        bool streaming = ctx.Settings.BoolOrNull("streaming") ?? true;
        int? sdfResolution = ctx.Settings.IntegerOrNull("sdfResolution");

        var renderers = new Dictionary<int, (string MeshRef, int MorphCount)>();
        for (int mi = 0; mi < doc.Meshes.Count; mi++)
        {
            var mesh = doc.Meshes[mi];
            string meshName = meshNames[mi];

            var validPrimitives = new List<(GltfPrimitive Prim, int OrigIndex)>();
            for (int pi = 0; pi < mesh.Primitives.Count; pi++)
            {
                var p = mesh.Primitives[pi];
                bool ok = p.Mode is ModeTriangles or ModeTriangleStrip or ModeTriangleFan &&
                          p.Attributes.ContainsKey("POSITION");
                if (!ok)
                    Warn($"{meshName}: a primitive is not triangles; not imported.");
                else
                    validPrimitives.Add((p, pi));
            }
            if (validPrimitives.Count == 0) continue;

            void WarnInfluences() =>
                Warn($"{meshName}: more than 4 joint influences on a vertex; kept the strongest 4 and normalized their weights.");

            int sourceTargetCount = 0;
            foreach (var (p, _) in validPrimitives)
            {
                if (p.Targets.Count > sourceTargetCount)
                    sourceTargetCount = p.Targets.Count;
            }
            int targetCount = Math.Min(MaxMorphTargets, sourceTargetCount);
            if (sourceTargetCount > targetCount)
                Warn($"{meshName}: {sourceTargetCount} Morph Targets; kept the first {MaxMorphTargets}.");

            var morphDeltas = new MorphDeltaBuilder();
            var partStreams = new List<VertexStreams>(validPrimitives.Count);
            var sourceSections = new List<MeshSourceSection>(validPrimitives.Count);
            int vertexCount = 0;
            bool hasUv1 = false;
            bool hasColor = false;
            bool isSkinned = false;

            foreach (var (prim, origIndex) in validPrimitives)
            {
                string matRef = MaterialOf(prim);
                string what = $"{meshName}: primitive {origIndex}";
                var (pStreams, pIndices) = BuildPrimitiveStreams(
                    doc,
                    what,
                    prim,
                    TangentUvOf(prim),
                    morphDeltas,
                    targetCount,
                    WarnInfluences);

                int baseVertex = vertexCount;
                vertexCount += pStreams.VertexCount;
                if (baseVertex > 0)
                {
                    uint[] shifted = new uint[pIndices.Length];
                    for (int k = 0; k < pIndices.Length; k++)
                        shifted[k] = pIndices[k] + (uint)baseVertex;
                    pIndices = shifted;
                }

                if (prim.Attributes.ContainsKey("TEXCOORD_1")) hasUv1 = true;
                if (prim.Attributes.ContainsKey("COLOR_0")) hasColor = true;
                if (prim.Attributes.ContainsKey("JOINTS_0")) isSkinned = true;

                partStreams.Add(pStreams);
                sourceSections.Add(new MeshSourceSection(matRef, pIndices));
            }

            VertexStreams streams = ConcatStreams(partStreams);
            uint[] attributes = new uint[vertexCount * 3];
            for (int v = 0; v < vertexCount; v++)
            {
                attributes[v * 3] = BitConverter.SingleToUInt32Bits(streams.Uvs[v * 2]);
                attributes[v * 3 + 1] = BitConverter.SingleToUInt32Bits(streams.Uvs[v * 2 + 1]);
                attributes[v * 3 + 2] = streams.Colors[v];
            }

            var nodesForMesh = meshNodes[mi];
            var inScene = nodesForMesh.Where(ids.ContainsKey).ToList();
            var distinctSkins = new List<int>();
            var seenSkins = new HashSet<int>();
            foreach (int ni in inScene)
            {
                if (doc.Nodes[ni].Skin is int sk && seenSkins.Add(sk))
                    distinctSkins.Add(sk);
            }
            int? primarySkin = distinctSkins.Count > 0
                ? distinctSkins[0]
                : nodesForMesh.Select(ni => doc.Nodes[ni].Skin).FirstOrDefault(static s => s.HasValue);

            bool canStream = streaming && !isSkinned && targetCount == 0 && distinctSkins.Count == 0 && !primarySkin.HasValue;
            ClusteredMesh clustered = ClusterDagBuilder.BakeMesh(
                new MeshSource(streams.Positions, sourceSections, streams.Uvs, NormalsOnly(streams.Normals), hasColor ? streams.Colors : null),
                new MeshBakeOptions(
                    Streaming: canStream,
                    OutlineNormals: bakeOutlineNormals,
                    SdfResolution: sdfResolution));

            var meshSections = new MeshSection[clustered.Sections.Count];
            var bakedSections = new BakedMeshSection[clustered.Sections.Count];
            for (int si = 0; si < clustered.Sections.Count; si++)
            {
                var ds = clustered.Sections[si];
                meshSections[si] = new MeshSection(ds.FirstCluster, ds.ClusterCount, ds.LeafClusterCount);
                bakedSections[si] = new BakedMeshSection(ds.Material, ds.FirstCluster, ds.ClusterCount, ds.LeafClusterCount);
            }

            BakedMorphTarget[]? morphTargets = null;
            BakedMorphDeltas? bakedMorphDeltas = null;
            if (targetCount > 0)
            {
                morphTargets = new BakedMorphTarget[targetCount];
                for (int t = 0; t < targetCount; t++)
                {
                    string tName = mesh.TargetNames is not null && t < mesh.TargetNames.Length && mesh.TargetNames[t].Length > 0
                        ? mesh.TargetNames[t]
                        : t.ToString(CultureInfo.InvariantCulture);
                    float tWeight = t < mesh.Weights.Length ? mesh.Weights[t] : 0f;
                    morphTargets[t] = new BakedMorphTarget { Name = tName, Weight = tWeight };
                }
                bakedMorphDeltas = new BakedMorphDeltas
                {
                    Offsets = [.. morphDeltas.Offsets],
                    Targets = [.. morphDeltas.Targets],
                    Positions = [.. morphDeltas.Positions],
                    Normals = [.. morphDeltas.Normals],
                };
            }

            var baked = new BakedMesh
            {
                Bounds = clustered.Bounds,
                Sections = meshSections,
                BakedSections = bakedSections,
                Clusters = clustered.Clusters,
                ClusterBounds = clustered.ClusterBounds,
                ClusterLod = clustered.ClusterLod,
                ClusterVertices = clustered.ClusterVertices,
                ClusterTriangles = clustered.ClusterTriangles,
                Positions = streams.Positions,
                Normals = streams.Normals,
                OutlineNormals = clustered.OutlineNormals,
                Attributes = attributes,
                // A mesh that bends takes no lightmap.
                Uv1 = hasUv1 ? streams.Uv1
                    : lightmapUvs && !isSkinned && targetCount == 0 ? LightmapUv.GenerateBoxChartUv1(streams.Positions, streams.Normals, [.. sourceSections.SelectMany(static s => s.Indices)])
                    : null,
                Sdfs = clustered.Sdfs,
                Joints = isSkinned ? streams.Joints : null,
                Weights = isSkinned ? streams.Weights : null,
                MorphTargets = morphTargets,
                MorphDeltas = bakedMorphDeltas,
            };

            if (clustered.Pages is { Count: > 1 } pages)
            {
                var (streamed, pageChunks) = ClusterDagBuilder.BuildStreamedBakedMesh(baked, pages, meshName);
                foreach (var (chunkId, chunkBytes) in pageChunks)
                    ctx.EmitChunk(chunkId, chunkBytes);
                assets[meshName] = BakedMeshCodec.Encode(streamed);
            }
            else
            {
                var toEncode = primarySkin is int ps
                    ? baked with { Skin = BuildBakedSkin(doc, doc.Skins[ps], ids, jointIndices) }
                    : baked;
                assets[meshName] = BakedMeshCodec.Encode(toEncode);
            }

            var skinVariants = new Dictionary<int, string>();
            for (int si = 0; si < distinctSkins.Count; si++)
            {
                int skinIdx = distinctSkins[si];
                string variant = meshName;
                if (si > 0)
                {
                    variant = $"{meshName}/skin/{si}";
                    while (takenMeshNames.Contains(variant))
                        variant += "_";
                    takenMeshNames.Add(variant);
                    var variantMesh = baked with { Skin = BuildBakedSkin(doc, doc.Skins[skinIdx], ids, jointIndices) };
                    assets[variant] = BakedMeshCodec.Encode(variantMesh);
                }
                skinVariants[skinIdx] = variant;
            }

            foreach (int ni in inScene)
            {
                string variant = doc.Nodes[ni].Skin is int sk && skinVariants.TryGetValue(sk, out string? vName)
                    ? vName
                    : meshName;
                renderers[ni] = (RefOf("icicle.mesh", variant), targetCount);
            }
        }

        byte[] sceneBytes = Encoding.UTF8.GetBytes(BuildSceneJson(doc, orderedSceneNodes, ids, renderers, jointIndices, targets));
        assets["scene"] = sceneBytes;

        var animNames = AssignNames(doc.Animations.Select(static a => a.Name).ToArray(), "animation");
        var rootTracks = RootTrackExtractor.Of(doc, ctx.Settings, ids, animNames.Select(static name => name["animation/".Length..]));
        for (int ai = 0; ai < doc.Animations.Count; ai++)
            assets[animNames[ai]] = BakeClip(doc, doc.Animations[ai], animNames[ai]["animation/".Length..], ids, targets, rootTracks);

        if (doc.Vrm is GltfVrmExtension vrm)
        {
            var vrmObj = new JsonObject();
            foreach (var (extKey, extVal) in vrm.NormalizedVrmcExtensions)
                vrmObj[extKey] = extVal.DeepClone();

            var nodeArr = new JsonArray();
            for (int ni = 0; ni < doc.Nodes.Count; ni++)
                nodeArr.Add(ids.TryGetValue(ni, out string? sid) ? (JsonNode?)JsonValue.Create(sid) : null);
            vrmObj["nodes"] = nodeArr;

            var matArr = new JsonArray();
            foreach (string mName in materialNames)
                matArr.Add((JsonNode?)JsonValue.Create(MaterialRef(mName)));
            vrmObj["materials"] = matArr;

            if (vrm.HumanoidBones.TryGetValue("head", out int headIdx) && ids.ContainsKey(headIdx))
            {
                var lookAtRest = new JsonObject
                {
                    ["head"] = RotationJson(ModelRotation(doc, headIdx)),
                };
                if (BuildEyeRest(doc, vrm, ids, "leftEye") is JsonObject leftEye)
                    lookAtRest["leftEye"] = leftEye;
                if (BuildEyeRest(doc, vrm, ids, "rightEye") is JsonObject rightEye)
                    lookAtRest["rightEye"] = rightEye;
                vrmObj["lookAtRest"] = lookAtRest;
            }

            assets["vrm"] = Encoding.UTF8.GetBytes(JsonUtil.ToCompactJson(vrmObj));
        }

        if (renderers.Count > 0)
        {
            var ordered = new Dictionary<string, byte[]>(assets.Count, StringComparer.Ordinal)
            {
                ["scene"] = sceneBytes,
            };
            foreach (var (k, v) in assets)
            {
                if (k != "scene")
                    ordered[k] = v;
            }
            return ordered;
        }
        return assets;
    }

    private static string[] AssignNames(string?[] rawNames, string prefix)
    {
        var usable = new string?[rawNames.Length];
        var taken = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < rawNames.Length; i++)
        {
            string? n = rawNames[i];
            if (!string.IsNullOrEmpty(n) && n.IndexOfAny(ForbiddenAssetNameChars) < 0)
            {
                usable[i] = n;
                taken.Add(n);
            }
        }

        var given = new HashSet<string>(StringComparer.Ordinal);
        // `taken` only grows, so each duplicate resumes probing at its base name's last suffix.
        var nextSuffix = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new string[rawNames.Length];
        for (int i = 0; i < rawNames.Length; i++)
        {
            string? own = usable[i];
            string name = own ?? i.ToString(CultureInfo.InvariantCulture);
            if (own is not null && given.Add(own))
            {
                // First occurrence keeps its exact name.
            }
            else
            {
                int n = own is not null ? nextSuffix.GetValueOrDefault(own, 1) : 1;
                for (; taken.Contains(name); n++)
                {
                    name = own is null
                        ? $"{i}{new string('_', n)}"
                        : $"{own}.{n}";
                }
                if (own is not null)
                    nextSuffix[own] = n;
                taken.Add(name);
            }
            result[i] = $"{prefix}/{name}";
        }
        return result;
    }

    private static (List<int> Order, Dictionary<int, string> Ids) BuildSceneIds(GltfDocument doc)
    {
        int[] roots;
        if (doc.DefaultScene is int ds)
            roots = doc.Scenes[ds].Nodes;
        else if (doc.Scenes.Count > 0)
            roots = doc.Scenes[0].Nodes;
        else
            roots = doc.Nodes.Where(static n => n.Parent is null).Select(static n => n.Index).ToArray();

        var order = new List<int>();
        var ids = new Dictionary<int, string>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        long totalIdChars = 0;

        // Explicit pre-order stack: hierarchy depth comes from the file and must not grow the call stack.
        var stack = new Stack<(int Node, string ParentPrefix)>();
        for (int r = roots.Length - 1; r >= 0; r--)
            stack.Push((roots[r], string.Empty));
        while (stack.TryPop(out var top))
        {
            var (nodeIdx, parentPrefix) = top;
            var node = doc.Nodes[nodeIdx];
            string rawName = node.Name ?? string.Empty;
            string segment = rawName.Length > 0
                ? InvalidSceneIdCharRegex().Replace(rawName, "_")
                : string.Empty;
            if (segment.Length == 0)
                segment = $"node{nodeIdx}";

            totalIdChars += parentPrefix.Length + segment.Length;
            if (totalIdChars > MaxSceneIdChars)
                throw new InvalidDataException($"Scene ids of the node hierarchy add up to more than {MaxSceneIdChars} characters; shorten node names or nesting.");
            string id = parentPrefix + segment;
            while (!taken.Add(id))
                id = $"{id}.{nodeIdx}";

            ids[nodeIdx] = id;
            order.Add(nodeIdx);
            string childPrefix = $"{id}/";
            for (int c = node.Children.Length - 1; c >= 0; c--)
                stack.Push((node.Children[c], childPrefix));
        }

        return (order, ids);
    }

    private static Dictionary<int, int> CollectSkeletonJoints(
        GltfDocument doc,
        List<int> orderedNodes,
        Dictionary<int, string> ids)
    {
        var used = new HashSet<int>();
        foreach (int ni in orderedNodes)
        {
            if (doc.Nodes[ni].Skin is not int skinIdx) continue;
            foreach (int joint in doc.Skins[skinIdx].Joints)
            {
                if (!ids.ContainsKey(joint))
                    throw new InvalidDataException($"A joint of \"{ids[ni]}\" is outside the Scene.");
                used.Add(joint);
            }
        }

        var map = new Dictionary<int, int>(used.Count);
        int next = 0;
        foreach (int ni in orderedNodes)
        {
            if (used.Contains(ni))
                map[ni] = next++;
        }
        return map;
    }

    private static Dictionary<int, uint> BuildAnimationTargets(List<int> orderedNodes, Dictionary<int, string> ids)
    {
        var targets = new Dictionary<int, uint>(orderedNodes.Count);
        var byHash = new Dictionary<uint, string>(orderedNodes.Count);
        foreach (int ni in orderedNodes)
        {
            string path = ids[ni];
            uint tid = AnimationCodec.TargetId(path);
            if (byHash.TryGetValue(tid, out string? other))
                throw new InvalidOperationException($"Target Id {tid} collides for \"{other}\" and \"{path}\".");
            byHash[tid] = path;
            targets[ni] = tid;
        }
        return targets;
    }

    private static BakedSkin BuildBakedSkin(
        GltfDocument doc,
        GltfSkin skin,
        Dictionary<int, string> ids,
        Dictionary<int, int> jointIndices)
    {
        int count = skin.Joints.Length;
        string?[] jointNames = new string?[count];
        uint[]? skelIndices = new uint[count];
        bool allInSkeleton = true;
        for (int i = 0; i < count; i++)
        {
            int jNode = skin.Joints[i];
            jointNames[i] = ids.TryGetValue(jNode, out string? sid) ? sid : null;
            if (jointIndices.TryGetValue(jNode, out int ji))
                skelIndices[i] = (uint)ji;
            else
                allInSkeleton = false;
        }

        float[] ibm;
        if (skin.InverseBindMatrices is int ibmIdx)
        {
            float[] decoded = doc.ReadAccessorAsFloats(ibmIdx);
            if (decoded.Length < count * 16)
                throw new InvalidDataException("The inverse bind matrix accessor has fewer matrices than the Skin has Joints.");
            ibm = decoded.Length == count * 16 ? decoded : decoded[..(count * 16)];
        }
        else
        {
            ibm = new float[count * 16];
            for (int i = 0; i < count; i++)
                IdentityMat4.CopyTo(ibm, i * 16);
        }

        return new BakedSkin
        {
            Joints = jointNames,
            SkeletonIndices = allInSkeleton ? skelIndices : null,
            InverseBindMatrices = ibm,
        };
    }

    private static byte[] BakeClip(
        GltfDocument doc,
        GltfAnimation animation,
        string name,
        Dictionary<int, string> ids,
        Dictionary<int, uint> targets,
        RootTrackExtractor? rootTracks)
    {
        var channels = new List<AnimationChannelData>();
        var targetPaths = new Dictionary<uint, string>();

        foreach (var ch in animation.Channels)
        {
            if (ch.TargetNode is not int nodeIdx || ch.TargetPath is null) continue;
            if (!targets.TryGetValue(nodeIdx, out uint tid)) continue;

            var sampler = animation.Samplers[ch.Sampler];
            AnimationInterpolation interp = sampler.Interpolation switch
            {
                "STEP" => AnimationInterpolation.Step,
                "LINEAR" => AnimationInterpolation.Linear,
                "CUBICSPLINE" => AnimationInterpolation.CubicSpline,
                _ => throw new InvalidDataException($"Unsupported animation interpolation \"{sampler.Interpolation}\"."),
            };

            float[] times = doc.ReadAccessorAsFloats(sampler.Input);
            float[] values = doc.ReadAccessorAsFloats(sampler.Output);
            int samples = times.Length * (interp == AnimationInterpolation.CubicSpline ? 3 : 1);
            if (ch.TargetPath == "weights" && samples > 0)
            {
                if (values.Length % samples != 0)
                    throw new InvalidDataException("The output does not contain whole Morph weight samples.");
                int width = values.Length / samples;
                if (width > MaxMorphTargets)
                {
                    float[] kept = new float[samples * MaxMorphTargets];
                    for (int s = 0; s < samples; s++)
                        Array.Copy(values, s * width, kept, s * MaxMorphTargets, MaxMorphTargets);
                    values = kept;
                }
            }

            targetPaths[tid] = ids[nodeIdx];
            string path = ch.TargetPath == "weights" ? "morphWeights" : ch.TargetPath;
            channels.Add(new AnimationChannelData(tid, path, times, values, interp));
        }

        var root = rootTracks?.Take(name, channels, targets);
        channels.Sort(static (a, b) =>
        {
            int cmp = a.Target.CompareTo(b.Target);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Path, b.Path);
        });
        return AnimationCodec.EncodeBinary(new AnimationClipData(channels, TargetPaths: targetPaths, Root: root));
    }

    private static string BuildSceneJson(
        GltfDocument doc,
        List<int> orderedNodes,
        Dictionary<int, string> ids,
        Dictionary<int, (string MeshRef, int MorphCount)> renderers,
        Dictionary<int, int> jointIndices,
        Dictionary<int, uint> targets)
    {
        var takenIds = new HashSet<string>(ids.Values, StringComparer.Ordinal);
        string skeletonId = "Skeleton";
        while (takenIds.Contains(skeletonId))
            skeletonId += "_";

        var usedComponents = new SortedSet<string>(StringComparer.Ordinal);
        var entities = new JsonArray();

        foreach (int ni in orderedNodes)
        {
            var node = doc.Nodes[ni];
            string id = ids[ni];
            var comps = new JsonObject();

            if (node.Parent is int pi && ids.TryGetValue(pi, out string? parentId))
            {
                comps["icicle.ChildOf"] = new JsonObject { ["parent"] = parentId };
                usedComponents.Add("icicle.ChildOf");
            }
            if (renderers.TryGetValue(ni, out var rend))
            {
                comps["icicle.MeshRenderer"] = new JsonObject { ["mesh"] = rend.MeshRef };
                usedComponents.Add("icicle.MeshRenderer");
                if (node.Skin is not null)
                {
                    comps["icicle.SkinnedMesh"] = new JsonObject { ["skeleton"] = skeletonId };
                    usedComponents.Add("icicle.SkinnedMesh");
                }
                if (rend.MorphCount > 0)
                {
                    float[]? weights = node.Weights is { Length: > 0 }
                        ? node.Weights
                        : (node.Mesh is int mi ? doc.Meshes[mi].Weights : null);
                    var wArr = new JsonArray();
                    for (int i = 0; i < MaxMorphTargets; i++)
                    {
                        float w = i < rend.MorphCount && weights is not null && i < weights.Length ? weights[i] : 0f;
                        wArr.Add((JsonNode?)JsonValue.Create(ValueCodec.ShortestF32(w)));
                    }
                    comps["icicle.MorphWeights"] = new JsonObject { ["weights"] = wArr };
                    usedComponents.Add("icicle.MorphWeights");
                }
            }
            if (jointIndices.TryGetValue(ni, out int jIdx))
            {
                comps["icicle.Joint"] = new JsonObject { ["skeleton"] = skeletonId, ["index"] = jIdx };
                usedComponents.Add("icicle.Joint");
            }

            comps["icicle.AnimationTarget"] = new JsonObject { ["player"] = null, ["id"] = targets[ni] };
            usedComponents.Add("icicle.AnimationTarget");

            var tr = new JsonObject();
            if (node.Translation != Vector3.Zero)
                tr["translation"] = ShortestVec3(node.Translation);
            if (node.Rotation != Quaternion.Identity)
                tr["rotation"] = ShortestRotation(node.Rotation);
            if (node.Scale != Vector3.One)
                tr["scale"] = ShortestVec3(node.Scale);
            comps["icicle.Transform"] = tr;
            usedComponents.Add("icicle.Transform");

            entities.Add((JsonNode?)new JsonObject
            {
                ["id"] = id,
                ["components"] = comps,
            });
        }

        if (jointIndices.Count > 0)
        {
            entities.Add((JsonNode?)new JsonObject
            {
                ["id"] = skeletonId,
                ["components"] = new JsonObject { ["icicle.Skeleton"] = new JsonObject() },
            });
            usedComponents.Add("icicle.Skeleton");
        }

        var compVersions = new JsonObject();
        foreach (string cid in usedComponents)
            compVersions[cid] = 1;

        var root = new JsonObject
        {
            ["format"] = "icicle.scene@1",
            ["components"] = compVersions,
            ["entities"] = entities,
        };

        var buf = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buf, IndentedWriterOptions))
        {
            root.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(buf.WrittenSpan) + "\n";
    }

    private static (VertexStreams Streams, uint[] Indices) BuildPrimitiveStreams(
        GltfDocument doc,
        string what,
        GltfPrimitive p,
        int? tangentUv,
        MorphDeltaBuilder deltas,
        int targetCount,
        Action warnInfluences)
    {
        int posAccIdx = p.Attributes["POSITION"];
        var posAcc = doc.Accessors[posAccIdx];
        if (posAcc.Type != GltfAccessorType.Vec3)
            throw new InvalidDataException($"{what}: POSITION accessor must be VEC3.");

        int vertexCount = posAcc.Count;
        float[] srcPositions = doc.ReadAccessorAsFloats(posAccIdx);
        for (int v = 0; v < vertexCount; v++)
        {
            int o = v * 3;
            if (!float.IsFinite(srcPositions[o]) || !float.IsFinite(srcPositions[o + 1]) || !float.IsFinite(srcPositions[o + 2]))
                throw new InvalidDataException($"{what}: the position of its vertex {v} is not a finite number.");
        }

        uint[] rawIndices;
        if (p.Indices is int idxAccIdx)
        {
            rawIndices = doc.ReadAccessorAsUInt32(idxAccIdx);
            for (int k = 0; k < rawIndices.Length; k++)
            {
                if (rawIndices[k] >= (uint)vertexCount)
                {
                    throw new InvalidDataException(
                        $"{what}: index {rawIndices[k]} at corner {k} is out of range for {vertexCount} vertices.");
                }
            }
        }
        else
        {
            rawIndices = IdentityIndices(vertexCount);
        }

        if (p.Mode == ModeTriangles && rawIndices.Length % 3 != 0)
            throw new InvalidDataException($"{what}: TRIANGLES index count {rawIndices.Length} is not a multiple of 3.");

        uint[] list = ToTriangleList(p.Mode, rawIndices);

        float[]? srcNormals = p.Attributes.TryGetValue("NORMAL", out int normIdx)
            ? RequireVertexCount(doc.ReadAccessorAsFloats(normIdx), vertexCount, 3, what, "NORMAL")
            : null;
        bool hasProvidedTangent = srcNormals is not null && p.Attributes.ContainsKey("TANGENT");
        float[]? srcTangents = hasProvidedTangent
            ? RequireVertexCount(doc.ReadAccessorAsFloats(p.Attributes["TANGENT"]), vertexCount, 4, what, "TANGENT")
            : null;
        float[]? srcUv0 = p.Attributes.TryGetValue("TEXCOORD_0", out int uv0Idx)
            ? RequireVertexCount(doc.ReadAccessorAsFloats(uv0Idx), vertexCount, 2, what, "TEXCOORD_0")
            : null;
        float[]? srcUv1 = p.Attributes.TryGetValue("TEXCOORD_1", out int uv1Idx)
            ? RequireVertexCount(doc.ReadAccessorAsFloats(uv1Idx), vertexCount, 2, what, "TEXCOORD_1")
            : null;

        float[]? srcColor = null;
        int colorStride = 0;
        if (p.Attributes.TryGetValue("COLOR_0", out int colIdx))
        {
            colorStride = doc.Accessors[colIdx].ComponentCount;
            if (colorStride is not (3 or 4))
                throw new InvalidDataException($"{what}: COLOR_0 must be VEC3 or VEC4.");
            srcColor = RequireVertexCount(doc.ReadAccessorAsFloats(colIdx), vertexCount, colorStride, what, "COLOR_0");
        }

        // Collect JOINTS_n / WEIGHTS_n pairs sorted by numeric suffix.
        var skinSets = new List<(int SetIndex, uint[] Joints, float[] Weights)>();
        foreach (var (semantic, jAccIdx) in p.Attributes)
        {
            var m = JointsSemanticRegex().Match(semantic);
            if (!m.Success) continue;
            string suffix = m.Groups[1].Value;
            if (!p.Attributes.TryGetValue($"WEIGHTS_{suffix}", out int wAccIdx))
                throw new InvalidDataException($"Joint attribute \"{semantic}\" has no matching weight attribute.");
            int setIndex = int.Parse(suffix, CultureInfo.InvariantCulture);
            uint[] jArr = doc.ReadAccessorAsUInt32(jAccIdx);
            float[] wArr = doc.ReadAccessorAsFloats(wAccIdx);
            if (jArr.Length < vertexCount * 4 || wArr.Length < vertexCount * 4)
                throw new InvalidDataException($"{what}: {semantic}/WEIGHTS_{suffix} has fewer elements than POSITION.");
            skinSets.Add((setIndex, jArr, wArr));
        }
        skinSets.Sort(static (a, b) => a.SetIndex.CompareTo(b.SetIndex));

        int primTargets = Math.Min(targetCount, p.Targets.Count);
        var morphPos = new float[]?[primTargets];
        var morphNorm = new float[]?[primTargets];
        for (int t = 0; t < primTargets; t++)
        {
            if (p.Targets[t].TryGetValue("POSITION", out int mpIdx))
                morphPos[t] = RequireVertexCount(doc.ReadAccessorAsFloats(mpIdx), vertexCount, 3, what, $"targets[{t}].POSITION");
            if (p.Targets[t].TryGetValue("NORMAL", out int mnIdx))
                morphNorm[t] = RequireVertexCount(doc.ReadAccessorAsFloats(mnIdx), vertexCount, 3, what, $"targets[{t}].NORMAL");
        }

        string tangentUvKey = $"TEXCOORD_{tangentUv}";
        float[]? tuv = tangentUv is not null && !hasProvidedTangent && p.Attributes.TryGetValue(tangentUvKey, out int tuvIdx)
            ? RequireVertexCount(doc.ReadAccessorAsFloats(tuvIdx), vertexCount, 2, what, tangentUvKey)
            : null;

        var weldFloats = new List<(float[] Values, int Stride)> { (srcPositions, 3) };
        if (srcNormals is not null) weldFloats.Add((srcNormals, 3));
        if (srcTangents is not null) weldFloats.Add((srcTangents, 4));
        if (srcUv0 is not null) weldFloats.Add((srcUv0, 2));
        if (srcUv1 is not null) weldFloats.Add((srcUv1, 2));
        if (tuv is not null) weldFloats.Add((tuv, 2));
        if (srcColor is not null) weldFloats.Add((srcColor, colorStride));
        foreach (var set in skinSets) weldFloats.Add((set.Weights, 4));
        foreach (float[]? mp in morphPos) if (mp is not null) weldFloats.Add((mp, 3));
        foreach (float[]? mn in morphNorm) if (mn is not null) weldFloats.Add((mn, 3));
        uint[] welded = WeldIdenticalVertices(list, vertexCount, weldFloats, [.. skinSets.Select(static s => s.Joints)]);
        bool anyWelded = !ReferenceEquals(welded, list);
        list = welded;

        float[]? flat = srcNormals is null
            ? ComputeFlatNormals(list, posAcc.ComponentType == GltfComponentType.Float ? null : doc.ReadAccessorAsDoubles(posAccIdx), srcPositions)
            : null;

        float[]? generatedTangents = null;
        if (tuv is not null && list.Length > 0)
        {
            float[] cornerPos = GatherPerCorner(list, srcPositions, 3);
            float[] cornerNorm = flat ?? GatherPerCorner(list, srcNormals!, 3);
            float[] cornerUv = GatherPerCorner(list, tuv, 2);
            generatedTangents = TangentGenerator.GenerateCornerTangents(cornerPos, cornerNorm, cornerUv);
        }

        uint[]? firstCorners = null;
        uint[] outIndices = list;
        if (flat is not null || generatedTangents is not null || anyWelded)
            (outIndices, firstCorners) = SplitCorners(list, flat, generatedTangents);

        int outCount = firstCorners?.Length ?? vertexCount;
        var streams = new VertexStreams(outCount);
        var influences = skinSets.Count > 0 ? new List<(ushort Joint, float Weight, int Order)>(skinSets.Count * 4) : null;

        for (int i = 0; i < outCount; i++)
        {
            int k = firstCorners is not null ? (int)firstCorners[i] : 0;
            int v = firstCorners is not null ? (int)list[k] : i;

            streams.Positions[i * 3] = srcPositions[v * 3];
            streams.Positions[i * 3 + 1] = srcPositions[v * 3 + 1];
            streams.Positions[i * 3 + 2] = srcPositions[v * 3 + 2];

            if (flat is not null)
            {
                streams.Normals[i * 7] = flat[k * 3];
                streams.Normals[i * 7 + 1] = flat[k * 3 + 1];
                streams.Normals[i * 7 + 2] = flat[k * 3 + 2];
            }
            else
            {
                streams.Normals[i * 7] = srcNormals![v * 3];
                streams.Normals[i * 7 + 1] = srcNormals[v * 3 + 1];
                streams.Normals[i * 7 + 2] = srcNormals[v * 3 + 2];
            }

            if (generatedTangents is not null)
            {
                streams.Normals[i * 7 + 3] = generatedTangents[k * 4];
                streams.Normals[i * 7 + 4] = generatedTangents[k * 4 + 1];
                streams.Normals[i * 7 + 5] = generatedTangents[k * 4 + 2];
                streams.Normals[i * 7 + 6] = generatedTangents[k * 4 + 3];
            }
            else if (srcTangents is not null)
            {
                streams.Normals[i * 7 + 3] = srcTangents[v * 4];
                streams.Normals[i * 7 + 4] = srcTangents[v * 4 + 1];
                streams.Normals[i * 7 + 5] = srcTangents[v * 4 + 2];
                streams.Normals[i * 7 + 6] = srcTangents[v * 4 + 3];
            }

            if (srcUv0 is not null)
            {
                streams.Uvs[i * 2] = srcUv0[v * 2];
                streams.Uvs[i * 2 + 1] = srcUv0[v * 2 + 1];
            }
            if (srcUv1 is not null)
            {
                streams.Uv1[i * 2] = srcUv1[v * 2];
                streams.Uv1[i * 2 + 1] = srcUv1[v * 2 + 1];
            }
            if (srcColor is not null)
            {
                int co = v * colorStride;
                uint r = ToUnorm8(srcColor[co]);
                uint g = ToUnorm8(srcColor[co + 1]);
                uint b = ToUnorm8(srcColor[co + 2]);
                uint a = colorStride == 4 ? ToUnorm8(srcColor[co + 3]) : 255u;
                streams.Colors[i] = r | (g << 8) | (b << 16) | (a << 24);
            }

            WriteInfluences(skinSets, v, streams, i, influences, warnInfluences);

            if (targetCount > 0)
            {
                for (int t = 0; t < primTargets; t++)
                {
                    float[]? mp = morphPos[t];
                    float[]? mn = morphNorm[t];
                    float dpx = mp is not null ? mp[v * 3] : 0f;
                    float dpy = mp is not null ? mp[v * 3 + 1] : 0f;
                    float dpz = mp is not null ? mp[v * 3 + 2] : 0f;
                    float dnx = mn is not null ? mn[v * 3] : 0f;
                    float dny = mn is not null ? mn[v * 3 + 1] : 0f;
                    float dnz = mn is not null ? mn[v * 3 + 2] : 0f;
                    if (dpx == 0f && dpy == 0f && dpz == 0f && dnx == 0f && dny == 0f && dnz == 0f)
                        continue;
                    deltas.Targets.Add((byte)t);
                    deltas.Positions.Add(dpx);
                    deltas.Positions.Add(dpy);
                    deltas.Positions.Add(dpz);
                    deltas.Normals.Add(dnx);
                    deltas.Normals.Add(dny);
                    deltas.Normals.Add(dnz);
                }
                deltas.Offsets.Add((uint)deltas.Targets.Count);
            }
        }

        return (streams, outIndices);
    }

    private static void WriteInfluences(
        List<(int SetIndex, uint[] Joints, float[] Weights)> sets,
        int vertex,
        VertexStreams into,
        int at,
        List<(ushort Joint, float Weight, int Order)>? scratch,
        Action warn)
    {
        if (sets.Count == 0)
        {
            into.Weights[at * 4] = 65535;
            return;
        }

        scratch!.Clear();
        int nonzero = 0;
        for (int s = 0; s < sets.Count; s++)
        {
            uint[] jArr = sets[s].Joints;
            float[] wArr = sets[s].Weights;
            int baseIdx = vertex * 4;
            for (int c = 0; c < 4; c++)
            {
                float w = wArr[baseIdx + c];
                if (!float.IsFinite(w) || w < 0f)
                    throw new InvalidDataException("A joint weight must be finite and nonnegative.");
                uint j = jArr[baseIdx + c];
                if (j > ushort.MaxValue)
                    throw new InvalidDataException($"Joint index {j} exceeds maximum supported value {ushort.MaxValue}.");
                if (w > 0f)
                {
                    scratch.Add(((ushort)j, w, nonzero++));
                }
            }
        }

        if (nonzero == 0)
            throw new InvalidDataException("A skinned vertex must have at least one nonzero joint weight.");

        if (nonzero > 4)
        {
            scratch.Sort(static (a, b) =>
            {
                int cmp = b.Weight.CompareTo(a.Weight);
                return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
            });
            warn();
        }

        int kept = Math.Min(4, scratch.Count);
        double sum = 0.0;
        for (int i = 0; i < kept; i++)
            sum += scratch[i].Weight;

        // Cumulative rounding guarantees the four uint16 weights sum exactly to 65535.
        double total = 0.0;
        int quantized = 0;
        for (int i = 0; i < 4; i++)
        {
            if (i < kept)
            {
                total += scratch[i].Weight;
                into.Joints[at * 4 + i] = scratch[i].Joint;
            }
            int next = (int)MipmapGenerator.JsRound((total / sum) * 65535.0);
            into.Weights[at * 4 + i] = (ushort)(next - quantized);
            quantized = next;
        }
    }

    private static float[] ComputeFlatNormals(uint[] list, double[]? posDoubles, float[] posFloats)
    {
        float[] output = new float[list.Length * 3];
        for (int k = 0; k < list.Length; k += 3)
        {
            int a = (int)list[k] * 3;
            int b = (int)list[k + 1] * 3;
            int c = (int)list[k + 2] * 3;
            double ax, ay, az, bx, by, bz, cx, cy, cz;
            if (posDoubles is not null)
            {
                ax = posDoubles[a]; ay = posDoubles[a + 1]; az = posDoubles[a + 2];
                bx = posDoubles[b]; by = posDoubles[b + 1]; bz = posDoubles[b + 2];
                cx = posDoubles[c]; cy = posDoubles[c + 1]; cz = posDoubles[c + 2];
            }
            else
            {
                ax = posFloats[a]; ay = posFloats[a + 1]; az = posFloats[a + 2];
                bx = posFloats[b]; by = posFloats[b + 1]; bz = posFloats[b + 2];
                cx = posFloats[c]; cy = posFloats[c + 1]; cz = posFloats[c + 2];
            }
            double e1x = bx - ax, e1y = by - ay, e1z = bz - az;
            double e2x = cx - ax, e2y = cy - ay, e2z = cz - az;
            double nx = e1y * e2z - e1z * e2y;
            double ny = e1z * e2x - e1x * e2z;
            double nz = e1x * e2y - e1y * e2x;
            double len = Math.Sqrt(nx * nx + ny * ny + nz * nz);
            if (len == 0.0) len = 1.0;
            float fx = (float)(nx / len), fy = (float)(ny / len), fz = (float)(nz / len);
            int dst = k * 3;
            output[dst] = fx; output[dst + 1] = fy; output[dst + 2] = fz;
            output[dst + 3] = fx; output[dst + 4] = fy; output[dst + 5] = fz;
            output[dst + 6] = fx; output[dst + 7] = fy; output[dst + 8] = fz;
        }
        return output;
    }

    // One output vertex per distinct (source vertex, per-corner normal, per-corner tangent), numbered by first corner.
    private static (uint[] Ids, uint[] First) SplitCorners(uint[] list, float[]? cornerNormals, float[]? cornerTangents)
    {
        int width = 1 + (cornerNormals is null ? 0 : 3) + (cornerTangents is null ? 0 : 4);
        int[] rows = new int[list.Length * width];
        for (int k = 0; k < list.Length; k++)
        {
            int at = k * width;
            rows[at++] = (int)list[k];
            for (int c = 0; cornerNormals is not null && c < 3; c++)
                rows[at++] = RowIds.CanonicalFloatBits(cornerNormals[k * 3 + c]);
            for (int c = 0; cornerTangents is not null && c < 4; c++)
                rows[at++] = RowIds.CanonicalFloatBits(cornerTangents[k * 4 + c]);
        }
        return RowIds.Compute(rows, width);
    }

    // Points every corner at the first source vertex equal to its own in every kept stream, so unwelded input
    // (non-indexed, or a vertex per corner) shares vertices across triangles and the Cluster DAG can simplify it.
    // Returns list itself when no two vertices are equal. Only vertices sharing a position (floats[0]) can be
    // equal, so the full key rows are built for those alone, not for every vertex of an already-welded mesh.
    private static uint[] WeldIdenticalVertices(uint[] list, int vertexCount, List<(float[] Values, int Stride)> floats, uint[][] joints)
    {
        float[] positions = floats[0].Values;
        int[] posRows = new int[checked(vertexCount * 3)];
        for (int i = 0; i < posRows.Length; i++)
            posRows[i] = RowIds.CanonicalFloatBits(positions[i]);
        var (posIds, posFirst) = RowIds.Compute(posRows, 3);
        if (posFirst.Length == vertexCount)
            return list;
        int[] shared = new int[posFirst.Length];
        foreach (uint id in posIds)
            shared[id]++;
        var candidates = new List<int>();
        for (int v = 0; v < vertexCount; v++)
        {
            if (shared[posIds[v]] > 1)
                candidates.Add(v);
        }

        int width = joints.Length * 4;
        foreach (var (_, stride) in floats) width += stride;
        if ((long)candidates.Count * width > Array.MaxLength)
            throw new InvalidDataException($"A primitive is too large to weld: {candidates.Count} vertices share positions across {width} values each.");
        int[] rows = new int[candidates.Count * width];
        int at = 0;
        foreach (int v in candidates)
        {
            foreach (var (values, stride) in floats)
            {
                for (int c = 0; c < stride; c++)
                    rows[at++] = RowIds.CanonicalFloatBits(values[v * stride + c]);
            }
            foreach (uint[] j in joints)
            {
                for (int c = 0; c < 4; c++)
                    rows[at++] = (int)j[v * 4 + c];
            }
        }
        var (ids, first) = RowIds.Compute(rows, width);
        if (first.Length == candidates.Count)
            return list;
        uint[] firstEqual = new uint[vertexCount];
        for (int v = 0; v < vertexCount; v++)
            firstEqual[v] = (uint)v;
        for (int k = 0; k < candidates.Count; k++)
            firstEqual[candidates[k]] = (uint)candidates[(int)first[ids[k]]];
        uint[] welded = new uint[list.Length];
        for (int k = 0; k < list.Length; k++)
            welded[k] = firstEqual[list[k]];
        return welded;
    }

    private static float[] GatherPerCorner(uint[] list, float[] src, int stride)
    {
        float[] dst = new float[list.Length * stride];
        for (int k = 0; k < list.Length; k++)
        {
            int from = (int)list[k] * stride;
            int to = k * stride;
            for (int c = 0; c < stride; c++)
                dst[to + c] = src[from + c];
        }
        return dst;
    }

    private static uint[] ToTriangleList(int mode, uint[] indices)
    {
        if (mode == ModeTriangles)
            return indices;
        int triCount = Math.Max(0, indices.Length - 2);
        uint[] output = new uint[triCount * 3];
        for (int i = 2; i < indices.Length; i++)
        {
            int at = (i - 2) * 3;
            int swap = mode == ModeTriangleStrip ? (i & 1) : 0;
            output[at] = indices[mode == ModeTriangleFan ? 0 : i - 2 + swap];
            output[at + 1] = indices[i - 1 - swap];
            output[at + 2] = indices[i];
        }
        return output;
    }

    private static uint[] IdentityIndices(int count)
    {
        uint[] arr = new uint[count];
        for (int i = 0; i < count; i++) arr[i] = (uint)i;
        return arr;
    }

    private static float[] RequireVertexCount(float[] arr, int vertexCount, int stride, string what, string semantic)
    {
        if (arr.Length < vertexCount * stride)
            throw new InvalidDataException($"{what}: {semantic} accessor has fewer elements than POSITION ({vertexCount}).");
        return arr;
    }

    private static float[] NormalsOnly(float[] normalTangents)
    {
        float[] normals = new float[normalTangents.Length / 7 * 3];
        for (int v = 0; v < normals.Length / 3; v++)
            normalTangents.AsSpan(v * 7, 3).CopyTo(normals.AsSpan(v * 3, 3));
        return normals;
    }

    private static VertexStreams ConcatStreams(List<VertexStreams> parts)
    {
        if (parts.Count == 1) return parts[0];
        int total = 0;
        foreach (var part in parts) total += part.VertexCount;
        var output = new VertexStreams(total);
        int vAt = 0;
        foreach (var part in parts)
        {
            int n = part.VertexCount;
            Array.Copy(part.Positions, 0, output.Positions, vAt * 3, n * 3);
            Array.Copy(part.Normals, 0, output.Normals, vAt * 7, n * 7);
            Array.Copy(part.Uvs, 0, output.Uvs, vAt * 2, n * 2);
            Array.Copy(part.Uv1, 0, output.Uv1, vAt * 2, n * 2);
            Array.Copy(part.Colors, 0, output.Colors, vAt, n);
            Array.Copy(part.Joints, 0, output.Joints, vAt * 4, n * 4);
            Array.Copy(part.Weights, 0, output.Weights, vAt * 4, n * 4);
            vAt += n;
        }
        return output;
    }

    private static uint ToUnorm8(float c)
    {
        float clamped = Math.Clamp(c, 0f, 1f);
        return (uint)MipmapGenerator.JsRound(clamped * 255.0);
    }

    private static Quaternion ModelRotation(GltfDocument doc, int? nodeIdx)
    {
        var rotation = Quaternion.Identity;
        for (int? ni = nodeIdx; ni is int i; ni = doc.Nodes[i].Parent)
            rotation = TransformMath.MultiplyRotations(doc.Nodes[i].Rotation, in rotation);
        return rotation;
    }

    private static JsonObject? BuildEyeRest(GltfDocument doc, GltfVrmExtension vrm, Dictionary<int, string> ids, string bone)
    {
        if (!vrm.HumanoidBones.TryGetValue(bone, out int eyeIdx) || !ids.ContainsKey(eyeIdx))
            return null;
        var eye = doc.Nodes[eyeIdx];
        return new JsonObject
        {
            ["local"] = RotationJson(eye.Rotation),
            ["parent"] = RotationJson(ModelRotation(doc, eye.Parent)),
        };
    }

    private static JsonArray RotationJson(Quaternion v) =>
        new((double)v.X, (double)v.Y, (double)v.Z, (double)v.W);

    private static JsonArray ShortestVec3(Vector3 v) =>
        new(ValueCodec.ShortestF32(v.X), ValueCodec.ShortestF32(v.Y), ValueCodec.ShortestF32(v.Z));

    private static JsonArray ShortestRotation(Quaternion v) =>
        new(ValueCodec.ShortestF32(v.X), ValueCodec.ShortestF32(v.Y), ValueCodec.ShortestF32(v.Z), ValueCodec.ShortestF32(v.W));

    private static bool TryGetInt(JsonNode? node, out int value)
    {
        var whole = JsonSchemaValidator.TryGetInt64(node, out long l) && l is >= int.MinValue and <= int.MaxValue;
        value = whole ? (int)l : 0;
        return whole;
    }
}
