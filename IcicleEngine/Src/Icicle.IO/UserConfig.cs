using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.IO;

/// <summary>OS-specific user configuration paths and preferred system language tags.</summary>
public static class UserConfigPaths
{
    /// <summary>
    /// Resolves the user's Icicle config directory: <c>ICICLE_CONFIG_DIR</c> when set and non-empty,
    /// otherwise <c>icicle</c> under the platform config directory (<c>$XDG_CONFIG_HOME</c> or
    /// <c>~/.config</c> on Linux, <c>%APPDATA%</c> on Windows, <c>~/Library/Application Support</c> on macOS).
    /// </summary>
    public static string UserConfigDir(
        IReadOnlyDictionary<string, string?>? env = null,
        OSPlatform? platform = null,
        string? home = null)
    {
        var overrideDir = GetEnv(env, "ICICLE_CONFIG_DIR");
        if (!string.IsNullOrEmpty(overrideDir))
            return overrideDir;

        var userHome = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var os = platform ?? CurrentPlatform();

        if (os == OSPlatform.Windows)
        {
            var appData = GetEnv(env, "APPDATA");
            var baseDir = appData ?? Path.Combine(userHome, "AppData", "Roaming");
            return Path.Combine(baseDir, "icicle");
        }

        if (os == OSPlatform.OSX)
            return Path.Combine(userHome, "Library", "Application Support", "icicle");

        var xdg = GetEnv(env, "XDG_CONFIG_HOME");
        var linuxBase = !string.IsNullOrEmpty(xdg) ? xdg : Path.Combine(userHome, ".config");
        return Path.Combine(linuxBase, "icicle");
    }

    /// <summary>Returns <c>&lt;configDir&gt;/editor/themes</c>.</summary>
    public static string UserThemesDir(string configDir)
    {
        ArgumentException.ThrowIfNullOrEmpty(configDir);
        return Path.Combine(configDir, "editor", "themes");
    }

    /// <summary>
    /// Returns system languages as BCP-47-like tags, most preferred first: <c>LANGUAGE</c>
    /// (colon-separated), <c>LC_ALL</c>, <c>LC_MESSAGES</c>, and <c>LANG</c> stripped of encoding
    /// (<c>.UTF-8</c>) and modifier (<c>@...</c>) suffixes with <c>C</c>/<c>POSIX</c> excluded,
    /// followed by <see cref="CultureInfo.CurrentUICulture"/>.
    /// </summary>
    public static IReadOnlyList<string> SystemLanguages(
        IReadOnlyDictionary<string, string?>? env = null,
        CultureInfo? uiCulture = null)
    {
        var tags = new List<string>();
        var language = GetEnv(env, "LANGUAGE");
        if (!string.IsNullOrEmpty(language))
        {
            foreach (var part in language.Split(':'))
                TryAddTag(tags, part);
        }

        TryAddTag(tags, GetEnv(env, "LC_ALL"));
        TryAddTag(tags, GetEnv(env, "LC_MESSAGES"));
        TryAddTag(tags, GetEnv(env, "LANG"));

        var runtimeLocale = (uiCulture ?? CultureInfo.CurrentUICulture).Name;
        if (!string.IsNullOrEmpty(runtimeLocale))
            tags.Add(runtimeLocale);

        return tags;
    }

    private static void TryAddTag(List<string> tags, string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return;

        var cut = raw.IndexOfAny(['.', '@']);
        var trimmed = cut >= 0 ? raw[..cut] : raw;
        var tag = trimmed.Replace('_', '-');
        if (tag.Length == 0 ||
            string.Equals(tag, "C", StringComparison.Ordinal) ||
            string.Equals(tag, "POSIX", StringComparison.Ordinal))
        {
            return;
        }

        tags.Add(tag);
    }

    private static string? GetEnv(IReadOnlyDictionary<string, string?>? env, string name) =>
        env is null
            ? Environment.GetEnvironmentVariable(name)
            : env.TryGetValue(name, out var value) ? value : null;

    private static OSPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows()) return OSPlatform.Windows;
        if (OperatingSystem.IsMacOS()) return OSPlatform.OSX;
        return OSPlatform.Linux;
    }
}

/// <summary>Editor preference TOML files under <c>&lt;configDir&gt;/editor/</c>.</summary>
public enum PreferenceFile
{
    Settings,
    Keymap,
    History,
    Layouts,
    Recent,
}

/// <summary>A user Theme file under <c>&lt;configDir&gt;/editor/themes/</c>.</summary>
public sealed record UserThemeFileText(string Id, string Path, string Text);

/// <summary>
/// Serialized atomic TOML preference store and theme file store with corrupt-file protection,
/// echo-suppressing text cache, and 100 ms debounced filesystem watching.
/// </summary>
public sealed class UserPreferenceStore
{
    private const int WatchDebounceMs = 100;

    private static readonly PreferenceFile[] WatchedFiles =
    [
        PreferenceFile.Settings,
        PreferenceFile.Keymap,
        PreferenceFile.Layouts,
    ];

    private readonly Lock _queueSync = new();
    private readonly ConcurrentDictionary<PreferenceFile, string> _known = new();
    private Task _queue = Task.CompletedTask;

    public UserPreferenceStore(string dir)
    {
        ArgumentException.ThrowIfNullOrEmpty(dir);
        ConfigDir = dir;
        EditorDir = Path.Combine(dir, "editor");
        ThemesDir = UserConfigPaths.UserThemesDir(dir);
    }

    public string ConfigDir { get; }
    public string EditorDir { get; }
    public string ThemesDir { get; }

    /// <summary>Reads <paramref name="file"/>; returns an empty object when missing and throws <see cref="TomlSyntaxError"/> when malformed.</summary>
    public async Task<JsonObject> ReadSettingsAsync(
        PreferenceFile file = PreferenceFile.Settings,
        CancellationToken cancellationToken = default)
    {
        string text;
        try
        {
            text = await File.ReadAllTextAsync(PathOf(file), Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new JsonObject();
        }
        return TomlParser.Parse(text);
    }

    /// <summary>
    /// Serializes a read-modify-write updating <c>[table].key</c> (or removing it when
    /// <paramref name="value"/> is <see langword="null"/>). Returns <see langword="false"/> without
    /// modifying disk when the existing file fails to parse as TOML.
    /// </summary>
    public Task<bool> WriteSettingAsync(
        string table,
        string key,
        JsonNode? value,
        PreferenceFile file = PreferenceFile.Settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(table);
        ArgumentException.ThrowIfNullOrEmpty(key);
        var cloned = value?.DeepClone();

        return EnqueueAsync(async () =>
        {
            var settings = await TryReadAsync(file, cancellationToken).ConfigureAwait(false);
            if (settings is null)
                return false;

            var rows = settings[table] as JsonObject ?? new JsonObject();
            if (cloned is null)
                rows.Remove(key);
            else
                rows[key] = cloned;

            settings[table] = rows;
            var text = TomlEmitter.Emit(settings);
            _known[file] = text;
            await AtomicFile.WriteWholeAsync(PathOf(file), Encoding.UTF8.GetBytes(text), cancellationToken).ConfigureAwait(false);
            return true;
        });
    }

    /// <summary>
    /// Writes <paramref name="doc"/> whole to <paramref name="file"/>, emitting top-level arrays of
    /// tables as <c>[[name]]</c> entries. Returns <see langword="false"/> if serialization or I/O fails.
    /// </summary>
    public Task<bool> WriteSettingsAsync(
        JsonObject doc,
        PreferenceFile file,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(doc);
        var snapshot = (JsonObject)doc.DeepClone();
        var props = new JsonObject();
        foreach (var (key, node) in snapshot)
        {
            if (node is JsonArray arr && arr.Count > 0 && arr.All(static item => item is JsonObject))
            {
                props[key] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "object" },
                };
            }
        }

        var schema = new JsonObject { ["properties"] = props };

        return EnqueueAsync(async () =>
        {
            try
            {
                var text = TomlEmitter.Emit(snapshot, schema);
                _known[file] = text;
                await AtomicFile.WriteWholeAsync(PathOf(file), Encoding.UTF8.GetBytes(text), cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        });
    }

    /// <summary>Lists every <c>*.toml</c> theme file under <see cref="ThemesDir"/>, sorted by filename.</summary>
    public async Task<IReadOnlyList<UserThemeFileText>> ListThemesAsync(CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(ThemesDir))
            return [];

        string[] files;
        try
        {
            files = Directory.GetFiles(ThemesDir, "*.toml", SearchOption.TopDirectoryOnly);
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        Array.Sort(files, static (a, b) => string.CompareOrdinal(Path.GetFileName(a), Path.GetFileName(b)));
        var result = new List<UserThemeFileText>(files.Length);
        foreach (var fullPath in files)
        {
            var name = Path.GetFileName(fullPath);
            if (!name.EndsWith(".toml", StringComparison.Ordinal))
                continue;
            var text = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            result.Add(new UserThemeFileText(name[..^".toml".Length], fullPath, text));
        }

        return result;
    }

    /// <summary>Atomically writes <c>themes/&lt;id&gt;.toml</c> and returns its full path.</summary>
    public async Task<string> WriteThemeAsync(string id, string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(text);
        var path = ThemeFile(id);
        await AtomicFile.WriteWholeAsync(path, Encoding.UTF8.GetBytes(text), cancellationToken).ConfigureAwait(false);
        return path;
    }

    /// <summary>Deletes <c>themes/&lt;id&gt;.toml</c> if it exists.</summary>
    public Task DeleteThemeAsync(string id, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            File.Delete(ThemeFile(id));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Already absent.
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Creates <see cref="ThemesDir"/> if needed, then invokes <paramref name="listener"/> 100 ms after
    /// the last external change to <c>settings.toml</c>, <c>keymap.toml</c>, <c>layouts.toml</c>, or
    /// any <c>themes/*.toml</c> file, suppressing echoes of the store's own preference writes.
    /// Throws an <see cref="IOException"/> wrapping the watcher creation failure (such as exhausted OS inotify
    /// instances or an unreadable folder) instead of leaving a folder unwatched.
    /// </summary>
    public IDisposable Watch(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        Directory.CreateDirectory(ThemesDir);
        return new WatchSubscription(this, listener);
    }

    private string PathOf(PreferenceFile file) => Path.Combine(EditorDir, FileNameOf(file));

    private string ThemeFile(string id) => Path.Combine(ThemesDir, $"{id}.toml");

    private static string FileNameOf(PreferenceFile file) => file switch
    {
        PreferenceFile.Settings => "settings.toml",
        PreferenceFile.Keymap => "keymap.toml",
        PreferenceFile.History => "history.toml",
        PreferenceFile.Layouts => "layouts.toml",
        PreferenceFile.Recent => "recent.toml",
        _ => throw new ArgumentOutOfRangeException(nameof(file), file, "Unknown preference file."),
    };

    private async Task<JsonObject?> TryReadAsync(PreferenceFile file, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadSettingsAsync(file, cancellationToken).ConfigureAwait(false);
        }
        catch (TomlSyntaxError)
        {
            return null;
        }
    }

    private Task<bool> EnqueueAsync(Func<Task<bool>> work)
    {
        lock (_queueSync)
        {
            var run = RunAfterAsync(_queue, work);
            _queue = SwallowAsync(run);
            return run;
        }
    }

    private static async Task<bool> RunAfterAsync(Task previous, Func<Task<bool>> work)
    {
        await previous.ConfigureAwait(false);
        return await work().ConfigureAwait(false);
    }

    private static async Task SwallowAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Keep subsequent queued writes unblocked.
        }
    }

    private sealed class WatchSubscription : IDisposable
    {
        private readonly UserPreferenceStore _store;
        private readonly Action _listener;
        private readonly Lock _sync = new();
        private readonly Timer _timer;
        private readonly List<FileSystemWatcher> _watchers = new(2);
        private bool _themesDirty;
        private bool _disposed;

        public WatchSubscription(UserPreferenceStore store, Action listener)
        {
            _store = store;
            _listener = listener;
            _timer = new Timer(OnTimer, null, Timeout.Infinite, Timeout.Infinite);

            try
            {
                AddWatcher(store.EditorDir, IsWatchedPreferenceName, isTheme: false);
                AddWatcher(store.ThemesDir, IsWatchedThemeName, isTheme: true);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void AddWatcher(string dir, Func<string?, bool> filter, bool isTheme)
        {
            var watcher = new FileSystemWatcher(dir)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            };
            _watchers.Add(watcher);
            watcher.Changed += (_, e) => { if (filter(e.Name)) Schedule(isTheme); };
            watcher.Created += (_, e) => { if (filter(e.Name)) Schedule(isTheme); };
            watcher.Deleted += (_, e) => { if (filter(e.Name)) Schedule(isTheme); };
            watcher.Renamed += (_, e) => { if (filter(e.Name) || filter(e.OldName)) Schedule(isTheme); };

            // A folder that cannot be watched is reported through Error while EnableRaisingEvents runs, not thrown.
            Exception? failure = null;
            ErrorEventHandler capture = (_, e) => failure ??= e.GetException();
            watcher.Error += capture;
            watcher.EnableRaisingEvents = true;
            watcher.Error -= capture;
            // Error reports any exception type (Win32Exception, InternalBufferOverflowException); callers catch one.
            if (failure is not null)
                throw new IOException($"Cannot watch folder \"{dir}\": {failure.Message}", failure);
        }

        private void Schedule(bool isTheme)
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _themesDirty |= isTheme;
                _timer.Change(WatchDebounceMs, Timeout.Infinite);
            }
        }

        private void OnTimer(object? state)
        {
            bool edited;
            lock (_sync)
            {
                if (_disposed)
                    return;
                edited = _themesDirty;
                _themesDirty = false;
            }

            // Runs in the write queue so a store write cannot land between reading a file and recording it as known.
            edited |= _store.EnqueueAsync(() => Task.Run(ReadChangedFiles)).GetAwaiter().GetResult();

            bool shouldNotify;
            lock (_sync)
            {
                shouldNotify = edited && !_disposed;
            }

            if (shouldNotify)
                _listener();
        }

        private bool ReadChangedFiles()
        {
            var changed = false;
            foreach (var file in WatchedFiles)
            {
                var text = ReadTextOrEmpty(_store.PathOf(file));
                var previous = _store._known.GetValueOrDefault(file, string.Empty);
                if (!string.Equals(text, previous, StringComparison.Ordinal))
                    changed = true;
                _store._known[file] = text;
            }
            return changed;
        }

        private static string ReadTextOrEmpty(string path)
        {
            try
            {
                return File.ReadAllText(path, Encoding.UTF8);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool IsWatchedPreferenceName(string? name) =>
            name is null ||
            string.Equals(name, "settings.toml", StringComparison.Ordinal) ||
            string.Equals(name, "keymap.toml", StringComparison.Ordinal) ||
            string.Equals(name, "layouts.toml", StringComparison.Ordinal);

        private static bool IsWatchedThemeName(string? name) =>
            name is null ||
            (name.EndsWith(".toml", StringComparison.Ordinal) && !AtomicFile.IsWriteTemp(name));

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _timer.Dispose();
            }

            foreach (var watcher in _watchers)
            {
                try
                {
                    watcher.EnableRaisingEvents = false;
                    watcher.Dispose();
                }
                catch
                {
                    // Ignore disposal errors from OS watchers.
                }
            }
            _watchers.Clear();
        }
    }
}
