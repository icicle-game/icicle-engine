using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;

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

public sealed record GltfBuffer(ReadOnlyMemory<byte> Data, int ByteLength, string? Uri);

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

public sealed record GltfImage(string? Name, string? Uri, string? MimeType, int? BufferView, ReadOnlyMemory<byte>? Bytes);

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
    private const int MaxConcurrentExternalReads = 8;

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
        ReadOnlyMemory<byte> bytes,
        IReadOnlyDictionary<string, byte[]>? externalResources = null)
    {
        var (jsonDoc, binChunk) = ExtractRootAndBin(bytes);
        using (jsonDoc)
        {
            var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (externalResources is not null)
            {
                foreach (var (k, v) in externalResources)
                    resources[k] = v;
            }
            return BuildDocument(jsonDoc.RootElement, binChunk, resources);
        }
    }

    public static async Task<GltfDocument> ParseAsync(
        byte[] bytes,
        string basePath,
        Func<string, Task<byte[]>>? readExternalAsync = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var (jsonDoc, binChunk) = ExtractRootAndBin(bytes.AsMemory());
        using (jsonDoc)
        {
            JsonElement root = jsonDoc.RootElement;
            var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            if (readExternalAsync is not null)
            {
                int slash = basePath.LastIndexOf('/');
                string dir = slash >= 0 ? basePath[..(slash + 1)] : string.Empty;
                var uris = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                CollectExternalUris(root, "buffers", seen, uris);
                CollectExternalUris(root, "images", seen, uris);
                await LoadExternalUrisAsync(uris, dir, readExternalAsync, resources).ConfigureAwait(false);
            }
            return BuildDocument(root, binChunk, resources);
        }
    }

    private static void CollectExternalUris(JsonElement root, string prop, HashSet<string> seen, List<string> uris)
    {
        if (!TryGetArray(root, prop, out JsonElement list))
            return;
        foreach (JsonElement item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!TryGetStringProp(item, "uri", out string uri) || uri.Length == 0 || uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                continue;
            if (seen.Add(uri))
                uris.Add(uri);
        }
    }

    private static async Task LoadExternalUrisAsync(
        List<string> uris,
        string dir,
        Func<string, Task<byte[]>> readExternalAsync,
        Dictionary<string, byte[]> resources)
    {
        if (uris.Count == 0)
            return;
        if (uris.Count == 1)
        {
            string uri = uris[0];
            resources[uri] = await readExternalAsync(dir + Uri.UnescapeDataString(uri)).ConfigureAwait(false);
            return;
        }

        byte[][] loaded = new byte[uris.Count][];
        using var gate = new SemaphoreSlim(Math.Min(MaxConcurrentExternalReads, uris.Count));
        var tasks = new Task[uris.Count];
        for (int i = 0; i < uris.Count; i++)
        {
            int idx = i;
            string fullPath = dir + Uri.UnescapeDataString(uris[idx]);
            tasks[idx] = FetchAsync(idx, fullPath);
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
        for (int i = 0; i < uris.Count; i++)
            resources[uris[i]] = loaded[i];

        async Task FetchAsync(int idx, string fullPath)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                loaded[idx] = await readExternalAsync(fullPath).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private static (JsonDocument Doc, ReadOnlyMemory<byte>? BinChunk) ExtractRootAndBin(ReadOnlyMemory<byte> memory)
    {
        ReadOnlySpan<byte> bytes = memory.Span;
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

            JsonDocument doc = ParseRootJson(memory.Slice(20, (int)jsonLen));
            try
            {
                ReadOnlyMemory<byte>? binChunk = null;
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
                        if (binChunk.HasValue)
                            throw new InvalidDataException("GLB contains multiple BIN chunks.");
                        binChunk = memory.Slice((int)dataStart, (int)chunkLen);
                    }
                    offset = dataEnd;
                }
                return (doc, binChunk);
            }
            catch
            {
                doc.Dispose();
                throw;
            }
        }

        return (ParseRootJson(memory), null);
    }

    private static JsonDocument ParseRootJson(ReadOnlyMemory<byte> utf8)
    {
        ReadOnlySpan<byte> span = utf8.Span;
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
            utf8 = utf8[3..];
        try
        {
            JsonDocument doc = JsonDocument.Parse(utf8, StrictJsonOptions);
            try
            {
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("glTF root JSON must be an object.");
                if (TryGetObj(root, "asset", out JsonElement asset) && TryGetStringProp(asset, "version", out string ver))
                {
                    if (ver != "2" && !ver.StartsWith("2.", StringComparison.Ordinal))
                        throw new InvalidDataException($"Unsupported glTF asset version \"{ver}\"; expected 2.x.");
                }
                return doc;
            }
            catch
            {
                doc.Dispose();
                throw;
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"glTF JSON is malformed: {ex.Message}", ex);
        }
    }

    private static GltfDocument BuildDocument(
        JsonElement root,
        ReadOnlyMemory<byte>? binChunk,
        Dictionary<string, byte[]> resources)
    {
        var buffers = ParseBuffers(root, binChunk, resources);
        var bufferViews = ParseBufferViews(root, buffers);
        var accessors = ParseAccessors(root, bufferViews);
        var samplers = ParseSamplers(root);
        var images = ParseImages(root, buffers, bufferViews, resources);
        var textures = ParseTextures(root, images.Count, samplers.Count);
        var materials = ParseMaterials(root);
        var meshes = ParseMeshes(root, accessors.Count, materials.Count);
        var nodes = ParseNodes(root, meshes.Count);
        var skins = ParseSkins(root, nodes.Count, accessors.Count);
        ValidateNodeSkins(nodes, skins.Count);
        var scenes = ParseScenes(root, nodes);
        int? defaultScene = OptIndex(root, "scene", scenes.Count, "scene");
        var animations = ParseAnimations(root, accessors.Count, nodes.Count);
        var vrm = TryGetObj(root, "extensions", out JsonElement exts)
            ? ParseVrmExtension(exts, nodes, materials)
            : null;

        return new GltfDocument(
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
        JsonElement root,
        ReadOnlyMemory<byte>? binChunk,
        Dictionary<string, byte[]> resources)
    {
        if (!TryGetArray(root, "buffers", out JsonElement arr))
            return [];
        var list = new List<GltfBuffer>(arr.GetArrayLength());
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"buffers[{i}]");
            int byteLength = RequireNonNegativeIntProp(obj, "byteLength", $"buffers[{i}].byteLength");
            string? uri = TryGetStringProp(obj, "uri", out string u) ? u : null;
            ReadOnlyMemory<byte> data;
            if (uri is null)
            {
                if (i == 0 && binChunk is ReadOnlyMemory<byte> bin)
                    data = bin;
                else
                    throw new InvalidDataException($"buffers[{i}] has no uri and no GLB BIN chunk.");
            }
            else if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                (byte[] decoded, _) = DecodeDataUri(uri, $"buffers[{i}].uri");
                data = decoded;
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
            i++;
        }
        return list;
    }

    private static List<GltfBufferView> ParseBufferViews(JsonElement root, List<GltfBuffer> buffers)
    {
        if (!TryGetArray(root, "bufferViews", out JsonElement arr))
            return [];
        var list = new List<GltfBufferView>(arr.GetArrayLength());
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"bufferViews[{i}]");
            int buffer = RequireIndexProp(obj, "buffer", buffers.Count, $"bufferViews[{i}].buffer");
            int byteOffset = OptNonNegativeInt(obj, "byteOffset", $"bufferViews[{i}].byteOffset");
            int byteLength = RequireNonNegativeIntProp(obj, "byteLength", $"bufferViews[{i}].byteLength");
            if ((long)byteOffset + byteLength > buffers[buffer].ByteLength)
            {
                throw new InvalidDataException(
                    $"bufferViews[{i}] ({byteOffset}..{(long)byteOffset + byteLength}) exceeds buffers[{buffer}] length {buffers[buffer].ByteLength}.");
            }
            int? byteStride = null;
            if (TryGetProp(obj, "byteStride", out JsonElement strideEl))
            {
                int stride = RequireNonNegativeInt(strideEl, $"bufferViews[{i}].byteStride");
                if (stride is < 1 or > 252)
                    throw new InvalidDataException($"bufferViews[{i}].byteStride {stride} is out of range [1, 252].");
                byteStride = stride;
            }
            int? target = TryGetIntProp(obj, "target", out int tgt) ? tgt : null;
            list.Add(new GltfBufferView(buffer, byteOffset, byteLength, byteStride, target));
            i++;
        }
        return list;
    }

    private static List<GltfAccessor> ParseAccessors(JsonElement root, List<GltfBufferView> bufferViews)
    {
        if (!TryGetArray(root, "accessors", out JsonElement arr))
            return [];
        var list = new List<GltfAccessor>(arr.GetArrayLength());
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"accessors[{i}]");
            int? bufferView = OptIndex(obj, "bufferView", bufferViews.Count, $"accessors[{i}].bufferView");
            int byteOffset = OptNonNegativeInt(obj, "byteOffset", $"accessors[{i}].byteOffset");
            var componentType = ParseComponentType(RequireNonNegativeIntProp(obj, "componentType", $"accessors[{i}].componentType"), $"accessors[{i}].componentType");
            bool normalized = TryGetBoolProp(obj, "normalized", out bool norm) && norm;
            int count = RequireNonNegativeIntProp(obj, "count", $"accessors[{i}].count");
            string typeStr = RequireStringProp(obj, "type", $"accessors[{i}].type");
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
            if (TryGetObj(obj, "sparse", out JsonElement spObj))
            {
                int spCount = RequireNonNegativeIntProp(spObj, "count", $"accessors[{i}].sparse.count");
                if (spCount > count)
                    throw new InvalidDataException($"accessors[{i}].sparse.count {spCount} exceeds accessor count {count}.");

                JsonElement idxObj = RequireObjProp(spObj, "indices", $"accessors[{i}].sparse.indices");
                int idxBv = RequireIndexProp(idxObj, "bufferView", bufferViews.Count, $"accessors[{i}].sparse.indices.bufferView");
                int idxOff = OptNonNegativeInt(idxObj, "byteOffset", $"accessors[{i}].sparse.indices.byteOffset");
                var idxType = ParseComponentType(RequireNonNegativeIntProp(idxObj, "componentType", $"accessors[{i}].sparse.indices.componentType"), $"accessors[{i}].sparse.indices.componentType");
                if (idxType is not (GltfComponentType.UnsignedByte or GltfComponentType.UnsignedShort or GltfComponentType.UnsignedInt))
                    throw new InvalidDataException($"accessors[{i}].sparse.indices.componentType {idxType} must be unsigned integer.");
                long idxEnd = (long)idxOff + (long)spCount * ComponentByteSize(idxType);
                if (idxEnd > bufferViews[idxBv].ByteLength)
                    throw new InvalidDataException($"accessors[{i}].sparse.indices exceeds bufferViews[{idxBv}] bounds.");

                JsonElement valObj = RequireObjProp(spObj, "values", $"accessors[{i}].sparse.values");
                int valBv = RequireIndexProp(valObj, "bufferView", bufferViews.Count, $"accessors[{i}].sparse.values.bufferView");
                int valOff = OptNonNegativeInt(valObj, "byteOffset", $"accessors[{i}].sparse.values.byteOffset");
                long valEnd = (long)valOff + (long)spCount * elemBytes;
                if (valEnd > bufferViews[valBv].ByteLength)
                    throw new InvalidDataException($"accessors[{i}].sparse.values exceeds bufferViews[{valBv}] bounds.");

                sparse = new GltfSparseAccessor(spCount, idxBv, idxOff, idxType, valBv, valOff);
            }

            list.Add(new GltfAccessor(bufferView, byteOffset, componentType, normalized, count, type, sparse));
            i++;
        }
        return list;
    }

    private static List<GltfSampler> ParseSamplers(JsonElement root)
    {
        if (!TryGetArray(root, "samplers", out JsonElement arr))
            return [];
        var list = new List<GltfSampler>(arr.GetArrayLength());
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"samplers[{i}]");
            int? mag = TryGetIntProp(obj, "magFilter", out int mg) ? mg : null;
            int? min = TryGetIntProp(obj, "minFilter", out int mn) ? mn : null;
            int wrapS = TryGetIntProp(obj, "wrapS", out int ws) ? ws : DefaultWrap;
            int wrapT = TryGetIntProp(obj, "wrapT", out int wt) ? wt : DefaultWrap;
            list.Add(new GltfSampler(mag, min, wrapS, wrapT));
            i++;
        }
        return list;
    }

    private static List<GltfImage> ParseImages(
        JsonElement root,
        List<GltfBuffer> buffers,
        List<GltfBufferView> bufferViews,
        Dictionary<string, byte[]> resources)
    {
        if (!TryGetArray(root, "images", out JsonElement arr))
            return [];
        var list = new List<GltfImage>(arr.GetArrayLength());
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"images[{i}]");
            string? name = TryGetStringProp(obj, "name", out string n) ? n : null;
            string? uri = TryGetStringProp(obj, "uri", out string u) ? u : null;
            string? mime = TryGetStringProp(obj, "mimeType", out string mt) ? mt : null;
            int? bvIdx = OptIndex(obj, "bufferView", bufferViews.Count, $"images[{i}].bufferView");
            ReadOnlyMemory<byte>? bytes = null;

            if (bvIdx is int bi)
            {
                var bv = bufferViews[bi];
                bytes = buffers[bv.Buffer].Data.Slice(bv.ByteOffset, bv.ByteLength);
            }
            else if (uri is not null)
            {
                if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    (byte[] decoded, string? dataMime) = DecodeDataUri(uri, $"images[{i}].uri");
                    bytes = decoded;
                    mime ??= dataMime;
                }
                else if (resources.TryGetValue(uri, out byte[]? ext))
                {
                    bytes = ext;
                }
            }

            if (mime is null && bytes is ReadOnlyMemory<byte> imgMem)
            {
                ReadOnlySpan<byte> imgSpan = imgMem.Span;
                if (PngCodec.IsPng(imgSpan)) mime = "image/png";
                else if (JpegCodec.IsJpeg(imgSpan)) mime = "image/jpeg";
            }

            list.Add(new GltfImage(name, uri, mime, bvIdx, bytes));
            i++;
        }
        return list;
    }

    private static List<GltfTexture> ParseTextures(JsonElement root, int imageCount, int samplerCount)
    {
        if (!TryGetArray(root, "textures", out JsonElement arr))
            return [];
        var list = new List<GltfTexture>(arr.GetArrayLength());
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"textures[{i}]");
            string? name = TryGetStringProp(obj, "name", out string n) ? n : null;
            int? source = OptIndex(obj, "source", imageCount, $"textures[{i}].source");
            int? sampler = OptIndex(obj, "sampler", samplerCount, $"textures[{i}].sampler");
            list.Add(new GltfTexture(name, source, sampler));
            i++;
        }
        return list;
    }

    private static List<GltfMaterial> ParseMaterials(JsonElement root)
    {
        if (!TryGetArray(root, "materials", out JsonElement arr))
            return [];
        var list = new List<GltfMaterial>(arr.GetArrayLength());
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"materials[{i}]");
            string? name = TryGetStringProp(obj, "name", out string n) ? n : null;
            int? ntIdx = null;
            int ntTc = 0;
            if (TryGetObj(obj, "normalTexture", out JsonElement nt))
            {
                if (TryGetIntProp(nt, "index", out int idx)) ntIdx = idx;
                if (TryGetIntProp(nt, "texCoord", out int tc)) ntTc = tc;
            }
            list.Add(new GltfMaterial(name, ToDetachedJsonObject(obj), ntIdx, ntTc));
            i++;
        }
        return list;
    }

    private static List<GltfMesh> ParseMeshes(JsonElement root, int accessorCount, int materialCount)
    {
        if (!TryGetArray(root, "meshes", out JsonElement arr))
            return [];
        var list = new List<GltfMesh>(arr.GetArrayLength());
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"meshes[{i}]");
            string? name = TryGetStringProp(obj, "name", out string n) ? n : null;
            float[] weights = TryGetArray(obj, "weights", out JsonElement wArr) ? ReadFloatArray(wArr) : [];
            string[]? targetNames = null;
            if (TryGetObj(obj, "extras", out JsonElement extras) && TryGetArray(extras, "targetNames", out JsonElement tnArr))
            {
                targetNames = new string[tnArr.GetArrayLength()];
                int t = 0;
                foreach (JsonElement tnEl in tnArr.EnumerateArray())
                    targetNames[t++] = TryGetString(tnEl, out string tn) ? tn : string.Empty;
            }

            List<GltfPrimitive> primitives;
            if (TryGetArray(obj, "primitives", out JsonElement primArr))
            {
                primitives = new List<GltfPrimitive>(primArr.GetArrayLength());
                int pi = 0;
                foreach (JsonElement pItem in primArr.EnumerateArray())
                {
                    JsonElement pObj = RequireObj(pItem, $"meshes[{i}].primitives[{pi}]");
                    var attrs = new Dictionary<string, int>(StringComparer.Ordinal);
                    if (TryGetObj(pObj, "attributes", out JsonElement aObj))
                    {
                        foreach (JsonProperty prop in aObj.EnumerateObject())
                            attrs[prop.Name] = RequireIndex(prop.Value, accessorCount, $"meshes[{i}].primitives[{pi}].attributes.{prop.Name}");
                    }
                    int? indices = OptIndex(pObj, "indices", accessorCount, $"meshes[{i}].primitives[{pi}].indices");
                    int? material = OptIndex(pObj, "material", materialCount, $"meshes[{i}].primitives[{pi}].material");
                    int mode = TryGetIntProp(pObj, "mode", out int md) ? md : DefaultPrimitiveMode;

                    var targets = new List<IReadOnlyDictionary<string, int>>();
                    if (TryGetArray(pObj, "targets", out JsonElement tArr))
                    {
                        int ti = 0;
                        foreach (JsonElement tItem in tArr.EnumerateArray())
                        {
                            JsonElement tObj = RequireObj(tItem, $"meshes[{i}].primitives[{pi}].targets[{ti}]");
                            var tMap = new Dictionary<string, int>(StringComparer.Ordinal);
                            foreach (JsonProperty prop in tObj.EnumerateObject())
                                tMap[prop.Name] = RequireIndex(prop.Value, accessorCount, $"meshes[{i}].primitives[{pi}].targets[{ti}].{prop.Name}");
                            targets.Add(tMap);
                            ti++;
                        }
                    }
                    primitives.Add(new GltfPrimitive(attrs, indices, material, mode, targets));
                    pi++;
                }
            }
            else
            {
                primitives = [];
            }

            list.Add(new GltfMesh(name, weights, targetNames, primitives));
            i++;
        }
        return list;
    }

    private const int MaxNodeDepth = 1024;

    private static List<GltfNode> ParseNodes(JsonElement root, int meshCount)
    {
        if (!TryGetArray(root, "nodes", out JsonElement arr))
            return [];
        int count = arr.GetArrayLength();
        var list = new List<GltfNode>(count);

        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"nodes[{i}]");
            string? name = TryGetStringProp(obj, "name", out string n) ? n : null;
            int[] children = [];
            if (TryGetArray(obj, "children", out JsonElement cArr))
            {
                children = new int[cArr.GetArrayLength()];
                int ci = 0;
                foreach (JsonElement cEl in cArr.EnumerateArray())
                {
                    children[ci] = RequireIndex(cEl, count, $"nodes[{i}].children[{ci}]");
                    ci++;
                }
            }
            int? mesh = OptIndex(obj, "mesh", meshCount, $"nodes[{i}].mesh");
            int? skin = TryGetIntProp(obj, "skin", out int sk) ? sk : null;
            float[]? weights = TryGetArray(obj, "weights", out JsonElement wArr) ? ReadFloatArray(wArr) : null;

            Vector3 translation = Vector3.Zero;
            Vector4 rotation = new(0f, 0f, 0f, 1f);
            Vector3 scale = Vector3.One;
            float[]? matrix = null;

            if (TryGetArray(obj, "matrix", out JsonElement mArr))
            {
                if (mArr.GetArrayLength() != 16)
                    throw new InvalidDataException($"nodes[{i}].matrix must have 16 numbers.");
                matrix = ReadFloatArray(mArr);
                (translation, rotation, scale) = DecomposeColumnMajorMatrix(matrix);
            }
            else
            {
                if (TryGetArray(obj, "translation", out JsonElement tArr))
                {
                    if (tArr.GetArrayLength() != 3) throw new InvalidDataException($"nodes[{i}].translation must have 3 numbers.");
                    translation = new Vector3(ReadFloat(tArr[0]), ReadFloat(tArr[1]), ReadFloat(tArr[2]));
                }
                if (TryGetArray(obj, "rotation", out JsonElement rArr))
                {
                    if (rArr.GetArrayLength() != 4) throw new InvalidDataException($"nodes[{i}].rotation must have 4 numbers.");
                    rotation = new Vector4(ReadFloat(rArr[0]), ReadFloat(rArr[1]), ReadFloat(rArr[2]), ReadFloat(rArr[3]));
                }
                if (TryGetArray(obj, "scale", out JsonElement sArr))
                {
                    if (sArr.GetArrayLength() != 3) throw new InvalidDataException($"nodes[{i}].scale must have 3 numbers.");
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
            i++;
        }

        // Assign parents and reject duplicate parents or cycles.
        for (int ni = 0; ni < count; ni++)
        {
            foreach (int child in list[ni].Children)
            {
                if (child == ni)
                    throw new InvalidDataException($"nodes[{ni}] cannot be a child of itself.");
                if (list[child].Parent is not null)
                    throw new InvalidDataException($"nodes[{child}] has multiple parents.");
                list[child].Parent = ni;
            }
        }

        byte[] state = new byte[count]; // 0 = unvisited, 1 = visiting, 2 = done
        for (int ni = 0; ni < count; ni++)
        {
            if (state[ni] != 0) continue;
            int cur = ni;
            while (cur >= 0 && state[cur] == 0)
            {
                state[cur] = 1;
                cur = list[cur].Parent ?? -1;
            }
            if (cur >= 0 && state[cur] == 1)
                throw new InvalidDataException($"Node hierarchy contains a cycle involving nodes[{cur}].");
            cur = ni;
            while (cur >= 0 && state[cur] == 1)
            {
                state[cur] = 2;
                cur = list[cur].Parent ?? -1;
            }
        }

        // Bounds hierarchy depth, which the importer's path-based Scene ids grow with quadratically.
        int[] depth = new int[count]; // 0 = not computed yet; roots are level 1
        var path = new Stack<int>();
        for (int ni = 0; ni < count; ni++)
        {
            int cur = ni;
            while (depth[cur] == 0 && list[cur].Parent is int p)
            {
                path.Push(cur);
                cur = p;
            }
            if (depth[cur] == 0)
                depth[cur] = 1;
            while (path.TryPop(out int child))
            {
                depth[child] = depth[cur] + 1;
                if (depth[child] > MaxNodeDepth)
                    throw new InvalidDataException($"nodes[{child}] is nested deeper than {MaxNodeDepth} levels.");
                cur = child;
            }
        }

        return list;
    }

    private static List<GltfSkin> ParseSkins(JsonElement root, int nodeCount, int accessorCount)
    {
        if (!TryGetArray(root, "skins", out JsonElement arr))
            return [];
        var list = new List<GltfSkin>(arr.GetArrayLength());
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"skins[{i}]");
            string? name = TryGetStringProp(obj, "name", out string n) ? n : null;
            if (!TryGetArray(obj, "joints", out JsonElement jArr))
                throw new InvalidDataException($"skins[{i}].joints is required.");
            int[] joints = new int[jArr.GetArrayLength()];
            int ji = 0;
            foreach (JsonElement jEl in jArr.EnumerateArray())
            {
                joints[ji] = RequireIndex(jEl, nodeCount, $"skins[{i}].joints[{ji}]");
                ji++;
            }
            int? ibm = OptIndex(obj, "inverseBindMatrices", accessorCount, $"skins[{i}].inverseBindMatrices");
            int? skel = OptIndex(obj, "skeleton", nodeCount, $"skins[{i}].skeleton");
            list.Add(new GltfSkin(name, joints, ibm, skel));
            i++;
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

    private static List<GltfScene> ParseScenes(JsonElement root, List<GltfNode> allNodes)
    {
        if (!TryGetArray(root, "scenes", out JsonElement arr))
            return [];
        var list = new List<GltfScene>(arr.GetArrayLength());
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"scenes[{i}]");
            string? name = TryGetStringProp(obj, "name", out string n) ? n : null;
            int[] nodes = [];
            if (TryGetArray(obj, "nodes", out JsonElement nArr))
            {
                nodes = new int[nArr.GetArrayLength()];
                var seen = new HashSet<int>();
                int ni = 0;
                foreach (JsonElement nEl in nArr.EnumerateArray())
                {
                    int idx = RequireIndex(nEl, allNodes.Count, $"scenes[{i}].nodes[{ni}]");
                    if (allNodes[idx].Parent is not null)
                        throw new InvalidDataException($"scenes[{i}].nodes[{ni}] is not a root node: nodes[{idx}] has a parent.");
                    if (!seen.Add(idx))
                        throw new InvalidDataException($"scenes[{i}].nodes[{ni}] repeats nodes[{idx}].");
                    nodes[ni] = idx;
                    ni++;
                }
            }
            list.Add(new GltfScene(name, nodes));
            i++;
        }
        return list;
    }

    private static List<GltfAnimation> ParseAnimations(JsonElement root, int accessorCount, int nodeCount)
    {
        if (!TryGetArray(root, "animations", out JsonElement arr))
            return [];
        var list = new List<GltfAnimation>(arr.GetArrayLength());
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            JsonElement obj = RequireObj(item, $"animations[{i}]");
            string? name = TryGetStringProp(obj, "name", out string n) ? n : null;

            List<GltfAnimationSampler> samplers;
            if (TryGetArray(obj, "samplers", out JsonElement sArr))
            {
                samplers = new List<GltfAnimationSampler>(sArr.GetArrayLength());
                int si = 0;
                foreach (JsonElement sItem in sArr.EnumerateArray())
                {
                    JsonElement sObj = RequireObj(sItem, $"animations[{i}].samplers[{si}]");
                    int input = RequireIndexProp(sObj, "input", accessorCount, $"animations[{i}].samplers[{si}].input");
                    int output = RequireIndexProp(sObj, "output", accessorCount, $"animations[{i}].samplers[{si}].output");
                    string interp = TryGetStringProp(sObj, "interpolation", out string it) ? it : "LINEAR";
                    if (interp is not ("STEP" or "LINEAR" or "CUBICSPLINE"))
                        throw new InvalidDataException($"animations[{i}].samplers[{si}] has unsupported interpolation \"{interp}\".");
                    samplers.Add(new GltfAnimationSampler(input, output, interp));
                    si++;
                }
            }
            else
            {
                samplers = [];
            }

            List<GltfAnimationChannel> channels;
            if (TryGetArray(obj, "channels", out JsonElement cArr))
            {
                channels = new List<GltfAnimationChannel>(cArr.GetArrayLength());
                int ci = 0;
                foreach (JsonElement cItem in cArr.EnumerateArray())
                {
                    JsonElement cObj = RequireObj(cItem, $"animations[{i}].channels[{ci}]");
                    int sampler = RequireIndexProp(cObj, "sampler", samplers.Count, $"animations[{i}].channels[{ci}].sampler");
                    int? targetNode = null;
                    string? targetPath = null;
                    if (TryGetObj(cObj, "target", out JsonElement targetObj))
                    {
                        targetNode = OptIndex(targetObj, "node", nodeCount, $"animations[{i}].channels[{ci}].target.node");
                        if (TryGetStringProp(targetObj, "path", out string tp)) targetPath = tp;
                    }
                    channels.Add(new GltfAnimationChannel(sampler, targetNode, targetPath));
                    ci++;
                }
            }
            else
            {
                channels = [];
            }

            list.Add(new GltfAnimation(name, samplers, channels));
            i++;
        }
        return list;
    }

    private static GltfVrmExtension? ParseVrmExtension(
        JsonElement extensions,
        List<GltfNode> nodes,
        List<GltfMaterial> materials)
    {
        if (TryGetObj(extensions, "VRMC_vrm", out JsonElement vrm1))
            return ParseVrm1(extensions, vrm1);
        if (TryGetObj(extensions, "VRM", out JsonElement vrm0))
            return ParseVrm0(vrm0, nodes, materials);
        return null;
    }

    private static GltfVrmExtension ParseVrm1(JsonElement extensions, JsonElement vrm1)
    {
        string specVersion = TryGetStringProp(vrm1, "specVersion", out string sv) ? sv : "1.0";
        var humanoid = new Dictionary<string, int>(StringComparer.Ordinal);
        if (TryGetObj(vrm1, "humanoid", out JsonElement humObj) && TryGetObj(humObj, "humanBones", out JsonElement hbObj))
        {
            foreach (JsonProperty prop in hbObj.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object && TryGetIntProp(prop.Value, "node", out int nodeIdx))
                    humanoid[prop.Name] = nodeIdx;
            }
        }

        var expressions = new List<GltfVrmExpression>();
        if (TryGetObj(vrm1, "expressions", out JsonElement exprRoot))
        {
            if (TryGetObj(exprRoot, "preset", out JsonElement preset))
                ParseVrm1ExprGroup(preset, isPreset: true, expressions);
            if (TryGetObj(exprRoot, "custom", out JsonElement custom))
                ParseVrm1ExprGroup(custom, isPreset: false, expressions);
        }

        bool hasLook = TryGetObj(vrm1, "lookAt", out JsonElement lookObj);
        string lookType = hasLook && TryGetStringProp(lookObj, "type", out string lt) && lt == "expression" ? "expression" : "bone";
        float defScale = lookType == "bone" ? 10f : 1f;
        GltfVrmRangeMap ReadRange(string propName)
        {
            if (!hasLook || !TryGetObj(lookObj, propName, out JsonElement ro))
                return new GltfVrmRangeMap(90f, defScale);
            float inMax = TryGetDoubleProp(ro, "inputMaxValue", out double im) ? (float)im : 90f;
            float outSc = TryGetDoubleProp(ro, "outputScale", out double os) ? (float)os : defScale;
            return new GltfVrmRangeMap(inMax, outSc);
        }
        var lookAt = new GltfVrmLookAt(
            lookType,
            hasLook ? ReadVec3ArrayProp(lookObj, "offsetFromHeadBone", Vector3.Zero) : Vector3.Zero,
            ReadRange("rangeMapHorizontalInner"),
            ReadRange("rangeMapHorizontalOuter"),
            ReadRange("rangeMapVerticalDown"),
            ReadRange("rangeMapVerticalUp"));

        GltfVrmSpringBone? springBone = null;
        if (TryGetObj(extensions, "VRMC_springBone", out JsonElement sbObj))
            springBone = ParseVrm1SpringBone(sbObj);

        var vrmc = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (JsonProperty prop in extensions.EnumerateObject())
        {
            if (prop.Name.StartsWith("VRMC_", StringComparison.Ordinal) && prop.Value.ValueKind == JsonValueKind.Object)
                vrmc[prop.Name] = ToDetachedJsonObject(prop.Value);
        }

        return new GltfVrmExtension(GltfVrmVersion.Vrm1, specVersion, humanoid, expressions, lookAt, springBone, vrmc);
    }

    private static void ParseVrm1ExprGroup(JsonElement group, bool isPreset, List<GltfVrmExpression> output)
    {
        foreach (JsonProperty prop in group.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
            JsonElement eo = prop.Value;
            bool isBinary = TryGetBoolProp(eo, "isBinary", out bool b) && b;
            static string ParseOverride(JsonElement obj, string key) =>
                TryGetStringProp(obj, key, out string s) && s is "block" or "blend" ? s : "none";

            var morphs = new List<GltfVrmMorphBind>();
            if (TryGetArray(eo, "morphTargetBinds", out JsonElement mbArr))
            {
                foreach (JsonElement mo in mbArr.EnumerateArray())
                {
                    if (mo.ValueKind != JsonValueKind.Object) continue;
                    if (TryGetIntProp(mo, "node", out int ni) && TryGetIntProp(mo, "index", out int ti))
                    {
                        float w = TryGetDoubleProp(mo, "weight", out double wv) ? (float)wv : 0f;
                        morphs.Add(new GltfVrmMorphBind(ni, ti, w));
                    }
                }
            }

            var colors = new List<GltfVrmMaterialColorBind>();
            if (TryGetArray(eo, "materialColorBinds", out JsonElement cbArr))
            {
                foreach (JsonElement co in cbArr.EnumerateArray())
                {
                    if (co.ValueKind != JsonValueKind.Object) continue;
                    if (TryGetIntProp(co, "material", out int mi) && TryGetStringProp(co, "type", out string ct))
                    {
                        float[] tv = ReadFloatArrayPropOrDefault(co, "targetValue", [0f, 0f, 0f, 0f]);
                        colors.Add(new GltfVrmMaterialColorBind(mi, ct, tv));
                    }
                }
            }

            var texs = new List<GltfVrmTextureTransformBind>();
            if (TryGetArray(eo, "textureTransformBinds", out JsonElement tbArr))
            {
                foreach (JsonElement to in tbArr.EnumerateArray())
                {
                    if (to.ValueKind != JsonValueKind.Object) continue;
                    if (TryGetIntProp(to, "material", out int mi))
                    {
                        float[] sc = ReadFloatArrayPropOrDefault(to, "scale", [1f, 1f]);
                        float[] of = ReadFloatArrayPropOrDefault(to, "offset", [0f, 0f]);
                        texs.Add(new GltfVrmTextureTransformBind(mi, sc, of));
                    }
                }
            }

            output.Add(new GltfVrmExpression(
                prop.Name,
                isPreset,
                isBinary,
                ParseOverride(eo, "overrideMouth"),
                ParseOverride(eo, "overrideBlink"),
                ParseOverride(eo, "overrideLookAt"),
                morphs,
                colors,
                texs));
        }
    }

    private static GltfVrmSpringBone ParseVrm1SpringBone(JsonElement sbObj)
    {
        var colliders = new List<GltfVrmSpringCollider>();
        if (TryGetArray(sbObj, "colliders", out JsonElement cArr))
        {
            foreach (JsonElement co in cArr.EnumerateArray())
            {
                if (co.ValueKind != JsonValueKind.Object) continue;
                int node = TryGetIntProp(co, "node", out int ni) ? ni : -1;
                bool hasCap = false;
                bool hasActive = false;
                JsonElement cap = default;
                JsonElement active = default;
                if (TryGetObj(co, "shape", out JsonElement shapeObj))
                {
                    if (TryGetObj(shapeObj, "capsule", out cap))
                    {
                        hasCap = true;
                        hasActive = true;
                        active = cap;
                    }
                    else if (TryGetObj(shapeObj, "sphere", out JsonElement sph))
                    {
                        hasActive = true;
                        active = sph;
                    }
                }
                float radius = hasActive && TryGetDoubleProp(active, "radius", out double rv) ? (float)rv : 0f;
                colliders.Add(new GltfVrmSpringCollider(
                    node,
                    hasCap ? "capsule" : "sphere",
                    hasActive ? ReadVec3ArrayProp(active, "offset", Vector3.Zero) : Vector3.Zero,
                    hasCap ? ReadVec3ArrayProp(cap, "tail", Vector3.Zero) : Vector3.Zero,
                    radius));
            }
        }

        var groups = new List<IReadOnlyList<int>>();
        if (TryGetArray(sbObj, "colliderGroups", out JsonElement cgArr))
        {
            foreach (JsonElement item in cgArr.EnumerateArray())
            {
                var ids = new List<int>();
                if (item.ValueKind == JsonValueKind.Object && TryGetArray(item, "colliders", out JsonElement ga))
                {
                    foreach (JsonElement g in ga.EnumerateArray())
                        if (TryGetInt(g, out int gi)) ids.Add(gi);
                }
                groups.Add(ids);
            }
        }

        var springs = new List<GltfVrmSpring>();
        if (TryGetArray(sbObj, "springs", out JsonElement sArr))
        {
            foreach (JsonElement so in sArr.EnumerateArray())
            {
                if (so.ValueKind != JsonValueKind.Object) continue;
                var joints = new List<GltfVrmSpringJoint>();
                if (TryGetArray(so, "joints", out JsonElement jArr))
                {
                    foreach (JsonElement jo in jArr.EnumerateArray())
                    {
                        if (jo.ValueKind != JsonValueKind.Object) continue;
                        joints.Add(new GltfVrmSpringJoint(
                            TryGetIntProp(jo, "node", out int jn) ? jn : -1,
                            TryGetDoubleProp(jo, "stiffness", out double st) ? (float)st : 1f,
                            TryGetDoubleProp(jo, "gravityPower", out double gp) ? (float)gp : 0f,
                            ReadVec3ArrayProp(jo, "gravityDir", new Vector3(0f, -1f, 0f)),
                            TryGetDoubleProp(jo, "dragForce", out double df) ? (float)df : 0.5f,
                            TryGetDoubleProp(jo, "hitRadius", out double hr) ? (float)hr : 0f));
                    }
                }
                var sg = new List<int>();
                if (TryGetArray(so, "colliderGroups", out JsonElement sga))
                {
                    foreach (JsonElement g in sga.EnumerateArray())
                        if (TryGetInt(g, out int gi)) sg.Add(gi);
                }
                int? center = TryGetIntProp(so, "center", out int cn) ? cn : null;
                springs.Add(new GltfVrmSpring(joints, sg, center));
            }
        }

        return new GltfVrmSpringBone(colliders, groups, springs);
    }

    private static GltfVrmExtension ParseVrm0(
        JsonElement vrm0,
        List<GltfNode> nodes,
        List<GltfMaterial> materials)
    {
        string specVersion = TryGetStringProp(vrm0, "specVersion", out string sv) ? sv : "0.0";
        var humanoid = new Dictionary<string, int>(StringComparer.Ordinal);
        var hbOut = new JsonObject();
        if (TryGetObj(vrm0, "humanoid", out JsonElement humObj) && TryGetArray(humObj, "humanBones", out JsonElement hbArr))
        {
            foreach (JsonElement bo in hbArr.EnumerateArray())
            {
                if (bo.ValueKind != JsonValueKind.Object) continue;
                if (TryGetStringProp(bo, "bone", out string bone) && TryGetIntProp(bo, "node", out int nodeIdx) && nodeIdx >= 0 && nodeIdx < nodes.Count)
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
        if (TryGetObj(vrm0, "blendShapeMaster", out JsonElement bsmObj) && TryGetArray(bsmObj, "blendShapeGroups", out JsonElement bsgArr))
        {
            foreach (JsonElement go in bsgArr.EnumerateArray())
            {
                if (go.ValueKind != JsonValueKind.Object) continue;
                string rawPreset = TryGetStringProp(go, "presetName", out string pn) ? pn : string.Empty;
                string rawName = TryGetStringProp(go, "name", out string gn) ? gn : rawPreset;
                bool isPreset = Vrm0PresetMap.TryGetValue(rawPreset, out string? mappedPreset);
                string exprName = isPreset ? mappedPreset! : rawName;
                if (exprName.Length == 0) continue;

                bool isBinary = TryGetBoolProp(go, "isBinary", out bool bin) && bin;
                var morphs = new List<GltfVrmMorphBind>();
                var morphJson = new JsonArray();
                if (TryGetArray(go, "binds", out JsonElement bArr))
                {
                    foreach (JsonElement bo in bArr.EnumerateArray())
                    {
                        if (bo.ValueKind != JsonValueKind.Object) continue;
                        if (!TryGetIntProp(bo, "mesh", out int meshIdx) || !TryGetIntProp(bo, "index", out int tIdx)) continue;
                        float weight = TryGetDoubleProp(bo, "weight", out double wv) ? (float)(wv / 100.0) : 0f;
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
                if (TryGetArray(go, "materialValues", out JsonElement mvArr))
                {
                    foreach (JsonElement mo in mvArr.EnumerateArray())
                    {
                        if (mo.ValueKind != JsonValueKind.Object) continue;
                        if (!TryGetStringProp(mo, "materialName", out string matName) || !matByName.TryGetValue(matName, out int matIdx)) continue;
                        if (!TryGetStringProp(mo, "propertyName", out string propName) || !Vrm0ColorPropMap.TryGetValue(propName, out string? colorType)) continue;
                        float[] tv = ReadFloatArrayPropOrDefault(mo, "targetValue", [0f, 0f, 0f, 1f]);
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

        bool hasFp = TryGetObj(vrm0, "firstPerson", out JsonElement fpObj);
        string lookType = hasFp && TryGetStringProp(fpObj, "lookAtTypeName", out string lat) &&
                          string.Equals(lat, "BlendShape", StringComparison.OrdinalIgnoreCase)
            ? "expression"
            : "bone";
        float defScale = lookType == "bone" ? 10f : 1f;
        GltfVrmRangeMap ReadVrm0Range(string propName)
        {
            if (!hasFp || !TryGetObj(fpObj, propName, out JsonElement ro))
                return new GltfVrmRangeMap(90f, defScale);
            float xr = TryGetDoubleProp(ro, "xRange", out double x) ? (float)x : 90f;
            float yr = TryGetDoubleProp(ro, "yRange", out double y) ? (float)y : defScale;
            return new GltfVrmRangeMap(xr, yr);
        }
        var offset = hasFp ? ReadVec3ObjectProp(fpObj, "firstPersonBoneOffset", Vector3.Zero) : Vector3.Zero;
        var hInner = ReadVrm0Range("lookAtHorizontalInner");
        var hOuter = ReadVrm0Range("lookAtHorizontalOuter");
        var vDown = ReadVrm0Range("lookAtVerticalDown");
        var vUp = ReadVrm0Range("lookAtVerticalUp");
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
        if (TryGetObj(vrm0, "secondaryAnimation", out JsonElement saObj))
        {
            var colliders = new List<GltfVrmSpringCollider>();
            var groups = new List<IReadOnlyList<int>>();
            var springs = new List<GltfVrmSpring>();
            var colJson = new JsonArray();
            var grpJson = new JsonArray();
            var sprJson = new JsonArray();

            if (TryGetArray(saObj, "colliderGroups", out JsonElement cgArr))
            {
                foreach (JsonElement cgo in cgArr.EnumerateArray())
                {
                    var groupIds = new List<int>();
                    var gIdsJson = new JsonArray();
                    if (cgo.ValueKind == JsonValueKind.Object && TryGetIntProp(cgo, "node", out int nodeIdx) && TryGetArray(cgo, "colliders", out JsonElement ca))
                    {
                        foreach (JsonElement cio in ca.EnumerateArray())
                        {
                            if (cio.ValueKind != JsonValueKind.Object) continue;
                            var off = ReadVec3ObjectProp(cio, "offset", Vector3.Zero);
                            float rad = TryGetDoubleProp(cio, "radius", out double rv) ? (float)rv : 0f;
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

            if (TryGetArray(saObj, "boneGroups", out JsonElement bgArr))
            {
                foreach (JsonElement bgo in bgArr.EnumerateArray())
                {
                    if (bgo.ValueKind != JsonValueKind.Object || !TryGetArray(bgo, "bones", out JsonElement rootBones)) continue;
                    float stiff = TryGetDoubleProp(bgo, "stiffness", out double st) ? (float)st : 1f;
                    float gravPow = TryGetDoubleProp(bgo, "gravityPower", out double gp) ? (float)gp : 0f;
                    var gravDir = ReadVec3ObjectProp(bgo, "gravityDir", new Vector3(0f, -1f, 0f));
                    float drag = TryGetDoubleProp(bgo, "dragForce", out double df) ? (float)df : 0.4f;
                    float hitRad = TryGetDoubleProp(bgo, "hitRadius", out double hr) ? (float)hr : 0.02f;
                    int? center = TryGetIntProp(bgo, "center", out int cn) && cn >= 0 && cn < nodes.Count ? cn : null;

                    var sg = new List<int>();
                    var sgJson = new JsonArray();
                    if (TryGetArray(bgo, "colliderGroups", out JsonElement sga))
                    {
                        foreach (JsonElement g in sga.EnumerateArray())
                        {
                            if (TryGetInt(g, out int gi) && gi >= 0 && gi < groups.Count)
                            {
                                sg.Add(gi);
                                sgJson.Add((JsonNode?)JsonValue.Create(gi));
                            }
                        }
                    }

                    foreach (JsonElement rb in rootBones.EnumerateArray())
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
        if (TryGetArray(vrm0, "materialProperties", out JsonElement mpArr))
        {
            matProps = new List<JsonObject>(mpArr.GetArrayLength());
            foreach (JsonElement item in mpArr.EnumerateArray())
                matProps.Add(item.ValueKind == JsonValueKind.Object ? ToDetachedJsonObject(item) : new JsonObject());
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
            ReadOnlySpan<byte> data = Buffers[bv.Buffer].Data.Span.Slice(bv.ByteOffset + acc.ByteOffset);
            bool tightlyPacked = stride == compCount * compSize && !NeedsMatrixPadding(acc.Type, compSize);

            if (tightlyPacked && BitConverter.IsLittleEndian && acc.ComponentType == GltfComponentType.Float)
            {
                MemoryMarshal.Cast<byte, float>(data.Slice(0, total * 4)).CopyTo(output);
            }
            else if (tightlyPacked && BitConverter.IsLittleEndian && acc.ComponentType == GltfComponentType.UnsignedShort)
            {
                ReadOnlySpan<ushort> src = MemoryMarshal.Cast<byte, ushort>(data.Slice(0, total * 2));
                if (acc.Normalized)
                {
                    for (int i = 0; i < total; i++)
                        output[i] = (float)(src[i] / 65535.0);
                }
                else
                {
                    for (int i = 0; i < total; i++)
                        output[i] = src[i];
                }
            }
            else if (tightlyPacked && BitConverter.IsLittleEndian && acc.ComponentType == GltfComponentType.UnsignedInt)
            {
                ReadOnlySpan<uint> src = MemoryMarshal.Cast<byte, uint>(data.Slice(0, total * 4));
                if (acc.Normalized)
                {
                    for (int i = 0; i < total; i++)
                        output[i] = (float)(src[i] / 4294967295.0);
                }
                else
                {
                    for (int i = 0; i < total; i++)
                        output[i] = src[i];
                }
            }
            else if (tightlyPacked && acc.ComponentType == GltfComponentType.Float)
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
            ReadOnlySpan<byte> idxData = Buffers[idxBv.Buffer].Data.Span.Slice(idxBv.ByteOffset + sp.IndicesByteOffset);
            ReadOnlySpan<byte> valData = Buffers[valBv.Buffer].Data.Span.Slice(valBv.ByteOffset + sp.ValuesByteOffset);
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
            ReadOnlySpan<byte> data = Buffers[bv.Buffer].Data.Span.Slice(bv.ByteOffset + acc.ByteOffset);
            if (BitConverter.IsLittleEndian && acc.ComponentType == GltfComponentType.Float && stride == compCount * 4 && !NeedsMatrixPadding(acc.Type, compSize))
            {
                ReadOnlySpan<float> src = MemoryMarshal.Cast<byte, float>(data.Slice(0, total * 4));
                for (int i = 0; i < total; i++)
                    output[i] = src[i];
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
                        output[dst + c] = ReadComponentDouble(data, off, acc.ComponentType, acc.Normalized);
                    }
                }
            }
        }

        if (acc.Sparse is { Count: > 0 } sp)
        {
            var idxBv = BufferViews[sp.IndicesBufferView];
            var valBv = BufferViews[sp.ValuesBufferView];
            ReadOnlySpan<byte> idxData = Buffers[idxBv.Buffer].Data.Span.Slice(idxBv.ByteOffset + sp.IndicesByteOffset);
            ReadOnlySpan<byte> valData = Buffers[valBv.Buffer].Data.Span.Slice(valBv.ByteOffset + sp.ValuesByteOffset);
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
            ReadOnlySpan<byte> data = Buffers[bv.Buffer].Data.Span.Slice(bv.ByteOffset + acc.ByteOffset);
            bool tightlyPacked = stride == compCount * compSize && !NeedsMatrixPadding(acc.Type, compSize);

            if (tightlyPacked && BitConverter.IsLittleEndian && acc.ComponentType == GltfComponentType.UnsignedInt)
            {
                MemoryMarshal.Cast<byte, uint>(data.Slice(0, total * 4)).CopyTo(output);
            }
            else if (tightlyPacked && BitConverter.IsLittleEndian && acc.ComponentType == GltfComponentType.UnsignedShort)
            {
                ReadOnlySpan<ushort> src = MemoryMarshal.Cast<byte, ushort>(data.Slice(0, total * 2));
                int i = 0;
                if (Vector128.IsHardwareAccelerated && total >= 8)
                {
                    ref ushort srcRef = ref MemoryMarshal.GetReference(src);
                    ref uint dstRef = ref MemoryMarshal.GetArrayDataReference(output);
                    int limit = total - 7;
                    for (; i < limit; i += 8)
                    {
                        var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                        (Vector128<uint> lo, Vector128<uint> hi) = Vector128.Widen(v);
                        lo.StoreUnsafe(ref dstRef, (nuint)i);
                        hi.StoreUnsafe(ref dstRef, (nuint)(i + 4));
                    }
                }
                for (; i < total; i++)
                    output[i] = src[i];
            }
            else if (tightlyPacked && acc.ComponentType == GltfComponentType.UnsignedByte)
            {
                for (int i = 0; i < total; i++)
                    output[i] = data[i];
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
                        output[dst + c] = ReadNonNegativeIntComponent(data, off, acc.ComponentType, accessorIndex);
                    }
                }
            }
        }

        if (acc.Sparse is { Count: > 0 } sp)
        {
            var idxBv = BufferViews[sp.IndicesBufferView];
            var valBv = BufferViews[sp.ValuesBufferView];
            ReadOnlySpan<byte> idxData = Buffers[idxBv.Buffer].Data.Span.Slice(idxBv.ByteOffset + sp.IndicesByteOffset);
            ReadOnlySpan<byte> valData = Buffers[valBv.Buffer].Data.Span.Slice(valBv.ByteOffset + sp.ValuesByteOffset);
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

    private static JsonObject ToDetachedJsonObject(JsonElement element) =>
        JsonObject.Create(element.Clone())!;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetProp(JsonElement obj, string name, out JsonElement value) =>
        obj.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetObj(JsonElement obj, string name, out JsonElement value) =>
        obj.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Object;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetArray(JsonElement obj, string name, out JsonElement value) =>
        obj.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array;

    private static JsonElement RequireObj(JsonElement el, string path) =>
        el.ValueKind == JsonValueKind.Object ? el : throw new InvalidDataException($"{path} must be a JSON object.");

    private static JsonElement RequireObjProp(JsonElement obj, string name, string path) =>
        TryGetObj(obj, name, out JsonElement el) ? el : throw new InvalidDataException($"{path} must be a JSON object.");

    private static string RequireStringProp(JsonElement obj, string name, string path) =>
        TryGetStringProp(obj, name, out string s) ? s : throw new InvalidDataException($"{path} must be a string.");

    private static int RequireNonNegativeInt(JsonElement el, string path) =>
        TryGetInt(el, out int v) && v >= 0 ? v : throw new InvalidDataException($"{path} must be a non-negative integer.");

    private static int RequireNonNegativeIntProp(JsonElement obj, string name, string path) =>
        TryGetProp(obj, name, out JsonElement el)
            ? RequireNonNegativeInt(el, path)
            : throw new InvalidDataException($"{path} must be a non-negative integer.");

    private static int OptNonNegativeInt(JsonElement obj, string name, string path) =>
        TryGetProp(obj, name, out JsonElement el) ? RequireNonNegativeInt(el, path) : 0;

    private static int RequireIndex(JsonElement el, int count, string path)
    {
        int v = RequireNonNegativeInt(el, path);
        if (v >= count)
            throw new InvalidDataException($"{path} index {v} is out of range [0, {count}).");
        return v;
    }

    private static int RequireIndexProp(JsonElement obj, string name, int count, string path) =>
        TryGetProp(obj, name, out JsonElement el)
            ? RequireIndex(el, count, path)
            : throw new InvalidDataException($"{path} must be a non-negative integer.");

    private static int? OptIndex(JsonElement obj, string name, int count, string path) =>
        TryGetProp(obj, name, out JsonElement el) ? RequireIndex(el, count, path) : null;

    private static bool TryGetString(JsonElement el, out string value)
    {
        if (el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString()!;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool TryGetStringProp(JsonElement obj, string name, out string value)
    {
        if (obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String)
        {
            value = el.GetString()!;
            return true;
        }
        value = string.Empty;
        return false;
    }

    private static bool TryGetBoolProp(JsonElement obj, string name, out bool value)
    {
        if (obj.TryGetProperty(name, out JsonElement el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = el.GetBoolean();
            return true;
        }
        value = false;
        return false;
    }

    private static bool TryGetInt(JsonElement el, out int value)
    {
        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt32(out int i)) { value = i; return true; }
            if (el.TryGetInt64(out long l) && l is >= int.MinValue and <= int.MaxValue) { value = (int)l; return true; }
            if (el.TryGetDouble(out double d) && double.IsFinite(d) && Math.Truncate(d) == d && d is >= int.MinValue and <= int.MaxValue)
            {
                value = (int)d;
                return true;
            }
        }
        value = 0;
        return false;
    }

    private static bool TryGetIntProp(JsonElement obj, string name, out int value)
    {
        if (obj.TryGetProperty(name, out JsonElement el))
            return TryGetInt(el, out value);
        value = 0;
        return false;
    }

    private static bool TryGetDouble(JsonElement el, out double value)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d))
        {
            value = d;
            return true;
        }
        value = 0.0;
        return false;
    }

    private static bool TryGetDoubleProp(JsonElement obj, string name, out double value)
    {
        if (obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d))
        {
            value = d;
            return true;
        }
        value = 0.0;
        return false;
    }

    private static float ReadFloat(JsonElement el) =>
        TryGetDouble(el, out double d) ? (float)d : float.NaN;

    private static float[] ReadFloatArray(JsonElement arr)
    {
        float[] result = new float[arr.GetArrayLength()];
        int i = 0;
        foreach (JsonElement el in arr.EnumerateArray())
            result[i++] = ReadFloat(el);
        return result;
    }

    private static float[] ReadFloatArrayPropOrDefault(JsonElement obj, string name, float[] fallback)
    {
        if (!TryGetArray(obj, name, out JsonElement arr)) return fallback;
        int len = arr.GetArrayLength();
        if (len == 0) return fallback;
        float[] result = new float[len];
        int i = 0;
        foreach (JsonElement el in arr.EnumerateArray())
        {
            result[i] = TryGetDouble(el, out double d) ? (float)d : (i < fallback.Length ? fallback[i] : 0f);
            i++;
        }
        return result;
    }

    private static Vector3 ReadVec3ArrayProp(JsonElement obj, string name, Vector3 fallback)
    {
        if (!TryGetArray(obj, name, out JsonElement arr) || arr.GetArrayLength() < 3) return fallback;
        return new Vector3(
            TryGetDouble(arr[0], out double x) ? (float)x : fallback.X,
            TryGetDouble(arr[1], out double y) ? (float)y : fallback.Y,
            TryGetDouble(arr[2], out double z) ? (float)z : fallback.Z);
    }

    private static Vector3 ReadVec3ObjectProp(JsonElement obj, string name, Vector3 fallback)
    {
        if (!TryGetObj(obj, name, out JsonElement child)) return fallback;
        return new Vector3(
            TryGetDoubleProp(child, "x", out double x) ? (float)x : fallback.X,
            TryGetDoubleProp(child, "y", out double y) ? (float)y : fallback.Y,
            TryGetDoubleProp(child, "z", out double z) ? (float)z : fallback.Z);
    }
}
