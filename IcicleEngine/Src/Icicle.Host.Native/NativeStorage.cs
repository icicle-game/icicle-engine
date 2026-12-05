using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.IO;

namespace Icicle.Host.Native;

/// <summary>Atomic disk-backed <see cref="IHostStorage"/> writing base64url <c>&lt;key&gt;.json</c> files.</summary>
public sealed partial class NativeStorage : IHostStorage
{
    private readonly string _root;

    public NativeStorage(string? directory = null, string appName = "icicle")
    {
        _root = Path.GetFullPath(directory ?? DefaultStorageDir(appName));
    }

    public string Backend => "native-fs";
    public string Root => _root;

    [GeneratedRegex(@"[^a-zA-Z0-9._-]")]
    private static partial Regex UnsafeAppNameChars();

    public static string DefaultStorageDir(
        string appName = "icicle",
        IReadOnlyDictionary<string, string?>? env = null,
        OSPlatform? platform = null,
        string? home = null)
    {
        var safe = UnsafeAppNameChars().Replace(appName, "_");
        if (string.IsNullOrEmpty(safe)) safe = "icicle";

        var userHome = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var os = platform ?? CurrentPlatform();

        if (os == OSPlatform.Windows)
        {
            var appData = GetEnv(env, "APPDATA");
            var baseDir = !string.IsNullOrEmpty(appData) ? appData : Path.Combine(userHome, "AppData", "Roaming");
            return Path.Combine(baseDir, "icicle", safe);
        }

        if (os == OSPlatform.OSX)
            return Path.Combine(userHome, "Library", "Application Support", "icicle", safe);

        var xdg = GetEnv(env, "XDG_DATA_HOME");
        var linuxBase = !string.IsNullOrEmpty(xdg) ? xdg : Path.Combine(userHome, ".local", "share");
        return Path.Combine(linuxBase, "icicle", safe);
    }

    public async ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        try
        {
            return await File.ReadAllTextAsync(PathOf(key), Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public async ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        Directory.CreateDirectory(_root);
        await AtomicFile.WriteWholeAsync(PathOf(key), Encoding.UTF8.GetBytes(value), cancellationToken).ConfigureAwait(false);
    }

    public ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        var file = PathOf(key);
        try
        {
            if (File.Exists(file))
                File.Delete(file);
        }
        catch (DirectoryNotFoundException)
        {
            // Already absent.
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(_root))
            return ValueTask.FromResult<IReadOnlyList<string>>([]);

        var keys = new List<string>();
        foreach (var file in Directory.EnumerateFiles(_root, "*.json"))
        {
            var decoded = DecodeFileName(Path.GetFileName(file));
            if (decoded is not null && decoded.StartsWith(prefix, StringComparison.Ordinal))
                keys.Add(decoded);
        }
        keys.Sort(StringComparer.Ordinal);
        return ValueTask.FromResult<IReadOnlyList<string>>(keys);
    }

    private string PathOf(string key) => Path.Combine(_root, EncodeKey(key));

    private static string EncodeKey(string key) =>
        $"{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(key))}.json";

    private static string? DecodeFileName(string fileName)
    {
        if (!fileName.EndsWith(".json", StringComparison.Ordinal))
            return null;
        try
        {
            var bytes = Base64Url.DecodeFromChars(fileName.AsSpan(0, fileName.Length - 5));
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static string? GetEnv(IReadOnlyDictionary<string, string?>? env, string name) =>
        env is not null
            ? (env.TryGetValue(name, out var val) ? val : null)
            : Environment.GetEnvironmentVariable(name);

    private static OSPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows()) return OSPlatform.Windows;
        if (OperatingSystem.IsMacOS()) return OSPlatform.OSX;
        return OSPlatform.Linux;
    }
}
