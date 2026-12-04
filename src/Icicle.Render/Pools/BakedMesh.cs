using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Icicle.Render.Pools;

/// <summary>A section range inside a <see cref="MeshData"/>.</summary>
public readonly record struct MeshSection(int FirstCluster, int ClusterCount, int? LeafClusterCount = null);

/// <summary>A section range inside a <see cref="BakedMesh"/> with its default material reference.</summary>
public sealed record BakedMeshSection(string Material, int FirstCluster, int ClusterCount, int? LeafClusterCount = null);

/// <summary>A morph target's name, default weight, and optional legacy dense deltas.</summary>
public sealed record BakedMorphTarget
{
    public required string Name { get; init; }
    public float Weight { get; init; }
    public float[]? Positions { get; init; }
    public float[]? Normals { get; init; }
}

/// <summary>Sparse morph target deltas grouped by mesh vertex in ascending target order (CSR).</summary>
public sealed record BakedMorphDeltas
{
    public required uint[] Offsets { get; init; }
    public required byte[] Targets { get; init; }
    public required float[] Positions { get; init; }
    public required float[] Normals { get; init; }
}

/// <summary>A mesh section's baked local-space 3D signed distance field.</summary>
public sealed record BakedMeshSdf
{
    public required float[] Min { get; init; }
    public required float[] Max { get; init; }
    public required int[] Dims { get; init; }
    public required float MaxDist { get; init; }
    public required uint Flags { get; init; }
    public required uint[] Voxels { get; init; }
}

/// <summary>Metadata for one streaming geometry page of a <see cref="BakedMesh"/>.</summary>
public sealed record BakedMeshPageMeta
{
    public required int Section { get; init; }
    public required int ClusterOffset { get; init; }
    public required int ClusterCount { get; init; }
    public required int VertexCount { get; init; }
    public required IReadOnlyList<int> Deps { get; init; }
    public required string ChunkId { get; init; }
}

/// <summary>Streaming page layout of a multi-page <see cref="BakedMesh"/>; Page 0 is inline and pinned.</summary>
public sealed record BakedMeshStreaming(IReadOnlyList<BakedMeshPageMeta> Pages);

/// <summary>Binary payload of one on-demand streamed geometry page (<c>localPage &gt;= 1</c>).</summary>
public sealed record BakedMeshPage
{
    public required float[] Positions { get; init; }
    public required float[] Normals { get; init; }
    public uint[]? OutlineNormals { get; init; }
    public required uint[] Attributes { get; init; }
    public float[]? Uv1 { get; init; }
    public required uint[] ClusterVertices { get; init; }
    public required byte[] ClusterTriangles { get; init; }
    public required uint[] ClusterOffsets { get; init; }
}

/// <summary>Source skin joint mapping and column-major 4x4 inverse bind matrices.</summary>
public sealed record BakedSkin
{
    public required IReadOnlyList<string?> Joints { get; init; }
    public uint[]? SkeletonIndices { get; init; }
    public required float[] InverseBindMatrices { get; init; }
}

/// <summary>A mesh's vertex and cluster streams submitted to <see cref="GeometryPool"/>.</summary>
public record MeshData
{
    /// <summary>Axis-aligned bounding box: min xyz, max xyz (6 floats).</summary>
    public required float[] Bounds { get; init; }
    public required IReadOnlyList<MeshSection> Sections { get; init; }
    /// <summary>Per cluster (4 u32): vertexOffset, triangleOffset (bytes), vertexCount, triangleCount.</summary>
    public required uint[] Clusters { get; init; }
    /// <summary>Per cluster (8 f32): bounding sphere (xyz, r), normal cone (xyz, cutoff).</summary>
    public required float[] ClusterBounds { get; init; }
    /// <summary>Optional per cluster (12 u32): LOD hierarchy metadata.</summary>
    public uint[]? ClusterLod { get; init; }
    public required uint[] ClusterVertices { get; init; }
    public required byte[] ClusterTriangles { get; init; }
    /// <summary>Per vertex (3 f32): xyz.</summary>
    public required float[] Positions { get; init; }
    /// <summary>Per vertex (7 f32): normal xyz, tangent xyzw.</summary>
    public required float[] Normals { get; init; }
    /// <summary>Optional per vertex (1 u32): octahedral snorm16x2 outline normal.</summary>
    public uint[]? OutlineNormals { get; init; }
    /// <summary>Per vertex (3 u32): uv0 (2 f32 bits), vertex color (unorm8x4).</summary>
    public required uint[] Attributes { get; init; }
    /// <summary>Optional per vertex (2 f32): second UV set.</summary>
    public float[]? Uv1 { get; init; }
    /// <summary>Optional deformer stream words (Stream 8).</summary>
    public uint[]? Deform { get; init; }
    public BakedMeshStreaming? Streaming { get; init; }
}

/// <summary>Baked mesh asset data including per-section material references, skin, morphs, and SDFs.</summary>
public sealed record BakedMesh : MeshData
{
    public required IReadOnlyList<BakedMeshSection> BakedSections { get; init; }
    public IReadOnlyList<BakedMeshSdf?>? Sdfs { get; init; }
    public ushort[]? Joints { get; init; }
    public ushort[]? Weights { get; init; }
    public BakedSkin? Skin { get; init; }
    public IReadOnlyList<BakedMorphTarget>? MorphTargets { get; init; }
    public BakedMorphDeltas? MorphDeltas { get; init; }

    /// <summary>Wraps a <see cref="MeshData"/> as a <see cref="BakedMesh"/> assigning <paramref name="material"/> to every section.</summary>
    public static BakedMesh FromMeshData(MeshData mesh, string material = "")
    {
        var bakedSections = new BakedMeshSection[mesh.Sections.Count];
        for (var i = 0; i < mesh.Sections.Count; i++)
        {
            var s = mesh.Sections[i];
            bakedSections[i] = new BakedMeshSection(material, s.FirstCluster, s.ClusterCount, s.LeafClusterCount);
        }
        return new BakedMesh
        {
            Bounds = mesh.Bounds,
            Sections = mesh.Sections,
            BakedSections = bakedSections,
            Clusters = mesh.Clusters,
            ClusterBounds = mesh.ClusterBounds,
            ClusterLod = mesh.ClusterLod,
            ClusterVertices = mesh.ClusterVertices,
            ClusterTriangles = mesh.ClusterTriangles,
            Positions = mesh.Positions,
            Normals = mesh.Normals,
            OutlineNormals = mesh.OutlineNormals,
            Attributes = mesh.Attributes,
            Uv1 = mesh.Uv1,
            Deform = mesh.Deform,
            Streaming = mesh.Streaming,
        };
    }
}

/// <summary>AOT-safe binary encoder/decoder for <see cref="BakedMesh"/> and <see cref="BakedMeshPage"/>.</summary>
public static class BakedMeshCodec
{
    private static int Pad4(int n) => (n + 3) & ~3;

    private readonly struct StreamSlice(byte[] bytes)
    {
        public readonly byte[] Bytes = bytes;
    }

    public static byte[] Encode(BakedMesh mesh)
    {
        var streams = new List<StreamSlice>();
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            WriteStreamF32(w, "bounds", mesh.Bounds, streams);

            w.WritePropertyName("sections");
            w.WriteStartArray();
            foreach (var s in mesh.BakedSections)
            {
                w.WriteStartObject();
                w.WriteString("material", s.Material);
                w.WriteNumber("firstCluster", s.FirstCluster);
                w.WriteNumber("clusterCount", s.ClusterCount);
                if (s.LeafClusterCount is int leaf)
                    w.WriteNumber("leafClusterCount", leaf);
                w.WriteEndObject();
            }
            w.WriteEndArray();

            WriteStreamU32(w, "clusters", mesh.Clusters, streams);
            WriteStreamF32(w, "clusterBounds", mesh.ClusterBounds, streams);
            if (mesh.ClusterLod is not null) WriteStreamU32(w, "clusterLod", mesh.ClusterLod, streams);
            WriteStreamU32(w, "clusterVertices", mesh.ClusterVertices, streams);
            WriteStreamU8(w, "clusterTriangles", mesh.ClusterTriangles, streams);
            WriteStreamF32(w, "positions", mesh.Positions, streams);
            WriteStreamF32(w, "normals", mesh.Normals, streams);
            if (mesh.OutlineNormals is not null) WriteStreamU32(w, "outlineNormals", mesh.OutlineNormals, streams);
            WriteStreamU32(w, "attributes", mesh.Attributes, streams);
            if (mesh.Uv1 is not null) WriteStreamF32(w, "uv1", mesh.Uv1, streams);
            if (mesh.Deform is not null) WriteStreamU32(w, "deform", mesh.Deform, streams);

            if (mesh.Streaming is not null)
            {
                w.WritePropertyName("streaming");
                w.WriteStartObject();
                w.WritePropertyName("pages");
                w.WriteStartArray();
                foreach (var p in mesh.Streaming.Pages)
                {
                    w.WriteStartObject();
                    w.WriteNumber("section", p.Section);
                    w.WriteNumber("clusterOffset", p.ClusterOffset);
                    w.WriteNumber("clusterCount", p.ClusterCount);
                    w.WriteNumber("vertexCount", p.VertexCount);
                    w.WritePropertyName("deps");
                    w.WriteStartArray();
                    foreach (var d in p.Deps) w.WriteNumberValue(d);
                    w.WriteEndArray();
                    w.WriteString("chunkId", p.ChunkId);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            }

            if (mesh.Sdfs is not null)
            {
                w.WritePropertyName("sdfs");
                w.WriteStartArray();
                foreach (var sdf in mesh.Sdfs)
                {
                    if (sdf is null)
                    {
                        w.WriteNullValue();
                        continue;
                    }
                    w.WriteStartObject();
                    WriteFloatArray(w, "min", sdf.Min);
                    WriteFloatArray(w, "max", sdf.Max);
                    w.WritePropertyName("dims");
                    w.WriteStartArray();
                    foreach (var d in sdf.Dims) w.WriteNumberValue(d);
                    w.WriteEndArray();
                    w.WriteNumber("maxDist", sdf.MaxDist);
                    w.WriteNumber("flags", sdf.Flags);
                    WriteStreamU32(w, "voxels", sdf.Voxels, streams);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }

            if (mesh.Joints is not null) WriteStreamU16(w, "joints", mesh.Joints, streams);
            if (mesh.Weights is not null) WriteStreamU16(w, "weights", mesh.Weights, streams);

            if (mesh.Skin is not null)
            {
                w.WritePropertyName("skin");
                w.WriteStartObject();
                w.WritePropertyName("joints");
                w.WriteStartArray();
                foreach (var j in mesh.Skin.Joints)
                {
                    if (j is null) w.WriteNullValue();
                    else w.WriteStringValue(j);
                }
                w.WriteEndArray();
                if (mesh.Skin.SkeletonIndices is not null)
                    WriteStreamU32(w, "skeletonIndices", mesh.Skin.SkeletonIndices, streams);
                WriteStreamF32(w, "inverseBindMatrices", mesh.Skin.InverseBindMatrices, streams);
                w.WriteEndObject();
            }

            if (mesh.MorphTargets is not null)
            {
                w.WritePropertyName("morphTargets");
                w.WriteStartArray();
                foreach (var mt in mesh.MorphTargets)
                {
                    w.WriteStartObject();
                    w.WriteString("name", mt.Name);
                    w.WriteNumber("weight", mt.Weight);
                    if (mt.Positions is not null) WriteStreamF32(w, "positions", mt.Positions, streams);
                    if (mt.Normals is not null) WriteStreamF32(w, "normals", mt.Normals, streams);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }

            if (mesh.MorphDeltas is not null)
            {
                w.WritePropertyName("morphDeltas");
                w.WriteStartObject();
                WriteStreamU32(w, "offsets", mesh.MorphDeltas.Offsets, streams);
                WriteStreamU8(w, "targets", mesh.MorphDeltas.Targets, streams);
                WriteStreamF32(w, "positions", mesh.MorphDeltas.Positions, streams);
                WriteStreamF32(w, "normals", mesh.MorphDeltas.Normals, streams);
                w.WriteEndObject();
            }

            w.WriteEndObject();
        }
        return Assemble(buffer.WrittenSpan, streams);
    }

    public static BakedMesh Decode(ReadOnlySpan<byte> bytes)
    {
        var headerLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        var headerBytes = bytes.Slice(4, headerLen);
        var reader = new StreamReader(bytes, Pad4(4 + headerLen));
        using var doc = JsonDocument.Parse(headerBytes.ToArray());
        var root = doc.RootElement;

        // Collect all stream references strictly in document traversal order.
        var streamMap = new Dictionary<string, object>(StringComparer.Ordinal);
        CollectStreams(root, "$", ref reader, streamMap);

        var bounds = ReadBounds(root.GetProperty("bounds"), "$", "bounds", streamMap);
        var sectionsEl = root.GetProperty("sections");
        var bakedSections = new BakedMeshSection[sectionsEl.GetArrayLength()];
        var meshSections = new MeshSection[bakedSections.Length];
        for (var i = 0; i < bakedSections.Length; i++)
        {
            var s = sectionsEl[i];
            var mat = s.TryGetProperty("material", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : "";
            var first = s.GetProperty("firstCluster").GetInt32();
            var count = s.GetProperty("clusterCount").GetInt32();
            int? leaf = s.TryGetProperty("leafClusterCount", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : null;
            bakedSections[i] = new BakedMeshSection(mat, first, count, leaf);
            meshSections[i] = new MeshSection(first, count, leaf);
        }

        BakedMeshStreaming? streaming = null;
        if (root.TryGetProperty("streaming", out var stEl) && stEl.ValueKind == JsonValueKind.Object)
        {
            var pagesEl = stEl.GetProperty("pages");
            var pages = new BakedMeshPageMeta[pagesEl.GetArrayLength()];
            for (var i = 0; i < pages.Length; i++)
            {
                var p = pagesEl[i];
                var depsEl = p.GetProperty("deps");
                var deps = new int[depsEl.GetArrayLength()];
                for (var d = 0; d < deps.Length; d++) deps[d] = depsEl[d].GetInt32();
                pages[i] = new BakedMeshPageMeta
                {
                    Section = p.GetProperty("section").GetInt32(),
                    ClusterOffset = p.GetProperty("clusterOffset").GetInt32(),
                    ClusterCount = p.GetProperty("clusterCount").GetInt32(),
                    VertexCount = p.GetProperty("vertexCount").GetInt32(),
                    Deps = deps,
                    ChunkId = p.GetProperty("chunkId").GetString() ?? "",
                };
            }
            streaming = new BakedMeshStreaming(pages);
        }

        BakedMeshSdf?[]? sdfs = null;
        if (root.TryGetProperty("sdfs", out var sdfsEl) && sdfsEl.ValueKind == JsonValueKind.Array)
        {
            sdfs = new BakedMeshSdf?[sdfsEl.GetArrayLength()];
            for (var i = 0; i < sdfs.Length; i++)
            {
                var e = sdfsEl[i];
                if (e.ValueKind == JsonValueKind.Null) continue;
                sdfs[i] = new BakedMeshSdf
                {
                    Min = ReadFloatArray(e.GetProperty("min")),
                    Max = ReadFloatArray(e.GetProperty("max")),
                    Dims = ReadIntArray(e.GetProperty("dims")),
                    MaxDist = e.GetProperty("maxDist").GetSingle(),
                    Flags = e.GetProperty("flags").GetUInt32(),
                    Voxels = (uint[])streamMap[$"$.sdfs[{i}].voxels"],
                };
            }
        }

        BakedSkin? skin = null;
        if (root.TryGetProperty("skin", out var skinEl) && skinEl.ValueKind == JsonValueKind.Object)
        {
            var jEl = skinEl.GetProperty("joints");
            var joints = new string?[jEl.GetArrayLength()];
            for (var i = 0; i < joints.Length; i++)
                joints[i] = jEl[i].ValueKind == JsonValueKind.Null ? null : jEl[i].GetString();
            skin = new BakedSkin
            {
                Joints = joints,
                SkeletonIndices = streamMap.TryGetValue("$.skin.skeletonIndices", out var si) ? (uint[])si : null,
                InverseBindMatrices = (float[])streamMap["$.skin.inverseBindMatrices"],
            };
        }

        BakedMorphTarget[]? morphTargets = null;
        if (root.TryGetProperty("morphTargets", out var mtEl) && mtEl.ValueKind == JsonValueKind.Array)
        {
            morphTargets = new BakedMorphTarget[mtEl.GetArrayLength()];
            for (var i = 0; i < morphTargets.Length; i++)
            {
                var mt = mtEl[i];
                morphTargets[i] = new BakedMorphTarget
                {
                    Name = mt.GetProperty("name").GetString() ?? "",
                    Weight = mt.GetProperty("weight").GetSingle(),
                    Positions = streamMap.TryGetValue($"$.morphTargets[{i}].positions", out var mp) ? (float[])mp : null,
                    Normals = streamMap.TryGetValue($"$.morphTargets[{i}].normals", out var mn) ? (float[])mn : null,
                };
            }
        }

        BakedMorphDeltas? morphDeltas = null;
        if (root.TryGetProperty("morphDeltas", out var mdEl) && mdEl.ValueKind == JsonValueKind.Object)
        {
            morphDeltas = new BakedMorphDeltas
            {
                Offsets = (uint[])streamMap["$.morphDeltas.offsets"],
                Targets = (byte[])streamMap["$.morphDeltas.targets"],
                Positions = (float[])streamMap["$.morphDeltas.positions"],
                Normals = (float[])streamMap["$.morphDeltas.normals"],
            };
        }

        return new BakedMesh
        {
            Bounds = bounds,
            Sections = meshSections,
            BakedSections = bakedSections,
            Clusters = (uint[])streamMap["$.clusters"],
            ClusterBounds = (float[])streamMap["$.clusterBounds"],
            ClusterLod = streamMap.TryGetValue("$.clusterLod", out var cl) ? (uint[])cl : null,
            ClusterVertices = (uint[])streamMap["$.clusterVertices"],
            ClusterTriangles = (byte[])streamMap["$.clusterTriangles"],
            Positions = (float[])streamMap["$.positions"],
            Normals = (float[])streamMap["$.normals"],
            OutlineNormals = streamMap.TryGetValue("$.outlineNormals", out var on) ? (uint[])on : null,
            Attributes = (uint[])streamMap["$.attributes"],
            Uv1 = streamMap.TryGetValue("$.uv1", out var uv1) ? (float[])uv1 : null,
            Deform = streamMap.TryGetValue("$.deform", out var df) ? (uint[])df : null,
            Streaming = streaming,
            Sdfs = sdfs,
            Joints = streamMap.TryGetValue("$.joints", out var jt) ? (ushort[])jt : null,
            Weights = streamMap.TryGetValue("$.weights", out var wt) ? (ushort[])wt : null,
            Skin = skin,
            MorphTargets = morphTargets,
            MorphDeltas = morphDeltas,
        };
    }

    public static byte[] EncodePage(BakedMeshPage page)
    {
        var streams = new List<StreamSlice>();
        var buffer = new ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            WriteStreamF32(w, "positions", page.Positions, streams);
            WriteStreamF32(w, "normals", page.Normals, streams);
            if (page.OutlineNormals is not null) WriteStreamU32(w, "outlineNormals", page.OutlineNormals, streams);
            WriteStreamU32(w, "attributes", page.Attributes, streams);
            if (page.Uv1 is not null) WriteStreamF32(w, "uv1", page.Uv1, streams);
            WriteStreamU32(w, "clusterVertices", page.ClusterVertices, streams);
            WriteStreamU8(w, "clusterTriangles", page.ClusterTriangles, streams);
            WriteStreamU32(w, "clusterOffsets", page.ClusterOffsets, streams);
            w.WriteEndObject();
        }
        return Assemble(buffer.WrittenSpan, streams);
    }

    public static BakedMeshPage DecodePage(ReadOnlySpan<byte> bytes)
    {
        var headerLen = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        var headerBytes = bytes.Slice(4, headerLen);
        var reader = new StreamReader(bytes, Pad4(4 + headerLen));
        using var doc = JsonDocument.Parse(headerBytes.ToArray());
        var streamMap = new Dictionary<string, object>(StringComparer.Ordinal);
        CollectStreams(doc.RootElement, "$", ref reader, streamMap);
        return new BakedMeshPage
        {
            Positions = (float[])streamMap["$.positions"],
            Normals = (float[])streamMap["$.normals"],
            OutlineNormals = streamMap.TryGetValue("$.outlineNormals", out var on) ? (uint[])on : null,
            Attributes = (uint[])streamMap["$.attributes"],
            Uv1 = streamMap.TryGetValue("$.uv1", out var uv1) ? (float[])uv1 : null,
            ClusterVertices = (uint[])streamMap["$.clusterVertices"],
            ClusterTriangles = (byte[])streamMap["$.clusterTriangles"],
            ClusterOffsets = (uint[])streamMap["$.clusterOffsets"],
        };
    }

    private ref struct StreamReader(ReadOnlySpan<byte> bytes, int offset)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private int _offset = offset;

        public object Read(string kind, int length)
        {
            switch (kind)
            {
                case "Float32Array":
                {
                    var byteLen = checked(length * 4);
                    var arr = new float[length];
                    _bytes.Slice(_offset, byteLen).CopyTo(MemoryMarshal.AsBytes(arr.AsSpan()));
                    _offset += Pad4(byteLen);
                    return arr;
                }
                case "Uint32Array":
                {
                    var byteLen = checked(length * 4);
                    var arr = new uint[length];
                    _bytes.Slice(_offset, byteLen).CopyTo(MemoryMarshal.AsBytes(arr.AsSpan()));
                    _offset += Pad4(byteLen);
                    return arr;
                }
                case "Uint16Array":
                {
                    var byteLen = checked(length * 2);
                    var arr = new ushort[length];
                    _bytes.Slice(_offset, byteLen).CopyTo(MemoryMarshal.AsBytes(arr.AsSpan()));
                    _offset += Pad4(byteLen);
                    return arr;
                }
                case "Uint8Array":
                {
                    var arr = _bytes.Slice(_offset, length).ToArray();
                    _offset += Pad4(length);
                    return arr;
                }
                default:
                    throw new InvalidDataException($"Unknown baked mesh stream type \"{kind}\".");
            }
        }
    }

    private static void CollectStreams(JsonElement el, string path, ref StreamReader reader, Dictionary<string, object> map)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("$stream", out var kindEl) && el.TryGetProperty("length", out var lenEl))
            {
                map[path] = reader.Read(kindEl.GetString()!, lenEl.GetInt32());
                return;
            }
            foreach (var prop in el.EnumerateObject())
                CollectStreams(prop.Value, $"{path}.{prop.Name}", ref reader, map);
        }
        else if (el.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var item in el.EnumerateArray())
            {
                CollectStreams(item, $"{path}[{i}]", ref reader, map);
                i++;
            }
        }
    }

    private static float[] ReadBounds(JsonElement el, string parent, string name, Dictionary<string, object> map)
    {
        if (map.TryGetValue($"{parent}.{name}", out var boxed)) return (float[])boxed;
        return ReadFloatArray(el);
    }

    private static float[] ReadFloatArray(JsonElement el)
    {
        var arr = new float[el.GetArrayLength()];
        for (var i = 0; i < arr.Length; i++) arr[i] = el[i].GetSingle();
        return arr;
    }

    private static int[] ReadIntArray(JsonElement el)
    {
        var arr = new int[el.GetArrayLength()];
        for (var i = 0; i < arr.Length; i++) arr[i] = el[i].GetInt32();
        return arr;
    }

    private static void WriteFloatArray(Utf8JsonWriter w, string name, float[] values)
    {
        w.WritePropertyName(name);
        w.WriteStartArray();
        foreach (var v in values) w.WriteNumberValue(v);
        w.WriteEndArray();
    }

    private static void WriteStreamF32(Utf8JsonWriter w, string name, float[] data, List<StreamSlice> streams)
    {
        streams.Add(new StreamSlice(MemoryMarshal.AsBytes(data.AsSpan()).ToArray()));
        WriteStreamRef(w, name, "Float32Array", data.Length);
    }

    private static void WriteStreamU32(Utf8JsonWriter w, string name, uint[] data, List<StreamSlice> streams)
    {
        streams.Add(new StreamSlice(MemoryMarshal.AsBytes(data.AsSpan()).ToArray()));
        WriteStreamRef(w, name, "Uint32Array", data.Length);
    }

    private static void WriteStreamU16(Utf8JsonWriter w, string name, ushort[] data, List<StreamSlice> streams)
    {
        streams.Add(new StreamSlice(MemoryMarshal.AsBytes(data.AsSpan()).ToArray()));
        WriteStreamRef(w, name, "Uint16Array", data.Length);
    }

    private static void WriteStreamU8(Utf8JsonWriter w, string name, byte[] data, List<StreamSlice> streams)
    {
        streams.Add(new StreamSlice(data));
        WriteStreamRef(w, name, "Uint8Array", data.Length);
    }

    private static void WriteStreamRef(Utf8JsonWriter w, string name, string kind, int length)
    {
        w.WritePropertyName(name);
        w.WriteStartObject();
        w.WriteString("$stream", kind);
        w.WriteNumber("length", length);
        w.WriteEndObject();
    }

    private static byte[] Assemble(ReadOnlySpan<byte> header, List<StreamSlice> streams)
    {
        var start = Pad4(4 + header.Length);
        var total = start;
        foreach (var s in streams) total += Pad4(s.Bytes.Length);
        var output = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(output, (uint)header.Length);
        header.CopyTo(output.AsSpan(4));
        var at = start;
        foreach (var s in streams)
        {
            s.Bytes.CopyTo(output, at);
            at += Pad4(s.Bytes.Length);
        }
        return output;
    }
}
