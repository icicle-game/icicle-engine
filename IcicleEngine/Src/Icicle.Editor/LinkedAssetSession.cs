using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;

namespace Icicle.Editor;

/// <summary>
/// The adapter a Panel gives its <see cref="ActiveEntityFollow{TTarget}"/>: what it reads off the Active Entity.
/// </summary>
/// <param name="Components">Components whose change in the Edit App makes the target read again.</param>
/// <param name="ReadAsync">Reads the Active Entity in the App that shows it; <see langword="null"/> shows nothing. Throws when the read fails.</param>
/// <param name="Same">Whether two reads show the same thing; a <see cref="LinkedAssetSession{TTarget, TDoc, TLayout}"/> rebuilds only on a change.</param>
/// <param name="Linked">The asset path a target links to, which a <see cref="LinkedAssetSession{TTarget, TDoc, TLayout}"/> opens.</param>
public sealed record LinkedTargetReader<TTarget>(
    IReadOnlyCollection<string> Components,
    Func<AppSession, string, Task<TTarget?>> ReadAsync,
    Func<TTarget, TTarget, bool>? Same = null,
    Func<TTarget, string?>? Linked = null)
    where TTarget : class;

/// <param name="Name">Prefix of the log contexts (<c>name.follow</c>).</param>
/// <param name="Selection">The Selection to follow; <see langword="null"/> follows nothing.</param>
/// <param name="Followed">Runs after a read that is still current, with the previous and the new target.</param>
public sealed record ActiveEntityFollowOptions<TTarget>(
    string Name,
    AppSession Main,
    PlaySession? Play,
    Func<Selection<string>>? Selection,
    LinkedTargetReader<TTarget> Reader,
    Action<TTarget?, TTarget?> Followed)
    where TTarget : class;

/// <summary>
/// Keeps a Panel's target in step with the Active Entity: reads it again when the Active Entity, the Edit App's
/// undo position or Play changes, when one of the reader's components changes, or on <see cref="Refresh"/>, and
/// drops any read that answers after a newer one started. A failed read is never shown: a transient failure keeps the
/// target and reads again on the next <see cref="Frame"/>; any other failure drops the target and is reported.
/// </summary>
public sealed class ActiveEntityFollow<TTarget> where TTarget : class
{
    private readonly ActiveEntityFollowOptions<TTarget> _options;
    private string _followed = string.Empty;

    public ActiveEntityFollow(ActiveEntityFollowOptions<TTarget> options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>The last current read; <see langword="null"/> when there is no Active Entity or it shows nothing.</summary>
    public TTarget? Target { get; private set; }

    /// <summary>Changes whenever a read starts or a Project opens; work begun under an older value is stale.</summary>
    public int Generation { get; private set; }

    /// <summary>Once per frame: starts a read when what the target depends on changed.</summary>
    public void Frame()
    {
        if (_options.Selection is null) return;
        var active = _options.Selection().Active;
        var key = string.Create(
            CultureInfo.InvariantCulture,
            $"{active}|{_options.Main.Undo.Position}|{_options.Play?.Playing ?? false}");
        if (string.Equals(key, _followed, StringComparison.Ordinal)) return;
        _followed = key;
        EditorAsync.Track(FollowAsync(active), $"{_options.Name}.follow");
    }

    /// <summary>Reads the target again on the next <see cref="Frame"/>.</summary>
    public void Refresh() => _followed = string.Empty;

    /// <summary>Components of <paramref name="app"/> changed (<see langword="null"/>: any); only the Edit App's matter.</summary>
    public void Changed(AppSession app, IReadOnlySet<string>? components)
    {
        if (ReferenceEquals(app, _options.Main) && (components is null || components.Overlaps(_options.Reader.Components)))
            Refresh();
    }

    /// <summary>A Project opened: forgets the target and drops reads in flight.</summary>
    public void Opened()
    {
        Generation++;
        Target = null;
        Refresh();
    }

    private async Task FollowAsync(string? active)
    {
        var token = ++Generation;
        TTarget? next;
        try
        {
            next = active is null
                ? null
                : await _options.Reader.ReadAsync(_options.Play?.AppOf(active) ?? _options.Main, active);
        }
        catch (Exception ex)
        {
            if (token != Generation) return;
            if (AppSession.IsTransient(ex))
            {
                Refresh();
                return;
            }
            var shown = Target;
            Target = null;
            _options.Followed(shown, null);
            throw;
        }
        if (token != Generation) return;
        var previous = Target;
        Target = next;
        _options.Followed(previous, next);
    }
}

/// <param name="Name">Prefix of the log contexts (<c>name.save_places</c>).</param>
/// <param name="Kind">Asset Kind of the documents the session opens.</param>
/// <param name="ReadLayout">Decodes one asset's stored table (<see langword="null"/>: a fresh layout).</param>
/// <param name="WriteLayout">Encodes one asset's layout; an empty table is not stored.</param>
/// <param name="File">The Store's file name, which the toast for a failed read names.</param>
/// <param name="Switching">Runs before a different asset or a Project opens, so the Panel drops its gestures and selection.</param>
/// <param name="Followed">Runs after each current read of the target, before an auto-link opens anything.</param>
public sealed record LinkedAssetSessionOptions<TTarget, TDoc, TLayout>(
    string Name,
    string Kind,
    AppSession Main,
    PlaySession? Play,
    Func<Selection<string>>? Selection,
    IAssetCatalogue Assets,
    AssetDocuments<TDoc> Documents,
    LinkedTargetReader<TTarget> Reader,
    Func<JsonObject?, TLayout> ReadLayout,
    Func<TLayout, JsonObject> WriteLayout,
    ILayoutStore? Store,
    string File,
    Action<EditorToast> Toast,
    Action Switching,
    Action Rebuild,
    Action<TTarget?>? Followed = null)
    where TTarget : class
    where TLayout : class;

/// <summary>
/// The asset a graph Panel edits, following the Active Entity: opens the asset the Active Entity links to until
/// one is opened by hand, follows the open asset through renames, and keeps the recent list and each asset's
/// layout (view and node places), stored per Project. A Store that fails to read or parse is toasted once and never
/// written until a later Project open reads it.
/// </summary>
public sealed class LinkedAssetSession<TTarget, TDoc, TLayout>
    where TTarget : class
    where TLayout : class
{
    public const int MaxRecent = 6;
    private const string RecentKey = "recent";

    private readonly LinkedAssetSessionOptions<TTarget, TDoc, TLayout> _options;
    private readonly ActiveEntityFollow<TTarget> _follow;
    private readonly Dictionary<string, TLayout> _layouts = new(StringComparer.Ordinal);
    private readonly List<string> _recent = [];
    private string? _openRef;
    private bool _autoLinked;
    private int _storeGeneration;
    private bool _unreadable;

    public LinkedAssetSession(LinkedAssetSessionOptions<TTarget, TDoc, TLayout> options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _follow = new ActiveEntityFollow<TTarget>(new ActiveEntityFollowOptions<TTarget>(
            options.Name, options.Main, options.Play, options.Selection, options.Reader, Followed));
        options.Assets.OnChanged(AssetsChanged);
    }

    /// <summary>What the Active Entity shows, as the reader last read it.</summary>
    public TTarget? Target => _follow.Target;

    /// <inheritdoc cref="ActiveEntityFollow{TTarget}.Generation"/>
    public int Generation => _follow.Generation;

    /// <summary>The open asset, or <see langword="null"/>.</summary>
    public AssetDocument<TDoc>? Open { get; private set; }

    /// <summary>Recently opened asset paths, newest first, at most <see cref="MaxRecent"/>.</summary>
    public IReadOnlyList<string> Recent => _recent;

    /// <summary>The layout stored for <paramref name="path"/>, created empty on first use.</summary>
    public TLayout LayoutOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!_layouts.TryGetValue(path, out var layout))
        {
            layout = _options.ReadLayout(null);
            _layouts[path] = layout;
        }
        return layout;
    }

    /// <summary>Opens <paramref name="path"/> by hand, which stops following the Active Entity's link; an open one is read again.</summary>
    public void Load(string path) => Load(path, autoLinked: false);

    /// <summary>Stores every layout and the recent list, unless the Store failed to read.</summary>
    public void Save()
    {
        if (_options.Store is null || _unreadable) return;
        var root = new JsonObject();
        if (_recent.Count > 0)
            root[RecentKey] = JsonUtil.StringArray(_recent);
        foreach (var (path, layout) in _layouts)
        {
            var table = _options.WriteLayout(layout);
            if (table.Count > 0) root[path] = table;
        }
        EditorAsync.Track(_options.Store.WriteAsync(TomlCodec.Emit(root)), $"{_options.Name}.save_places");
    }

    /// <inheritdoc cref="ActiveEntityFollow{TTarget}.Frame"/>
    public void Frame() => _follow.Frame();

    /// <inheritdoc cref="ActiveEntityFollow{TTarget}.Refresh"/>
    public void Refresh() => _follow.Refresh();

    /// <inheritdoc cref="ActiveEntityFollow{TTarget}.Changed"/>
    public void Changed(AppSession app, IReadOnlySet<string>? components) => _follow.Changed(app, components);

    /// <summary>A Project opened: closes the asset, forgets the target, and reads the Project's layouts and recent list.</summary>
    public async Task OpenedAsync()
    {
        _options.Switching();
        var generation = ++_storeGeneration;
        _unreadable = false;
        _follow.Opened();
        Open = null;
        _openRef = null;
        _autoLinked = false;
        _layouts.Clear();
        _recent.Clear();
        string? text = null;
        Exception? failed = null;
        if (_options.Store is not null)
        {
            try { text = await _options.Store.ReadAsync(); }
            catch (Exception ex) { failed = ex; }
        }
        if (generation != _storeGeneration) return;
        if (failed is null) Parse(text);
        else Unreadable(failed);
        _options.Rebuild();
    }

    private void Load(string path, bool autoLinked)
    {
        ArgumentNullException.ThrowIfNull(path);
        _options.Documents.Changed([path]);
        if (Open is not null && string.Equals(Open.Path, path, StringComparison.Ordinal))
        {
            if (!autoLinked) _autoLinked = false;
            return;
        }
        _options.Switching();
        Open = _options.Documents.At(path);
        _openRef = RefOf(path);
        _autoLinked = autoLinked;
        _recent.RemoveAll(p => string.Equals(p, path, StringComparison.Ordinal));
        _recent.Insert(0, path);
        if (_recent.Count > MaxRecent)
            _recent.RemoveRange(MaxRecent, _recent.Count - MaxRecent);
        Save();
        Open.Frame();
        _options.Rebuild();
    }

    private void Followed(TTarget? previous, TTarget? next)
    {
        _options.Followed?.Invoke(next);
        if (next is not null &&
            _options.Reader.Linked?.Invoke(next) is { } linked &&
            (Open is null || _autoLinked) &&
            !string.Equals(Open?.Path, linked, StringComparison.Ordinal))
        {
            Load(linked, autoLinked: true);
            return;
        }
        var same = previous is null || next is null
            ? previous is null && next is null
            : _options.Reader.Same?.Invoke(previous, next) ?? false;
        if (!same) _options.Rebuild();
    }

    private void AssetsChanged()
    {
        _follow.Refresh();
        var save = false;
        if (Open is not null)
        {
            _options.Documents.Changed([Paths.FileOf(Open.Path)]);
            var path = _openRef is null ? null : _options.Assets.PathOf(_openRef);
            if (path is not null)
            {
                if (!string.Equals(path, Open.Path, StringComparison.Ordinal) && _options.Assets.AssetOf(path) is not null)
                {
                    Renamed(Open.Path, path);
                    save = true;
                    Open = _options.Documents.At(path);
                }
                _openRef = RefOf(path);
            }
        }
        var before = _recent.Count;
        if (before > 0)
        {
            var existing = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in _options.Assets.Items(_options.Kind))
            {
                if (JsonNodeHelpers.TryGetString(item.Value["path"], out var p))
                    existing.Add(p);
            }
            _recent.RemoveAll(p => !existing.Contains(p) || _options.Assets.AssetOf(p) is null);
            if (_recent.Count != before) save = true;
        }
        if (save) Save();
        _options.Rebuild();
    }

    private void Renamed(string from, string to)
    {
        if (_layouts.Remove(from, out var layout)) _layouts[to] = layout;
        else _layouts.Remove(to);
        var at = _recent.FindIndex(p => string.Equals(p, from, StringComparison.Ordinal));
        if (at < 0) return;
        _recent[at] = to;
        for (var i = _recent.Count - 1; i >= 0; i--)
        {
            if (i != at && string.Equals(_recent[i], to, StringComparison.Ordinal))
                _recent.RemoveAt(i);
        }
    }

    private void Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            var root = TomlCodec.Parse(text);
            if (root[RecentKey] is JsonArray recent)
            {
                foreach (var item in recent)
                {
                    if (JsonNodeHelpers.TryGetString(item, out var p) && p.Length > 0 &&
                        !_recent.Contains(p, StringComparer.Ordinal))
                    {
                        _recent.Add(p);
                        if (_recent.Count >= MaxRecent) break;
                    }
                }
            }
            foreach (var (path, table) in root)
            {
                if (!string.Equals(path, RecentKey, StringComparison.Ordinal) && table is JsonObject t)
                    _layouts[path] = _options.ReadLayout(t);
            }
        }
        catch (Exception ex)
        {
            _layouts.Clear();
            _recent.Clear();
            Unreadable(ex);
        }
    }

    private void Unreadable(Exception ex)
    {
        _unreadable = true;
        var file = _options.File;
        _options.Toast(new EditorToast(ToastKind.Error, m => m.Format(I18nKeys.ShellFileUnreadable, ("file", file)), Detail: ex.Message));
    }

    private string RefOf(string path) => _options.Assets.RefOf(_options.Kind, path) ?? $"{_options.Kind}:{path}";
}
