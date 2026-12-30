using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Icicle.Core;
using Icicle.Render.Textures;

namespace Icicle.Importers;

/// <summary>Pure managed 8-bit Baseline, Extended, and Progressive Huffman JPEG decoder to RGBA8.</summary>
public static class JpegCodec
{
    private const uint MaxScans = 100;
    private const uint MaxPixels = PagedTexture.MaxSize * PagedTexture.MaxSize;
    private const ulong MaxVisits = 2_000_000_000;
    private const uint VisitsPerBlock = 8;

    private const int Cos1 = 4017, Sin1 = 799, Cos3 = 3406, Sin3 = 2276, Cos6 = 1567, Sin6 = 3784;
    private const int Sqrt2 = 5793, SqrtHalf = 2896;

    private static ReadOnlySpan<byte> Zigzag =>
    [
        0,  1,  8,  16, 9,  2,  3,  10, 17, 24, 32, 25, 18, 11, 4,  5,
        12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6,  7,  14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51,
        58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    // Fixed-point YCbCr coefficients verified exact against floor(coeff * (c - 128)) for all 65,536 (Cb, Cr) pairs.
    private const int RedCrCoeff = 91879;       // >> 16
    private const int BlueCbCoeff = 116128;     // >> 16
    private const int GreenCbCoeff = -1443410;  // >> 22
    private const int GreenCrCoeff = -2995307;  // >> 22

    public static bool IsJpeg(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 2 && bytes[0] == 0xff && bytes[1] == 0xd8;

    public static RgbaImage Decode(ReadOnlySpan<byte> bytes)
    {
        var decoder = new Decoder();
        try
        {
            decoder.Read(bytes);
            if (decoder.Count == 0)
                throw new InvalidDataException("it has no frame header");
            if (decoder.Count == 4 && !decoder.Adobe)
                throw new InvalidDataException("it has 4 color components without Adobe's marker, whose colors are unknown");

            for (int i = 0; i < decoder.Count; i++)
                decoder.DecodeSamples(decoder.Components[i]);

            ulong pixelBytes = (ulong)decoder.Width * decoder.Height * 4ul;
            if (pixelBytes > (ulong)Array.MaxLength)
                throw new InvalidDataException("it needs more memory than there is");

            byte[] pixels = new byte[(int)pixelBytes];
            decoder.ToRgba(pixels);
            return new RgbaImage((int)decoder.Width, (int)decoder.Height, pixels);
        }
        finally
        {
            decoder.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int YCbCrRedDelta(int dcr) => (RedCrCoeff * dcr) >> 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int YCbCrGreenDelta(int dcb, int dcr) => (GreenCbCoeff * dcb + GreenCrCoeff * dcr) >> 22;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int YCbCrBlueDelta(int dcb) => (BlueCbCoeff * dcb) >> 16;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> YCbCrToRgba4(Vector128<int> vy, Vector128<int> vcb, Vector128<int> vcr)
    {
        var c128 = Vector128.Create(128);
        var zero = Vector128<int>.Zero;
        var c255 = Vector128.Create(255);
        var dcb = vcb - c128;
        var dcr = vcr - c128;
        var r = Vector128.Min(Vector128.Max(vy + Vector128.ShiftRightArithmetic(dcr * RedCrCoeff, 16), zero), c255).AsUInt32();
        var g = Vector128.Min(Vector128.Max(vy + Vector128.ShiftRightArithmetic(dcb * GreenCbCoeff + dcr * GreenCrCoeff, 22), zero), c255).AsUInt32();
        var b = Vector128.Min(Vector128.Max(vy + Vector128.ShiftRightArithmetic(dcb * BlueCbCoeff, 16), zero), c255).AsUInt32();
        return r | Vector128.ShiftLeft(g, 8) | Vector128.ShiftLeft(b, 16) | Vector128.Create(0xff000000u);
    }

    private static int ClampByte(int v) => v < 0 ? 0 : v > 255 ? 255 : v;
    private static double ClampByte(double v) => v < 0.0 ? 0.0 : v > 255.0 ? 255.0 : v;

    private static void Transform1D(Span<int> p, bool rows)
    {
        unchecked
        {
            int shift = rows ? 8 : 12;
            int half = 1 << (shift - 1);
            int odd = rows ? 4 : 0;

            int v0 = (p[0] * Sqrt2 + half) >> shift;
            int v1 = (p[4] * Sqrt2 + half) >> shift;
            int v2 = p[2];
            int v3 = p[6];
            int v4 = ((p[1] - p[7]) * SqrtHalf + half) >> shift;
            int v7 = ((p[1] + p[7]) * SqrtHalf + half) >> shift;
            int v5 = p[3] << odd;
            int v6 = p[5] << odd;

            int t = (v0 - v1 + 1) >> 1; v0 = (v0 + v1 + 1) >> 1; v1 = t;
            t = (v2 * Sin6 + v3 * Cos6 + half) >> shift; v2 = (v2 * Cos6 - v3 * Sin6 + half) >> shift; v3 = t;
            t = (v4 - v6 + 1) >> 1; v4 = (v4 + v6 + 1) >> 1; v6 = t;
            t = (v7 + v5 + 1) >> 1; v5 = (v7 - v5 + 1) >> 1; v7 = t;
            t = (v0 - v3 + 1) >> 1; v0 = (v0 + v3 + 1) >> 1; v3 = t;
            t = (v1 - v2 + 1) >> 1; v1 = (v1 + v2 + 1) >> 1; v2 = t;
            t = (v4 * Sin3 + v7 * Cos3 + 2048) >> 12; v4 = (v4 * Cos3 - v7 * Sin3 + 2048) >> 12; v7 = t;
            t = (v5 * Sin1 + v6 * Cos1 + 2048) >> 12; v5 = (v5 * Cos1 - v6 * Sin1 + 2048) >> 12; v6 = t;

            p[0] = v0 + v7; p[7] = v0 - v7;
            p[1] = v1 + v6; p[6] = v1 - v6;
            p[2] = v2 + v5; p[5] = v2 - v5;
            p[3] = v3 + v4; p[4] = v3 - v4;
        }
    }

    private static void InverseDct(ReadOnlySpan<short> block, ReadOnlySpan<int> table, Span<byte> output, int stride)
    {
        unchecked
        {
            Span<int> p = stackalloc int[64];
            for (int i = 0; i < 64; i++)
                p[i] = block[i] * table[i];

            for (int y = 0; y < 8; y++)
            {
                Span<int> row = p.Slice(y * 8, 8);
                if ((row[1] | row[2] | row[3] | row[4] | row[5] | row[6] | row[7]) != 0)
                {
                    Transform1D(row, rows: true);
                }
                else
                {
                    int dc = (row[0] * Sqrt2 + 512) >> 10;
                    row.Fill(dc);
                }
            }

            Span<int> col = stackalloc int[8];
            for (int x = 0; x < 8; x++)
            {
                for (int y = 0; y < 8; y++)
                    col[y] = p[y * 8 + x];
                if ((col[1] | col[2] | col[3] | col[4] | col[5] | col[6] | col[7]) != 0)
                {
                    Transform1D(col, rows: false);
                    for (int y = 0; y < 8; y++)
                        p[y * 8 + x] = col[y];
                }
                else
                {
                    int dc = (col[0] * Sqrt2 + 8192) >> 14;
                    for (int y = 0; y < 8; y++)
                        p[y * 8 + x] = dc;
                }
            }

            for (int y = 0; y < 8; y++)
            {
                int dst = y * stride;
                int src = y * 8;
                for (int x = 0; x < 8; x++)
                {
                    int sample = ((p[src + x] + 8) >> 4) + 128;
                    output[dst + x] = (byte)ClampByte(sample);
                }
            }
        }
    }

    private sealed class HuffmanTable
    {
        public readonly ushort[] Fast = new ushort[512];
        public readonly int[] End = new int[17];
        public readonly int[] Delta = new int[17];
        public readonly byte[] Values = new byte[256];

        public void Build(ReadOnlySpan<byte> counts, ReadOnlySpan<byte> from, int count)
        {
            Array.Clear(Fast);
            Array.Clear(Values);
            from[..count].CopyTo(Values);
            int code = 0, k = 0;
            for (int length = 1; length <= 16; length++)
            {
                Delta[length] = k - code;
                int n = counts[length - 1];
                for (int i = 0; i < n; i++, k++, code++)
                {
                    if (code >= (1 << length))
                        throw new InvalidDataException("it has a Huffman table with more codes than fit");
                    if (length > 9)
                        continue;
                    int first = code << (9 - length);
                    int span = 1 << (9 - length);
                    ushort entry = (ushort)((length << 8) | Values[k]);
                    for (int j = 0; j < span; j++)
                        Fast[first + j] = entry;
                }
                End[length] = code;
                code <<= 1;
            }
        }
    }

    private sealed class Component
    {
        public uint Id, H, V, Table;
        public uint Across, Down, AcrossMcus, DownMcus;
        public int Predicted;
        public uint Dc, Ac;
        public short[] Coefficients = [];
        public byte[] Pixels = [];

        public void ReturnCoefficients()
        {
            if (Coefficients.Length > 0)
            {
                ArrayPool<short>.Shared.Return(Coefficients);
                Coefficients = [];
            }
        }

        public void ReturnPixels()
        {
            if (Pixels.Length > 0)
            {
                ArrayPool<byte>.Shared.Return(Pixels);
                Pixels = [];
            }
        }

        public Span<short> Block(uint row, uint column) =>
            Coefficients.AsSpan((int)(((ulong)row * AcrossMcus + column) * 64ul), 64);
    }

    private ref struct BitReader(ReadOnlySpan<byte> bytes, int at)
    {
        private readonly ReadOnlySpan<byte> _bytes = bytes;
        public int At = at;
        private ulong _buffer;
        private int _count;
        private int _padding;

        public readonly bool PastEnd => _count < _padding;

        private void Fill()
        {
            while (_count <= 48)
            {
                uint b = 0;
                if (At < _bytes.Length && _bytes[At] != 0xff)
                {
                    b = _bytes[At++];
                }
                else if (At + 1 < _bytes.Length && _bytes[At + 1] == 0)
                {
                    b = 0xff;
                    At += 2;
                }
                else
                {
                    _padding += 8;
                }
                _buffer = (_buffer << 8) | b;
                _count += 8;
            }
        }

        public void Align()
        {
            for (int unused = (_count - _padding) / 8; unused > 0; unused--)
                At -= At >= 2 && _bytes[At - 1] == 0 && _bytes[At - 2] == 0xff ? 2 : 1;
            _buffer = 0;
            _count = 0;
            _padding = 0;
        }

        private readonly uint Peek(int n) => (uint)(_buffer >> (_count - n)) & ((1u << n) - 1u);

        public uint Get(int n)
        {
            if (n == 0)
                return 0;
            if (_count < n)
                Fill();
            _count -= n;
            return (uint)(_buffer >> _count) & ((1u << n) - 1u);
        }

        public uint Code(HuffmanTable table)
        {
            if (_count < 16)
                Fill();
            uint fast = table.Fast[Peek(9)];
            if (fast != 0)
            {
                _count -= (int)(fast >> 8);
                return fast & 255u;
            }
            for (int n = 10; n <= 16; n++)
            {
                int c = (int)Peek(n);
                if (c >= table.End[n] || c + table.Delta[n] < 0)
                    continue;
                _count -= n;
                return table.Values[(c + table.Delta[n]) & 255];
            }
            throw new InvalidDataException("its data has a code no Huffman table has");
        }

        public int Number(int n)
        {
            if (n == 0)
                return 0;
            int v = (int)Get(n);
            return v >= (1 << (n - 1)) ? v : v - (1 << n) + 1;
        }
    }

    private struct ScanState
    {
        public uint First, Last, High, Low, Run;
    }

    private sealed class Decoder
    {
        public uint Width, Height, Count;
        public bool Adobe;
        public readonly Component[] Components = [new(), new(), new(), new()];

        private uint _restart, _scans, _maxH = 1, _maxV = 1, _mcusAcross, _mcusDown;
        private ulong _visits;
        private bool _progressive, _jfif, _adobeTransform;
        private readonly bool[] _hasTable = new bool[16];
        private readonly int[][] _tables = CreateQuantTables();
        private readonly HuffmanTable[] _dc = CreateHuffmanTables();
        private readonly HuffmanTable[] _ac = CreateHuffmanTables();

        private static int[][] CreateQuantTables()
        {
            var t = new int[16][];
            for (int i = 0; i < 16; i++)
                t[i] = new int[64];
            return t;
        }

        private static HuffmanTable[] CreateHuffmanTables()
        {
            var t = new HuffmanTable[16];
            for (int i = 0; i < 16; i++)
                t[i] = new HuffmanTable();
            return t;
        }

        private static uint ReadByte(ReadOnlySpan<byte> bytes, int at)
        {
            if ((uint)at >= (uint)bytes.Length)
                throw new InvalidDataException("it ends before its end-of-image marker");
            return bytes[at];
        }

        private static uint ReadBe16(ReadOnlySpan<byte> bytes, int at) =>
            (ReadByte(bytes, at) << 8) | ReadByte(bytes, at + 1);

        private static int SegmentEnd(ReadOnlySpan<byte> bytes, int at)
        {
            uint size = ReadBe16(bytes, at);
            if (size < 2 || size > (uint)(bytes.Length - at))
                throw new InvalidDataException("it ends inside a marker segment");
            return at + (int)size;
        }

        private static int CheckedBits(uint bits)
        {
            if (bits > 15)
                throw new InvalidDataException($"its data has a number of {bits} bits");
            return (int)bits;
        }

        private void ReadTables(ReadOnlySpan<byte> bytes, int at, int end)
        {
            ReadOnlySpan<byte> zz = Zigzag;
            while (at < end)
            {
                uint spec = bytes[at++];
                uint wide = spec >> 4;
                if (wide > 1)
                    throw new InvalidDataException("it has a quantization table of an unknown precision");
                int need = wide != 0 ? 128 : 64;
                if (end - at < need)
                    throw new InvalidDataException("it ends inside a quantization table");
                uint idx = spec & 15;
                _hasTable[idx] = true;
                int[] table = _tables[idx];
                int step = 1 + (int)wide;
                for (int i = 0; i < 64; i++, at += step)
                    table[zz[i]] = wide != 0 ? (bytes[at] << 8) | bytes[at + 1] : bytes[at];
            }
        }

        private void ReadHuffman(ReadOnlySpan<byte> bytes, int at, int end)
        {
            while (at < end)
            {
                if (end - at < 17)
                    throw new InvalidDataException("it ends inside a Huffman table");
                uint spec = bytes[at];
                int total = 0;
                for (int i = 0; i < 16; i++)
                    total += bytes[at + 1 + i];
                if (total > 256 || end - at - 17 < total)
                    throw new InvalidDataException("it ends inside a Huffman table");
                HuffmanTable target = ((spec >> 4) != 0 ? _ac : _dc)[spec & 15];
                target.Build(bytes.Slice(at + 1, 16), bytes.Slice(at + 17, total), total);
                at += 17 + total;
            }
        }

        private void ReadFrame(ReadOnlySpan<byte> bytes, int at, int end)
        {
            if (Count != 0)
                throw new InvalidDataException("it has several frames");
            if (end - at < 6)
                throw new InvalidDataException("it ends inside its frame header");
            if (bytes[at] != 8)
                throw new InvalidDataException($"it has {bytes[at]} bits per sample; only 8 are supported");

            Height = ReadBe16(bytes, at + 1);
            Width = ReadBe16(bytes, at + 3);
            uint n = bytes[at + 5];
            if (Width == 0 || Height == 0)
                throw new InvalidDataException("its frame header has no size");
            if ((ulong)Width * Height > MaxPixels)
                throw new InvalidDataException($"it has more than {MaxPixels} pixels");
            if (n is not (1 or 3 or 4))
                throw new InvalidDataException($"it has {n} color components; only 1, 3 and 4 are supported");
            if (end - at - 6 < (int)(n * 3))
                throw new InvalidDataException("it ends inside its frame header");

            for (int i = 0; i < (int)n; i++)
            {
                int q = at + 6 + i * 3;
                Component c = Components[i];
                c.Id = bytes[q];
                c.H = (uint)(bytes[q + 1] >> 4);
                c.V = (uint)(bytes[q + 1] & 15);
                c.Table = bytes[q + 2];
                if (c.H is < 1 or > 4 || c.V is < 1 or > 4)
                    throw new InvalidDataException("it has sampling factors that are not 1 to 4");
                for (int k = 0; k < i; k++)
                {
                    if (Components[k].Id == c.Id)
                        throw new InvalidDataException($"two of its color components have the id {c.Id}");
                }
                if (c.H > _maxH) _maxH = c.H;
                if (c.V > _maxV) _maxV = c.V;
            }

            Count = n;
            _mcusAcross = (Width + 8 * _maxH - 1) / (8 * _maxH);
            _mcusDown = (Height + 8 * _maxV - 1) / (8 * _maxV);
            ulong blocks = 0;
            for (int i = 0; i < (int)n; i++)
            {
                Component c = Components[i];
                c.Across = ((Width + 7) / 8 * c.H + _maxH - 1) / _maxH;
                c.Down = ((Height + 7) / 8 * c.V + _maxV - 1) / _maxV;
                c.AcrossMcus = _mcusAcross * c.H;
                c.DownMcus = _mcusDown * c.V;
                blocks += (ulong)c.Across * c.Down;
            }

            if (blocks > (ulong)bytes.Length * 8ul)
                throw new InvalidDataException("its data is shorter than its size needs");

            for (int i = 0; i < (int)n; i++)
            {
                Component c = Components[i];
                ulong coeffs = (ulong)c.AcrossMcus * c.DownMcus * 64ul;
                if (coeffs > (ulong)Array.MaxLength)
                    throw new InvalidDataException("it needs more memory than there is");
                c.Coefficients = ArrayPool<short>.Shared.Rent((int)coeffs);
                Array.Clear(c.Coefficients, 0, (int)coeffs);
            }
        }

        private void DecodeBaseline(ref BitReader b, Component c, Span<short> z)
        {
            ReadOnlySpan<byte> zz = Zigzag;
            c.Predicted = unchecked(c.Predicted + b.Number(CheckedBits(b.Code(_dc[c.Dc]))));
            z[0] = unchecked((short)c.Predicted);
            HuffmanTable table = _ac[c.Ac];
            for (uint k = 1; k < 64; k++)
            {
                uint rs = b.Code(table);
                int s = (int)(rs & 15);
                uint r = rs >> 4;
                if (s == 0)
                {
                    if (r < 15)
                        break;
                    k += 15;
                    continue;
                }
                k += r;
                int value = b.Number(s);
                if (k < 64)
                    z[zz[(int)k]] = unchecked((short)value);
            }
        }

        private void DecodeDcFirst(ref BitReader b, Component c, in ScanState s, Span<short> z)
        {
            uint diff = unchecked((uint)b.Number(CheckedBits(b.Code(_dc[c.Dc]))) << (int)s.Low);
            c.Predicted = unchecked((int)((uint)c.Predicted + diff));
            z[0] = unchecked((short)c.Predicted);
        }

        private void DecodeAcFirst(ref BitReader b, Component c, ref ScanState s, Span<short> z)
        {
            if (s.Run != 0)
            {
                s.Run--;
                return;
            }
            ReadOnlySpan<byte> zz = Zigzag;
            HuffmanTable table = _ac[c.Ac];
            for (uint k = s.First; k <= s.Last; k++)
            {
                uint rs = b.Code(table);
                int n = (int)(rs & 15);
                uint r = rs >> 4;
                if (n == 0)
                {
                    if (r < 15)
                    {
                        s.Run = b.Get((int)r) + (1u << (int)r) - 1u;
                        break;
                    }
                    k += 15;
                    continue;
                }
                k += r;
                int value = unchecked(b.Number(n) * (1 << (int)s.Low));
                if (k < 64)
                    z[zz[(int)k]] = unchecked((short)value);
            }
        }

        private static void RefineCoeff(ref BitReader b, ref short v, int one)
        {
            if (b.Get(1) != 0)
                v = unchecked((short)(v + (v < 0 ? -one : one)));
        }

        private void DecodeAcRefine(ref BitReader b, Component c, ref ScanState s, Span<short> z)
        {
            ReadOnlySpan<byte> zz = Zigzag;
            HuffmanTable table = _ac[c.Ac];
            int one = 1 << (int)s.Low;
            uint k = s.First;
            if (s.Run == 0)
            {
                for (; k <= s.Last; k++)
                {
                    uint rs = b.Code(table);
                    uint n = rs & 15;
                    uint r = rs >> 4;
                    int value = 0;
                    if (n > 1)
                        throw new InvalidDataException("its data refines a coefficient by more than one bit");
                    if (n != 0)
                        value = b.Get(1) != 0 ? one : -one;
                    else if (r < 15)
                    {
                        s.Run = b.Get((int)r) + (1u << (int)r);
                        break;
                    }
                    for (; k <= s.Last; k++)
                    {
                        ref short v = ref z[zz[(int)k]];
                        if (v != 0)
                            RefineCoeff(ref b, ref v, one);
                        else if (r-- == 0)
                        {
                            if (value != 0)
                                v = unchecked((short)value);
                            break;
                        }
                    }
                }
            }
            if (s.Run == 0)
                return;
            for (; k <= s.Last; k++)
            {
                ref short v = ref z[zz[(int)k]];
                if (v != 0)
                    RefineCoeff(ref b, ref v, one);
            }
            s.Run--;
        }

        private void DecodeBlock(ref BitReader b, Component c, ref ScanState s, Span<short> z)
        {
            if (!_progressive)
                DecodeBaseline(ref b, c, z);
            else if (s.First != 0)
            {
                if (s.High != 0)
                    DecodeAcRefine(ref b, c, ref s, z);
                else
                    DecodeAcFirst(ref b, c, ref s, z);
            }
            else if (s.High == 0)
                DecodeDcFirst(ref b, c, in s, z);
            else if (b.Get(1) != 0)
                z[0] = unchecked((short)((ushort)z[0] | (1 << (int)s.Low)));
        }

        private int ReadScan(ReadOnlySpan<byte> bytes, int at)
        {
            if (Count == 0)
                throw new InvalidDataException("it has a scan before its frame header");
            if (++_scans > MaxScans)
                throw new InvalidDataException($"it has more than {MaxScans} scans");

            uint n = ReadByte(bytes, at + 2);
            at += 3;
            if (n < 1 || n > Count)
                throw new InvalidDataException($"it has a scan of {n} color components");

            Component[] of = new Component[n];
            for (int i = 0; i < (int)n; i++, at += 2)
            {
                uint id = ReadByte(bytes, at);
                uint spec = ReadByte(bytes, at + 1);
                Component? found = null;
                for (int k = 0; k < (int)Count; k++)
                {
                    if (Components[k].Id == id)
                        found = Components[k];
                }
                if (found is null)
                    throw new InvalidDataException($"it has a scan of the color component {id}, which its frame header lacks");
                found.Dc = spec >> 4;
                found.Ac = spec & 15;
                of[i] = found;
            }

            ScanState scan = new()
            {
                First = ReadByte(bytes, at),
                Last = ReadByte(bytes, at + 1),
                High = ReadByte(bytes, at + 2) >> 4,
                Low = ReadByte(bytes, at + 2) & 15,
            };
            at += 3;
            if (_progressive && (scan.First > 63 || scan.Last > 63))
                throw new InvalidDataException("it has a scan of coefficients past the last");

            uint total = n == 1 ? of[0].Across * of[0].Down : _mcusAcross * _mcusDown;
            uint blocksPerMcu = 0;
            for (int i = 0; i < (int)n; i++)
                blocksPerMcu += of[i].H * of[i].V;
            uint coefficients = !_progressive ? 64u
                : scan.First == 0 ? 1u
                : scan.Last < scan.First ? 0u
                : scan.Last - scan.First + 1u;

            ulong scanVisits = (ulong)total * (n == 1 ? 1ul : blocksPerMcu) * (coefficients + VisitsPerBlock);
            if (scanVisits > MaxVisits - _visits)
                throw new InvalidDataException("its scans visit too many coefficients");
            _visits += scanVisits;

            var b = new BitReader(bytes, at);
            for (uint mcu = 0; mcu < total;)
            {
                for (int i = 0; i < (int)n; i++)
                    of[i].Predicted = 0;
                scan.Run = 0;
                uint end = _restart != 0 && _restart < total - mcu ? mcu + _restart : total;
                for (; mcu < end; mcu++)
                {
                    if (n == 1)
                    {
                        Component c0 = of[0];
                        DecodeBlock(ref b, c0, ref scan, c0.Block(mcu / c0.Across, mcu % c0.Across));
                    }
                    else
                    {
                        uint row = mcu / _mcusAcross;
                        uint col = mcu % _mcusAcross;
                        for (int i = 0; i < (int)n; i++)
                        {
                            Component c = of[i];
                            for (uint y = 0; y < c.V; y++)
                            {
                                for (uint x = 0; x < c.H; x++)
                                    DecodeBlock(ref b, c, ref scan, c.Block(row * c.V + y, col * c.H + x));
                            }
                        }
                    }
                    if (b.PastEnd)
                        throw new InvalidDataException("the data of one of its scans ends too early");
                }
                b.Align();
                if (mcu == total)
                {
                    while (!(ReadByte(bytes, b.At) == 0xff && ReadByte(bytes, b.At + 1) != 0))
                        b.At++;
                }
                uint marker = ReadBe16(bytes, b.At);
                if (marker < 0xff00)
                    throw new InvalidDataException("a marker is missing from its data");
                if (marker is < 0xffd0 or > 0xffd7)
                    break;
                b.At += 2;
            }
            return b.At;
        }

        public void Read(ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 4 || bytes[0] != 0xff || bytes[1] != 0xd8)
                throw new InvalidDataException("it is neither a PNG nor a JPEG");

            bool recovered = false;
            int at = 2;
            for (; ; )
            {
                uint marker = ReadBe16(bytes, at);
                at += 2;
                if (marker == 0xffd9)
                    return;
                if (marker == 0xff00)
                    continue;
                if (marker == 0xffff)
                {
                    at--;
                    continue;
                }
                switch (marker)
                {
                    case 0xffda:
                        at = ReadScan(bytes, at);
                        continue;
                    case 0xffc0:
                    case 0xffc1:
                    case 0xffc2:
                    {
                        _progressive = marker == 0xffc2;
                        int end = SegmentEnd(bytes, at);
                        ReadFrame(bytes, at + 2, end);
                        at = end;
                        continue;
                    }
                    case 0xffc4:
                    {
                        int end = SegmentEnd(bytes, at);
                        ReadHuffman(bytes, at + 2, end);
                        at = end;
                        continue;
                    }
                    case 0xffdb:
                    {
                        int end = SegmentEnd(bytes, at);
                        ReadTables(bytes, at + 2, end);
                        at = end;
                        continue;
                    }
                    case 0xffdd:
                    {
                        int end = SegmentEnd(bytes, at);
                        if (end - at < 4)
                            throw new InvalidDataException("it ends inside its restart interval");
                        _restart = ReadBe16(bytes, at + 2);
                        at = end;
                        continue;
                    }
                    case 0xffe0:
                    {
                        int end = SegmentEnd(bytes, at);
                        if (end - at >= 16 && bytes.Slice(at + 2, 5).SequenceEqual("JFIF\0"u8))
                            _jfif = true;
                        at = end;
                        continue;
                    }
                    case 0xffee:
                    {
                        int end = SegmentEnd(bytes, at);
                        if (end - at >= 14 && bytes.Slice(at + 2, 5).SequenceEqual("Adobe"u8))
                        {
                            Adobe = true;
                            _adobeTransform = bytes[at + 13] != 0;
                        }
                        at = end;
                        continue;
                    }
                }

                if (marker is (>= 0xffe0 and <= 0xffef) or 0xfffe or 0xffdc)
                {
                    at = SegmentEnd(bytes, at);
                    continue;
                }
                if (at >= 3 && bytes[at - 3] == 0xff && bytes[at - 2] is >= 0xc0 and <= 0xfe)
                {
                    at -= 3;
                    continue;
                }
                if (marker is 0xe0 or 0xe1 && !recovered)
                {
                    recovered = true;
                    int end = SegmentEnd(bytes, at);
                    if (ReadByte(bytes, end) == 0xff)
                    {
                        at = end;
                        continue;
                    }
                }
                throw new InvalidDataException($"it has the unknown JPEG marker {marker}");
            }
        }

        public void Dispose()
        {
            for (int i = 0; i < Components.Length; i++)
            {
                Components[i].ReturnCoefficients();
                Components[i].ReturnPixels();
            }
        }

        public void DecodeSamples(Component c)
        {
            if (c.Table > 15 || !_hasTable[c.Table])
                throw new InvalidDataException($"it lacks the quantization table {c.Table}");
            int stride = (int)(c.Across * 8);
            ulong pixelCount = (ulong)stride * c.Down * 8ul;
            if (pixelCount > (ulong)Array.MaxLength)
                throw new InvalidDataException("it needs more memory than there is");
            c.Pixels = ArrayPool<byte>.Shared.Rent((int)pixelCount);
            int[] table = _tables[c.Table];
            int down = (int)c.Down;
            int across = (int)c.Across;
            if ((long)down * across >= 64)
            {
                ImporterParallel.For(0, down, y =>
                {
                    int rowOffset = y * 8 * stride;
                    for (uint x = 0; x < (uint)across; x++)
                        InverseDct(c.Block((uint)y, x), table, c.Pixels.AsSpan(rowOffset + (int)(x * 8)), stride);
                });
            }
            else
            {
                for (uint y = 0; y < c.Down; y++)
                {
                    int rowOffset = (int)(y * 8) * stride;
                    for (uint x = 0; x < c.Across; x++)
                        InverseDct(c.Block(y, x), table, c.Pixels.AsSpan(rowOffset + (int)(x * 8)), stride);
                }
            }
            c.ReturnCoefficients();
        }

        private bool IsRgb()
        {
            if (_jfif)
                return false;
            if (Adobe)
                return !_adobeTransform;
            return Components[0].Id == 'R' && Components[1].Id == 'G' && Components[2].Id == 'B';
        }

        public void ToRgba(byte[] output)
        {
            int count = (int)Count;
            int width = (int)Width;
            int height = (int)Height;
            bool rgb = count == 3 && IsRgb();

            double[] scaleY = new double[count];
            int[][] columns = new int[count][];
            try
            {
                for (int i = 0; i < count; i++)
                {
                    double sx = (double)Components[i].H / _maxH;
                    scaleY[i] = (double)Components[i].V / _maxV;
                    int[] col = ArrayPool<int>.Shared.Rent(width);
                    for (int x = 0; x < width; x++)
                        col[x] = (int)(uint)(x * sx);
                    columns[i] = col;
                }

                bool ycbcr444 = count == 3 && !rgb &&
                    Components[0].H == _maxH && Components[1].H == _maxH && Components[2].H == _maxH;
                bool ycbcrHalfChromaX = count == 3 && !rgb &&
                    Components[0].H == _maxH && Components[1].H * 2 == _maxH && Components[2].H * 2 == _maxH;

                void ConvertRow(int y)
                {
                    int outPos = y * width * 4;
                    if (count == 1)
                    {
                        Component c0 = Components[0];
                        int line0 = (int)(uint)(y * scaleY[0]) * (int)(c0.Across * 8);
                        byte[] p0 = c0.Pixels;
                        int[] col0 = columns[0];
                        for (int x = 0; x < width; x++, outPos += 4)
                        {
                            byte g = p0[line0 + col0[x]];
                            output[outPos] = g;
                            output[outPos + 1] = g;
                            output[outPos + 2] = g;
                            output[outPos + 3] = 255;
                        }
                    }
                    else if (rgb)
                    {
                        Component c0 = Components[0], c1 = Components[1], c2 = Components[2];
                        int l0 = (int)(uint)(y * scaleY[0]) * (int)(c0.Across * 8);
                        int l1 = (int)(uint)(y * scaleY[1]) * (int)(c1.Across * 8);
                        int l2 = (int)(uint)(y * scaleY[2]) * (int)(c2.Across * 8);
                        byte[] p0 = c0.Pixels, p1 = c1.Pixels, p2 = c2.Pixels;
                        int[] col0 = columns[0], col1 = columns[1], col2 = columns[2];
                        for (int x = 0; x < width; x++, outPos += 4)
                        {
                            output[outPos] = p0[l0 + col0[x]];
                            output[outPos + 1] = p1[l1 + col1[x]];
                            output[outPos + 2] = p2[l2 + col2[x]];
                            output[outPos + 3] = 255;
                        }
                    }
                    else if (count == 3)
                    {
                        Component c0 = Components[0], c1 = Components[1], c2 = Components[2];
                        int l0 = (int)(uint)(y * scaleY[0]) * (int)(c0.Across * 8);
                        int l1 = (int)(uint)(y * scaleY[1]) * (int)(c1.Across * 8);
                        int l2 = (int)(uint)(y * scaleY[2]) * (int)(c2.Across * 8);
                        byte[] p0 = c0.Pixels, p1 = c1.Pixels, p2 = c2.Pixels;
                        int x = 0;
                        if (Vector128.IsHardwareAccelerated && BitConverter.IsLittleEndian && width >= 4 && (ycbcr444 || ycbcrHalfChromaX))
                        {
                            ref byte dstRef = ref MemoryMarshal.GetArrayDataReference(output);
                            int limit = width - 3;
                            if (ycbcr444)
                            {
                                for (; x < limit; x += 4, outPos += 16)
                                {
                                    int i0 = l0 + x, i1 = l1 + x, i2 = l2 + x;
                                    var vy = Vector128.Create((int)p0[i0], p0[i0 + 1], p0[i0 + 2], p0[i0 + 3]);
                                    var vcb = Vector128.Create((int)p1[i1], p1[i1 + 1], p1[i1 + 2], p1[i1 + 3]);
                                    var vcr = Vector128.Create((int)p2[i2], p2[i2 + 1], p2[i2 + 2], p2[i2 + 3]);
                                    YCbCrToRgba4(vy, vcb, vcr).AsByte().StoreUnsafe(ref dstRef, (nuint)outPos);
                                }
                            }
                            else
                            {
                                for (; x < limit; x += 4, outPos += 16)
                                {
                                    int i0 = l0 + x, cx = x >> 1;
                                    int cb0 = p1[l1 + cx], cb1 = p1[l1 + cx + 1];
                                    int cr0 = p2[l2 + cx], cr1 = p2[l2 + cx + 1];
                                    var vy = Vector128.Create((int)p0[i0], p0[i0 + 1], p0[i0 + 2], p0[i0 + 3]);
                                    var vcb = Vector128.Create(cb0, cb0, cb1, cb1);
                                    var vcr = Vector128.Create(cr0, cr0, cr1, cr1);
                                    YCbCrToRgba4(vy, vcb, vcr).AsByte().StoreUnsafe(ref dstRef, (nuint)outPos);
                                }
                            }
                        }
                        int[] col0 = columns[0], col1 = columns[1], col2 = columns[2];
                        for (; x < width; x++, outPos += 4)
                        {
                            int luma = p0[l0 + col0[x]];
                            int dcb = p1[l1 + col1[x]] - 128;
                            int dcr = p2[l2 + col2[x]] - 128;
                            output[outPos] = (byte)ClampByte(luma + YCbCrRedDelta(dcr));
                            output[outPos + 1] = (byte)ClampByte(luma + YCbCrGreenDelta(dcb, dcr));
                            output[outPos + 2] = (byte)ClampByte(luma + YCbCrBlueDelta(dcb));
                            output[outPos + 3] = 255;
                        }
                    }
                    else
                    {
                        Component c0 = Components[0], c1 = Components[1], c2 = Components[2], c3 = Components[3];
                        int l0 = (int)(uint)(y * scaleY[0]) * (int)(c0.Across * 8);
                        int l1 = (int)(uint)(y * scaleY[1]) * (int)(c1.Across * 8);
                        int l2 = (int)(uint)(y * scaleY[2]) * (int)(c2.Across * 8);
                        int l3 = (int)(uint)(y * scaleY[3]) * (int)(c3.Across * 8);
                        byte[] p0 = c0.Pixels, p1 = c1.Pixels, p2 = c2.Pixels, p3 = c3.Pixels;
                        int[] col0 = columns[0], col1 = columns[1], col2 = columns[2], col3 = columns[3];
                        for (int x = 0; x < width; x++, outPos += 4)
                        {
                            byte s0 = p0[l0 + col0[x]];
                            byte s1 = p1[l1 + col1[x]];
                            byte s2 = p2[l2 + col2[x]];
                            byte ink3 = (byte)(255 - p3[l3 + col3[x]]);
                            byte ink0, ink1, ink2;
                            if (_adobeTransform)
                            {
                                double luma = s0;
                                double cb = s1 - 128.0;
                                double cr = s2 - 128.0;
                                ink0 = (byte)(255.0 - (255.0 - ClampByte(luma + 1.402 * cr)));
                                ink1 = (byte)(255.0 - (255.0 - ClampByte(luma - 0.3441363 * cb - 0.71413636 * cr)));
                                ink2 = (byte)(255.0 - (255.0 - ClampByte(luma + 1.772 * cb)));
                            }
                            else
                            {
                                ink0 = (byte)(255 - s0);
                                ink1 = (byte)(255 - s1);
                                ink2 = (byte)(255 - s2);
                            }
                            double kScale = 1.0 - ink3 / 255.0;
                            output[outPos] = (byte)(255.0 - ClampByte(ink0 * kScale + ink3));
                            output[outPos + 1] = (byte)(255.0 - ClampByte(ink1 * kScale + ink3));
                            output[outPos + 2] = (byte)(255.0 - ClampByte(ink2 * kScale + ink3));
                            output[outPos + 3] = 255;
                        }
                    }
                }

                if (height >= 64)
                    ImporterParallel.For(0, height, ConvertRow);
                else
                    for (int y = 0; y < height; y++)
                        ConvertRow(y);
            }
            finally
            {
                for (int i = 0; i < count; i++)
                {
                    if (columns[i] is int[] col)
                        ArrayPool<int>.Shared.Return(col);
                }
            }
        }
    }
}
