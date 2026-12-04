namespace Icicle.Importers;

/// <summary>Decoded image stored as tightly packed RGBA8 rows from top to bottom.</summary>
public readonly record struct DecodedImage(int Width, int Height, byte[] Pixels);
