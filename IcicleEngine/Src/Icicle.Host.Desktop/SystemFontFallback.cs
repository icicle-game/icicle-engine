using System.Collections.Concurrent;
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
/// Windows and macOS, double-checking glyph coverage with <see cref="SfntInspector.SfntCovers"/>
/// and caching loaded font bytes, face counts, and resolved codepoints per instance.
/// </summary>
public static class SystemFontFallback
{
    private sealed record CachedFont(byte[] Bytes, string Name, string Path, int FontCount);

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
        var fileCache = new ConcurrentDictionary<string, Lazy<Task<CachedFont?>>>(StringComparer.Ordinal);
        var codePointCache = new ConcurrentDictionary<uint, HostFontFile?>();

        Task<CachedFont?> GetCachedFontAsync(string path, string name)
        {
            var entry = fileCache.GetOrAdd(
                path,
                p => new Lazy<Task<CachedFont?>>(
                    async () =>
                    {
                        try
                        {
                            var bytes = await readFile(p).ConfigureAwait(false);
                            return new CachedFont(bytes, name, p, SfntInspector.SfntFontCount(bytes));
                        }
                        catch
                        {
                            return null;
                        }
                    },
                    LazyThreadSafetyMode.ExecutionAndPublication));
            return entry.Value;
        }

        if (platform == OSPlatform.Windows || platform == OSPlatform.OSX)
        {
            var list = platform == OSPlatform.Windows
                ? BuildWindowsList(opts.Env)
                : MacCandidates;

            return async codePoint =>
            {
                if (codePointCache.TryGetValue(codePoint, out var cached))
                    return cached;

                HostFontFile? resolved = null;
                foreach (var (path, name) in list)
                {
                    var font = await GetCachedFontAsync(path, name).ConfigureAwait(false);
                    if (font is null || font.FontCount <= 0) continue;
                    for (var index = 0; index < font.FontCount; index++)
                    {
                        if (SfntInspector.SfntCovers(font.Bytes, index, codePoint))
                        {
                            resolved = new HostFontFile(font.Bytes, index, font.Name, font.Path);
                            break;
                        }
                    }
                    if (resolved is not null) break;
                }

                codePointCache.TryAdd(codePoint, resolved);
                return resolved;
            };
        }

        var fcMatch = opts.FcMatchAsync ?? DefaultFcMatchAsync;
        var loadedGate = new Lock();
        var loadedFaces = new List<HostFontFile>();
        var loadedKeys = new HashSet<(string Path, int Index)>();

        return async codePoint =>
        {
            if (codePointCache.TryGetValue(codePoint, out var cached))
                return cached;

            // Fast path: reuse an already-loaded fallback font face if it covers this codepoint.
            HostFontFile[] snapshot;
            lock (loadedGate) snapshot = loadedFaces.Count == 0 ? [] : [.. loadedFaces];
            for (var i = 0; i < snapshot.Length; i++)
            {
                var face = snapshot[i];
                if (SfntInspector.SfntCovers(face.Bytes, face.Index, codePoint))
                {
                    codePointCache.TryAdd(codePoint, face);
                    return face;
                }
            }

            HostFontFile? resolved = null;
            var output = await fcMatch(codePoint).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(output))
            {
                var parts = output.Split('\n');
                var path = parts.Length > 0 ? parts[0].Trim() : string.Empty;
                if (path.Length > 0)
                {
                    var index = parts.Length > 1 && int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)
                        ? idx
                        : 0;
                    var name = parts.Length > 2 ? parts[2].Trim() : string.Empty;
                    var font = await GetCachedFontAsync(path, name).ConfigureAwait(false);
                    if (font is not null && SfntInspector.SfntCovers(font.Bytes, index, codePoint))
                    {
                        resolved = new HostFontFile(font.Bytes, index, name.Length > 0 ? name : font.Name, font.Path);
                        lock (loadedGate)
                        {
                            if (loadedKeys.Add((font.Path, index)))
                                loadedFaces.Add(resolved);
                        }
                    }
                }
            }

            codePointCache.TryAdd(codePoint, resolved);
            return resolved;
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

    private static readonly TimeSpan FcMatchTimeout = TimeSpan.FromSeconds(5);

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
            using var cts = new CancellationTokenSource(FcMatchTimeout);
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
            try
            {
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                var stdout = await stdoutTask.ConfigureAwait(false);
                await stderrTask.ConfigureAwait(false);
                return proc.ExitCode == 0 ? stdout : string.Empty;
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* Best-effort kill on timeout. */ }
                ObserveQuietly(stdoutTask);
                ObserveQuietly(stderrTask);
                return string.Empty;
            }
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void ObserveQuietly(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);

    private static OSPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows()) return OSPlatform.Windows;
        if (OperatingSystem.IsMacOS()) return OSPlatform.OSX;
        return OSPlatform.Linux;
    }
}
