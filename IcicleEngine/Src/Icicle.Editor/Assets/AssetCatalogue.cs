using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Assets;

/// <summary>Rich display details resolved from an asset reference (<c>&lt;kind&gt;:&lt;id|path&gt;[#sub]</c>).</summary>
public sealed record DetailedShownAsset(
    string Name,
    string Kind,
    KindLook Look,
    string? Path = null,
    string? Id = null,
    bool Missing = false,
    Func<MessageCatalog, string>? Folder = null)
{
    /// <summary>An Asset known by its id alone reads as its Kind, or as an ellipsis while the files are not listed yet.</summary>
    public ShownAsset ToSummary() => new(Name, Folder, Missing, Path is null && AssetId.IsValid(Id)
        ? Missing ? m => m.Format(I18nKeys.InspectorMissingAsset, ("type", Look.Label(m))) : static _ => "…"
        : null);
}

/// <summary>
/// Incremental index of the edited App's Project assets, Asset Ids, registered Asset Kinds, and Importers.
/// The one place that names, picks and resolves Assets, and makes new files.
/// </summary>
public sealed partial class AssetCatalogue : IAssetFileSource
{
    [GeneratedRegex(@"-\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericSuffixRegex();

    [GeneratedRegex(@"[a-z]\w*(?:\.\w+)+:([0-9a-z]{10})(?![\w./-])(?:#[^""\s,\]]+)?", RegexOptions.CultureInvariant)]
    private static partial Regex ReferenceRegex();

    private sealed record ClaimInfo(
        string Id,
        ImmutableArray<string> Extensions,
        ImmutableArray<string> Produces,
        AssetLook? Look);

    private readonly AppSession _main;
    private readonly List<Action<IReadOnlyList<string>>> _listeners = [];

    private ImmutableArray<ClaimInfo> _kinds = [];
    private ImmutableArray<ClaimInfo> _importers = [];
    private HashSet<string> _all = new(StringComparer.Ordinal);
    private ImmutableArray<string> _own = [];
    private Dictionary<string, string> _ids = new(StringComparer.Ordinal);
    private Dictionary<string, string> _pathsById = new(StringComparer.Ordinal);
    private Dictionary<string, int> _stems = new(StringComparer.Ordinal);
    private Dictionary<string, int> _names = new(StringComparer.Ordinal);
    private readonly AppPoll _poll;
    private long? _cursor;
    // Guards relists, which never join a read in flight: a relist started before a project switch must not apply after it.
    private int _era;

    public AssetCatalogue(AppSession main)
    {
        _main = main ?? throw new ArgumentNullException(nameof(main));
        _poll = main.Poll("assets.pull", AppSession.StatsMs, ReadAsync, Apply);
        _main.OnReplaced(Forget);
    }

    /// <summary>The App whose files these are.</summary>
    internal AppSession Main => _main;

    public IReadOnlyList<string> Paths => _own;

    public string KindOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var authored = LongestClaim(_kinds, path);
        if (authored is not null) return authored.Id;
        var importer = LongestClaim(_importers, path);
        if (importer is null) return string.Empty;
        return importer.Produces.Length == 1 ? importer.Produces[0] : importer.Id;
    }

    public KindLook KindLookOf(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        foreach (var k in _kinds)
        {
            if (string.Equals(k.Id, kind, StringComparison.Ordinal))
                return AssetLooks.ForKind(kind, k.Look);
        }
        foreach (var imp in _importers)
        {
            if (string.Equals(imp.Id, kind, StringComparison.Ordinal))
                return AssetLooks.ForKind(kind, imp.Look);
        }
        return AssetLooks.ForKind(kind, null);
    }

    public AssetKindLook LookOf(string kind, DesignTokens? tokens = null) =>
        AssetLooks.ToSummary(KindLookOf(kind), tokens);

    public (string Stem, string Extension) Split(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string? best = null;
        void Check(ImmutableArray<ClaimInfo> list)
        {
            foreach (var claim in list)
            {
                foreach (var ext in claim.Extensions)
                {
                    if ((best is null || ext.Length > best.Length) && AssetId.EndsIn(path, ext))
                        best = ext;
                }
            }
        }
        Check(_kinds);
        Check(_importers);
        if (best is not null)
            return (path[..^best.Length], path[^best.Length..]);

        var slash = path.LastIndexOf('/');
        var dot = path.LastIndexOf('.');
        if (dot > slash + 1)
            return (path[..dot], path[dot..]);
        return (path, string.Empty);
    }

    public string NameOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var file = Editor.Paths.FileOf(path);
        var alone = _stems.GetValueOrDefault(StemKey(file)) < 2;
        var name = Editor.Paths.BaseName(alone ? Split(file).Stem : file);
        return string.Equals(path, file, StringComparison.Ordinal)
            ? name
            : $"{name} › {Editor.Paths.BaseName(path[(file.Length + 1)..])}";
    }

    public string? IdOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return _ids.TryGetValue(Editor.Paths.FileOf(path), out var id) ? id : null;
    }

    public string WhereOf(MessageCatalog msg, string kind, string path)
    {
        ArgumentNullException.ThrowIfNull(msg);
        return msg.Format(I18nKeys.AssetsWhere,
            ("type", KindLookOf(kind).Label(msg)),
            ("folder", FolderName(msg, path)));
    }

    public DetailedShownAsset ShownDetailed(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var colon = reference.IndexOf(':', StringComparison.Ordinal);
        var kind = colon >= 0 ? reference[..colon] : string.Empty;
        var look = KindLookOf(kind);
        var target = Editor.Paths.RefPath(reference);
        if (target.StartsWith('#'))
            return new DetailedShownAsset(Editor.Paths.BaseName(target[1..]), kind, look, Missing: false);

        var file = Editor.Paths.FileOf(target);
        var path = PathOf(reference);
        var missing = _all.Count > 0 && (path is null || !_all.Contains(Editor.Paths.FileOf(path)));
        if (path is null)
            return new DetailedShownAsset(file, kind, look, Id: file, Missing: missing);

        var twin = !missing && _names.GetValueOrDefault(NameKey(Editor.Paths.FileOf(path))) > 1;
        return new DetailedShownAsset(
            Name: NameOf(path),
            Kind: kind,
            Look: look,
            Path: path,
            Id: IdOf(path),
            Missing: missing,
            Folder: twin ? m => FolderName(m, path) : null);
    }

    /// <summary><paramref name="text"/> with the name of each Asset in place of the reference to it.</summary>
    public string Named(string text) => ReferenceRegex().Replace(text, match =>
        AssetId.IsValid(match.Groups[1].Value) && PathOf(match.Value) is { } path ? NameOf(path) : match.Value);

    public ShownAsset Shown(string reference) => ShownDetailed(reference).ToSummary();

    public bool Matches(string path, string text)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(text);
        var target = Editor.Paths.RefPath(text.Trim()).ToLowerInvariant();
        var file = Editor.Paths.FileOf(target);
        var ownFile = Editor.Paths.FileOf(path);
        var at = path.ToLowerInvariant();
        var named = !string.Equals(path, ownFile, StringComparison.Ordinal) &&
                    !string.Equals(target, file, StringComparison.Ordinal);
        if (named && !at.EndsWith(target[file.Length..], StringComparison.Ordinal))
            return false;
        var id = IdOf(path);
        if (id is not null && file.Length >= 4 && id.StartsWith(file, StringComparison.Ordinal))
            return true;
        return file.Contains('/', StringComparison.Ordinal)
            ? at.Contains(file, StringComparison.Ordinal)
            : string.Equals(Editor.Paths.BaseName(ownFile), file, StringComparison.OrdinalIgnoreCase);
    }

    public AssetEntrySummary? AssetOf(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var hash = path.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
        {
            var sub = path[(hash + 1)..];
            var slash = sub.IndexOf('/', StringComparison.Ordinal);
            var seg = slash >= 0 ? sub[..slash] : sub;
            // shortcut: sub-Asset names start with their kind's last segment, matching the glTF importer.
            return new AssetEntrySummary(path, $"icicle.{seg}");
        }
        var authored = LongestClaim(_kinds, path);
        if (authored is not null)
            return new AssetEntrySummary(path, authored.Id);
        var importer = LongestClaim(_importers, path);
        if (importer is null) return null;
        // shortcut: an imported model's Scene is its `#scene` sub-Asset.
        if (importer.Produces.Contains("icicle.scene", StringComparer.Ordinal))
            return new AssetEntrySummary($"{path}#scene", "icicle.scene");
        return importer.Produces.Length > 0 ? new AssetEntrySummary(path, importer.Produces[0]) : null;
    }

    public string? PathOf(string reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var target = Editor.Paths.RefPath(reference);
        var file = Editor.Paths.FileOf(target);
        var path = AssetId.IsValid(file) ? (_pathsById.TryGetValue(file, out var p) ? p : null) : file;
        return string.IsNullOrEmpty(path) ? null : path + target[file.Length..];
    }

    public string RefOf(string kind, string path)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(path);
        var file = Editor.Paths.FileOf(path);
        var target = _ids.TryGetValue(file, out var id) ? id : file;
        return $"{kind}:{target}{path[file.Length..]}";
    }

    public async Task<IReadOnlyList<string>> RefsOfAsync(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        await PullAsync();
        var tasks = _all.Select(async path =>
        {
            if (string.Equals(LongestClaim(_kinds, path)?.Id, kind, StringComparison.Ordinal))
                return (IReadOnlyList<string>)[RefOf(kind, path)];
            var imp = LongestClaim(_importers, path);
            if (imp is null || !imp.Produces.Contains(kind, StringComparer.Ordinal))
                return [];
            try
            {
                var file = await _main.CallAsync("asset.file", new JsonObject { ["path"] = path }) as JsonObject;
                if (file?["assets"] is not JsonArray arr) return [];
                var found = new List<string>();
                foreach (var item in arr)
                {
                    if (item is JsonObject ao &&
                        JsonNodeHelpers.TryGetString(ao["kind"], out var k) &&
                        string.Equals(k, kind, StringComparison.Ordinal) &&
                        JsonNodeHelpers.TryGetString(ao["ref"], out var r))
                    {
                        found.Add(r);
                    }
                }
                return found;
            }
            catch (Exception ex)
            {
                EditorAsync.ReportIfUnexpected("assets.refs", ex);
                return [];
            }
        });
        var results = await Task.WhenAll(tasks);
        var flat = new List<string>();
        foreach (var r in results) flat.AddRange(r);
        return flat;
    }

    /// <summary>
    /// Gives an Asset field the Asset that a pasted path, Asset Id or reference names; the status bar tells when it names
    /// none of the kind, which is called <paramref name="kindLabel"/>.
    /// </summary>
    internal async Task PasteAsync(
        string kind, string text, string kindLabel, Action<FieldEdit<string?>> edit, Action<Func<MessageCatalog, string>> status)
    {
        if (await RefFromAsync(kind, text) is { } pasted)
            edit(new FieldEdit<string?>(FieldPhase.Set, _ => pasted));
        else
            status(m => m.Format(I18nKeys.InspectorNoSuchAsset, ("type", kindLabel)));
    }

    public async Task<string?> RefFromAsync(string kind, string text)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(text);
        await PullAsync();
        JsonObject? found;
        try
        {
            found = await _main.CallAsync("asset.resolve", new JsonObject { ["ref"] = text.Trim() }) as JsonObject;
        }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("assets.ref_from", ex);
            return null;
        }
        if (found is null) return null;
        var hasKind = JsonNodeHelpers.TryGetString(found["kind"], out var fk);
        var hasRef = JsonNodeHelpers.TryGetString(found["ref"], out var fr);
        if (hasKind && string.Equals(fk, kind, StringComparison.Ordinal) &&
            hasRef && Editor.Paths.RefPath(fr).StartsWith('#'))
        {
            return fr;
        }
        if (!JsonNodeHelpers.TryGetString(found["path"], out var path) || !_all.Contains(Editor.Paths.FileOf(path)))
            return null;
        if (hasKind)
            return string.Equals(fk, kind, StringComparison.Ordinal) && hasRef ? fr : null;

        try
        {
            var fileObj = await _main.CallAsync("asset.file", new JsonObject { ["path"] = Editor.Paths.FileOf(path) }) as JsonObject;
            var made = new List<(string Path, string Ref)>();
            if (fileObj?["assets"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is JsonObject ao &&
                        JsonNodeHelpers.TryGetString(ao["kind"], out var k) &&
                        string.Equals(k, kind, StringComparison.Ordinal) &&
                        JsonNodeHelpers.TryGetString(ao["ref"], out var r))
                    {
                        var ap = JsonNodeHelpers.TryGetString(ao["path"], out var p) ? p : string.Empty;
                        made.Add((ap, r));
                    }
                }
            }
            var named = made.FirstOrDefault(m => string.Equals(m.Path, path, StringComparison.Ordinal));
            if (named.Ref is not null || !string.Equals(path, Editor.Paths.FileOf(path), StringComparison.Ordinal))
                return named.Ref;
            if (made.Count == 1) return made[0].Ref;
        }
        catch (Exception ex)
        {
            // Fall through to whole-file mapping.
            EditorAsync.ReportIfUnexpected("assets.sub_asset", ex);
        }
        var whole = AssetOf(path);
        return whole is not null && string.Equals(whole.Kind, kind, StringComparison.Ordinal)
            ? RefOf(kind, whole.Path)
            : null;
    }

    public IReadOnlyList<QuickPickItem<JsonObject>> Items(string kind) => BuildPathItems(kind);

    public IReadOnlyList<QuickPickItem<JsonObject>> AllItems() => BuildPathItems(null);

    public IReadOnlyList<QuickPickItem<string>> RefItems(IReadOnlyList<string> refs)
    {
        ArgumentNullException.ThrowIfNull(refs);
        var entries = refs.Select(r =>
        {
            var s = ShownDetailed(r);
            return (Choice: r, Value: r, s.Name, s.Kind, s.Look, s.Path);
        }).ToList();
        return BuildChoices(entries, typed: false);
    }

    public async Task<(bool Picked, string? Value)> PickAsync(
        CommandContext ctx,
        string kind,
        string? current,
        string? anchor)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        IReadOnlyList<string> refs;
        try { refs = await RefsOfAsync(kind); }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("assets.pick_refs", ex);
            refs = [];
        }

        return await ctx.QuickPickAsync(new QuickPickSpec<string?>(
            Placeholder: static m => m.Get(I18nKeys.InspectorSearchAssets),
            Items: [new(string.Empty, null, static m => m.Get(I18nKeys.InspectorNone)), .. RefItems(refs).Select(static i => i.With<string?>(i.Value))],
            ActiveId: current,
            Anchor: anchor,
            Resolve: async text =>
            {
                if (text.AsSpan().IndexOfAny(":/#") < 0 && !AssetId.IsValid(text.Trim())) return null;
                return await RefFromAsync(kind, text) is { } found ? RefItems([found])[0].With<string?>(found) : null;
            }));
    }

    public void OnChanged(Action listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _listeners.Add(_ => listener());
    }

    public void OnChanged(Action<IReadOnlyList<string>> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        _listeners.Add(listener);
    }

    /// <summary>Once per frame: reads asset changes at most every <see cref="AppSession.StatsMs"/>.</summary>
    public void Frame(double now) => _poll.Tick(now);

    /// <summary>Joins the read in flight, or reads asset changes now.</summary>
    public Task PullAsync() => _poll.PullAsync();

    /// <summary><paramref name="path"/>, then what to call a file instead while that is taken: <c>wood-2</c>, <c>wood-3</c>, …</summary>
    public IEnumerable<string> NamesLike(string path)
    {
        yield return path;
        var (stem, ending) = Split(path);
        var bare = NumericSuffixRegex().Replace(stem, string.Empty);
        for (var n = 2; ; n++) yield return string.Create(CultureInfo.InvariantCulture, $"{bare}-{n}{ending}");
    }

    /// <summary>
    /// Writes a new file with <paramref name="json"/>, <paramref name="bytes"/>, or what <paramref name="text"/> makes of its path, under the first of
    /// <see cref="NamesLike"/> no file has. Answers that path, once it is listed.
    /// </summary>
    public Task<string> CreateAsync(string path, JsonObject? json = null, Func<string, string>? text = null, byte[]? bytes = null) => TakeNameAsync(path, free =>
    {
        var file = new JsonObject { ["path"] = free, ["create"] = true };
        if (json is not null) file["json"] = json.DeepClone();
        if (text is not null) file["text"] = text(free);
        if (bytes is not null) file["base64"] = Convert.ToBase64String(bytes);
        return _main.CallAsync("asset.write", file);
    });

    /// <summary>Copies a file to the first of its <see cref="NamesLike"/> no file has. Answers that path, once it is listed.</summary>
    public Task<string> DuplicateAsync(string path) => TakeNameAsync(path, free =>
        _main.CallAsync("asset.copy", new JsonObject { ["from"] = path, ["to"] = free }));

    private async Task<string> TakeNameAsync(string path, Func<string, Task> make)
    {
        foreach (var free in NamesLike(path))
        {
            if (_all.Contains(free)) continue;
            try
            {
                await make(free);
            }
            catch (IcicleError taken) when (taken.Code == IcicleErrorCodes.Conflict)
            {
                // A file the list does not know yet.
                continue;
            }
            await RelistAsync();
            return free;
        }
        throw new System.Diagnostics.UnreachableException();
    }

    public async Task RelistAsync()
    {
        var at = _era;
        var list = await _main.CallAsync("asset.list") as JsonObject;
        if (at == _era && list is not null)
            ApplyList(list, []);
    }

    public void Reset()
    {
        Forget();
        _all = new HashSet<string>(StringComparer.Ordinal);
        _own = [];
        _ids = new Dictionary<string, string>(StringComparer.Ordinal);
        _pathsById = new Dictionary<string, string>(StringComparer.Ordinal);
        _stems = new Dictionary<string, int>(StringComparer.Ordinal);
        _names = new Dictionary<string, int>(StringComparer.Ordinal);
    }

    private void Forget()
    {
        _era++;
        _cursor = null;
        _poll.Forget();
    }

    private sealed record Changes(JsonNode? Kinds, JsonNode? Importers, JsonObject? Changed, IReadOnlyList<string> Paths, JsonObject? List);

    private async Task<Changes> ReadAsync()
    {
        var kindsTask = _main.OnceAsync("asset.kinds");
        var importersTask = _main.OnceAsync("asset.importers");
        var changeParams = new JsonObject();
        if (_cursor.HasValue) changeParams["since"] = _cursor.Value;
        var changesTask = _main.CallAsync("asset.file_changes", changeParams);
        await Task.WhenAll(kindsTask, importersTask, changesTask);

        var changesObj = changesTask.Result as JsonObject;
        var changedPaths = JsonNodeHelpers.Strings(changesObj?["paths"]);
        var due = !_cursor.HasValue || changedPaths.Count > 0;
        var listObj = due ? await _main.CallAsync("asset.list") as JsonObject : null;
        return new Changes(kindsTask.Result, importersTask.Result, changesObj, changedPaths, listObj);
    }

    private void Apply(Changes read)
    {
        _kinds = ParseClaims((read.Kinds as JsonObject)?["kinds"], isImporter: false);
        _importers = ParseClaims((read.Importers as JsonObject)?["importers"], isImporter: true);
        if (JsonNodeHelpers.TryGetInt64(read.Changed?["cursor"], out var cur))
            _cursor = cur;
        if (read.List is not null)
            ApplyList(read.List, read.Paths);
    }

    private void ApplyList(JsonObject listObj, IReadOnlyList<string> changed)
    {
        var sources = new List<string>();
        var own = ImmutableArray.CreateBuilder<string>();
        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        var pathsById = new Dictionary<string, string>(StringComparer.Ordinal);

        if (listObj["files"] is JsonArray files)
        {
            foreach (var item in files)
            {
                if (item is not JsonObject fo || !JsonNodeHelpers.TryGetString(fo["path"], out var path))
                    continue;
                if (JsonNodeHelpers.TryGetString(fo["id"], out var id) && id.Length > 0)
                {
                    ids[path] = id;
                    pathsById[id] = path;
                }
                if (AssetId.IsSidecar(path)) continue;
                sources.Add(path);
                if (!path.StartsWith('@')) own.Add(path);
            }
        }

        _all = new HashSet<string>(sources, StringComparer.Ordinal);
        _own = own.ToImmutable();
        _ids = ids;
        _pathsById = pathsById;

        var stems = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in sources)
        {
            var key = StemKey(p);
            stems[key] = stems.GetValueOrDefault(key) + 1;
        }
        _stems = stems;

        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var p in sources)
        {
            var key = NameKey(p);
            names[key] = names.GetValueOrDefault(key) + 1;
        }
        _names = names;

        foreach (var fn in _listeners) fn(changed);
    }

    private IReadOnlyList<QuickPickItem<JsonObject>> BuildPathItems(string? kind)
    {
        var entries = new List<(string Choice, JsonObject Value, string Name, string Kind, KindLook Look, string? Path)>();
        foreach (var path in _own)
        {
            var k = KindOf(path);
            if (kind is not null && !string.Equals(k, kind, StringComparison.Ordinal)) continue;
            entries.Add((path, new JsonObject { ["path"] = path }, NameOf(path), k, KindLookOf(k), path));
        }
        return BuildChoices(entries, typed: kind is null);
    }

    private IReadOnlyList<QuickPickItem<T>> BuildChoices<T>(
        IReadOnlyList<(string Choice, T Value, string Name, string Kind, KindLook Look, string? Path)> assets,
        bool typed)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var a in assets)
            counts[a.Name] = counts.GetValueOrDefault(a.Name) + 1;

        var result = new QuickPickItem<T>[assets.Count];
        for (var i = 0; i < assets.Count; i++)
        {
            var a = assets[i];
            string? Where(MessageCatalog m) => a.Path is not null && counts[a.Name] > 1 ? WhereOf(m, a.Kind, a.Path) : null;
            result[i] = new QuickPickItem<T>(
                Id: a.Choice,
                Value: a.Value,
                Label: _ => a.Name,
                Icon: a.Look.Icon,
                Keys: m => Where(m) ?? (typed ? a.Look.Label(m) : null),
                Name: m => m.Format(I18nKeys.AssetsTyped, ("name", a.Name), ("type", Where(m) ?? a.Look.Label(m))),
                Matches: text => a.Path is not null && Matches(a.Path, text));
        }
        return result;
    }

    private string StemKey(string file) => $"{KindOf(file)}\n{Split(file).Stem}";
    private string NameKey(string file) => $"{KindOf(file)}\n{NameOf(file)}";

    private static string FolderName(MessageCatalog msg, string path)
    {
        var folder = Editor.Paths.FolderOf(Editor.Paths.FileOf(path));
        return folder.Length > 0 ? folder : msg.Get(I18nKeys.PanelsAssets);
    }

    private static ClaimInfo? LongestClaim(ImmutableArray<ClaimInfo> claims, string path)
    {
        ClaimInfo? best = null;
        var bestLen = -1;
        foreach (var c in claims)
        {
            foreach (var ext in c.Extensions)
            {
                if (ext.Length > bestLen && AssetId.EndsIn(path, ext))
                {
                    best = c;
                    bestLen = ext.Length;
                }
            }
        }
        return best;
    }

    private static ImmutableArray<ClaimInfo> ParseClaims(JsonNode? node, bool isImporter)
    {
        if (node is not JsonArray arr || arr.Count == 0) return [];
        var builder = ImmutableArray.CreateBuilder<ClaimInfo>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject obj || !JsonNodeHelpers.TryGetString(obj["id"], out var id))
                continue;
            var exts = JsonNodeHelpers.Strings(obj["extensions"]);
            var produces = isImporter ? JsonNodeHelpers.Strings(obj["produces"]) : [];
            AssetLook? look = null;
            if (obj["look"] is JsonObject lo)
            {
                var lbl = JsonNodeHelpers.TryGetString(lo["label"], out var l) ? l : string.Empty;
                var ic = JsonNodeHelpers.TryGetString(lo["icon"], out var i) ? i : string.Empty;
                var hue = JsonNodeHelpers.TryGetString(lo["hue"], out var h) ? h : string.Empty;
                look = new AssetLook(lbl, ic, hue);
            }
            builder.Add(new ClaimInfo(id, [.. exts], [.. produces], look));
        }
        return builder.ToImmutable();
    }
}
