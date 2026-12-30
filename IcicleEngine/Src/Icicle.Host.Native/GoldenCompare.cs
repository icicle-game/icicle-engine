using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>Pixel and image ratio tolerance for golden image comparisons.</summary>
public sealed record ImageTolerance(
    double Threshold = 2.0 / 255.0,
    double Ratio = 0.005);

/// <summary>Pixel-by-pixel comparison outcome with a faded-grey/red diff image.</summary>
public sealed record ImageComparison(
    bool Match,
    double DiffRatio,
    double MaxDelta,
    RgbaImage Diff);

public enum GoldenStatus
{
    Match,
    Mismatch,
    Missing,
    Updated,
}

public sealed record GoldenResult(
    GoldenStatus Status,
    double DiffRatio,
    double MaxDelta,
    string? ActualPath = null,
    string? DiffPath = null)
{
    public string StatusWireName => Status switch
    {
        GoldenStatus.Match => "match",
        GoldenStatus.Mismatch => "mismatch",
        GoldenStatus.Missing => "missing",
        GoldenStatus.Updated => "updated",
        _ => "mismatch",
    };

    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["status"] = StatusWireName,
            ["diffRatio"] = DiffRatio,
            ["maxDelta"] = MaxDelta,
        };
        if (ActualPath is not null) obj["actualPath"] = ActualPath;
        if (DiffPath is not null) obj["diffPath"] = DiffPath;
        return obj;
    }
}

/// <summary>Golden screenshot comparison with <c>ICICLE_UPDATE_GOLDEN=1</c> update mode.</summary>
public static class GoldenCompare
{
    public static ImageComparison CompareImages(
        RgbaImage actual,
        RgbaImage expected,
        ImageTolerance? tolerance = null)
    {
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(expected);
        var tol = tolerance ?? new ImageTolerance();
        var pixels = checked(actual.Width * actual.Height);
        var diff = new byte[checked(pixels * 4)];

        if (actual.Width != expected.Width || actual.Height != expected.Height)
        {
            for (var i = 0; i < diff.Length; i += 4)
            {
                diff[i] = 255;
                diff[i + 1] = 0;
                diff[i + 2] = 0;
                diff[i + 3] = 255;
            }
            return new ImageComparison(false, 1.0, 1.0, new RgbaImage(actual.Width, actual.Height, diff));
        }

        var differing = 0;
        var maxDelta = 0.0;
        for (var i = 0; i < diff.Length; i += 4)
        {
            var delta = 0;
            for (var c = 0; c < 4; c++)
            {
                var d = Math.Abs(actual.Pixels[i + c] - expected.Pixels[i + c]);
                if (d > delta) delta = d;
            }
            var norm = delta / 255.0;
            if (norm > maxDelta) maxDelta = norm;
            if (norm > tol.Threshold)
            {
                differing++;
                diff[i] = 255;
                diff[i + 1] = 0;
                diff[i + 2] = 0;
                diff[i + 3] = 255;
            }
            else
            {
                var lum = 0.299 * actual.Pixels[i] + 0.587 * actual.Pixels[i + 1] + 0.114 * actual.Pixels[i + 2];
                var faded = (byte)Math.Clamp(Math.Round(255.0 - (255.0 - lum) * 0.3), 0.0, 255.0);
                diff[i] = faded;
                diff[i + 1] = faded;
                diff[i + 2] = faded;
                diff[i + 3] = 255;
            }
        }

        var diffRatio = pixels == 0 ? 0.0 : (double)differing / pixels;
        return new ImageComparison(
            diffRatio <= tol.Ratio,
            diffRatio,
            maxDelta,
            new RgbaImage(actual.Width, actual.Height, diff));
    }

    public static async Task<GoldenResult> ExpectGoldenAsync(
        RgbaImage actual,
        string goldenPath,
        ImageTolerance? tolerance = null,
        Func<RgbaImage, RgbaImage, ImageTolerance, ImageComparison>? compare = null,
        bool? updateGolden = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentException.ThrowIfNullOrEmpty(goldenPath);
        var tol = tolerance ?? new ImageTolerance();
        var cmp = compare ?? CompareImages;
        var shouldUpdate = updateGolden ??
            string.Equals(Environment.GetEnvironmentVariable("ICICLE_UPDATE_GOLDEN"), "1", StringComparison.Ordinal);

        if (shouldUpdate)
        {
            await AtomicFile.WriteWholeAsync(goldenPath, PngCodec.Encode(actual), cancellationToken).ConfigureAwait(false);
            return new GoldenResult(GoldenStatus.Updated, 0.0, 0.0);
        }

        byte[]? bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(goldenPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            bytes = null;
        }

        if (bytes is null)
        {
            var actualPath = Beside(goldenPath, "actual");
            await AtomicFile.WriteWholeAsync(actualPath, PngCodec.Encode(actual), cancellationToken).ConfigureAwait(false);
            return new GoldenResult(GoldenStatus.Missing, 1.0, 1.0, ActualPath: actualPath);
        }

        var outcome = cmp(actual, PngCodec.Decode(bytes, verifyCrc: true), tol);
        if (outcome.Match)
            return new GoldenResult(GoldenStatus.Match, outcome.DiffRatio, outcome.MaxDelta);

        var mismatchActual = Beside(goldenPath, "actual");
        var diffPath = Beside(goldenPath, "diff");
        await AtomicFile.WriteWholeAsync(mismatchActual, PngCodec.Encode(actual), cancellationToken).ConfigureAwait(false);
        await AtomicFile.WriteWholeAsync(diffPath, PngCodec.Encode(outcome.Diff), cancellationToken).ConfigureAwait(false);
        return new GoldenResult(GoldenStatus.Mismatch, outcome.DiffRatio, outcome.MaxDelta, mismatchActual, diffPath);
    }

    private static string Beside(string goldenPath, string suffix) =>
        goldenPath.EndsWith(".png", StringComparison.Ordinal)
            ? $"{goldenPath[..^4]}.{suffix}.png"
            : $"{goldenPath}.{suffix}.png";
}
