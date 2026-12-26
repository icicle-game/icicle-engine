using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Materials;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;

namespace Icicle.Render.Gi;

/// <summary>
/// A Material as indirect light sees it, whatever its Shading Model: one reading for the Global SDF surface injection and the lightmap bake.
/// Textures are Asset refs; each consumer looks them up where it keeps its own.
/// </summary>
public sealed record GiSurfaceMaterial
{
    private const uint UnlitFlag = 1u;
    private const uint BlendFlag = 2u;

    public (float R, float G, float B) BaseColor { get; init; } = (0.5f, 0.5f, 0.5f);
    public float Roughness { get; init; } = 0.8f;
    public (float R, float G, float B) Emissive { get; init; } = (0f, 0f, 0f);
    /// <summary>Bit 0: unlit. Bit 1: see <see cref="Transparent"/>. The Global SDF shader reads them.</summary>
    public uint Flags { get; init; }
    public string? BaseColorTexture { get; init; }
    public string? EmissiveTexture { get; init; }
    /// <summary>The UV set each texture reads. A Mesh SDF keeps only UV set 0, so DDGI samples both there.</summary>
    public uint BaseColorUvSet { get; init; }
    public uint EmissiveUvSet { get; init; }
    public (float X, float Y) UvScale { get; init; } = (1f, 1f);
    public (float X, float Y) UvOffset { get; init; } = (0f, 0f);

    /// <summary>An <see cref="AlphaMode.Blend"/> Material: indirect light passes as if it were not there.</summary>
    public bool Transparent => (Flags & BlendFlag) != 0u;

    /// <summary>Reads <paramref name="material"/>; its Shading Model's own <see cref="ShadingModelDefinition.GiSurface"/> goes first.</summary>
    public static GiSurfaceMaterial Of(MaterialData material, ShadingModelDefinition? model)
    {
        var surface = model?.GiSurface?.Invoke(material.Params) ?? FromParams(material.ShadingModel, material.Params);
        return material.RenderState.AlphaMode == AlphaMode.Blend ? surface with { Flags = surface.Flags | BlendFlag } : surface;
    }

    private static GiSurfaceMaterial FromParams(string shadingModel, IReadOnlyDictionary<string, JsonNode?> p)
    {
        var textured = new GiSurfaceMaterial
        {
            BaseColorTexture = ReadTexture(p, "baseColorTexture"),
            EmissiveTexture = ReadTexture(p, "emissiveTexture"),
            BaseColorUvSet = ReadUvSet(p, "baseColorTextureTexCoord"),
            EmissiveUvSet = ReadUvSet(p, "emissiveTextureTexCoord"),
            Emissive = ReadRgb(p, "emissiveFactor", (0f, 0f, 0f)),
            UvScale = ReadVec2(p, "uvScale", (1f, 1f)),
            UvOffset = ReadVec2(p, "uvOffset", (0f, 0f)),
        };
        switch (shadingModel)
        {
            case "icicle.pbr":
                return textured with
                {
                    BaseColor = ReadRgb(p, "baseColorFactor", (1f, 1f, 1f)),
                    Roughness = ReadFloat(p, "roughnessFactor", 1f),
                };
            case "icicle.toon":
            {
                var b = ReadRgb(p, "baseColorFactor", (1f, 1f, 1f));
                var s = ReadRgb(p, "shadeColorFactor", (0f, 0f, 0f));
                return textured with
                {
                    BaseColor = (s.R * 0.3f + b.R * 0.7f, s.G * 0.3f + b.G * 0.7f, s.B * 0.3f + b.B * 0.7f),
                    Roughness = 0.9f,
                };
            }
            case "icicle.unlit":
                return textured with
                {
                    BaseColor = (0f, 0f, 0f),
                    Roughness = 1f,
                    Emissive = ReadRgb(p, "baseColorFactor", (1f, 1f, 1f)),
                    Flags = UnlitFlag,
                    BaseColorTexture = null,
                    EmissiveTexture = textured.BaseColorTexture,
                    EmissiveUvSet = textured.BaseColorUvSet,
                };
            default:
                return textured with
                {
                    BaseColor = ReadRgb(p, "baseColorFactor", (0.5f, 0.5f, 0.5f)),
                    Roughness = ReadFloat(p, "roughnessFactor", 0.8f),
                };
        }
    }

    private static float ReadFloat(IReadOnlyDictionary<string, JsonNode?> p, string key, float fallback) =>
        p.TryGetValue(key, out var node) && JsonSchemaValidator.TryGetDouble(node, out var d) ? (float)d : fallback;

    private static (float, float) ReadVec2(IReadOnlyDictionary<string, JsonNode?> p, string key, (float, float) fallback) =>
        p.TryGetValue(key, out var node) && node is JsonArray { Count: >= 2 } a &&
        JsonSchemaValidator.TryGetDouble(a[0], out var x) && JsonSchemaValidator.TryGetDouble(a[1], out var y)
            ? ((float)x, (float)y)
            : fallback;

    private static (float R, float G, float B) ReadRgb(IReadOnlyDictionary<string, JsonNode?> p, string key, (float, float, float) fallback) =>
        p.TryGetValue(key, out var node) && node is JsonArray { Count: >= 3 } a &&
        JsonSchemaValidator.TryGetDouble(a[0], out var r) && JsonSchemaValidator.TryGetDouble(a[1], out var g) && JsonSchemaValidator.TryGetDouble(a[2], out var b)
            ? ((float)r, (float)g, (float)b)
            : fallback;

    private static string? ReadTexture(IReadOnlyDictionary<string, JsonNode?> p, string key) =>
        p.TryGetValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    // The shading models read set 1 for exactly 1 and set 0 for anything else.
    private static uint ReadUvSet(IReadOnlyDictionary<string, JsonNode?> p, string key) => ReadFloat(p, key, 0f) == 1f ? 1u : 0u;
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
    private sealed record Slot(GiSurfaceMaterial Surface, uint BaseColorTexture, uint EmissiveTexture);

    private readonly List<Slot?> _slots = [];
    private bool _dirty = true;
    private IGpuBuffer? _buffer;

    public GiMaterialTable(ITextureHandleResolver textures)
    {
        _textures = textures;
    }

    public int SlotCount => _slots.Count;

    /// <summary>Monotonic counter incremented whenever the GPU table is rewritten.</summary>
    public int Revision { get; private set; }

    public void Set(int slot, MaterialData material, ShadingModelDefinition? model)
    {
        var surface = GiSurfaceMaterial.Of(material, model);
        while (_slots.Count <= slot) _slots.Add(null);
        _slots[slot] = new Slot(surface, HandleOf(surface.BaseColorTexture), HandleOf(surface.EmissiveTexture));
        _dirty = true;
    }

    private uint HandleOf(string? texture) => texture is null ? 0u : _textures.HandleOf(texture);

    public void Remove(int slot)
    {
        if ((uint)slot < (uint)_slots.Count) _slots[slot] = null;
        _dirty = true;
    }

    public uint[] Pack()
    {
        var count = Math.Max(1, _slots.Count);
        var u32 = new uint[count * RecordWords];
        var f32 = MemoryMarshal.Cast<uint, float>(u32.AsSpan());
        for (var i = 0; i < count; i++)
        {
            var at = i * RecordWords;
            if (i >= _slots.Count || _slots[i] is not var (rec, baseColorTexture, emissiveTexture))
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
            u32[at + 8] = baseColorTexture;
            u32[at + 9] = emissiveTexture;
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
