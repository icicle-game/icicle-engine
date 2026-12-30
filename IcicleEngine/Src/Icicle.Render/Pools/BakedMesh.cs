using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Icicle.Render.Pools;

/// <summary>A section range inside a <see cref="MeshData"/>.</summary>
/// <param name="FirstCluster">The number of its first cluster in the mesh.</param>
/// <param name="ClusterCount">How many clusters it has, those of the coarser levels included.</param>
/// <param name="LeafClusterCount">How many of them, from the first on, are the finest level; null when all are.</param>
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

/// <summary>
/// Streaming page layout of a multi-page <see cref="BakedMesh"/>; Page 0 is inline and pinned.
/// Each page depends only on earlier pages, so dependency walks always terminate.
/// </summary>
public sealed record BakedMeshStreaming
{
    public BakedMeshStreaming(IReadOnlyList<BakedMeshPageMeta> pages) => Pages = pages;

    public IReadOnlyList<BakedMeshPageMeta> Pages
    {
        get;
        init
        {
            for (var i = 0; i < value.Count; i++)
            {
                foreach (var dep in value[i].Deps)
                {
                    if ((uint)dep >= (uint)i)
                        throw new ArgumentException($"Streaming page {i} depends on page {dep}; a page may depend only on earlier pages.", nameof(Pages));
                }
            }
            field = value;
        }
    }
}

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
    /// <summary>The parts of the mesh that each have a Material of their own.</summary>
    public required IReadOnlyList<MeshSection> Sections { get; init; }
    /// <summary>Per cluster (4 u32): vertexOffset, triangleOffset (bytes), vertexCount, triangleCount.</summary>
    public required uint[] Clusters { get; init; }
    /// <summary>Per cluster (8 f32): bounding sphere (xyz, r), normal cone (xyz, cutoff).</summary>
    public required float[] ClusterBounds { get; init; }
    /// <summary>Optional per cluster (12 u32): LOD hierarchy metadata.</summary>
    public uint[]? ClusterLod { get; init; }
    /// <summary>The numbers of the vertices that each cluster uses, one cluster after the other.</summary>
    public required uint[] ClusterVertices { get; init; }
    /// <summary>Three bytes per triangle, each the place of a corner among the vertices of its cluster in <see cref="ClusterVertices"/>.</summary>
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
        var jr = new Utf8JsonReader(bytes.Slice(4, headerLen));
        var sr = new StreamReader(bytes, Pad4(4 + headerLen));

        ExpectToken(ref jr, JsonTokenType.StartObject);

        float[]? bounds = null;
        BakedMeshSection[]? bakedSections = null;
        MeshSection[]? meshSections = null;
        uint[]? clusters = null;
        float[]? clusterBounds = null;
        uint[]? clusterLod = null;
        uint[]? clusterVertices = null;
        byte[]? clusterTriangles = null;
        float[]? positions = null;
        float[]? normals = null;
        uint[]? outlineNormals = null;
        uint[]? attributes = null;
        float[]? uv1 = null;
        uint[]? deform = null;
        BakedMeshStreaming? streaming = null;
        BakedMeshSdf?[]? sdfs = null;
        ushort[]? joints = null;
        ushort[]? weights = null;
        BakedSkin? skin = null;
        BakedMorphTarget[]? morphTargets = null;
        BakedMorphDeltas? morphDeltas = null;

        while (jr.Read() && jr.TokenType != JsonTokenType.EndObject)
        {
            if (jr.TokenType != JsonTokenType.PropertyName)
                throw new InvalidDataException("Expected property name in baked mesh header.");

            if (jr.ValueTextEquals("bounds"u8))
            {
                ReadNext(ref jr);
                bounds = jr.TokenType == JsonTokenType.StartArray ? ReadFloatArray(ref jr) : ReadStreamF32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("sections"u8))
            {
                (bakedSections, meshSections) = ReadSections(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("clusters"u8))
            {
                ReadNext(ref jr);
                clusters = ReadStreamU32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("clusterBounds"u8))
            {
                ReadNext(ref jr);
                clusterBounds = ReadStreamF32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("clusterLod"u8))
            {
                ReadNext(ref jr);
                clusterLod = jr.TokenType == JsonTokenType.Null ? null : ReadStreamU32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("clusterVertices"u8))
            {
                ReadNext(ref jr);
                clusterVertices = ReadStreamU32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("clusterTriangles"u8))
            {
                ReadNext(ref jr);
                clusterTriangles = ReadStreamU8(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("positions"u8))
            {
                ReadNext(ref jr);
                positions = ReadStreamF32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("normals"u8))
            {
                ReadNext(ref jr);
                normals = ReadStreamF32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("outlineNormals"u8))
            {
                ReadNext(ref jr);
                outlineNormals = jr.TokenType == JsonTokenType.Null ? null : ReadStreamU32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("attributes"u8))
            {
                ReadNext(ref jr);
                attributes = ReadStreamU32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("uv1"u8))
            {
                ReadNext(ref jr);
                uv1 = jr.TokenType == JsonTokenType.Null ? null : ReadStreamF32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("deform"u8))
            {
                ReadNext(ref jr);
                deform = jr.TokenType == JsonTokenType.Null ? null : ReadStreamU32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("streaming"u8))
            {
                ReadNext(ref jr);
                streaming = jr.TokenType == JsonTokenType.StartObject ? ReadStreaming(ref jr, ref sr) : null;
            }
            else if (jr.ValueTextEquals("sdfs"u8))
            {
                ReadNext(ref jr);
                sdfs = jr.TokenType == JsonTokenType.StartArray ? ReadSdfs(ref jr, ref sr) : null;
            }
            else if (jr.ValueTextEquals("joints"u8))
            {
                ReadNext(ref jr);
                joints = jr.TokenType == JsonTokenType.Null ? null : ReadStreamU16(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("weights"u8))
            {
                ReadNext(ref jr);
                weights = jr.TokenType == JsonTokenType.Null ? null : ReadStreamU16(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("skin"u8))
            {
                ReadNext(ref jr);
                skin = jr.TokenType == JsonTokenType.StartObject ? ReadSkin(ref jr, ref sr) : null;
            }
            else if (jr.ValueTextEquals("morphTargets"u8))
            {
                ReadNext(ref jr);
                morphTargets = jr.TokenType == JsonTokenType.StartArray ? ReadMorphTargets(ref jr, ref sr) : null;
            }
            else if (jr.ValueTextEquals("morphDeltas"u8))
            {
                ReadNext(ref jr);
                morphDeltas = jr.TokenType == JsonTokenType.StartObject ? ReadMorphDeltas(ref jr, ref sr) : null;
            }
            else
            {
                ReadNext(ref jr);
                SkipValue(ref jr, ref sr);
            }
        }

        return new BakedMesh
        {
            Bounds = Required(bounds, "bounds"),
            Sections = Required(meshSections, "sections"),
            BakedSections = Required(bakedSections, "sections"),
            Clusters = Required(clusters, "clusters"),
            ClusterBounds = Required(clusterBounds, "clusterBounds"),
            ClusterLod = clusterLod,
            ClusterVertices = Required(clusterVertices, "clusterVertices"),
            ClusterTriangles = Required(clusterTriangles, "clusterTriangles"),
            Positions = Required(positions, "positions"),
            Normals = Required(normals, "normals"),
            OutlineNormals = outlineNormals,
            Attributes = Required(attributes, "attributes"),
            Uv1 = uv1,
            Deform = deform,
            Streaming = streaming,
            Sdfs = sdfs,
            Joints = joints,
            Weights = weights,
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
        var jr = new Utf8JsonReader(bytes.Slice(4, headerLen));
        var sr = new StreamReader(bytes, Pad4(4 + headerLen));

        ExpectToken(ref jr, JsonTokenType.StartObject);

        float[]? positions = null;
        float[]? normals = null;
        uint[]? outlineNormals = null;
        uint[]? attributes = null;
        float[]? uv1 = null;
        uint[]? clusterVertices = null;
        byte[]? clusterTriangles = null;
        uint[]? clusterOffsets = null;

        while (jr.Read() && jr.TokenType != JsonTokenType.EndObject)
        {
            if (jr.TokenType != JsonTokenType.PropertyName)
                throw new InvalidDataException("Expected property name in baked mesh page header.");

            if (jr.ValueTextEquals("positions"u8)) { ReadNext(ref jr); positions = ReadStreamF32(ref jr, ref sr); }
            else if (jr.ValueTextEquals("normals"u8)) { ReadNext(ref jr); normals = ReadStreamF32(ref jr, ref sr); }
            else if (jr.ValueTextEquals("outlineNormals"u8)) { ReadNext(ref jr); outlineNormals = jr.TokenType == JsonTokenType.Null ? null : ReadStreamU32(ref jr, ref sr); }
            else if (jr.ValueTextEquals("attributes"u8)) { ReadNext(ref jr); attributes = ReadStreamU32(ref jr, ref sr); }
            else if (jr.ValueTextEquals("uv1"u8)) { ReadNext(ref jr); uv1 = jr.TokenType == JsonTokenType.Null ? null : ReadStreamF32(ref jr, ref sr); }
            else if (jr.ValueTextEquals("clusterVertices"u8)) { ReadNext(ref jr); clusterVertices = ReadStreamU32(ref jr, ref sr); }
            else if (jr.ValueTextEquals("clusterTriangles"u8)) { ReadNext(ref jr); clusterTriangles = ReadStreamU8(ref jr, ref sr); }
            else if (jr.ValueTextEquals("clusterOffsets"u8)) { ReadNext(ref jr); clusterOffsets = ReadStreamU32(ref jr, ref sr); }
            else { ReadNext(ref jr); SkipValue(ref jr, ref sr); }
        }

        return new BakedMeshPage
        {
            Positions = Required(positions, "positions"),
            Normals = Required(normals, "normals"),
            OutlineNormals = outlineNormals,
            Attributes = Required(attributes, "attributes"),
            Uv1 = uv1,
            ClusterVertices = Required(clusterVertices, "clusterVertices"),
            ClusterTriangles = Required(clusterTriangles, "clusterTriangles"),
            ClusterOffsets = Required(clusterOffsets, "clusterOffsets"),
        };
    }

    private enum StreamKind { Unknown, Float32, Uint32, Uint16, Uint8 }

    private ref struct StreamReader(ReadOnlySpan<byte> bytes, int offset)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        private int _offset = offset;

        public float[] ReadF32(int length)
        {
            var src = Take(checked(length * 4));
            var arr = new float[length];
            src.CopyTo(MemoryMarshal.AsBytes(arr.AsSpan()));
            _offset += Pad4(src.Length);
            return arr;
        }

        public uint[] ReadU32(int length)
        {
            var src = Take(checked(length * 4));
            var arr = new uint[length];
            src.CopyTo(MemoryMarshal.AsBytes(arr.AsSpan()));
            _offset += Pad4(src.Length);
            return arr;
        }

        public ushort[] ReadU16(int length)
        {
            var src = Take(checked(length * 2));
            var arr = new ushort[length];
            src.CopyTo(MemoryMarshal.AsBytes(arr.AsSpan()));
            _offset += Pad4(src.Length);
            return arr;
        }

        public byte[] ReadU8(int length)
        {
            var arr = Take(length).ToArray();
            _offset += Pad4(length);
            return arr;
        }

        // Checked before allocating so a forged header length cannot allocate past the payload.
        private readonly ReadOnlySpan<byte> Take(int byteLen) =>
            byteLen <= _bytes.Length - _offset
                ? _bytes.Slice(_offset, byteLen)
                : throw new InvalidDataException($"Baked mesh stream of {byteLen} bytes runs past the end of the payload.");

        public void Skip(StreamKind kind, int length)
        {
            var elemBytes = kind switch
            {
                StreamKind.Float32 or StreamKind.Uint32 => 4,
                StreamKind.Uint16 => 2,
                StreamKind.Uint8 => 1,
                _ => throw new InvalidDataException("Unknown baked mesh stream type."),
            };
            var byteLen = (long)length * elemBytes;
            if (length < 0 || byteLen > _bytes.Length - _offset)
                throw new InvalidDataException($"Baked mesh stream of {length} elements runs past the end of the payload.");
            _offset += Pad4((int)byteLen);
        }
    }

    private static T Required<T>(T? value, string name) where T : class =>
        value ?? throw new InvalidDataException($"Baked mesh header missing required field \"{name}\".");

    private static void ReadNext(ref Utf8JsonReader jr)
    {
        if (!jr.Read()) throw new InvalidDataException("Unexpected end of baked mesh JSON header.");
    }

    private static void ExpectToken(ref Utf8JsonReader jr, JsonTokenType expected)
    {
        ReadNext(ref jr);
        if (jr.TokenType != expected)
            throw new InvalidDataException($"Expected {expected} in baked mesh header, got {jr.TokenType}.");
    }

    private static StreamKind ParseStreamKind(ref Utf8JsonReader jr)
    {
        if (jr.ValueTextEquals("Float32Array"u8)) return StreamKind.Float32;
        if (jr.ValueTextEquals("Uint32Array"u8)) return StreamKind.Uint32;
        if (jr.ValueTextEquals("Uint16Array"u8)) return StreamKind.Uint16;
        if (jr.ValueTextEquals("Uint8Array"u8)) return StreamKind.Uint8;
        throw new InvalidDataException($"Unknown baked mesh stream type \"{jr.GetString()}\".");
    }

    private static (StreamKind Kind, int Length) ReadStreamHeader(ref Utf8JsonReader jr, StreamKind expected)
    {
        if (jr.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException($"Expected stream reference object, got {jr.TokenType}.");
        var kind = StreamKind.Unknown;
        var length = -1;
        while (jr.Read() && jr.TokenType != JsonTokenType.EndObject)
        {
            if (jr.ValueTextEquals("$stream"u8)) { ReadNext(ref jr); kind = ParseStreamKind(ref jr); }
            else if (jr.ValueTextEquals("length"u8)) { ReadNext(ref jr); length = jr.GetInt32(); }
            else { ReadNext(ref jr); jr.Skip(); }
        }
        if (kind != expected || length < 0)
            throw new InvalidDataException($"Invalid stream reference: expected {expected}, got {kind} (length {length}).");
        return (kind, length);
    }

    private static float[] ReadStreamF32(ref Utf8JsonReader jr, ref StreamReader sr) =>
        sr.ReadF32(ReadStreamHeader(ref jr, StreamKind.Float32).Length);

    private static uint[] ReadStreamU32(ref Utf8JsonReader jr, ref StreamReader sr) =>
        sr.ReadU32(ReadStreamHeader(ref jr, StreamKind.Uint32).Length);

    private static ushort[] ReadStreamU16(ref Utf8JsonReader jr, ref StreamReader sr) =>
        sr.ReadU16(ReadStreamHeader(ref jr, StreamKind.Uint16).Length);

    private static byte[] ReadStreamU8(ref Utf8JsonReader jr, ref StreamReader sr) =>
        sr.ReadU8(ReadStreamHeader(ref jr, StreamKind.Uint8).Length);

    private static void SkipValue(ref Utf8JsonReader jr, ref StreamReader sr)
    {
        if (jr.TokenType == JsonTokenType.StartObject)
        {
            var kind = StreamKind.Unknown;
            var hasLen = false;
            var length = 0;
            while (jr.Read() && jr.TokenType != JsonTokenType.EndObject)
            {
                if (jr.ValueTextEquals("$stream"u8)) { ReadNext(ref jr); kind = ParseStreamKind(ref jr); }
                else if (jr.ValueTextEquals("length"u8)) { ReadNext(ref jr); length = jr.GetInt32(); hasLen = true; }
                else { ReadNext(ref jr); SkipValue(ref jr, ref sr); }
            }
            if (kind != StreamKind.Unknown && hasLen) sr.Skip(kind, length);
        }
        else if (jr.TokenType == JsonTokenType.StartArray)
        {
            while (jr.Read() && jr.TokenType != JsonTokenType.EndArray)
                SkipValue(ref jr, ref sr);
        }
    }

    private static (BakedMeshSection[] Baked, MeshSection[] Mesh) ReadSections(ref Utf8JsonReader jr, ref StreamReader sr)
    {
        ExpectToken(ref jr, JsonTokenType.StartArray);
        var baked = new List<BakedMeshSection>();
        var mesh = new List<MeshSection>();
        while (jr.Read() && jr.TokenType != JsonTokenType.EndArray)
        {
            var mat = "";
            var first = 0;
            var count = 0;
            int? leaf = null;
            while (jr.Read() && jr.TokenType != JsonTokenType.EndObject)
            {
                if (jr.ValueTextEquals("material"u8)) { ReadNext(ref jr); if (jr.TokenType == JsonTokenType.String) mat = jr.GetString()!; }
                else if (jr.ValueTextEquals("firstCluster"u8)) { ReadNext(ref jr); first = jr.GetInt32(); }
                else if (jr.ValueTextEquals("clusterCount"u8)) { ReadNext(ref jr); count = jr.GetInt32(); }
                else if (jr.ValueTextEquals("leafClusterCount"u8)) { ReadNext(ref jr); if (jr.TokenType == JsonTokenType.Number) leaf = jr.GetInt32(); }
                else { ReadNext(ref jr); SkipValue(ref jr, ref sr); }
            }
            baked.Add(new BakedMeshSection(mat, first, count, leaf));
            mesh.Add(new MeshSection(first, count, leaf));
        }
        return ([.. baked], [.. mesh]);
    }

    private static BakedMeshStreaming ReadStreaming(ref Utf8JsonReader jr, ref StreamReader sr)
    {
        var pages = new List<BakedMeshPageMeta>();
        while (jr.Read() && jr.TokenType != JsonTokenType.EndObject)
        {
            if (jr.ValueTextEquals("pages"u8))
            {
                ExpectToken(ref jr, JsonTokenType.StartArray);
                while (jr.Read() && jr.TokenType != JsonTokenType.EndArray)
                {
                    int section = 0, clusterOffset = 0, clusterCount = 0, vertexCount = 0;
                    int[] deps = [];
                    var chunkId = "";
                    while (jr.Read() && jr.TokenType != JsonTokenType.EndObject)
                    {
                        if (jr.ValueTextEquals("section"u8)) { ReadNext(ref jr); section = jr.GetInt32(); }
                        else if (jr.ValueTextEquals("clusterOffset"u8)) { ReadNext(ref jr); clusterOffset = jr.GetInt32(); }
                        else if (jr.ValueTextEquals("clusterCount"u8)) { ReadNext(ref jr); clusterCount = jr.GetInt32(); }
                        else if (jr.ValueTextEquals("vertexCount"u8)) { ReadNext(ref jr); vertexCount = jr.GetInt32(); }
                        else if (jr.ValueTextEquals("deps"u8)) { ExpectToken(ref jr, JsonTokenType.StartArray); deps = ReadIntArray(ref jr); }
                        else if (jr.ValueTextEquals("chunkId"u8)) { ReadNext(ref jr); chunkId = jr.GetString() ?? ""; }
                        else { ReadNext(ref jr); SkipValue(ref jr, ref sr); }
                    }
                    foreach (var dep in deps)
                    {
                        if ((uint)dep >= (uint)pages.Count)
                            throw new InvalidDataException($"Baked mesh streaming page {pages.Count} depends on page {dep}; a page may depend only on earlier pages.");
                    }
                    pages.Add(new BakedMeshPageMeta
                    {
                        Section = section,
                        ClusterOffset = clusterOffset,
                        ClusterCount = clusterCount,
                        VertexCount = vertexCount,
                        Deps = deps,
                        ChunkId = chunkId,
                    });
                }
            }
            else
            {
                ReadNext(ref jr);
                SkipValue(ref jr, ref sr);
            }
        }
        return new BakedMeshStreaming(pages.ToArray());
    }

    private static BakedMeshSdf?[] ReadSdfs(ref Utf8JsonReader jr, ref StreamReader sr)
    {
        var list = new List<BakedMeshSdf?>();
        while (jr.Read() && jr.TokenType != JsonTokenType.EndArray)
        {
            if (jr.TokenType == JsonTokenType.Null)
            {
                list.Add(null);
                continue;
            }
            float[]? min = null, max = null;
            int[]? dims = null;
            float maxDist = 0f;
            uint flags = 0u;
            uint[]? voxels = null;
            while (jr.Read() && jr.TokenType != JsonTokenType.EndObject)
            {
                if (jr.ValueTextEquals("min"u8)) { ExpectToken(ref jr, JsonTokenType.StartArray); min = ReadFloatArray(ref jr); }
                else if (jr.ValueTextEquals("max"u8)) { ExpectToken(ref jr, JsonTokenType.StartArray); max = ReadFloatArray(ref jr); }
                else if (jr.ValueTextEquals("dims"u8)) { ExpectToken(ref jr, JsonTokenType.StartArray); dims = ReadIntArray(ref jr); }
                else if (jr.ValueTextEquals("maxDist"u8)) { ReadNext(ref jr); maxDist = jr.GetSingle(); }
                else if (jr.ValueTextEquals("flags"u8)) { ReadNext(ref jr); flags = jr.GetUInt32(); }
                else if (jr.ValueTextEquals("voxels"u8)) { ReadNext(ref jr); voxels = ReadStreamU32(ref jr, ref sr); }
                else { ReadNext(ref jr); SkipValue(ref jr, ref sr); }
            }
            list.Add(new BakedMeshSdf
            {
                Min = Required(min, "sdfs.min"),
                Max = Required(max, "sdfs.max"),
                Dims = Required(dims, "sdfs.dims"),
                MaxDist = maxDist,
                Flags = flags,
                Voxels = Required(voxels, "sdfs.voxels"),
            });
        }
        return list.ToArray();
    }

    private static BakedSkin ReadSkin(ref Utf8JsonReader jr, ref StreamReader sr)
    {
        string?[]? joints = null;
        uint[]? skeletonIndices = null;
        float[]? inverseBindMatrices = null;
        while (jr.Read() && jr.TokenType != JsonTokenType.EndObject)
        {
            if (jr.ValueTextEquals("joints"u8))
            {
                ExpectToken(ref jr, JsonTokenType.StartArray);
                var list = new List<string?>();
                while (jr.Read() && jr.TokenType != JsonTokenType.EndArray)
                    list.Add(jr.TokenType == JsonTokenType.Null ? null : jr.GetString());
                joints = list.ToArray();
            }
            else if (jr.ValueTextEquals("skeletonIndices"u8))
            {
                ReadNext(ref jr);
                skeletonIndices = jr.TokenType == JsonTokenType.Null ? null : ReadStreamU32(ref jr, ref sr);
            }
            else if (jr.ValueTextEquals("inverseBindMatrices"u8))
            {
                ReadNext(ref jr);
                inverseBindMatrices = ReadStreamF32(ref jr, ref sr);
            }
            else
            {
                ReadNext(ref jr);
                SkipValue(ref jr, ref sr);
            }
        }
        return new BakedSkin
        {
            Joints = Required(joints, "skin.joints"),
            SkeletonIndices = skeletonIndices,
            InverseBindMatrices = Required(inverseBindMatrices, "skin.inverseBindMatrices"),
        };
    }

    private static BakedMorphTarget[] ReadMorphTargets(ref Utf8JsonReader jr, ref StreamReader sr)
    {
        var list = new List<BakedMorphTarget>();
        while (jr.Read() && jr.TokenType != JsonTokenType.EndArray)
        {
            var name = "";
            var weight = 0f;
            float[]? positions = null;
            float[]? normals = null;
            while (jr.Read() && jr.TokenType != JsonTokenType.EndObject)
            {
                if (jr.ValueTextEquals("name"u8)) { ReadNext(ref jr); name = jr.GetString() ?? ""; }
                else if (jr.ValueTextEquals("weight"u8)) { ReadNext(ref jr); weight = jr.GetSingle(); }
                else if (jr.ValueTextEquals("positions"u8)) { ReadNext(ref jr); positions = jr.TokenType == JsonTokenType.Null ? null : ReadStreamF32(ref jr, ref sr); }
                else if (jr.ValueTextEquals("normals"u8)) { ReadNext(ref jr); normals = jr.TokenType == JsonTokenType.Null ? null : ReadStreamF32(ref jr, ref sr); }
                else { ReadNext(ref jr); SkipValue(ref jr, ref sr); }
            }
            list.Add(new BakedMorphTarget { Name = name, Weight = weight, Positions = positions, Normals = normals });
        }
        return list.ToArray();
    }

    private static BakedMorphDeltas ReadMorphDeltas(ref Utf8JsonReader jr, ref StreamReader sr)
    {
        uint[]? offsets = null;
        byte[]? targets = null;
        float[]? positions = null;
        float[]? normals = null;
        while (jr.Read() && jr.TokenType != JsonTokenType.EndObject)
        {
            if (jr.ValueTextEquals("offsets"u8)) { ReadNext(ref jr); offsets = ReadStreamU32(ref jr, ref sr); }
            else if (jr.ValueTextEquals("targets"u8)) { ReadNext(ref jr); targets = ReadStreamU8(ref jr, ref sr); }
            else if (jr.ValueTextEquals("positions"u8)) { ReadNext(ref jr); positions = ReadStreamF32(ref jr, ref sr); }
            else if (jr.ValueTextEquals("normals"u8)) { ReadNext(ref jr); normals = ReadStreamF32(ref jr, ref sr); }
            else { ReadNext(ref jr); SkipValue(ref jr, ref sr); }
        }
        return new BakedMorphDeltas
        {
            Offsets = Required(offsets, "morphDeltas.offsets"),
            Targets = Required(targets, "morphDeltas.targets"),
            Positions = Required(positions, "morphDeltas.positions"),
            Normals = Required(normals, "morphDeltas.normals"),
        };
    }

    private static float[] ReadFloatArray(ref Utf8JsonReader jr)
    {
        var list = new List<float>(6);
        while (jr.Read() && jr.TokenType != JsonTokenType.EndArray)
            list.Add(jr.GetSingle());
        return list.ToArray();
    }

    private static int[] ReadIntArray(ref Utf8JsonReader jr)
    {
        var list = new List<int>(4);
        while (jr.Read() && jr.TokenType != JsonTokenType.EndArray)
            list.Add(jr.GetInt32());
        return list.ToArray();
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
