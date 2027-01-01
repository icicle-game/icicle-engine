using System;
using System.Linq;
using Icicle.Core;
using Icicle.Render.Textures;

/// <summary>Writes the texture from which the monitors and the lamps of the machines read, a row for each machine.</summary>
internal static class Telemetry
{
    public const int Columns = 128, Steps = 121, Speed = 124, Running = 125;
    private const string Feed = "icicle.texture:tdfeed0001";

    public static void Show(AssetStore assets, ReadOnlySpan<float> rows)
    {
        if (assets.GetData<BakedTexture>(assets.Load(Feed)) is not { } shown) return;
        var pixels = new byte[shown.Levels[0].Length];
        for (int i = 0; i < rows.Length; i++)
        {
            int value = (int)MathF.Round(Math.Clamp(rows[i], 0, 1) * 65535);
            (pixels[4 * i], pixels[4 * i + 1], pixels[4 * i + 3]) = ((byte)(value >> 8), (byte)value, 255);
        }
        if (!pixels.AsSpan().SequenceEqual(shown.Levels[0])) assets.Replace(Feed, shown with { Levels = [pixels, .. shown.Levels.Skip(1)] });
    }
}
