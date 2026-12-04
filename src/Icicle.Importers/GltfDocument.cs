using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Icicle.Importers;

public enum GltfComponentType
{
    Byte = 5120,
    UnsignedByte = 5121,
    Short = 5122,
    UnsignedShort = 5123,
    UnsignedInt = 5125,
    Float = 5126,
}

public enum GltfAccessorType
{
    Scalar,
    Vec2,
    Vec3,
    Vec4,
    Mat2,
    Mat3,
    Mat4,
}

public enum GltfVrmVersion
{
    Vrm0,
    Vrm1,
}

public sealed record GltfBuffer(byte[] Data, int ByteLength, string? Uri);

public sealed record GltfBufferView(int Buffer, int ByteOffset, int ByteLength, int? ByteStride, int? Target);

public sealed record GltfSparseAccessor(
    int Count,
    int IndicesBufferView,
    int IndicesByteOffset,
    GltfComponentType IndicesComponentType,
    int ValuesBufferView,
    int ValuesByteOffset);

public sealed record GltfAccessor(
    int? BufferView,
    int ByteOffset,
    GltfComponentType ComponentType,
    bool Normalized,
    int Count,
    GltfAccessorType Type,
    GltfSparseAccessor? Sparse)
{
    public int ComponentCount => Type switch
    {
        GltfAccessorType.Scalar => 1,
        GltfAccessorType.Vec2 => 2,
        GltfAccessorType.Vec3 => 3,
        GltfAccessorType.Vec4 => 4,
        GltfAccessorType.Mat2 => 4,
        GltfAccessorType.Mat3 => 9,
        GltfAccessorType.Mat4 => 16,
        _ => throw new InvalidDataException($"Unsupported accessor type {Type}."),
    };
}

public sealed record GltfScene(string? Name, int[] Nodes);

public sealed class GltfNode
{
    public required int Index { get; init; }
    public string? Name { get; init; }
    public required int[] Children { get; init; }
    public int? Parent { get; internal set; }
    public int? Mesh { get; init; }
    public int? Skin { get; init; }
    public float[]? Weights { get; init; }
    public Vector3 Translation { get; init; }
    public Vector4 Rotation { get; init; }
    public Vector3 Scale { get; init; }
    public float[]? Matrix { get; init; }
}

public sealed record GltfPrimitive(
    IReadOnlyDictionary<string, int> Attributes,
    int? Indices,
    int? Material,
    int Mode,
    IReadOnlyList<IReadOnlyDictionary<string, int>> Targets);

public sealed record GltfMesh(
    string? Name,
    float[] Weights,
    string[]? TargetNames,
    IReadOnlyList<GltfPrimitive> Primitives);

public sealed record GltfSkin(string? Name, int[] Joints, int? InverseBindMatrices, int? Skeleton);

public sealed record GltfAnimationSampler(int Input, int Output, string Interpolation);

public sealed record GltfAnimationChannel(int Sampler, int? TargetNode, string? TargetPath);

public sealed record GltfAnimation(
    string? Name,
    IReadOnlyList<GltfAnimationSampler> Samplers,
    IReadOnlyList<GltfAnimationChannel> Channels);

public sealed record GltfTexture(string? Name, int? Source, int? Sampler);

public sealed record GltfSampler(int? MagFilter, int? MinFilter, int WrapS, int WrapT);

public sealed record GltfImage(string? Name, string? Uri, string? MimeType, int? BufferView, byte[]? Bytes);

public sealed record GltfMaterial(
    string? Name,
    JsonObject RawJson,
    int? NormalTextureIndex,
    int NormalTextureTexCoord);

public sealed record GltfVrmMorphBind(int Node, int Index, float Weight);
public sealed record GltfVrmMaterialColorBind(int Material, string Type, float[] TargetValue);
public sealed record GltfVrmTextureTransformBind(int Material, float[] Scale, float[] Offset);

public sealed record GltfVrmExpression(
    string Name,
    bool IsPreset,
    bool IsBinary,
    string OverrideMouth,
    string OverrideBlink,
    string OverrideLookAt,
    IReadOnlyList<GltfVrmMorphBind> MorphTargetBinds,
    IReadOnlyList<GltfVrmMaterialColorBind> MaterialColorBinds,
    IReadOnlyList<GltfVrmTextureTransformBind> TextureTransformBinds);

public readonly record struct GltfVrmRangeMap(float InputMaxValue, float OutputScale);

public sealed record GltfVrmLookAt(
    string Type,
    Vector3 OffsetFromHeadBone,
    GltfVrmRangeMap HorizontalInner,
    GltfVrmRangeMap HorizontalOuter,
    GltfVrmRangeMap VerticalDown,
    GltfVrmRangeMap VerticalUp);

public sealed record GltfVrmSpringCollider(int Node, string Shape, Vector3 Offset, Vector3 Tail, float Radius);
public sealed record GltfVrmSpringJoint(int Node, float Stiffness, float GravityPower, Vector3 GravityDir, float DragForce, float HitRadius);
public sealed record GltfVrmSpring(IReadOnlyList<GltfVrmSpringJoint> Joints, IReadOnlyList<int> ColliderGroups, int? Center);

public sealed record GltfVrmSpringBone(
    IReadOnlyList<GltfVrmSpringCollider> Colliders,
    IReadOnlyList<IReadOnlyList<int>> ColliderGroups,
    IReadOnlyList<GltfVrmSpring> Springs);

public sealed record GltfVrmExtension(
    GltfVrmVersion Version,
    string SpecVersion,
    IReadOnlyDictionary<string, int> HumanoidBones,
    IReadOnlyList<GltfVrmExpression> Expressions,
    GltfVrmLookAt LookAt,
    GltfVrmSpringBone? SpringBone,
    IReadOnlyDictionary<string, JsonObject> NormalizedVrmcExtensions,
    IReadOnlyList<JsonObject>? Vrm0MaterialProperties = null);

/// <summary>
/// Pure managed, reflection-free glTF 2.0 / GLB 2.0 parser with strict container/buffer bounds
/// validation and VRM 1.0 (<c>VRMC_*</c>) + VRM 0.x (<c>VRM</c>) extension support.
/// </summary>
public sealed class GltfDocument
{
    public const uint GlbMagic = 0x46546C67u;      // "glTF"
    public const uint GlbChunkJson = 0x4E4F534Au;  // "JSON"
    public const uint GlbChunkBin = 0x004E4942u;   // "BIN\0"

    private const int DefaultWrap = 10497; // REPEAT
    private const int DefaultPrimitiveMode = 4; // TRIANGLES
    private const long MaxZeroInitAccessorValues = 64L * 1024 * 1024;

    private static readonly JsonDocumentOptions StrictJsonOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
    };

    private static readonly Dictionary<string, string> Vrm0PresetMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["joy"] = "happy",
        ["angry"] = "angry",
        ["sorrow"] = "sad",
        ["fun"] = "relaxed",
        ["a"] = "aa",
        ["i"] = "ih",
        ["u"] = "ou",
        ["e"] = "ee",
        ["o"] = "oh",
        ["blink"] = "blink",
        ["blink_l"] = "blinkLeft",
        ["blink_r"] = "blinkRight",
        ["lookup"] = "lookUp",
        ["lookdown"] = "lookDown",
        ["lookleft"] = "lookLeft",
        ["lookright"] = "lookRight",
        ["neutral"] = "neutral",
    };

    private static readonly Dictionary<string, string> Vrm0ColorPropMap = new(StringComparer.Ordinal)
    {
        ["_Color"] = "color",
        ["_ShadeColor"] = "shadeColor",
        ["_EmissionColor"] = "emissionColor",
        ["_RimColor"] = "rimColor",
        ["_OutlineColor"] = "outlineColor",
    };

    private GltfDocument(
        JsonObject rootJson,
        int? defaultScene,
        IReadOnlyList<GltfBuffer> buffers,
        IReadOnlyList<GltfBufferView> bufferViews,
        IReadOnlyList<GltfAccessor> accessors,
        IReadOnlyList<GltfScene> scenes,
        IReadOnlyList<GltfNode> nodes,
        IReadOnlyList<GltfMesh> meshes,
        IReadOnlyList<GltfSkin> skins,
        IReadOnlyList<GltfAnimation> animations,
        IReadOnlyList<GltfTexture> textures,
        IReadOnlyList<GltfSampler> samplers,
        IReadOnlyList<GltfImage> images,
        IReadOnlyList<GltfMaterial> materials,
        GltfVrmExtension? vrm)
    {
        RootJson = rootJson;
        DefaultScene = defaultScene;
        Buffers = buffers;
        BufferViews = bufferViews;
        Accessors = accessors;
        Scenes = scenes;
        Nodes = nodes;
        Meshes = meshes;
        Skins = skins;
        Animations = animations;
        Textures = textures;
        Samplers = samplers;
        Images = images;
        Materials = materials;
        Vrm = vrm;
    }

    public JsonObject RootJson { get; }
    public JsonObject? Extensions => RootJson["extensions"] as JsonObject;
    public int? DefaultScene { get; }
    public IReadOnlyList<GltfBuffer> Buffers { get; }
    public IReadOnlyList<GltfBufferView> BufferViews { get; }
    public IReadOnlyList<GltfAccessor> Accessors { get; }
    public IReadOnlyList<GltfScene> Scenes { get; }
    public IReadOnlyList<GltfNode> Nodes { get; }
    public IReadOnlyList<GltfMesh> Meshes { get; }
    public IReadOnlyList<GltfSkin> Skins { get; }
    public IReadOnlyList<GltfAnimation> Animations { get; }
    public IReadOnlyList<GltfTexture> Textures { get; }
    public IReadOnlyList<GltfSampler> Samplers { get; }
    public IReadOnlyList<GltfImage> Images { get; }
    public IReadOnlyList<GltfMaterial> Materials { get; }
    public GltfVrmExtension? Vrm { get; }

    public static bool IsGlb(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) == GlbMagic;

    public static GltfDocument Parse(
        ReadOnlySpan<byte> bytes,
        IReadOnlyDictionary<string, byte[]>? externalResources = null)
    {
        var (root, binChunk) = ExtractRootAndBin(bytes);
        var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (externalResources is not null)
        {
            foreach (var (k, v) in externalResources)
                resources[k] = v;
        }
        return BuildDocument(root, binChunk, resources);
    }

    public static async Task<GltfDocument> ParseAsync(
        byte[] bytes,
        string basePath,
        Func<string, Task<byte[]>>? readExternalAsync = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var (root, binChunk) = ExtractRootAndBin(bytes);
        var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (readExternalAsync is not null)
        {
            int slash = basePath.LastIndexOf('/');
            string dir = slash >= 0 ? basePath[..(slash + 1)] : string.Empty;
            await LoadExternalUrisAsync(root["buffers"] as JsonArray, dir, readExternalAsync, resources).ConfigureAwait(false);
            await LoadExternalUrisAsync(root["images"] as JsonArray, dir, readExternalAsync, resources).ConfigureAwait(false);
        }
        return BuildDocument(root, binChunk, resources);
    }

    private static async Task LoadExternalUrisAsync(
        JsonArray? list,
        string dir,
        Func<string, Task<byte[]>> readExternalAsync,
        Dictionary<string, byte[]> resources)
    {
        if (list is null) return;
        foreach (var item in list)
        {
            if (item is not JsonObject obj) continue;
            if (!TryGetString(obj["uri"], out string uri) || uri.Length == 0 || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (resources.ContainsKey(uri)) continue;
            string decoded = Uri.UnescapeDataString(uri);
            resources[uri] = await readExternalAsync(dir + decoded).ConfigureAwait(false);
        }
    }

    private static (JsonObject Root, byte[]? BinChunk) ExtractRootAndBin(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0)
            throw new InvalidDataException("glTF payload is empty.");

        if (IsGlb(bytes))
        {
            if (bytes.Length < 12)
                throw new InvalidDataException("GLB header is truncated (expected at least 12 bytes).");
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4));
            if (version != 2u)
                throw new InvalidDataException($"Unsupported GLB version {version}; expected 2.");
            uint totalLength = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4));
            if (totalLength < 12u || totalLength > (uint)bytes.Length)
                throw new InvalidDataException($"GLB declared length {totalLength} is invalid for {bytes.Length} bytes.");

            if (totalLength < 20u)
                throw new InvalidDataException("GLB is missing the required JSON chunk.");

            uint jsonLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
            uint jsonType = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(16, 4));
            if (jsonType != GlbChunkJson)
                throw new InvalidDataException($"First GLB chunk must be JSON (0x{GlbChunkJson:X8}), got 0x{jsonType:X8}.");
            ulong jsonEnd = 20ul + jsonLen;
            if (jsonEnd > totalLength)
                throw new InvalidDataException($"GLB JSON chunk length {jsonLen} extends past total length {totalLength}.");

            JsonObject root = ParseRootJson(bytes.Slice(20, (int)jsonLen));
            byte[]? binChunk = null;
            ulong offset = jsonEnd;
            while (offset < totalLength)
            {
                if (offset + 8ul > totalLength)
                    throw new InvalidDataException($"GLB chunk header at offset {offset} is truncated.");
                uint chunkLen = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice((int)offset, 4));
                uint chunkType = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice((int)offset + 4, 4));
                ulong dataStart = offset + 8ul;
                ulong dataEnd = dataStart + chunkLen;
                if (dataEnd > totalLength)
                    throw new InvalidDataException($"GLB chunk 0x{chunkType:X8} at offset {offset} length {chunkLen} extends past total length {totalLength}.");

                if (chunkType == GlbChunkBin)
                {
                    if (binChunk is not null)
                        throw new InvalidDataException("GLB contains multiple BIN chunks.");
                    binChunk = bytes.Slice((int)dataStart, (int)chunkLen).ToArray();
                }
                offset = dataEnd;
            }
            return (root, binChunk);
        }

        return (ParseRootJson(bytes), null);
    }

    private static JsonObject ParseRootJson(ReadOnlySpan<byte> utf8)
    {
        // Strip UTF-8 BOM if present.
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF)
            utf8 = utf8[3..];
        try
        {
            var node = JsonNode.Parse(utf8, documentOptions: StrictJsonOptions);
            if (node is not JsonObject obj)
                throw new InvalidDataException("glTF root JSON must be an object.");
            if (obj["asset"] is JsonObject asset && TryGetString(asset["version"], out string ver))
            {
                if (ver != "2" && !ver.StartsWith("2.", StringComparison.Ordinal))
                    throw new InvalidDataException($"Unsupported glTF asset version \"{ver}\"; expected 2.x.");
            }
            return obj;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"glTF JSON is malformed: {ex.Message}", ex);
        }
    }

    private static GltfDocument BuildDocument(
        JsonObject root,
        byte[]? binChunk,
        Dictionary<string, byte[]> resources)
    {
        var buffers = ParseBuffers(root["buffers"] as JsonArray, binChunk, resources);
        var bufferViews = ParseBufferViews(root["bufferViews"] as JsonArray, buffers);
        var accessors = ParseAccessors(root["accessors"] as JsonArray, bufferViews);
        var samplers = ParseSamplers(root["samplers"] as JsonArray);
        var images = ParseImages(root["images"] as JsonArray, buffers, bufferViews, resources);
        var textures = ParseTextures(root["textures"] as JsonArray, images.Count, samplers.Count);
        var materials = ParseMaterials(root["materials"] as JsonArray);
        var meshes = ParseMeshes(root["meshes"] as JsonArray, accessors.Count, materials.Count);
        var nodes = ParseNodes(root["nodes"] as JsonArray, meshes.Count);
        var skins = ParseSkins(root["skins"] as JsonArray, nodes.Count, accessors.Count);
        ValidateNodeSkins(nodes, skins.Count);
        var scenes = ParseScenes(root["scenes"] as JsonArray, nodes.Count);
        int? defaultScene = OptIndex(root["scene"], scenes.Count, "scene");
        var animations = ParseAnimations(root["animations"] as JsonArray, accessors.Count, nodes.Count);
        var vrm = ParseVrmExtension(root["extensions"] as JsonObject, nodes, materials);

        return new GltfDocument(
            root,
            defaultScene,
            buffers,
            bufferViews,
            accessors,
            scenes,
            nodes,
            meshes,
            skins,
            animations,
            textures,
            samplers,
            images,
            materials,
            vrm);
    }

    private static List<GltfBuffer> ParseBuffers(
        JsonArray? arr,
        byte[]? binChunk,
        Dictionary<string, byte[]> resources)
    {
        var list = new List<GltfBuffer>(arr?.Count ?? 0);
        if (arr is null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            var obj = RequireObj(arr[i], $"buffers[{i}]");
            int byteLength = RequireNonNegativeInt(obj["byteLength"], $"buffers[{i}].byteLength");
            string? uri = TryGetString(obj["uri"], out string u) ? u : null;
            byte[] data;
            if (uri is null)
            {
                if (i == 0 && binChunk is not null)
                    data = binChunk;
                else
                    throw new InvalidDataException($"buffers[{i}] has no uri and no GLB BIN chunk.");
            }
            else if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                (data, _) = DecodeDataUri(uri, $"buffers[{i}].uri");
            }
            else if (resources.TryGetValue(uri, out byte[]? ext))
            {
                data = ext;
            }
            else
            {
                throw new InvalidDataException($"buffers[{i}] references unresolved external uri \"{uri}\".");
            }

            if (data.Length < byteLength)
                throw new InvalidDataException($"buffers[{i}] has {data.Length} bytes, fewer than declared byteLength {byteLength}.");
            list.Add(new GltfBuffer(data, byteLength, uri));
        }
        return list;
    }

    private static List<GltfBufferView> ParseBufferViews(JsonArray? arr, List<GltfBuffer> buffers)
    {
        var list = new List<GltfBufferView>(arr?.Count ?? 0);
        if (arr is null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            var obj = RequireObj(arr[i], $"bufferViews[{i}]");
            int buffer = RequireIndex(obj["buffer"], buffers.Count, $"bufferViews[{i}].buffer");
            int byteOffset = OptNonNegativeInt(obj["byteOffset"], $"bufferViews[{i}].byteOffset");
            int byteLength = RequireNonNegativeInt(obj["byteLength"], $"bufferViews[{i}].byteLength");
            if ((long)byteOffset + byteLength > buffers[buffer].ByteLength)
            {
                throw new InvalidDataException(
                    $"bufferViews[{i}] ({byteOffset}..{(long)byteOffset + byteLength}) exceeds buffers[{buffer}] length {buffers[buffer].ByteLength}.");
            }
            int? byteStride = null;
            if (obj["byteStride"] is not null)
            {
                int stride = RequireNonNegativeInt(obj["byteStride"], $"bufferViews[{i}].byteStride");
                if (stride is < 1 or > 252)
                    throw new InvalidDataException($"bufferViews[{i}].byteStride {stride} is out of range [1, 252].");
                byteStride = stride;
            }
            int? target = TryGetInt(obj["target"], out int tgt) ? tgt : null;
            list.Add(new GltfBufferView(buffer, byteOffset, byteLength, byteStride, target));
        }
        return list;
    }

    private static List<GltfAccessor> ParseAccessors(JsonArray? arr, List<GltfBufferView> bufferViews)
    {
        var list = new List<GltfAccessor>(arr?.Count ?? 0);
        if (arr is null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            var obj = RequireObj(arr[i], $"accessors[{i}]");
            int? bufferView = OptIndex(obj["bufferView"], bufferViews.Count, $"accessors[{i}].bufferView");
            int byteOffset = OptNonNegativeInt(obj["byteOffset"], $"accessors[{i}].byteOffset");
            var componentType = ParseComponentType(RequireNonNegativeInt(obj["componentType"], $"accessors[{i}].componentType"), $"accessors[{i}].componentType");
            bool normalized = TryGetBool(obj["normalized"], out bool norm) && norm;
            int count = RequireNonNegativeInt(obj["count"], $"accessors[{i}].count");
            string typeStr = RequireString(obj["type"], $"accessors[{i}].type");
            var type = ParseAccessorType(typeStr, $"accessors[{i}].type");

            int elemBytes = PackedElementByteSize(type, componentType);
            if (bufferView is int bvIdx)
            {
                var bv = bufferViews[bvIdx];
                int stride = bv.ByteStride ?? elemBytes;
                if (stride < elemBytes)
                    throw new InvalidDataException($"accessors[{i}] element size {elemBytes} exceeds bufferView byteStride {stride}.");
                if (count > 0)
                {
                    long lastEnd = (long)byteOffset + (long)(count - 1) * stride + elemBytes;
                    if (lastEnd > bv.ByteLength)
                        throw new InvalidDataException($"accessors[{i}] extends to byte {lastEnd}, past bufferViews[{bvIdx}] length {bv.ByteLength}.");
                }
                else if (byteOffset > bv.ByteLength)
                {
                    throw new InvalidDataException($"accessors[{i}].byteOffset {byteOffset} exceeds bufferViews[{bvIdx}] length {bv.ByteLength}.");
                }
            }
            else if (byteOffset != 0)
            {
                throw new InvalidDataException($"accessors[{i}] specifies byteOffset without a bufferView.");
            }

            GltfSparseAccessor? sparse = null;
            if (obj["sparse"] is JsonObject spObj)
            {
                int spCount = RequireNonNegativeInt(spObj["count"], $"accessors[{i}].sparse.count");
                if (spCount > count)
                    throw new InvalidDataException($"accessors[{i}].sparse.count {spCount} exceeds accessor count {count}.");

                var idxObj = RequireObj(spObj["indices"], $"accessors[{i}].sparse.indices");
                int idxBv = RequireIndex(idxObj["bufferView"], bufferViews.Count, $"accessors[{i}].sparse.indices.bufferView");
                int idxOff = OptNonNegativeInt(idxObj["byteOffset"], $"accessors[{i}].sparse.indices.byteOffset");
                var idxType = ParseComponentType(RequireNonNegativeInt(idxObj["componentType"], $"accessors[{i}].sparse.indices.componentType"), $"accessors[{i}].sparse.indices.componentType");
                if (idxType is not (GltfComponentType.UnsignedByte or GltfComponentType.UnsignedShort or GltfComponentType.UnsignedInt))
                    throw new InvalidDataException($"accessors[{i}].sparse.indices.componentType {idxType} must be unsigned integer.");
                long idxEnd = (long)idxOff + (long)spCount * ComponentByteSize(idxType);
                if (idxEnd > bufferViews[idxBv].ByteLength)
                    throw new InvalidDataException($"accessors[{i}].sparse.indices exceeds bufferViews[{idxBv}] bounds.");

                var valObj = RequireObj(spObj["values"], $"accessors[{i}].sparse.values");
                int valBv = RequireIndex(valObj["bufferView"], bufferViews.Count, $"accessors[{i}].sparse.values.bufferView");
                int valOff = OptNonNegativeInt(valObj["byteOffset"], $"accessors[{i}].sparse.values.byteOffset");
                long valEnd = (long)valOff + (long)spCount * elemBytes;
                if (valEnd > bufferViews[valBv].ByteLength)
                    throw new InvalidDataException($"accessors[{i}].sparse.values exceeds bufferViews[{valBv}] bounds.");

                sparse = new GltfSparseAccessor(spCount, idxBv, idxOff, idxType, valBv, valOff);
            }

            list.Add(new GltfAccessor(bufferView, byteOffset, componentType, normalized, count, type, sparse));
        }
        return list;
    }

    private static List<GltfSampler> ParseSamplers(JsonArray? arr)
    {
        var list = new List<GltfSampler>(arr?.Count ?? 0);
        if (arr is null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            var obj = RequireObj(arr[i], $"samplers[{i}]");
            int? mag = TryGetInt(obj["magFilter"], out int mg) ? mg : null;
            int? min = TryGetInt(obj["minFilter"], out int mn) ? mn : null;
            int wrapS = TryGetInt(obj["wrapS"], out int ws) ? ws : DefaultWrap;
            int wrapT = TryGetInt(obj["wrapT"], out int wt) ? wt : DefaultWrap;
            list.Add(new GltfSampler(mag, min, wrapS, wrapT));
        }
        return list;
    }

    private static List<GltfImage> ParseImages(
        JsonArray? arr,
        List<GltfBuffer> buffers,
        List<GltfBufferView> bufferViews,
        Dictionary<string, byte[]> resources)
    {
        var list = new List<GltfImage>(arr?.Count ?? 0);
        if (arr is null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            var obj = RequireObj(arr[i], $"images[{i}]");
            string? name = TryGetString(obj["name"], out string n) ? n : null;
            string? uri = TryGetString(obj["uri"], out string u) ? u : null;
            string? mime = TryGetString(obj["mimeType"], out string mt) ? mt : null;
            int? bvIdx = OptIndex(obj["bufferView"], bufferViews.Count, $"images[{i}].bufferView");
            byte[]? bytes = null;

            if (bvIdx is int bi)
            {
                var bv = bufferViews[bi];
                bytes = buffers[bv.Buffer].Data.AsSpan(bv.ByteOffset, bv.ByteLength).ToArray();
            }
            else if (uri is not null)
            {
                if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    (bytes, string? dataMime) = DecodeDataUri(uri, $"images[{i}].uri");
                    mime ??= dataMime;
                }
                else if (resources.TryGetValue(uri, out byte[]? ext))
                {
                    bytes = ext;
                }
            }

            if (mime is null && bytes is not null)
            {
                if (PngCodec.IsPng(bytes)) mime = "image/png";
                else if (JpegCodec.IsJpeg(bytes)) mime = "image/jpeg";
            }

            list.Add(new GltfImage(name, uri, mime, bvIdx, bytes));
        }
        return list;
    }

    private static List<GltfTexture> ParseTextures(JsonArray? arr, int imageCount, int samplerCount)
    {
        var list = new List<GltfTexture>(arr?.Count ?? 0);
        if (arr is null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            var obj = RequireObj(arr[i], $"textures[{i}]");
            string? name = TryGetString(obj["name"], out string n) ? n : null;
            int? source = OptIndex(obj["source"], imageCount, $"textures[{i}].source");
            int? sampler = OptIndex(obj["sampler"], samplerCount, $"textures[{i}].sampler");
            list.Add(new GltfTexture(name, source, sampler));
        }
        return list;
    }

    private static List<GltfMaterial> ParseMaterials(JsonArray? arr)
    {
        var list = new List<GltfMaterial>(arr?.Count ?? 0);
        if (arr is null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            var obj = RequireObj(arr[i], $"materials[{i}]");
            string? name = TryGetString(obj["name"], out string n) ? n : null;
            var nt = obj["normalTexture"] as JsonObject;
            int? ntIdx = nt is not null && TryGetInt(nt["index"], out int idx) ? idx : null;
            int ntTc = nt is not null && TryGetInt(nt["texCoord"], out int tc) ? tc : 0;
            list.Add(new GltfMaterial(name, obj, ntIdx, ntTc));
        }
        return list;
    }

    private static List<GltfMesh> ParseMeshes(JsonArray? arr, int accessorCount, int materialCount)
    {
        var list = new List<GltfMesh>(arr?.Count ?? 0);
        if (arr is null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            var obj = RequireObj(arr[i], $"meshes[{i}]");
            string? name = TryGetString(obj["name"], out string n) ? n : null;
            float[] weights = ReadFloatArrayOrEmpty(obj["weights"]);
            string[]? targetNames = null;
            if ((obj["extras"] as JsonObject)?["targetNames"] is JsonArray tnArr)
            {
                targetNames = new string[tnArr.Count];
                for (int t = 0; t < tnArr.Count; t++)
                    targetNames[t] = TryGetString(tnArr[t], out string tn) ? tn : string.Empty;
            }

            var primArr = obj["primitives"] as JsonArray;
            var primitives = new List<GltfPrimitive>(primArr?.Count ?? 0);
            if (primArr is not null)
            {
                for (int pi = 0; pi < primArr.Count; pi++)
                {
                    var pObj = RequireObj(primArr[pi], $"meshes[{i}].primitives[{pi}]");
                    var attrs = new Dictionary<string, int>(StringComparer.Ordinal);
                    if (pObj["attributes"] is JsonObject aObj)
                    {
                        foreach (var (semantic, val) in aObj)
                            attrs[semantic] = RequireIndex(val, accessorCount, $"meshes[{i}].primitives[{pi}].attributes.{semantic}");
                    }
                    int? indices = OptIndex(pObj["indices"], accessorCount, $"meshes[{i}].primitives[{pi}].indices");
                    int? material = OptIndex(pObj["material"], materialCount, $"meshes[{i}].primitives[{pi}].material");
                    int mode = TryGetInt(pObj["mode"], out int md) ? md : DefaultPrimitiveMode;

                    var targets = new List<IReadOnlyDictionary<string, int>>();
                    if (pObj["targets"] is JsonArray tArr)
                    {
                        for (int ti = 0; ti < tArr.Count; ti++)
                        {
                            var tObj = RequireObj(tArr[ti], $"meshes[{i}].primitives[{pi}].targets[{ti}]");
                            var tMap = new Dictionary<string, int>(StringComparer.Ordinal);
                            foreach (var (semantic, val) in tObj)
                                tMap[semantic] = RequireIndex(val, accessorCount, $"meshes[{i}].primitives[{pi}].targets[{ti}].{semantic}");
                            targets.Add(tMap);
                        }
                    }
                    primitives.Add(new GltfPrimitive(attrs, indices, material, mode, targets));
                }
            }
            list.Add(new GltfMesh(name, weights, targetNames, primitives));
        }
        return list;
    }

    private static List<GltfNode> ParseNodes(JsonArray? arr, int meshCount)
    {
        int count = arr?.Count ?? 0;
        var list = new List<GltfNode>(count);
        if (arr is null) return list;

        for (int i = 0; i < count; i++)
        {
            var obj = RequireObj(arr[i], $"nodes[{i}]");
            string? name = TryGetString(obj["name"], out string n) ? n : null;
            int[] children = [];
            if (obj["children"] is JsonArray cArr)
            {
                children = new int[cArr.Count];
                for (int ci = 0; ci < cArr.Count; ci++)
                    children[ci] = RequireIndex(cArr[ci], count, $"nodes[{i}].children[{ci}]");
            }
            int? mesh = OptIndex(obj["mesh"], meshCount, $"nodes[{i}].mesh");
            int? skin = TryGetInt(obj["skin"], out int sk) ? sk : null;
            float[]? weights = obj["weights"] is JsonArray ? ReadFloatArrayOrEmpty(obj["weights"]) : null;

            Vector3 translation = Vector3.Zero;
            Vector4 rotation = new(0f, 0f, 0f, 1f);
            Vector3 scale = Vector3.One;
            float[]? matrix = null;

            if (obj["matrix"] is JsonArray mArr)
            {
                if (mArr.Count != 16)
                    throw new InvalidDataException($"nodes[{i}].matrix must have 16 numbers.");
                matrix = ReadFloatArrayOrEmpty(mArr);
                (translation, rotation, scale) = DecomposeColumnMajorMatrix(matrix);
            }
            else
            {
                if (obj["translation"] is JsonArray tArr)
                {
                    if (tArr.Count != 3) throw new InvalidDataException($"nodes[{i}].translation must have 3 numbers.");
                    translation = new Vector3(ReadFloat(tArr[0]), ReadFloat(tArr[1]), ReadFloat(tArr[2]));
                }
                if (obj["rotation"] is JsonArray rArr)
                {
                    if (rArr.Count != 4) throw new InvalidDataException($"nodes[{i}].rotation must have 4 numbers.");
                    rotation = new Vector4(ReadFloat(rArr[0]), ReadFloat(rArr[1]), ReadFloat(rArr[2]), ReadFloat(rArr[3]));
                }
                if (obj["scale"] is JsonArray sArr)
                {
                    if (sArr.Count != 3) throw new InvalidDataException($"nodes[{i}].scale must have 3 numbers.");
                    scale = new Vector3(ReadFloat(sArr[0]), ReadFloat(sArr[1]), ReadFloat(sArr[2]));
                }
            }

            list.Add(new GltfNode
            {
                Index = i,
                Name = name,
                Children = children,
                Mesh = mesh,
                Skin = skin,
                Weights = weights,
                Translation = translation,
                Rotation = rotation,
                Scale = scale,
                Matrix = matrix,
            });
        }

        // Assign parents and reject duplicate parents or cycles.
        for (int i = 0; i < count; i++)
        {
            foreach (int child in list[i].Children)
            {
                if (child == i)
                    throw new InvalidDataException($"nodes[{i}] cannot be a child of itself.");
                if (list[child].Parent is not null)
                    throw new InvalidDataException($"nodes[{child}] has multiple parents.");
                list[child].Parent = i;
            }
        }

        byte[] state = new byte[count]; // 0 = unvisited, 1 = visiting, 2 = done
        for (int i = 0; i < count; i++)
        {
            if (state[i] != 0) continue;
            int cur = i;
            while (cur >= 0 && state[cur] == 0)
            {
                state[cur] = 1;
                cur = list[cur].Parent ?? -1;
            }
            if (cur >= 0 && state[cur] == 1)
                throw new InvalidDataException($"Node hierarchy contains a cycle involving nodes[{cur}].");
            cur = i;
            while (cur >= 0 && state[cur] == 1)
            {
                state[cur] = 2;
                cur = list[cur].Parent ?? -1;
            }
        }

        return list;
    }

    private static List<GltfSkin> ParseSkins(JsonArray? arr, int nodeCount, int accessorCount)
    {
        var list = new List<GltfSkin>(arr?.Count ?? 0);
        if (arr is null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            var obj = RequireObj(arr[i], $"skins[{i}]");
            string? name = TryGetString(obj["name"], out string n) ? n : null;
            if (obj["joints"] is not JsonArray jArr)
                throw new InvalidDataException($"skins[{i}].joints is required.");
            int[] joints = new int[jArr.Count];
            for (int ji = 0; ji < jArr.Count; ji++)
                joints[ji] = RequireIndex(jArr[ji], nodeCount, $"skins[{i}].joints[{ji}]");
            int? ibm = OptIndex(obj["inverseBindMatrices"], accessorCount, $"skins[{i}].inverseBindMatrices");
            int? skel = OptIndex(obj["skeleton"], nodeCount, $"skins[{i}].skeleton");
            list.Add(new GltfSkin(name, joints, ibm, skel));
        }
        return list;
    }

    private static void ValidateNodeSkins(List<GltfNode> nodes, int skinCount)
    {
        for (int i = 0; i < nodes.Count; i++)
        {
            if (nodes[i].Skin is int s && (s < 0 || s >= skinCount))
                throw new InvalidDataException($"nodes[{i}].skin index {s} is out of range [0, {skinCount}).");
        }
    }

    private static List<GltfScene> ParseScenes(JsonArray? arr, int nodeCount)
    {
        var list = new List<GltfScene>(arr?.Count ?? 0);
        if (arr is null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            var obj = RequireObj(arr[i], $"scenes[{i}]");
            string? name = TryGetString(obj["name"], out string n) ? n : null;
            int[] nodes = [];
            if (obj["nodes"] is JsonArray nArr)
            {
                nodes = new int[nArr.Count];
                for (int ni = 0; ni < nArr.Count; ni++)
                    nodes[ni] = RequireIndex(nArr[ni], nodeCount, $"scenes[{i}].nodes[{ni}]");
            }
            list.Add(new GltfScene(name, nodes));
        }
        return list;
    }

    private static List<GltfAnimation> ParseAnimations(JsonArray? arr, int accessorCount, int nodeCount)
    {
        var list = new List<GltfAnimation>(arr?.Count ?? 0);
        if (arr is null) return list;
        for (int i = 0; i < arr.Count; i++)
        {
            var obj = RequireObj(arr[i], $"animations[{i}]");
            string? name = TryGetString(obj["name"], out string n) ? n : null;

            var sArr = obj["samplers"] as JsonArray;
            var samplers = new List<GltfAnimationSampler>(sArr?.Count ?? 0);
            if (sArr is not null)
            {
                for (int si = 0; si < sArr.Count; si++)
                {
                    var sObj = RequireObj(sArr[si], $"animations[{i}].samplers[{si}]");
                    int input = RequireIndex(sObj["input"], accessorCount, $"animations[{i}].samplers[{si}].input");
                    int output = RequireIndex(sObj["output"], accessorCount, $"animations[{i}].samplers[{si}].output");
                    string interp = TryGetString(sObj["interpolation"], out string it) ? it : "LINEAR";
                    if (interp is not ("STEP" or "LINEAR" or "CUBICSPLINE"))
                        throw new InvalidDataException($"animations[{i}].samplers[{si}] has unsupported interpolation \"{interp}\".");
                    samplers.Add(new GltfAnimationSampler(input, output, interp));
                }
            }

            var cArr = obj["channels"] as JsonArray;
            var channels = new List<GltfAnimationChannel>(cArr?.Count ?? 0);
            if (cArr is not null)
            {
                for (int ci = 0; ci < cArr.Count; ci++)
                {
                    var cObj = RequireObj(cArr[ci], $"animations[{i}].channels[{ci}]");
                    int sampler = RequireIndex(cObj["sampler"], samplers.Count, $"animations[{i}].channels[{ci}].sampler");
                    var targetObj = cObj["target"] as JsonObject;
                    int? targetNode = OptIndex(targetObj?["node"], nodeCount, $"animations[{i}].channels[{ci}].target.node");
                    string? targetPath = TryGetString(targetObj?["path"], out string tp) ? tp : null;
                    channels.Add(new GltfAnimationChannel(sampler, targetNode, targetPath));
                }
            }

            list.Add(new GltfAnimation(name, samplers, channels));
        }
        return list;
    }

    private static GltfVrmExtension? ParseVrmExtension(
        JsonObject? extensions,
        List<GltfNode> nodes,
        List<GltfMaterial> materials)
    {
        if (extensions is null) return null;
        if (extensions["VRMC_vrm"] is JsonObject vrm1)
            return ParseVrm1(extensions, vrm1);
        if (extensions["VRM"] is JsonObject vrm0)
            return ParseVrm0(vrm0, nodes, materials);
        return null;
    }

    private static GltfVrmExtension ParseVrm1(JsonObject extensions, JsonObject vrm1)
    {
        string specVersion = TryGetString(vrm1["specVersion"], out string sv) ? sv : "1.0";
        var humanoid = new Dictionary<string, int>(StringComparer.Ordinal);
        if ((vrm1["humanoid"] as JsonObject)?["humanBones"] is JsonObject hbObj)
        {
            foreach (var (bone, val) in hbObj)
            {
                if (val is JsonObject bo && TryGetInt(bo["node"], out int nodeIdx))
                    humanoid[bone] = nodeIdx;
            }
        }

        var expressions = new List<GltfVrmExpression>();
        var exprRoot = vrm1["expressions"] as JsonObject;
        ParseVrm1ExprGroup(exprRoot?["preset"] as JsonObject, isPreset: true, expressions);
        ParseVrm1ExprGroup(exprRoot?["custom"] as JsonObject, isPreset: false, expressions);

        var lookObj = vrm1["lookAt"] as JsonObject;
        string lookType = TryGetString(lookObj?["type"], out string lt) && lt == "expression" ? "expression" : "bone";
        float defScale = lookType == "bone" ? 10f : 1f;
        GltfVrmRangeMap ReadRange(JsonNode? node)
        {
            var ro = node as JsonObject;
            float inMax = TryGetDouble(ro?["inputMaxValue"], out double im) ? (float)im : 90f;
            float outSc = TryGetDouble(ro?["outputScale"], out double os) ? (float)os : defScale;
            return new GltfVrmRangeMap(inMax, outSc);
        }
        var lookAt = new GltfVrmLookAt(
            lookType,
            ReadVec3Array(lookObj?["offsetFromHeadBone"], Vector3.Zero),
            ReadRange(lookObj?["rangeMapHorizontalInner"]),
            ReadRange(lookObj?["rangeMapHorizontalOuter"]),
            ReadRange(lookObj?["rangeMapVerticalDown"]),
            ReadRange(lookObj?["rangeMapVerticalUp"]));

        GltfVrmSpringBone? springBone = null;
        if (extensions["VRMC_springBone"] is JsonObject sbObj)
            springBone = ParseVrm1SpringBone(sbObj);

        var vrmc = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var (key, val) in extensions)
        {
            if (key.StartsWith("VRMC_", StringComparison.Ordinal) && val is JsonObject vo)
                vrmc[key] = (JsonObject)vo.DeepClone();
        }

        return new GltfVrmExtension(GltfVrmVersion.Vrm1, specVersion, humanoid, expressions, lookAt, springBone, vrmc);
    }

    private static void ParseVrm1ExprGroup(JsonObject? group, bool isPreset, List<GltfVrmExpression> output)
    {
        if (group is null) return;
        foreach (var (name, node) in group)
        {
            if (node is not JsonObject eo) continue;
            bool isBinary = TryGetBool(eo["isBinary"], out bool b) && b;
            string ParseOverride(JsonNode? n) => TryGetString(n, out string s) && s is "block" or "blend" ? s : "none";

            var morphs = new List<GltfVrmMorphBind>();
            if (eo["morphTargetBinds"] is JsonArray mbArr)
            {
                foreach (var item in mbArr)
                {
                    if (item is not JsonObject mo) continue;
                    if (TryGetInt(mo["node"], out int ni) && TryGetInt(mo["index"], out int ti))
                    {
                        float w = TryGetDouble(mo["weight"], out double wv) ? (float)wv : 0f;
                        morphs.Add(new GltfVrmMorphBind(ni, ti, w));
                    }
                }
            }

            var colors = new List<GltfVrmMaterialColorBind>();
            if (eo["materialColorBinds"] is JsonArray cbArr)
            {
                foreach (var item in cbArr)
                {
                    if (item is not JsonObject co) continue;
                    if (TryGetInt(co["material"], out int mi) && TryGetString(co["type"], out string ct))
                    {
                        float[] tv = ReadFloatArrayOrDefault(co["targetValue"], [0f, 0f, 0f, 0f]);
                        colors.Add(new GltfVrmMaterialColorBind(mi, ct, tv));
                    }
                }
            }

            var texs = new List<GltfVrmTextureTransformBind>();
            if (eo["textureTransformBinds"] is JsonArray tbArr)
            {
                foreach (var item in tbArr)
                {
                    if (item is not JsonObject to) continue;
                    if (TryGetInt(to["material"], out int mi))
                    {
                        float[] sc = ReadFloatArrayOrDefault(to["scale"], [1f, 1f]);
                        float[] of = ReadFloatArrayOrDefault(to["offset"], [0f, 0f]);
                        texs.Add(new GltfVrmTextureTransformBind(mi, sc, of));
                    }
                }
            }

            output.Add(new GltfVrmExpression(
                name,
                isPreset,
                isBinary,
                ParseOverride(eo["overrideMouth"]),
                ParseOverride(eo["overrideBlink"]),
                ParseOverride(eo["overrideLookAt"]),
                morphs,
                colors,
                texs));
        }
    }

    private static GltfVrmSpringBone ParseVrm1SpringBone(JsonObject sbObj)
    {
        var colliders = new List<GltfVrmSpringCollider>();
        if (sbObj["colliders"] is JsonArray cArr)
        {
            foreach (var item in cArr)
            {
                if (item is not JsonObject co) continue;
                int node = TryGetInt(co["node"], out int ni) ? ni : -1;
                var shapeObj = co["shape"] as JsonObject;
                var cap = shapeObj?["capsule"] as JsonObject;
                var sph = shapeObj?["sphere"] as JsonObject;
                var active = cap ?? sph;
                float radius = TryGetDouble(active?["radius"], out double rv) ? (float)rv : 0f;
                colliders.Add(new GltfVrmSpringCollider(
                    node,
                    cap is not null ? "capsule" : "sphere",
                    ReadVec3Array(active?["offset"], Vector3.Zero),
                    ReadVec3Array(cap?["tail"], Vector3.Zero),
                    radius));
            }
        }

        var groups = new List<IReadOnlyList<int>>();
        if (sbObj["colliderGroups"] is JsonArray cgArr)
        {
            foreach (var item in cgArr)
            {
                var ids = new List<int>();
                if ((item as JsonObject)?["colliders"] is JsonArray ga)
                {
                    foreach (var g in ga)
                        if (TryGetInt(g, out int gi)) ids.Add(gi);
                }
                groups.Add(ids);
            }
        }

        var springs = new List<GltfVrmSpring>();
        if (sbObj["springs"] is JsonArray sArr)
        {
            foreach (var item in sArr)
            {
                if (item is not JsonObject so) continue;
                var joints = new List<GltfVrmSpringJoint>();
                if (so["joints"] is JsonArray jArr)
                {
                    foreach (var ji in jArr)
                    {
                        if (ji is not JsonObject jo) continue;
                        joints.Add(new GltfVrmSpringJoint(
                            TryGetInt(jo["node"], out int jn) ? jn : -1,
                            TryGetDouble(jo["stiffness"], out double st) ? (float)st : 1f,
                            TryGetDouble(jo["gravityPower"], out double gp) ? (float)gp : 0f,
                            ReadVec3Array(jo["gravityDir"], new Vector3(0f, -1f, 0f)),
                            TryGetDouble(jo["dragForce"], out double df) ? (float)df : 0.5f,
                            TryGetDouble(jo["hitRadius"], out double hr) ? (float)hr : 0f));
                    }
                }
                var sg = new List<int>();
                if (so["colliderGroups"] is JsonArray sga)
                {
                    foreach (var g in sga)
                        if (TryGetInt(g, out int gi)) sg.Add(gi);
                }
                int? center = TryGetInt(so["center"], out int cn) ? cn : null;
                springs.Add(new GltfVrmSpring(joints, sg, center));
            }
        }

        return new GltfVrmSpringBone(colliders, groups, springs);
    }

    private static GltfVrmExtension ParseVrm0(
        JsonObject vrm0,
        List<GltfNode> nodes,
        List<GltfMaterial> materials)
    {
        string specVersion = TryGetString(vrm0["specVersion"], out string sv) ? sv : "0.0";
        var humanoid = new Dictionary<string, int>(StringComparer.Ordinal);
        var hbOut = new JsonObject();
        if ((vrm0["humanoid"] as JsonObject)?["humanBones"] is JsonArray hbArr)
        {
            foreach (var item in hbArr)
            {
                if (item is not JsonObject bo) continue;
                if (TryGetString(bo["bone"], out string bone) && TryGetInt(bo["node"], out int nodeIdx) && nodeIdx >= 0 && nodeIdx < nodes.Count)
                {
                    humanoid[bone] = nodeIdx;
                    hbOut[bone] = new JsonObject { ["node"] = nodeIdx };
                }
            }
        }

        var meshToNodes = new Dictionary<int, List<int>>();
        foreach (var n in nodes)
        {
            if (n.Mesh is int mi)
            {
                if (!meshToNodes.TryGetValue(mi, out var list))
                    meshToNodes[mi] = list = [];
                list.Add(n.Index);
            }
        }
        var matByName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < materials.Count; i++)
        {
            if (materials[i].Name is string mn && !matByName.ContainsKey(mn))
                matByName[mn] = i;
        }

        var expressions = new List<GltfVrmExpression>();
        var presetOut = new JsonObject();
        var customOut = new JsonObject();
        if ((vrm0["blendShapeMaster"] as JsonObject)?["blendShapeGroups"] is JsonArray bsgArr)
        {
            foreach (var item in bsgArr)
            {
                if (item is not JsonObject go) continue;
                string rawPreset = TryGetString(go["presetName"], out string pn) ? pn : string.Empty;
                string rawName = TryGetString(go["name"], out string gn) ? gn : rawPreset;
                bool isPreset = Vrm0PresetMap.TryGetValue(rawPreset, out string? mappedPreset);
                string exprName = isPreset ? mappedPreset! : rawName;
                if (exprName.Length == 0) continue;

                bool isBinary = TryGetBool(go["isBinary"], out bool bin) && bin;
                var morphs = new List<GltfVrmMorphBind>();
                var morphJson = new JsonArray();
                if (go["binds"] is JsonArray bArr)
                {
                    foreach (var b in bArr)
                    {
                        if (b is not JsonObject bo) continue;
                        if (!TryGetInt(bo["mesh"], out int meshIdx) || !TryGetInt(bo["index"], out int tIdx)) continue;
                        float weight = TryGetDouble(bo["weight"], out double wv) ? (float)(wv / 100.0) : 0f;
                        if (meshToNodes.TryGetValue(meshIdx, out var hostNodes))
                        {
                            foreach (int nodeIdx in hostNodes)
                            {
                                morphs.Add(new GltfVrmMorphBind(nodeIdx, tIdx, weight));
                                morphJson.Add((JsonNode?)new JsonObject
                                {
                                    ["node"] = nodeIdx,
                                    ["index"] = tIdx,
                                    ["weight"] = (double)weight,
                                });
                            }
                        }
                    }
                }

                var colors = new List<GltfVrmMaterialColorBind>();
                var colorJson = new JsonArray();
                if (go["materialValues"] is JsonArray mvArr)
                {
                    foreach (var mv in mvArr)
                    {
                        if (mv is not JsonObject mo) continue;
                        if (!TryGetString(mo["materialName"], out string matName) || !matByName.TryGetValue(matName, out int matIdx)) continue;
                        if (!TryGetString(mo["propertyName"], out string propName) || !Vrm0ColorPropMap.TryGetValue(propName, out string? colorType)) continue;
                        float[] tv = ReadFloatArrayOrDefault(mo["targetValue"], [0f, 0f, 0f, 1f]);
                        colors.Add(new GltfVrmMaterialColorBind(matIdx, colorType, tv));
                        var tvArr = new JsonArray();
                        foreach (float v in tv) tvArr.Add((JsonNode?)JsonValue.Create((double)v));
                        colorJson.Add((JsonNode?)new JsonObject
                        {
                            ["material"] = matIdx,
                            ["type"] = colorType,
                            ["targetValue"] = tvArr,
                        });
                    }
                }

                expressions.Add(new GltfVrmExpression(exprName, isPreset, isBinary, "none", "none", "none", morphs, colors, []));
                var exprObj = new JsonObject
                {
                    ["isBinary"] = isBinary,
                    ["overrideBlink"] = "none",
                    ["overrideLookAt"] = "none",
                    ["overrideMouth"] = "none",
                    ["morphTargetBinds"] = morphJson,
                    ["materialColorBinds"] = colorJson,
                };
                if (isPreset) presetOut[exprName] = exprObj;
                else customOut[exprName] = exprObj;
            }
        }

        var fpObj = vrm0["firstPerson"] as JsonObject;
        string lookType = TryGetString(fpObj?["lookAtTypeName"], out string lat) &&
                          string.Equals(lat, "BlendShape", StringComparison.OrdinalIgnoreCase)
            ? "expression"
            : "bone";
        float defScale = lookType == "bone" ? 10f : 1f;
        GltfVrmRangeMap ReadVrm0Range(JsonNode? node)
        {
            var ro = node as JsonObject;
            float xr = TryGetDouble(ro?["xRange"], out double x) ? (float)x : 90f;
            float yr = TryGetDouble(ro?["yRange"], out double y) ? (float)y : defScale;
            return new GltfVrmRangeMap(xr, yr);
        }
        var offset = ReadVec3Object(fpObj?["firstPersonBoneOffset"], Vector3.Zero);
        var hInner = ReadVrm0Range(fpObj?["lookAtHorizontalInner"]);
        var hOuter = ReadVrm0Range(fpObj?["lookAtHorizontalOuter"]);
        var vDown = ReadVrm0Range(fpObj?["lookAtVerticalDown"]);
        var vUp = ReadVrm0Range(fpObj?["lookAtVerticalUp"]);
        var lookAt = new GltfVrmLookAt(lookType, offset, hInner, hOuter, vDown, vUp);

        static JsonObject RangeJson(GltfVrmRangeMap rm) => new()
        {
            ["inputMaxValue"] = (double)rm.InputMaxValue,
            ["outputScale"] = (double)rm.OutputScale,
        };

        var normVrm = new JsonObject
        {
            ["specVersion"] = "1.0",
            ["humanoid"] = new JsonObject { ["humanBones"] = hbOut },
            ["expressions"] = new JsonObject { ["preset"] = presetOut, ["custom"] = customOut },
            ["lookAt"] = new JsonObject
            {
                ["type"] = lookType,
                ["offsetFromHeadBone"] = new JsonArray((double)offset.X, (double)offset.Y, (double)offset.Z),
                ["rangeMapHorizontalInner"] = RangeJson(hInner),
                ["rangeMapHorizontalOuter"] = RangeJson(hOuter),
                ["rangeMapVerticalDown"] = RangeJson(vDown),
                ["rangeMapVerticalUp"] = RangeJson(vUp),
            },
        };

        var vrmc = new Dictionary<string, JsonObject>(StringComparer.Ordinal) { ["VRMC_vrm"] = normVrm };

        GltfVrmSpringBone? springBone = null;
        if (vrm0["secondaryAnimation"] is JsonObject saObj)
        {
            var colliders = new List<GltfVrmSpringCollider>();
            var groups = new List<IReadOnlyList<int>>();
            var springs = new List<GltfVrmSpring>();
            var colJson = new JsonArray();
            var grpJson = new JsonArray();
            var sprJson = new JsonArray();

            if (saObj["colliderGroups"] is JsonArray cgArr)
            {
                foreach (var item in cgArr)
                {
                    var groupIds = new List<int>();
                    var gIdsJson = new JsonArray();
                    if (item is JsonObject cgo && TryGetInt(cgo["node"], out int nodeIdx) && cgo["colliders"] is JsonArray ca)
                    {
                        foreach (var ci in ca)
                        {
                            if (ci is not JsonObject cio) continue;
                            var off = ReadVec3Object(cio["offset"], Vector3.Zero);
                            float rad = TryGetDouble(cio["radius"], out double rv) ? (float)rv : 0f;
                            int idx = colliders.Count;
                            colliders.Add(new GltfVrmSpringCollider(nodeIdx, "sphere", off, Vector3.Zero, rad));
                            colJson.Add((JsonNode?)new JsonObject
                            {
                                ["node"] = nodeIdx,
                                ["shape"] = new JsonObject
                                {
                                    ["sphere"] = new JsonObject
                                    {
                                        ["offset"] = new JsonArray((double)off.X, (double)off.Y, (double)off.Z),
                                        ["radius"] = (double)rad,
                                    },
                                },
                            });
                            groupIds.Add(idx);
                            gIdsJson.Add((JsonNode?)JsonValue.Create(idx));
                        }
                    }
                    groups.Add(groupIds);
                    grpJson.Add((JsonNode?)new JsonObject { ["colliders"] = gIdsJson });
                }
            }

            if (saObj["boneGroups"] is JsonArray bgArr)
            {
                foreach (var item in bgArr)
                {
                    if (item is not JsonObject bgo || bgo["bones"] is not JsonArray rootBones) continue;
                    float stiff = TryGetDouble(bgo["stiffness"], out double st) ? (float)st : 1f;
                    float gravPow = TryGetDouble(bgo["gravityPower"], out double gp) ? (float)gp : 0f;
                    var gravDir = ReadVec3Object(bgo["gravityDir"], new Vector3(0f, -1f, 0f));
                    float drag = TryGetDouble(bgo["dragForce"], out double df) ? (float)df : 0.4f;
                    float hitRad = TryGetDouble(bgo["hitRadius"], out double hr) ? (float)hr : 0.02f;
                    int? center = TryGetInt(bgo["center"], out int cn) && cn >= 0 && cn < nodes.Count ? cn : null;

                    var sg = new List<int>();
                    var sgJson = new JsonArray();
                    if (bgo["colliderGroups"] is JsonArray sga)
                    {
                        foreach (var g in sga)
                        {
                            if (TryGetInt(g, out int gi) && gi >= 0 && gi < groups.Count)
                            {
                                sg.Add(gi);
                                sgJson.Add((JsonNode?)JsonValue.Create(gi));
                            }
                        }
                    }

                    foreach (var rb in rootBones)
                    {
                        if (!TryGetInt(rb, out int rootIdx) || rootIdx < 0 || rootIdx >= nodes.Count) continue;
                        var joints = new List<GltfVrmSpringJoint>();
                        var jJson = new JsonArray();
                        int cur = rootIdx;
                        while (cur >= 0 && cur < nodes.Count)
                        {
                            joints.Add(new GltfVrmSpringJoint(cur, stiff, gravPow, gravDir, drag, hitRad));
                            jJson.Add((JsonNode?)new JsonObject
                            {
                                ["node"] = cur,
                                ["stiffness"] = (double)stiff,
                                ["gravityPower"] = (double)gravPow,
                                ["gravityDir"] = new JsonArray((double)gravDir.X, (double)gravDir.Y, (double)gravDir.Z),
                                ["dragForce"] = (double)drag,
                                ["hitRadius"] = (double)hitRad,
                            });
                            // shortcut: follows first child only for branching VRM 0.x spring roots; split per branch if needed.
                            cur = nodes[cur].Children.Length > 0 ? nodes[cur].Children[0] : -1;
                        }
                        if (joints.Count > 0)
                        {
                            springs.Add(new GltfVrmSpring(joints, sg, center));
                            var sObj = new JsonObject
                            {
                                ["joints"] = jJson,
                                ["colliderGroups"] = (JsonArray)sgJson.DeepClone(),
                            };
                            if (center is int cVal) sObj["center"] = cVal;
                            sprJson.Add((JsonNode?)sObj);
                        }
                    }
                }
            }

            if (colliders.Count > 0 || springs.Count > 0)
            {
                springBone = new GltfVrmSpringBone(colliders, groups, springs);
                vrmc["VRMC_springBone"] = new JsonObject
                {
                    ["specVersion"] = "1.0",
                    ["colliders"] = colJson,
                    ["colliderGroups"] = grpJson,
                    ["springs"] = sprJson,
                };
            }
        }

        List<JsonObject>? matProps = null;
        if (vrm0["materialProperties"] is JsonArray mpArr)
        {
            matProps = new List<JsonObject>(mpArr.Count);
            foreach (var item in mpArr)
                matProps.Add(item is JsonObject mo ? (JsonObject)mo.DeepClone() : new JsonObject());
        }

        return new GltfVrmExtension(GltfVrmVersion.Vrm0, specVersion, humanoid, expressions, lookAt, springBone, vrmc, matProps);
    }

    /// <summary>Decodes an accessor into tightly packed <see cref="float"/> components (applying <c>normalized</c>, <c>byteStride</c>, matrix column padding, and <c>sparse</c> overrides).</summary>
    public float[] ReadAccessorAsFloats(int accessorIndex)
    {
        var acc = GetAccessor(accessorIndex);
        int compCount = acc.ComponentCount;
        int total = CheckedTotalValues(acc.Count, compCount, accessorIndex, acc.BufferView is null);
        float[] output = new float[total];
        if (total == 0) return output;

        int compSize = ComponentByteSize(acc.ComponentType);
        int elemBytes = PackedElementByteSize(acc.Type, acc.ComponentType);
        if (acc.BufferView is int bvIdx)
        {
            var bv = BufferViews[bvIdx];
            int stride = bv.ByteStride ?? elemBytes;
            ReadOnlySpan<byte> data = Buffers[bv.Buffer].Data.AsSpan(bv.ByteOffset + acc.ByteOffset);

            // Fast path for tightly packed float accessors.
            if (acc.ComponentType == GltfComponentType.Float && stride == compCount * 4 && !NeedsMatrixPadding(acc.Type, compSize))
            {
                for (int i = 0; i < total; i++)
                    output[i] = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(i * 4, 4));
            }
            else
            {
                for (int i = 0; i < acc.Count; i++)
                {
                    int rowOff = i * stride;
                    int dst = i * compCount;
                    for (int c = 0; c < compCount; c++)
                    {
                        int off = rowOff + ComponentOffsetInElement(acc.Type, compSize, c);
                        output[dst + c] = (float)ReadComponentDouble(data, off, acc.ComponentType, acc.Normalized);
                    }
                }
            }
        }

        if (acc.Sparse is { Count: > 0 } sp)
        {
            var idxBv = BufferViews[sp.IndicesBufferView];
            var valBv = BufferViews[sp.ValuesBufferView];
            ReadOnlySpan<byte> idxData = Buffers[idxBv.Buffer].Data.AsSpan(idxBv.ByteOffset + sp.IndicesByteOffset);
            ReadOnlySpan<byte> valData = Buffers[valBv.Buffer].Data.AsSpan(valBv.ByteOffset + sp.ValuesByteOffset);
            int idxStep = ComponentByteSize(sp.IndicesComponentType);

            for (int s = 0; s < sp.Count; s++)
            {
                uint target = ReadUnsignedInt(idxData, s * idxStep, sp.IndicesComponentType);
                if (target >= (uint)acc.Count)
                    throw new InvalidDataException($"accessors[{accessorIndex}].sparse index {target} is out of range [0, {acc.Count}).");
                int rowOff = s * elemBytes;
                int dst = (int)target * compCount;
                for (int c = 0; c < compCount; c++)
                {
                    int off = rowOff + ComponentOffsetInElement(acc.Type, compSize, c);
                    output[dst + c] = (float)ReadComponentDouble(valData, off, acc.ComponentType, acc.Normalized);
                }
            }
        }

        return output;
    }

    /// <summary>Decodes an accessor into tightly packed <see cref="double"/> components (preserving full precision for quantized integers).</summary>
    public double[] ReadAccessorAsDoubles(int accessorIndex)
    {
        var acc = GetAccessor(accessorIndex);
        int compCount = acc.ComponentCount;
        int total = CheckedTotalValues(acc.Count, compCount, accessorIndex, acc.BufferView is null);
        double[] output = new double[total];
        if (total == 0) return output;

        int compSize = ComponentByteSize(acc.ComponentType);
        int elemBytes = PackedElementByteSize(acc.Type, acc.ComponentType);
        if (acc.BufferView is int bvIdx)
        {
            var bv = BufferViews[bvIdx];
            int stride = bv.ByteStride ?? elemBytes;
            ReadOnlySpan<byte> data = Buffers[bv.Buffer].Data.AsSpan(bv.ByteOffset + acc.ByteOffset);
            for (int i = 0; i < acc.Count; i++)
            {
                int rowOff = i * stride;
                int dst = i * compCount;
                for (int c = 0; c < compCount; c++)
                {
                    int off = rowOff + ComponentOffsetInElement(acc.Type, compSize, c);
                    output[dst + c] = ReadComponentDouble(data, off, acc.ComponentType, acc.Normalized);
                }
            }
        }

        if (acc.Sparse is { Count: > 0 } sp)
        {
            var idxBv = BufferViews[sp.IndicesBufferView];
            var valBv = BufferViews[sp.ValuesBufferView];
            ReadOnlySpan<byte> idxData = Buffers[idxBv.Buffer].Data.AsSpan(idxBv.ByteOffset + sp.IndicesByteOffset);
            ReadOnlySpan<byte> valData = Buffers[valBv.Buffer].Data.AsSpan(valBv.ByteOffset + sp.ValuesByteOffset);
            int idxStep = ComponentByteSize(sp.IndicesComponentType);

            for (int s = 0; s < sp.Count; s++)
            {
                uint target = ReadUnsignedInt(idxData, s * idxStep, sp.IndicesComponentType);
                if (target >= (uint)acc.Count)
                    throw new InvalidDataException($"accessors[{accessorIndex}].sparse index {target} is out of range [0, {acc.Count}).");
                int rowOff = s * elemBytes;
                int dst = (int)target * compCount;
                for (int c = 0; c < compCount; c++)
                {
                    int off = rowOff + ComponentOffsetInElement(acc.Type, compSize, c);
                    output[dst + c] = ReadComponentDouble(valData, off, acc.ComponentType, acc.Normalized);
                }
            }
        }

        return output;
    }

    /// <summary>Decodes an integer accessor (e.g., primitive indices or <c>JOINTS_n</c>) into <see cref="uint"/> values.</summary>
    public uint[] ReadAccessorAsUInt32(int accessorIndex)
    {
        var acc = GetAccessor(accessorIndex);
        if (acc.ComponentType == GltfComponentType.Float)
            throw new InvalidDataException($"accessors[{accessorIndex}] has FLOAT componentType where an integer accessor is required.");

        int compCount = acc.ComponentCount;
        int total = CheckedTotalValues(acc.Count, compCount, accessorIndex, acc.BufferView is null);
        uint[] output = new uint[total];
        if (total == 0) return output;

        int compSize = ComponentByteSize(acc.ComponentType);
        int elemBytes = PackedElementByteSize(acc.Type, acc.ComponentType);
        if (acc.BufferView is int bvIdx)
        {
            var bv = BufferViews[bvIdx];
            int stride = bv.ByteStride ?? elemBytes;
            ReadOnlySpan<byte> data = Buffers[bv.Buffer].Data.AsSpan(bv.ByteOffset + acc.ByteOffset);
            for (int i = 0; i < acc.Count; i++)
            {
                int rowOff = i * stride;
                int dst = i * compCount;
                for (int c = 0; c < compCount; c++)
                {
                    int off = rowOff + ComponentOffsetInElement(acc.Type, compSize, c);
                    output[dst + c] = ReadNonNegativeIntComponent(data, off, acc.ComponentType, accessorIndex);
                }
            }
        }

        if (acc.Sparse is { Count: > 0 } sp)
        {
            var idxBv = BufferViews[sp.IndicesBufferView];
            var valBv = BufferViews[sp.ValuesBufferView];
            ReadOnlySpan<byte> idxData = Buffers[idxBv.Buffer].Data.AsSpan(idxBv.ByteOffset + sp.IndicesByteOffset);
            ReadOnlySpan<byte> valData = Buffers[valBv.Buffer].Data.AsSpan(valBv.ByteOffset + sp.ValuesByteOffset);
            int idxStep = ComponentByteSize(sp.IndicesComponentType);

            for (int s = 0; s < sp.Count; s++)
            {
                uint target = ReadUnsignedInt(idxData, s * idxStep, sp.IndicesComponentType);
                if (target >= (uint)acc.Count)
                    throw new InvalidDataException($"accessors[{accessorIndex}].sparse index {target} is out of range [0, {acc.Count}).");
                int rowOff = s * elemBytes;
                int dst = (int)target * compCount;
                for (int c = 0; c < compCount; c++)
                {
                    int off = rowOff + ComponentOffsetInElement(acc.Type, compSize, c);
                    output[dst + c] = ReadNonNegativeIntComponent(valData, off, acc.ComponentType, accessorIndex);
                }
            }
        }

        return output;
    }

    private GltfAccessor GetAccessor(int index)
    {
        if ((uint)index >= (uint)Accessors.Count)
            throw new InvalidDataException($"Accessor index {index} is out of range [0, {Accessors.Count}).");
        return Accessors[index];
    }

    private static int CheckedTotalValues(int count, int compCount, int accessorIndex, bool zeroInit)
    {
        long total = (long)count * compCount;
        if (zeroInit && total > MaxZeroInitAccessorValues)
            throw new InvalidDataException($"accessors[{accessorIndex}] without bufferView exceeds maximum allowed element count.");
        if (total > Array.MaxLength)
            throw new InvalidDataException($"accessors[{accessorIndex}] exceeds maximum array length.");
        return (int)total;
    }

    private static int ComponentByteSize(GltfComponentType ct) => ct switch
    {
        GltfComponentType.Byte or GltfComponentType.UnsignedByte => 1,
        GltfComponentType.Short or GltfComponentType.UnsignedShort => 2,
        GltfComponentType.UnsignedInt or GltfComponentType.Float => 4,
        _ => throw new InvalidDataException($"Unsupported componentType {(int)ct}."),
    };

    private static bool NeedsMatrixPadding(GltfAccessorType type, int compSize) =>
        (type == GltfAccessorType.Mat2 && compSize == 1) ||
        (type == GltfAccessorType.Mat3 && compSize is 1 or 2);

    private static int PackedElementByteSize(GltfAccessorType type, GltfComponentType ct)
    {
        int s = ComponentByteSize(ct);
        return type switch
        {
            GltfAccessorType.Scalar => s,
            GltfAccessorType.Vec2 => s * 2,
            GltfAccessorType.Vec3 => s * 3,
            GltfAccessorType.Vec4 => s * 4,
            GltfAccessorType.Mat2 => s == 1 ? 8 : s * 4,
            GltfAccessorType.Mat3 => s == 1 ? 12 : s == 2 ? 24 : s * 9,
            GltfAccessorType.Mat4 => s * 16,
            _ => throw new InvalidDataException($"Unsupported accessor type {type}."),
        };
    }

    private static int ComponentOffsetInElement(GltfAccessorType type, int compSize, int c)
    {
        if (type == GltfAccessorType.Mat2 && compSize == 1)
            return (c / 2) * 4 + (c % 2);
        if (type == GltfAccessorType.Mat3 && compSize == 1)
            return (c / 3) * 4 + (c % 3);
        if (type == GltfAccessorType.Mat3 && compSize == 2)
            return (c / 3) * 8 + (c % 3) * 2;
        return c * compSize;
    }

    private static double ReadComponentDouble(ReadOnlySpan<byte> data, int offset, GltfComponentType ct, bool normalized) => ct switch
    {
        GltfComponentType.Byte => normalized ? Math.Max((sbyte)data[offset] / 127.0, -1.0) : (sbyte)data[offset],
        GltfComponentType.UnsignedByte => normalized ? data[offset] / 255.0 : data[offset],
        GltfComponentType.Short => normalized
            ? Math.Max(BinaryPrimitives.ReadInt16LittleEndian(data.Slice(offset, 2)) / 32767.0, -1.0)
            : BinaryPrimitives.ReadInt16LittleEndian(data.Slice(offset, 2)),
        GltfComponentType.UnsignedShort => normalized
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2)) / 65535.0
            : BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2)),
        GltfComponentType.UnsignedInt => normalized
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)) / 4294967295.0
            : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)),
        GltfComponentType.Float => BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset, 4)),
        _ => throw new InvalidDataException($"Unsupported componentType {(int)ct}."),
    };

    private static uint ReadUnsignedInt(ReadOnlySpan<byte> data, int offset, GltfComponentType ct) => ct switch
    {
        GltfComponentType.UnsignedByte => data[offset],
        GltfComponentType.UnsignedShort => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2)),
        GltfComponentType.UnsignedInt => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)),
        _ => throw new InvalidDataException($"Unsupported unsigned index componentType {(int)ct}."),
    };

    private static uint ReadNonNegativeIntComponent(ReadOnlySpan<byte> data, int offset, GltfComponentType ct, int accessorIndex) => ct switch
    {
        GltfComponentType.Byte => (sbyte)data[offset] is >= 0 and var sb
            ? (uint)sb
            : throw new InvalidDataException($"accessors[{accessorIndex}] contains negative signed byte value."),
        GltfComponentType.UnsignedByte => data[offset],
        GltfComponentType.Short => BinaryPrimitives.ReadInt16LittleEndian(data.Slice(offset, 2)) is >= 0 and var s
            ? (uint)s
            : throw new InvalidDataException($"accessors[{accessorIndex}] contains negative signed short value."),
        GltfComponentType.UnsignedShort => BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2)),
        GltfComponentType.UnsignedInt => BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4)),
        _ => throw new InvalidDataException($"Unsupported integer componentType {(int)ct}."),
    };

    private static (Vector3 Translation, Vector4 Rotation, Vector3 Scale) DecomposeColumnMajorMatrix(float[] m)
    {
        var translation = new Vector3(m[12], m[13], m[14]);
        double c0x = m[0], c0y = m[1], c0z = m[2];
        double c1x = m[4], c1y = m[5], c1z = m[6];
        double c2x = m[8], c2y = m[9], c2z = m[10];

        double sx = Math.Sqrt(c0x * c0x + c0y * c0y + c0z * c0z);
        double sy = Math.Sqrt(c1x * c1x + c1y * c1y + c1z * c1z);
        double sz = Math.Sqrt(c2x * c2x + c2y * c2y + c2z * c2z);

        double det =
            c0x * (c1y * c2z - c2y * c1z) -
            c1x * (c0y * c2z - c2y * c0z) +
            c2x * (c0y * c1z - c1y * c0z);
        if (det < 0.0)
            sx = -sx;

        var scale = new Vector3((float)sx, (float)sy, (float)sz);
        if (Math.Abs(sx) < 1e-12 || Math.Abs(sy) < 1e-12 || Math.Abs(sz) < 1e-12)
            return (translation, new Vector4(0f, 0f, 0f, 1f), scale);

        double r00 = c0x / sx, r10 = c0y / sx, r20 = c0z / sx;
        double r01 = c1x / sy, r11 = c1y / sy, r21 = c1z / sy;
        double r02 = c2x / sz, r12 = c2y / sz, r22 = c2z / sz;

        // Shepperd's method for numerical stability across all rotation angles.
        double qx, qy, qz, qw;
        double trace = r00 + r11 + r22;
        if (trace > 0.0)
        {
            double s = Math.Sqrt(trace + 1.0) * 2.0;
            qw = 0.25 * s;
            qx = (r21 - r12) / s;
            qy = (r02 - r20) / s;
            qz = (r10 - r01) / s;
        }
        else if (r00 > r11 && r00 > r22)
        {
            double s = Math.Sqrt(1.0 + r00 - r11 - r22) * 2.0;
            qw = (r21 - r12) / s;
            qx = 0.25 * s;
            qy = (r01 + r10) / s;
            qz = (r02 + r20) / s;
        }
        else if (r11 > r22)
        {
            double s = Math.Sqrt(1.0 + r11 - r00 - r22) * 2.0;
            qw = (r02 - r20) / s;
            qx = (r01 + r10) / s;
            qy = 0.25 * s;
            qz = (r12 + r21) / s;
        }
        else
        {
            double s = Math.Sqrt(1.0 + r22 - r00 - r11) * 2.0;
            qw = (r10 - r01) / s;
            qx = (r02 + r20) / s;
            qy = (r12 + r21) / s;
            qz = 0.25 * s;
        }

        double qLen = Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
        var rotation = qLen > 1e-12
            ? new Vector4((float)(qx / qLen), (float)(qy / qLen), (float)(qz / qLen), (float)(qw / qLen))
            : new Vector4(0f, 0f, 0f, 1f);
        return (translation, rotation, scale);
    }

    private static (byte[] Bytes, string? MimeType) DecodeDataUri(string uri, string path)
    {
        int comma = uri.IndexOf(',');
        if (comma < 0)
            throw new InvalidDataException($"{path} has malformed data URI (missing comma).");
        string header = uri[5..comma];
        string payload = uri[(comma + 1)..];
        bool isBase64 = header.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
        string media = isBase64 ? header[..^7] : header;
        int semi = media.IndexOf(';');
        string? mime = semi >= 0 ? media[..semi] : media;
        if (string.IsNullOrWhiteSpace(mime)) mime = null;

        if (isBase64)
        {
            try
            {
                return (Convert.FromBase64String(payload), mime);
            }
            catch (FormatException ex)
            {
                throw new InvalidDataException($"{path} contains invalid base64 data: {ex.Message}", ex);
            }
        }
        return (Encoding.Latin1.GetBytes(Uri.UnescapeDataString(payload)), mime);
    }

    private static GltfComponentType ParseComponentType(int raw, string path) => raw switch
    {
        5120 => GltfComponentType.Byte,
        5121 => GltfComponentType.UnsignedByte,
        5122 => GltfComponentType.Short,
        5123 => GltfComponentType.UnsignedShort,
        5125 => GltfComponentType.UnsignedInt,
        5126 => GltfComponentType.Float,
        _ => throw new InvalidDataException($"{path} has unsupported componentType {raw}."),
    };

    private static GltfAccessorType ParseAccessorType(string raw, string path) => raw switch
    {
        "SCALAR" => GltfAccessorType.Scalar,
        "VEC2" => GltfAccessorType.Vec2,
        "VEC3" => GltfAccessorType.Vec3,
        "VEC4" => GltfAccessorType.Vec4,
        "MAT2" => GltfAccessorType.Mat2,
        "MAT3" => GltfAccessorType.Mat3,
        "MAT4" => GltfAccessorType.Mat4,
        _ => throw new InvalidDataException($"{path} has unsupported accessor type \"{raw}\"."),
    };

    private static JsonObject RequireObj(JsonNode? node, string path) =>
        node as JsonObject ?? throw new InvalidDataException($"{path} must be a JSON object.");

    private static string RequireString(JsonNode? node, string path) =>
        TryGetString(node, out string s) ? s : throw new InvalidDataException($"{path} must be a string.");

    private static int RequireNonNegativeInt(JsonNode? node, string path) =>
        TryGetInt(node, out int v) && v >= 0 ? v : throw new InvalidDataException($"{path} must be a non-negative integer.");

    private static int OptNonNegativeInt(JsonNode? node, string path) =>
        node is null ? 0 : RequireNonNegativeInt(node, path);

    private static int RequireIndex(JsonNode? node, int count, string path)
    {
        int v = RequireNonNegativeInt(node, path);
        if (v >= count)
            throw new InvalidDataException($"{path} index {v} is out of range [0, {count}).");
        return v;
    }

    private static int? OptIndex(JsonNode? node, int count, string path) =>
        node is null ? null : RequireIndex(node, count, path);

    private static bool TryGetString(JsonNode? node, out string value)
    {
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.TryGetValue<string>(out string? s))
        {
            value = s;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool TryGetBool(JsonNode? node, out bool value)
    {
        if (node is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False && v.TryGetValue<bool>(out bool b))
        {
            value = b;
            return true;
        }
        value = false;
        return false;
    }

    private static bool TryGetInt(JsonNode? node, out int value)
    {
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.Number)
        {
            if (v.TryGetValue<int>(out int i)) { value = i; return true; }
            if (v.TryGetValue<long>(out long l) && l is >= int.MinValue and <= int.MaxValue) { value = (int)l; return true; }
            if (v.TryGetValue<double>(out double d) && double.IsFinite(d) && Math.Truncate(d) == d && d is >= int.MinValue and <= int.MaxValue)
            {
                value = (int)d;
                return true;
            }
        }
        value = 0;
        return false;
    }

    private static bool TryGetDouble(JsonNode? node, out double value)
    {
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.Number)
        {
            if (v.TryGetValue<double>(out double d)) { value = d; return true; }
            if (v.TryGetValue<long>(out long l)) { value = l; return true; }
            if (v.TryGetValue<int>(out int i)) { value = i; return true; }
        }
        value = 0.0;
        return false;
    }

    private static float ReadFloat(JsonNode? node) =>
        TryGetDouble(node, out double d) ? (float)d : float.NaN;

    private static float[] ReadFloatArrayOrEmpty(JsonNode? node)
    {
        if (node is not JsonArray arr) return [];
        float[] result = new float[arr.Count];
        for (int i = 0; i < arr.Count; i++) result[i] = ReadFloat(arr[i]);
        return result;
    }

    private static float[] ReadFloatArrayOrDefault(JsonNode? node, float[] fallback)
    {
        if (node is not JsonArray arr || arr.Count == 0) return fallback;
        float[] result = new float[arr.Count];
        for (int i = 0; i < arr.Count; i++)
            result[i] = TryGetDouble(arr[i], out double d) ? (float)d : (i < fallback.Length ? fallback[i] : 0f);
        return result;
    }

    private static Vector3 ReadVec3Array(JsonNode? node, Vector3 fallback)
    {
        if (node is not JsonArray arr || arr.Count < 3) return fallback;
        return new Vector3(
            TryGetDouble(arr[0], out double x) ? (float)x : fallback.X,
            TryGetDouble(arr[1], out double y) ? (float)y : fallback.Y,
            TryGetDouble(arr[2], out double z) ? (float)z : fallback.Z);
    }

    private static Vector3 ReadVec3Object(JsonNode? node, Vector3 fallback)
    {
        if (node is not JsonObject obj) return fallback;
        return new Vector3(
            TryGetDouble(obj["x"], out double x) ? (float)x : fallback.X,
            TryGetDouble(obj["y"], out double y) ? (float)y : fallback.Y,
            TryGetDouble(obj["z"], out double z) ? (float)z : fallback.Z);
    }
}
