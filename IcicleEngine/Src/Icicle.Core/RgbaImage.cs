namespace Icicle.Core;

/// <summary>8-bit straight-alpha RGBA pixels, row by row from the top (<c>Width * Height * 4</c> bytes).</summary>
public sealed record RgbaImage(int Width, int Height, byte[] Pixels);
