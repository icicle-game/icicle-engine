using System.Numerics;
using Icicle.Core;
using Icicle.Render.Textures;

namespace Icicle.Render.Gi;

/// <summary>One baked lightmap as a Game shows it.</summary>
/// <param name="Texture">A color for each texel, and in alpha the part of <paramref name="MaxRange"/> it is multiplied by.</param>
/// <param name="MaxRange">The brightest light its bytes can hold.</param>
public sealed record LightmapPage(BakedTexture Texture, float MaxRange);

/// <summary>
/// The baked light of a Scene, as its <c>.lighting</c> file holds it: <see cref="LightmapPage"/>s, the Light Probes as one
/// list of <see cref="LightmapProbeGrid"/>s, and a <see cref="BakedEnvMap"/> for each Reflection Probe. The Scene names each
/// part by a hash of its content, so a Scene that was not saved with this bake finds nothing in it rather than wrong light.
/// </summary>
public sealed class BakedLighting
{
    private const uint Magic = 0x54474C49u; // "ILGT" in the file
    private const uint FormatVersion = 1u;

    private readonly SortedDictionary<uint, object> _parts = [];

    private BakedLighting()
    {
    }

    /// <param name="parts">Any of the kinds of parts, in any order; of equal ones it keeps one.</param>
    public BakedLighting(IEnumerable<object> parts)
    {
        foreach (var part in parts) _parts[NameOf(part)] = part;
    }

    /// <summary>All parts by their names.</summary>
    public IReadOnlyDictionary<uint, object> Parts => _parts;

    /// <summary>The part the Scene calls <paramref name="name"/>, or null when this bake has none.</summary>
    public T? Find<T>(uint name) where T : class => _parts.GetValueOrDefault(name) as T;

    public static uint NameOf(object part) => Hash(Write(part));

    // 0 is what a Component says that names nothing.
    private static uint Hash(byte[] bytes) => Math.Max(1u, Fnv1a.Hash32Value(bytes));

    // The first number says what the part is.
    private static byte[] Write(object part)
    {
        using var stream = new MemoryStream();
        using var to = new BinaryWriter(stream);
        switch (part)
        {
            case LightmapPage page:
                to.Write(0);
                to.Write(page.MaxRange);
                to.Write(BakedTextureCodec.Encode(page.Texture));
                break;
            case LightmapProbeGrid[] grids:
                to.Write(1);
                to.Write(grids.Length);
                foreach (var g in grids)
                {
                    foreach (var v in new[] { g.Origin.X, g.Origin.Y, g.Origin.Z, g.Spacing.X, g.Spacing.Y, g.Spacing.Z }) to.Write(v);
                    foreach (var n in new[] { g.Dims.X, g.Dims.Y, g.Dims.Z }) to.Write(n);
                    foreach (var v in g.Irradiance) to.Write(v);
                }
                break;
            case BakedEnvMap map:
                to.Write(2);
                to.Write(BakedEnvMapCodec.Encode(map));
                break;
            default:
                throw new ArgumentException($"{part.GetType()} is no part of baked lighting.", nameof(part));
        }
        return stream.ToArray();
    }

    private static object Read(byte[] bytes)
    {
        using var from = new BinaryReader(new MemoryStream(bytes));
        switch (from.ReadInt32())
        {
            case 0:
                return new LightmapPage(Texture: BakedTextureCodec.Decode(bytes.AsSpan(8)), MaxRange: from.ReadSingle());
            case 1:
                var grids = new LightmapProbeGrid[from.ReadInt32()];
                for (var i = 0; i < grids.Length; i++)
                {
                    (float, float, float) Three() => (from.ReadSingle(), from.ReadSingle(), from.ReadSingle());
                    var (origin, spacing) = (Three(), Three());
                    var dims = (X: from.ReadInt32(), Y: from.ReadInt32(), Z: from.ReadInt32());
                    var irradiance = new float[checked(dims.X * dims.Y * dims.Z * 3)];
                    for (var v = 0; v < irradiance.Length; v++) irradiance[v] = from.ReadSingle();
                    grids[i] = new LightmapProbeGrid(origin, spacing, dims, irradiance);
                }
                return grids;
            case 2:
                return BakedEnvMapCodec.Decode(bytes.AsSpan(4));
            case var other:
                throw new InvalidDataException($"a part of an unknown kind {other}");
        }
    }

    /// <summary>The bytes of its file, the same for the same light.</summary>
    public byte[] Encode()
    {
        using var stream = new MemoryStream();
        using var to = new BinaryWriter(stream);
        to.Write(Magic);
        to.Write(FormatVersion);
        to.Write(_parts.Count);
        foreach (var (name, part) in _parts)
        {
            var bytes = Write(part);
            to.Write(name);
            to.Write(bytes.Length);
            to.Write(bytes);
        }
        return stream.ToArray();
    }

    public static BakedLighting Decode(byte[] bytes)
    {
        using var from = new BinaryReader(new MemoryStream(bytes));
        try
        {
            if (from.ReadUInt32() != Magic) throw new InvalidDataException("it does not begin as such a file does");
            if (from.ReadUInt32() is not FormatVersion and var version) throw new InvalidDataException($"its version is {version}, not {FormatVersion}");
            var count = from.ReadInt32();
            var lighting = new BakedLighting();
            for (var i = 0; i < count; i++)
            {
                var name = from.ReadUInt32();
                var length = from.ReadInt32();
                var part = from.ReadBytes(length);
                if (part.Length != length || Hash(part) != name) throw new InvalidDataException($"part {i + 1} of {count} is not what was written");
                lighting._parts[name] = Read(part);
            }
            if (from.BaseStream.Position != bytes.Length) throw new InvalidDataException("it goes on after its last part");
            return lighting;
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or ArgumentException)
        {
            throw new InvalidDataException(ex.Message.TrimEnd('.'), ex);
        }
    }
}
