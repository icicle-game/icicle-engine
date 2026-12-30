using System;
using Icicle.Gpu;

// Periodic height fields. R carries large patches, GB carry the ripple slope and A carries grit.
internal static class Weathering
{
    private const int Size = 1024;

    internal static void Upload(IGpuDevice device, IGpuTexture texture)
    {
        var random = new Random(37155);
        var lattice = new byte[Size * Size];
        random.NextBytes(lattice);
        var stone = new float[lattice.Length];
        var sea = new float[lattice.Length];
        float weight = 1;
        for (int n = 8; n <= Size; n *= 2)
        {
            int step = Size / n;
            for (int y = 0; y < Size; y++)
            {
                int v = y / step, a = v * Size, b = (v + 1) % n * Size;
                float fy = Fade((y % step) / (float)step);
                for (int x = 0; x < Size; x++)
                {
                    int u = x / step, k = (u + 1) % n;
                    float fx = Fade((x % step) / (float)step);
                    float r = float.Lerp(float.Lerp(lattice[a + u], lattice[a + k], fx),
                        float.Lerp(lattice[b + u], lattice[b + k], fx), fy) / 255f - .5f;
                    stone[y * Size + x] += r * weight;
                    if (n <= 256) sea[y * Size + x] += r * (32f / n);
                }
            }
            weight *= .78f;
        }

        var pixels = new byte[lattice.Length * 4];
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                int i = y * Size + x;
                float dx = sea[y * Size + (x + 1) % Size] - sea[y * Size + (x + Size - 1) % Size];
                float dy = sea[(y + 1) % Size * Size + x] - sea[(y + Size - 1) % Size * Size + x];
                pixels[4 * i] = Encode(stone[i] * .62f);
                pixels[4 * i + 1] = Encode(dx * 2.8f);
                pixels[4 * i + 2] = Encode(dy * 2.8f);
                pixels[4 * i + 3] = lattice[i];
            }
        }
        Mips(device,texture,pixels);
    }

    internal static void Mips(IGpuDevice device, IGpuTexture texture, byte[] pixels)
    {
        for (int side = Size, level = 0; side >= 1; side /= 2, level++)
        {
            device.Queue.WriteTexture(new() { Texture = texture, MipLevel = (uint)level },
                pixels.AsSpan(0, side * side * 4), new() { BytesPerRow = (uint)side * 4 }, new((uint)side, (uint)side));
            for (int y = 0; y < side / 2; y++)
            for (int x = 0; x < side / 2; x++)
            for (int c = 0; c < 4; c++)
            {
                int i = (2 * y * side + 2 * x) * 4 + c;
                int j = i + side * 4;
                pixels[(y * side / 2 + x) * 4 + c] = (byte)((pixels[i] + pixels[i + 4] + pixels[j] + pixels[j + 4] + 2) / 4);
            }
        }
    }

    private static float Fade(float x) => x * x * (3 - 2 * x);
    private static byte Encode(float f) => (byte)Math.Clamp((int)((.5f + f) * 255), 0, 255);
}
