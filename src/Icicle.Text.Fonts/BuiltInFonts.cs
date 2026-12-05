namespace Icicle.Text.Fonts;

/// <summary>Provides and registers the embedded default TrueType fonts and <c>fonts.json</c> manifest.</summary>
public static class BuiltInFonts
{
    private const string ResourcePrefix = "Icicle.Text.Fonts.";

    /// <summary>Registers this assembly's embedded font resources with <see cref="BundledFonts"/>.</summary>
    public static void Register() => BundledFonts.RegisterProvider(TryReadEmbedded);

    /// <summary>Reads an embedded font asset or <c>fonts.json</c>, returning <see langword="null"/> when absent.</summary>
    public static byte[]? TryReadEmbedded(string fileName)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        using var stream = typeof(BuiltInFonts).Assembly.GetManifestResourceStream(ResourcePrefix + fileName);
        if (stream is null)
            return null;
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }
}
