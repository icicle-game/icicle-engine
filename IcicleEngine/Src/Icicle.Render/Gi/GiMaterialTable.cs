using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Gpu;
using Icicle.Render.Materials;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;

namespace Icicle.Render.Gi;

/// <summary>Shading-model-agnostic surface summary consumed by Global SDF surface injection (48 B/slot).</summary>
public sealed record GiSurfaceMaterial
{
    public (float R, float G, float B) BaseColor { get; init; } = (0.5f, 0.5f, 0.5f);
    public float Roughness { get; init; } = 0.8f;
    public (float R, float G, float B) Emissive { get; init; } = (0f, 0f, 0f);
    public uint Flags { get; init; }
    public uint BaseColorTexture { get; init; }
    public uint EmissiveTexture { get; init; }
    public (float X, float Y) UvScale { get; init; } = (1f, 1f);
    public (float X, float Y) UvOffset { get; init; } = (0f, 0f);
}

/// <summary>Compact 48-byte-per-slot material table aligned 1:1 with <see cref="MaterialTable"/> slots.</summary>
public sealed class GiMaterialTable : IDisposable
{
    public const int RecordWords = 12;
    public const int RecordBytes = RecordWords * 4;

    public static readonly ShaderLibrary Library = new(
        "icicle_gi_material",
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["./lib.wesl"] = """
struct GiMaterial {
  base_color_roughness: vec4f,
  emissive_flags: vec4f,
  textures_uv: vec4u,
}
""",
        });

    private readonly ITextureHandleResolver _textures;
    private readonly List<GiSurfaceMaterial?> _slots = [];
    private bool _dirty = true;
    private IGpuBuffer? _buffer;

    public GiMaterialTable(ITextureHandleResolver textures)
    {
        _textures = textures;
    }

    public int SlotCount => _slots.Count;

    /// <summary>Monotonic counter incremented whenever the GPU table is rewritten.</summary>
    public int Revision { get; private set; }

    public void Set(
        int slot,
        MaterialData material,
        Func<IReadOnlyDictionary<string, JsonNode?>, GiSurfaceMaterial?>? custom = null)
    {
        while (_slots.Count <= slot) _slots.Add(null);
        _slots[slot] = Extract(material, _textures, custom);
        _dirty = true;
    }

    public void Remove(int slot)
    {
        if ((uint)slot < (uint)_slots.Count) _slots[slot] = null;
        _dirty = true;
    }

    public static GiSurfaceMaterial Extract(
        MaterialData material,
        ITextureHandleResolver textures,
        Func<IReadOnlyDictionary<string, JsonNode?>, GiSurfaceMaterial?>? custom = null)
    {
        var p = material.Params;
        var blendFlag = material.RenderState.AlphaMode == AlphaMode.Blend ? 2u : 0u;
        if (custom is not null && custom(p) is { } ov)
            return blendFlag != 0u ? ov with { Flags = ov.Flags | blendFlag } : ov;

        var uvScale = ReadVec2(p, "uvScale", (1f, 1f));
        var uvOffset = ReadVec2(p, "uvOffset", (0f, 0f));

        switch (material.ShadingModel)
        {
            case "icicle.pbr":
                return new GiSurfaceMaterial
                {
                    BaseColor = ReadRgb(p, "baseColorFactor", (1f, 1f, 1f)),
                    Roughness = ReadFloat(p, "roughnessFactor", 1f),
                    Emissive = ReadRgb(p, "emissiveFactor", (0f, 0f, 0f)),
                    Flags = blendFlag,
                    BaseColorTexture = ReadTex(p, "baseColorTexture", textures),
                    EmissiveTexture = ReadTex(p, "emissiveTexture", textures),
                    UvScale = uvScale,
                    UvOffset = uvOffset,
                };
            case "icicle.toon":
            {
                var b = ReadRgb(p, "baseColorFactor", (1f, 1f, 1f));
                var s = ReadRgb(p, "shadeColorFactor", (0f, 0f, 0f));
                return new GiSurfaceMaterial
                {
                    BaseColor = (s.R * 0.3f + b.R * 0.7f, s.G * 0.3f + b.G * 0.7f, s.B * 0.3f + b.B * 0.7f),
                    Roughness = 0.9f,
                    Emissive = ReadRgb(p, "emissiveFactor", (0f, 0f, 0f)),
                    Flags = blendFlag,
                    BaseColorTexture = ReadTex(p, "baseColorTexture", textures),
                    EmissiveTexture = ReadTex(p, "emissiveTexture", textures),
                    UvScale = uvScale,
                    UvOffset = uvOffset,
                };
            }
            case "icicle.unlit":
                return new GiSurfaceMaterial
                {
                    BaseColor = (0f, 0f, 0f),
                    Roughness = 1f,
                    Emissive = ReadRgb(p, "baseColorFactor", (1f, 1f, 1f)),
                    Flags = 1u | blendFlag,
                    BaseColorTexture = 0u,
                    EmissiveTexture = ReadTex(p, "baseColorTexture", textures),
                    UvScale = uvScale,
                    UvOffset = uvOffset,
                };
            default:
                return new GiSurfaceMaterial
                {
                    BaseColor = ReadRgb(p, "baseColorFactor", (0.5f, 0.5f, 0.5f)),
                    Roughness = ReadFloat(p, "roughnessFactor", 0.8f),
                    Emissive = ReadRgb(p, "emissiveFactor", (0f, 0f, 0f)),
                    Flags = blendFlag,
                    BaseColorTexture = ReadTex(p, "baseColorTexture", textures),
                    EmissiveTexture = ReadTex(p, "emissiveTexture", textures),
                    UvScale = uvScale,
                    UvOffset = uvOffset,
                };
        }
    }

    public uint[] Pack()
    {
        var count = Math.Max(1, _slots.Count);
        var u32 = new uint[count * RecordWords];
        var f32 = MemoryMarshal.Cast<uint, float>(u32.AsSpan());
        for (var i = 0; i < count; i++)
        {
            var at = i * RecordWords;
            var rec = i < _slots.Count ? _slots[i] : null;
            if (rec is null)
            {
                f32[at + 3] = 1f;
                u32[at + 10] = Pack2x16f(1f, 1f);
                continue;
            }
            f32[at] = rec.BaseColor.R;
            f32[at + 1] = rec.BaseColor.G;
            f32[at + 2] = rec.BaseColor.B;
            f32[at + 3] = rec.Roughness;
            f32[at + 4] = rec.Emissive.R;
            f32[at + 5] = rec.Emissive.G;
            f32[at + 6] = rec.Emissive.B;
            u32[at + 7] = rec.Flags;
            u32[at + 8] = rec.BaseColorTexture;
            u32[at + 9] = rec.EmissiveTexture;
            u32[at + 10] = Pack2x16f(rec.UvScale.X, rec.UvScale.Y);
            u32[at + 11] = Pack2x16f(rec.UvOffset.X, rec.UvOffset.Y);
        }
        return u32;
    }

    public IGpuBuffer Upload(GpuSession session)
    {
        if (_dirty || _buffer is null)
        {
            _buffer = StorageWords.Upload(session, "icicle.giMaterials", _buffer, Pack());
            _dirty = false;
            Revision++;
        }
        return _buffer;
    }

    private static uint Pack2x16f(float x, float y) =>
        BitConverter.HalfToUInt16Bits((Half)x) | ((uint)BitConverter.HalfToUInt16Bits((Half)y) << 16);

    private static float ReadFloat(IReadOnlyDictionary<string, JsonNode?> p, string key, float fallback) =>
        p.TryGetValue(key, out var node) && node is JsonValue v && v.TryGetValue<double>(out var d) ? (float)d : fallback;

    private static (float, float) ReadVec2(IReadOnlyDictionary<string, JsonNode?> p, string key, (float, float) fallback)
    {
        if (p.TryGetValue(key, out var node) && node is JsonArray arr && arr.Count >= 2 &&
            arr[0] is JsonValue v0 && v0.TryGetValue<double>(out var x) &&
            arr[1] is JsonValue v1 && v1.TryGetValue<double>(out var y))
        {
            return ((float)x, (float)y);
        }
        return fallback;
    }

    private static (float R, float G, float B) ReadRgb(IReadOnlyDictionary<string, JsonNode?> p, string key, (float, float, float) fallback)
    {
        if (p.TryGetValue(key, out var node) && node is JsonArray arr && arr.Count >= 3 &&
            arr[0] is JsonValue v0 && v0.TryGetValue<double>(out var r) &&
            arr[1] is JsonValue v1 && v1.TryGetValue<double>(out var g) &&
            arr[2] is JsonValue v2 && v2.TryGetValue<double>(out var b))
        {
            return ((float)r, (float)g, (float)b);
        }
        return fallback;
    }

    private static uint ReadTex(IReadOnlyDictionary<string, JsonNode?> p, string key, ITextureHandleResolver textures) =>
        p.TryGetValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0
            ? textures.HandleOf(s)
            : 0u;

    public void Dispose()
    {
        if (_buffer is not null)
        {
            _buffer.Destroy();
            _buffer.Dispose();
        }
        _buffer = null;
    }
}
