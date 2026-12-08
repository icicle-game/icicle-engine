using System.Buffers.Binary;
using System.Numerics;
using Icicle.Gpu;
using Icicle.Render.Textures;

namespace Icicle.Render.Gi;

/// <summary>
/// Pre-baked octahedral RGBM (<c>maxRange = 32</c>) GGX-prefiltered environment map (<c>icicle.envMap</c>)
/// with hemisphere ambient colors and L2 spherical harmonics irradiance (<c>E / pi</c> linear RGB).
/// </summary>
public sealed record BakedEnvMap
{
    public const int Sh9Count = 9;

    public required int Size { get; init; }
    public float MaxRange { get; init; } = EnvMapCache.RgbMMaxRange;
    public required IReadOnlyList<byte[]> Levels { get; init; }
    public required Vector3 SkyAmbient { get; init; }
    public required Vector3 GroundAmbient { get; init; }
    public required Vector3[] Sh9 { get; init; }

    public int MaxRoughnessMip => Math.Max(1, BitOperations.Log2((uint)Math.Max(2, Size)) - 1);

    /// <summary>Wraps the prefiltered RGBM mip chain as a linear wrap <see cref="BakedTexture"/> for <see cref="TexturePages"/> upload.</summary>
    public BakedTexture ToBakedTexture() => new()
    {
        ColorSpace = TextureColorSpace.Linear,
        Usage = TextureUsage.Wrap,
        Sampler = SamplerKind.LinearClamp,
        SourceSize = (Size, Size),
        PixelsPerUnit = 1f,
        Anchor = (0.5f, 0.5f),
        Width = Size,
        Height = Size,
        Levels = Levels,
    };

    /// <summary>Evaluates L2 spherical harmonics diffuse irradiance (<c>E / pi</c> linear RGB) along <paramref name="normal"/>.</summary>
    public Vector3 EvaluateSh9Irradiance(Vector3 normal)
    {
        if (Sh9.Length < Sh9Count) return Vector3.Zero;
        var len = normal.Length();
        var n = len > 1e-6f ? normal / len : Vector3.UnitY;
        Span<float> basis = stackalloc float[Sh9Count];
        EvalSh9Basis(n, basis);
        var sum = Vector3.Zero;
        for (var i = 0; i < Sh9Count; i++)
            sum += Sh9[i] * basis[i];
        return Vector3.Max(sum, Vector3.Zero);
    }

    internal static void EvalSh9Basis(Vector3 n, Span<float> basis)
    {
        basis[0] = 0.28209479f;
        basis[1] = 0.48860251f * n.Y;
        basis[2] = 0.48860251f * n.Z;
        basis[3] = 0.48860251f * n.X;
        basis[4] = 1.09254843f * n.X * n.Y;
        basis[5] = 1.09254843f * n.Y * n.Z;
        basis[6] = 0.31539157f * (3f * n.Z * n.Z - 1f);
        basis[7] = 1.09254843f * n.X * n.Z;
        basis[8] = 0.54627422f * (n.X * n.X - n.Y * n.Y);
    }
}

/// <summary>AOT-safe binary codec for <see cref="BakedEnvMap"/> (<c>IENV</c> v1).</summary>
public static class BakedEnvMapCodec
{
    public const uint Magic = 0x564E4549u; // "IENV" LE
    public const uint FormatVersion = 1u;
    private const int HeaderBytes = 4 + 4 + 4 + 4 + 4 + 12 + 12 + (BakedEnvMap.Sh9Count * 12); // 152 B

    public static byte[] Encode(BakedEnvMap env)
    {
        ArgumentNullException.ThrowIfNull(env);
        if (env.Size <= 0 || !BitOperations.IsPow2((uint)env.Size))
            throw new ArgumentOutOfRangeException(nameof(env), "BakedEnvMap Size must be a positive power of two.");
        var expectedMips = BitOperations.Log2((uint)env.Size) + 1;
        if (env.Levels.Count != expectedMips)
            throw new ArgumentException($"BakedEnvMap expected {expectedMips} mip levels, got {env.Levels.Count}.", nameof(env));
        if (env.Sh9.Length != BakedEnvMap.Sh9Count)
            throw new ArgumentException($"BakedEnvMap expected {BakedEnvMap.Sh9Count} SH9 coefficients.", nameof(env));

        var total = HeaderBytes;
        for (var mip = 0; mip < expectedMips; mip++)
        {
            var dim = Math.Max(1, env.Size >> mip);
            var expectedLen = dim * dim * 4;
            if (env.Levels[mip].Length != expectedLen)
                throw new ArgumentException($"BakedEnvMap mip {mip} expected {expectedLen} bytes, got {env.Levels[mip].Length}.", nameof(env));
            total += expectedLen;
        }

        var output = new byte[total];
        var span = output.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(0, 4), Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), FormatVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8, 4), (uint)env.Size);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(12, 4), (uint)expectedMips);
        BinaryPrimitives.WriteSingleLittleEndian(span.Slice(16, 4), env.MaxRange);
        WriteVec3(span.Slice(20, 12), env.SkyAmbient);
        WriteVec3(span.Slice(32, 12), env.GroundAmbient);
        for (var i = 0; i < BakedEnvMap.Sh9Count; i++)
            WriteVec3(span.Slice(44 + i * 12, 12), env.Sh9[i]);

        var at = HeaderBytes;
        for (var mip = 0; mip < expectedMips; mip++)
        {
            env.Levels[mip].CopyTo(output, at);
            at += env.Levels[mip].Length;
        }
        return output;
    }

    public static BakedEnvMap Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < HeaderBytes)
            throw new InvalidDataException("BakedEnvMap payload is truncated before the header.");
        var magic = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(0, 4));
        if (magic != Magic)
            throw new InvalidDataException($"BakedEnvMap has invalid magic 0x{magic:X8}.");
        var version = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4));
        if (version != FormatVersion)
            throw new InvalidDataException($"Unsupported BakedEnvMap format version {version}.");

        var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(8, 4));
        var rawMips = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(12, 4));
        var maxRange = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(16, 4));
        if (rawSize < 16u || rawSize > 2048u || !BitOperations.IsPow2(rawSize))
            throw new InvalidDataException($"BakedEnvMap has invalid size {rawSize}.");
        var expectedMips = (uint)(BitOperations.Log2(rawSize) + 1);
        if (rawMips != expectedMips)
            throw new InvalidDataException($"BakedEnvMap has invalid mip count {rawMips}; expected {expectedMips}.");
        if (!float.IsFinite(maxRange) || maxRange <= 0f)
            throw new InvalidDataException($"BakedEnvMap has invalid maxRange {maxRange}.");

        var skyAmbient = ReadFiniteVec3(bytes.Slice(20, 12));
        var groundAmbient = ReadFiniteVec3(bytes.Slice(32, 12));
        var sh9 = new Vector3[BakedEnvMap.Sh9Count];
        for (var i = 0; i < BakedEnvMap.Sh9Count; i++)
            sh9[i] = ReadFiniteVec3(bytes.Slice(44 + i * 12, 12));

        var size = (int)rawSize;
        var levels = new byte[expectedMips][];
        var at = HeaderBytes;
        for (var mip = 0; mip < expectedMips; mip++)
        {
            var dim = Math.Max(1, size >> mip);
            long lenLong = (long)dim * dim * 4L;
            if (lenLong > int.MaxValue || (long)at + lenLong > bytes.Length)
                throw new InvalidDataException($"BakedEnvMap mip {mip} ({dim}x{dim}) runs past the end of the payload.");
            var len = (int)lenLong;
            levels[mip] = bytes.Slice(at, len).ToArray();
            at += len;
        }
        if (at != bytes.Length)
            throw new InvalidDataException($"BakedEnvMap has {bytes.Length - at} unexpected trailing byte(s).");

        return new BakedEnvMap
        {
            Size = size,
            MaxRange = maxRange,
            Levels = levels,
            SkyAmbient = Vector3.Max(skyAmbient, Vector3.Zero),
            GroundAmbient = Vector3.Max(groundAmbient, Vector3.Zero),
            Sh9 = sh9,
        };
    }

    private static void WriteVec3(Span<byte> dst, Vector3 v)
    {
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(0, 4), float.IsFinite(v.X) ? v.X : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(4, 4), float.IsFinite(v.Y) ? v.Y : 0f);
        BinaryPrimitives.WriteSingleLittleEndian(dst.Slice(8, 4), float.IsFinite(v.Z) ? v.Z : 0f);
    }

    private static Vector3 ReadFiniteVec3(ReadOnlySpan<byte> src)
    {
        var x = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(0, 4));
        var y = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(4, 4));
        var z = BinaryPrimitives.ReadSingleLittleEndian(src.Slice(8, 4));
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            throw new InvalidDataException("BakedEnvMap header contains non-finite irradiance values.");
        return new Vector3(x, y, z);
    }
}
