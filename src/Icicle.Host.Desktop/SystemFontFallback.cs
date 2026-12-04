using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Text;

namespace Icicle.Host.Desktop;

public sealed record SystemFontFallbackOptions(
    OSPlatform? Platform = null,
    Func<string, Task<byte[]>>? ReadFileAsync = null,
    IReadOnlyDictionary<string, string?>? Env = null,
    Func<uint, Task<string>>? FcMatchAsync = null);

/// <summary>
/// OS font fallback: queries <c>fc-match</c> on Linux and fixed CJK/symbol candidate lists on
/// Windows and macOS, double-checking glyph coverage with <see cref="SfntInspector.SfntCovers"/>.
/// </summary>
public static class SystemFontFallback
{
    private static readonly (string File, string Name)[] WindowsCandidates =
    [
        ("msyh.ttc", "Microsoft YaHei"),
        ("msjh.ttc", "Microsoft JhengHei"),
        ("YuGothR.ttc", "Yu Gothic"),
        ("malgun.ttf", "Malgun Gothic"),
        ("seguisym.ttf", "Segoe UI Symbol"),
    ];

    private static readonly (string Path, string Name)[] MacCandidates =
    [
        ("/System/Library/Fonts/PingFang.ttc", "PingFang SC"),
        ("/System/Library/Fonts/Hiragino Sans GB.ttc", "Hiragino Sans GB"),
        ("/System/Library/Fonts/AppleSDGothicNeo.ttc", "Apple SD Gothic Neo"),
        ("/System/Library/Fonts/Apple Symbols.ttf", "Apple Symbols"),
    ];

    public static FontFallback Create(SystemFontFallbackOptions? options = null)
    {
        var opts = options ?? new SystemFontFallbackOptions();
        var platform = opts.Platform ?? CurrentPlatform();
        var readFile = opts.ReadFileAsync ?? (static path => File.ReadAllBytesAsync(path));

        async Task<HostFontFile?> TryOpenAsync(string path, string name, int index)
        {
            try
            {
                var bytes = await readFile(path).ConfigureAwait(false);
                return new HostFontFile(bytes, index, name, path);
            }
            catch
            {
                return null;
            }
        }

        if (platform == OSPlatform.Windows || platform == OSPlatform.OSX)
        {
            var list = platform == OSPlatform.Windows
                ? BuildWindowsList(opts.Env)
                : MacCandidates;

            return async codePoint =>
            {
                foreach (var (path, name) in list)
                {
                    var font = await TryOpenAsync(path, name, 0).ConfigureAwait(false);
                    if (font is null) continue;
                    var count = SfntInspector.SfntFontCount(font.Bytes);
                    for (var index = 0; index < count; index++)
                    {
                        if (SfntInspector.SfntCovers(font.Bytes, index, codePoint))
                            return font with { Index = index };
                    }
                }
                return null;
            };
        }

        var fcMatch = opts.FcMatchAsync ?? DefaultFcMatchAsync;
        return async codePoint =>
        {
            var output = await fcMatch(codePoint).ConfigureAwait(false);
            if (string.IsNullOrEmpty(output)) return null;
            var parts = output.Split('\n');
            var path = parts.Length > 0 ? parts[0].Trim() : string.Empty;
            if (path.Length == 0) return null;
            var index = parts.Length > 1 && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)
                ? idx
                : 0;
            var name = parts.Length > 2 ? parts[2].Trim() : string.Empty;
            var font = await TryOpenAsync(path, name, index).ConfigureAwait(false);
            return font is not null && SfntInspector.SfntCovers(font.Bytes, font.Index, codePoint) ? font : null;
        };
    }

    private static (string Path, string Name)[] BuildWindowsList(IReadOnlyDictionary<string, string?>? env)
    {
        var windir = env is not null
            ? (env.TryGetValue("WINDIR", out var w) && !string.IsNullOrEmpty(w) ? w : @"C:\Windows")
            : (Environment.GetEnvironmentVariable("WINDIR") is { Length: > 0 } ew ? ew : @"C:\Windows");
        var fonts = $@"{windir.TrimEnd('\\', '/')}\Fonts";
        return WindowsCandidates.Select(c => ($@"{fonts}\{c.File}", c.Name)).ToArray();
    }

    private static async Task<string> DefaultFcMatchAsync(uint codePoint)
    {
        try
        {
            var psi = new ProcessStartInfo("fc-match")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-f");
            psi.ArgumentList.Add("%{file}\n%{index}\n%{family[0]}");
            psi.ArgumentList.Add($"sans-serif:charset={codePoint:x}");
            using var proc = Process.Start(psi);
            if (proc is null) return string.Empty;
            var stdout = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
            await proc.WaitForExitAsync().ConfigureAwait(false);
            return proc.ExitCode == 0 ? stdout : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static OSPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows()) return OSPlatform.Windows;
        if (OperatingSystem.IsMacOS()) return OSPlatform.OSX;
        return OSPlatform.Linux;
    }
}
