using System.Text.Json;

namespace Icicle.Text;

/// <summary>Metadata entry from the embedded <c>fonts.json</c> manifest.</summary>
public sealed record BundledFontEntry(
    string File,
    string Family,
    string Version,
    string Sha256,
    int Bytes,
    IReadOnlyDictionary<string, FontAxisRange> Axes,
    Hinting Hinting,
    string License);

/// <summary>Access to the four bundled TrueType fonts and their <c>fonts.json</c> manifest.</summary>
public static class BundledFonts
{
    private static Func<string, byte[]?>? _provider;

    public static IReadOnlyList<string> FontFileNames { get; } =
    [
        "Inter.ttf",
        "JetBrainsMono.ttf",
        "NotoSansSC-GB2312.ttf",
        "icicle-icons.ttf",
    ];

    /// <summary>Registers an embedded font asset provider (for example, <c>Icicle.Text.Fonts.BuiltInFonts.Register()</c>).</summary>
    public static void RegisterProvider(Func<string, byte[]?>? provider) =>
        Volatile.Write(ref _provider, provider);

    /// <summary>Reads a bundled font asset from the registered font provider, falling back to disk paths.</summary>
    public static byte[] ReadBytes(string fileName)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);

        if (Volatile.Read(ref _provider)?.Invoke(fileName) is { } provided)
            return provided;

        var diskPath = ResolveFallbackPath(fileName);
        if (diskPath is not null)
            return File.ReadAllBytes(diskPath);

        throw new FileNotFoundException(
            $"Bundled font asset '{fileName}' was not found. Reference Icicle.Text.Fonts and call BuiltInFonts.Register(), or place the font under Fonts/.",
            fileName);
    }

    /// <summary>Parses the bundled <c>fonts.json</c> manifest using <see cref="JsonDocument"/> (AOT/trim-safe).</summary>
    public static IReadOnlyList<BundledFontEntry> ReadManifest()
    {
        var jsonBytes = ReadBytes("fonts.json");
        using var doc = JsonDocument.Parse(jsonBytes);
        var fontsArray = doc.RootElement.GetProperty("fonts");
        var entries = new List<BundledFontEntry>(fontsArray.GetArrayLength());

        foreach (var item in fontsArray.EnumerateArray())
        {
            var file = item.GetProperty("file").GetString() ?? string.Empty;
            var family = item.GetProperty("family").GetString() ?? string.Empty;
            var version = item.GetProperty("version").GetString() ?? string.Empty;
            var sha256 = item.GetProperty("sha256").GetString() ?? string.Empty;
            var bytes = item.GetProperty("bytes").GetInt32();
            var license = item.GetProperty("license").GetString() ?? string.Empty;
            var hintingText = item.GetProperty("hinting").GetString();
            var hinting = string.Equals(hintingText, "none", StringComparison.Ordinal)
                ? Hinting.None
                : Hinting.Light;

            var axes = new Dictionary<string, FontAxisRange>(StringComparer.Ordinal);
            if (item.TryGetProperty("axes", out var axesObj) && axesObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in axesObj.EnumerateObject())
                {
                    var min = prop.Value.GetProperty("min").GetDouble();
                    var def = prop.Value.GetProperty("default").GetDouble();
                    var max = prop.Value.GetProperty("max").GetDouble();
                    axes[prop.Name] = new FontAxisRange(min, def, max);
                }
            }

            entries.Add(new BundledFontEntry(file, family, version, sha256, bytes, axes, hinting, license));
        }

        return entries;
    }

    private static string? ResolveFallbackPath(string fileName)
    {
        var baseDir = AppContext.BaseDirectory;
        if (string.IsNullOrEmpty(baseDir))
            return null;

        var besideExe = Path.Combine(baseDir, "Fonts", fileName);
        if (File.Exists(besideExe))
            return besideExe;

        var dir = new DirectoryInfo(baseDir);
        for (var i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Src", "Icicle.Text.Fonts", "Fonts", fileName);
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}
