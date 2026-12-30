using System.Buffers.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>
/// Atomic disk-backed <see cref="HostStorage"/>. Keys up to 64 UTF-8 bytes map to lowercase-hex
/// <c>&lt;utf8-hex&gt;.json</c> files holding the raw value; longer keys map to <c>_&lt;sha256-hex&gt;.json</c>
/// files holding <c>&lt;key length&gt;:&lt;key&gt;&lt;value&gt;</c>. Names never differ only by case and stay short.
/// Files named by the earlier <c>&lt;base64url&gt;.json</c> encoding are not read: a lookup that would have found one,
/// and any listing that meets one, throws <see cref="InvalidDataException"/> naming it.
/// </summary>
public sealed partial class NativeStorage : HostStorage
{
    // 128 hex chars + ".json" + the 41-char atomic temp suffix stays under the 255-byte file name limit.
    private const int MaxHexKeyBytes = 64;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string _root;

    public NativeStorage(string? directory = null, string appName = "icicle")
    {
        _root = Path.GetFullPath(directory ?? DefaultStorageDir(appName));
    }

    public override string Backend => "native-fs";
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

    public override async ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var name = FileNameOf(key);
        string text;
        try
        {
            text = await File.ReadAllTextAsync(Path.Combine(_root, name), Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            var legacy = LegacyNameOf(key);
            if (DecodeHexName(legacy) is null && File.Exists(Path.Combine(_root, legacy)))
                throw LegacyFileError(legacy);
            return null;
        }
        if (!IsHashedName(name))
            return text;
        var (stored, value) = ReadHashed(text, name);
        return stored == key
            ? value
            : throw new InvalidDataException($"Storage file '{name}' holds a different key with the same SHA-256 hash.");
    }

    public override async ValueTask SetAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        Directory.CreateDirectory(_root);
        var name = FileNameOf(key);
        var content = IsHashedName(name) ? $"{key.Length.ToString(CultureInfo.InvariantCulture)}:{key}{value}" : value;
        await AtomicFile.WriteWholeAsync(Path.Combine(_root, name), Encoding.UTF8.GetBytes(content), cancellationToken).ConfigureAwait(false);
    }

    public override async ValueTask<bool> TryReplaceAsync(string key, string? expected, string value,
        string? backupKey = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_root);
        // Lock a stable sibling. The primary itself is replaced by rename during the write.
        FileStream lease;
        try
        {
            lease = new FileStream(Path.Combine(_root, FileNameOf(key) + ".lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 35)
        {
            return false; // A cooperating writer already holds the lock.
        }
        using (lease)
        {
            if (await GetAsync(key, cancellationToken).ConfigureAwait(false) != expected) return false;
            if (backupKey is not null && expected is not null)
                await SetAsync(backupKey, expected, cancellationToken).ConfigureAwait(false);
            await SetAsync(key, value, cancellationToken).ConfigureAwait(false);
            return true;
        }
    }

    public override ValueTask RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        cancellationToken.ThrowIfCancellationRequested();
        var file = Path.Combine(_root, FileNameOf(key));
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

    public override ValueTask<IReadOnlyList<string>> KeysAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Directory.Exists(_root))
            return ValueTask.FromResult<IReadOnlyList<string>>([]);

        var keys = new List<string>();
        foreach (var file in Directory.EnumerateFiles(_root, "*.json"))
        {
            var name = Path.GetFileName(file);
            string? key;
            try
            {
                key = IsHashedName(name) ? ReadHashed(File.ReadAllText(file, Encoding.UTF8), name).Key : DecodeHexName(name);
            }
            catch (FileNotFoundException)
            {
                continue; // Removed while listing.
            }
            if (key is null && IsLegacyName(name))
                throw LegacyFileError(name);
            if (key is not null && key.StartsWith(prefix, StringComparison.Ordinal))
                keys.Add(key);
        }
        keys.Sort(StringComparer.Ordinal);
        return ValueTask.FromResult<IReadOnlyList<string>>(keys);
    }

    private static string FileNameOf(string key)
    {
        var bytes = Encoding.UTF8.GetBytes(key);
        return bytes.Length <= MaxHexKeyBytes
            ? $"{Convert.ToHexStringLower(bytes)}.json"
            : $"_{Convert.ToHexStringLower(SHA256.HashData(bytes))}.json";
    }

    private static bool IsHashedName(string fileName) => fileName.StartsWith('_');

    private static string LegacyNameOf(string key) => $"{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(key))}.json";

    private static bool IsLegacyName(string fileName)
    {
        if (!fileName.EndsWith(".json", StringComparison.Ordinal))
            return false;
        try
        {
            return LegacyNameOf(Encoding.UTF8.GetString(Base64Url.DecodeFromChars(fileName.AsSpan(0, fileName.Length - 5)))) == fileName;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private InvalidDataException LegacyFileError(string fileName) => new(
        $"Storage file '{Path.Combine(_root, fileName)}' is named by the base64url key encoding of an earlier version, which this version does not read. " +
        "Migrate its value under the current encoding or remove the file.");

    /// <summary>Decodes a hex file name, ignoring any name this encoding would not produce (e.g. foreign files).</summary>
    private static string? DecodeHexName(string fileName)
    {
        if (!fileName.EndsWith(".json", StringComparison.Ordinal))
            return null;
        string key;
        try
        {
            key = StrictUtf8.GetString(Convert.FromHexString(fileName.AsSpan(0, fileName.Length - 5)));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return null;
        }
        return FileNameOf(key) == fileName ? key : null;
    }

    private static (string Key, string Value) ReadHashed(string text, string fileName)
    {
        var colon = text.IndexOf(':');
        if (colon > 0
            && int.TryParse(text.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
            && length <= text.Length - colon - 1)
        {
            var key = text.Substring(colon + 1, length);
            if (FileNameOf(key) == fileName)
                return (key, text[(colon + 1 + length)..]);
        }
        throw new InvalidDataException($"Storage file '{fileName}' does not start with the length-prefixed key whose SHA-256 hash names it.");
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
