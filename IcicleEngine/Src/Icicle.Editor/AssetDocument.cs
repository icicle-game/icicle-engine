using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Assets;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Undo;

namespace Icicle.Editor;

public enum AssetDocumentState
{
    Saved,
    Previewing,
    Failed,
}

public sealed record CommitOptions(
    bool Rejects = false,
    Action? Undone = null,
    Action? Redone = null,
    Action? Applied = null);

public sealed record AssetDocumentsOptions<T>(
    AssetCatalogue Assets,
    string Kind,
    string Extension,
    Func<JsonObject, JsonObject?, Task<T>> Decode,
    Func<string, string> NameOf,
    Func<T, JsonObject> Encode,
    Action<EditorToast> Toast,
    Action Rebuild,
    Action<string>? Given = null,
    Func<T, T, JsonObject?>? Changes = null)
{
    internal bool Has(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) && !path.Contains('#', StringComparison.Ordinal);
}

/// <summary>One authored Asset edited via the hosted App: lazy read, live preview, canonical conflict check, and undoable commit.</summary>
public sealed class AssetDocument<T>
{
    private sealed class PendingPreview(T doc)
    {
        public T Doc { get; set; } = doc;
    }

    private sealed class UndoFileAction(Func<bool, Task> undo, Func<bool, Task> redo) : IUndoAction
    {
        public Task UndoAsync(bool force) => undo(force);
        public Task RedoAsync(bool force) => redo(force);
    }

    private readonly AssetDocumentsOptions<T> _options;
    private AppSession Main => _options.Assets.Main;
    private string _knownRef;
    private bool _hasLanded;
    private T _landed = default!;
    private JsonObject? _held;
    private bool _hasFile;
    private T _file = default!;
    private bool _hasShown;
    private T _shown = default!;
    // What the App has, when that is not the file.
    private (T Doc, bool Has) _previewed;
    private PendingPreview? _waiting;
    private bool _failed;
    private bool _stale = true;
    private bool _reading;
    private bool _loading;
    private long _generation = -1;
    private int _edits;
    private int _sends;
    private Task _queue = Task.CompletedTask;

    public string Path { get; }
    public string Ref { get; }
    public bool Editable { get; }
    public bool HasDoc => _hasShown || _hasFile;
    public T? Doc => _hasShown ? _shown : _hasFile ? _file : default;
    public bool HasFile => _hasFile;
    public T? File => _hasFile ? _file : default;
    public bool IsDirty => _hasShown || _sends > 0;
    public AssetDocumentState State => _hasShown || _sends > 0
        ? AssetDocumentState.Previewing
        : _failed ? AssetDocumentState.Failed : AssetDocumentState.Saved;
    public string? Error { get; private set; }
    /// <summary>Why the App could not load the file as it is now, which may still be read and edited here.</summary>
    public string? LoadError { get; private set; }

    internal AssetDocument(AssetDocumentsOptions<T> options, string path)
    {
        _options = options;
        Path = path;
        Ref = $"{options.Kind}:{path}";
        _knownRef = Ref;
        Editable = options.Has(path);
    }

    internal void MarkStale() => _stale = true;

    internal void Forget()
    {
        _generation = -1;
        _loading = false;
        _stale = true;
    }

    /// <summary>Once per frame while displayed: refreshes from disk/App when stale and no edit is active.</summary>
    public void Frame()
    {
        if (_stale && !_reading && !_hasShown && _sends == 0)
            EditorAsync.Track(RefreshAsync(), "asset_doc.refresh");
    }

    /// <summary>Loads or reloads the Asset now when stale.</summary>
    public async Task RefreshAsync()
    {
        _reading = true;
        _stale = false;
        var since = _edits;
        try
        {
            if (!_loading)
                await Main.CallAsync("asset.load", new JsonObject { ["ref"] = Ref });
            var info = await Main.CallAsync("asset.info", new JsonObject { ["ref"] = Ref }) as JsonObject
                ?? new JsonObject();
            _loading = (JsonNodeHelpers.TryGetBool(info["pending"], out var pend) && pend) ||
                (JsonNodeHelpers.TryGetString(info["state"], out var infoState) &&
                 (string.Equals(infoState, "pending", StringComparison.Ordinal) ||
                  string.Equals(infoState, "loading", StringComparison.Ordinal)));
            if (JsonNodeHelpers.TryGetString(info["ref"], out var known) && known.Length > 0)
                _knownRef = known;
            if (_loading)
            {
                _stale = true;
                return;
            }
            var gen = JsonNodeHelpers.TryGetInt64(info["generation"], out var g) ? g : 0L;
            var was = LoadError;
            LoadError = JsonNodeHelpers.TryGetString(info["error"], out var error) ? error : null;
            if (gen == _generation && _hasFile)
            {
                if (LoadError != was) _options.Rebuild();
                return;
            }

            var json = Editable ? await ReadJsonAsync() : null;
            var doc = await _options.Decode(info, json);
            if (since == _edits)
            {
                _generation = gen;
                _held = json;
                _landed = _file = doc;
                _previewed = default;
                _hasLanded = _hasFile = true;
                Error = null;
            }
            else
            {
                _stale = true;
            }
        }
        catch (Exception ex) when (AppSession.IsTransient(ex))
        {
            // Asked again in the next frame; what was read before stays until then.
            _loading = false;
            _stale = true;
            if (_hasFile || Error == ex.Message) return;
            Error = ex.Message;
        }
        catch (Exception ex)
        {
            _loading = false;
            if (since == _edits)
            {
                Error = ex.Message;
                _hasLanded = _hasFile = false;
                _landed = _file = default!;
            }
            else
            {
                _stale = true;
            }
        }
        finally
        {
            _reading = false;
        }
        _options.Rebuild();
    }

    /// <summary>Sends a live preview to the App without writing the file; coalesces queued previews to latest.</summary>
    public void Preview(T next)
    {
        _failed = false;
        _shown = next;
        _hasShown = true;
        if (_waiting is not null)
        {
            _waiting.Doc = next;
            _options.Rebuild();
            return;
        }
        var mine = new PendingPreview(next);
        _waiting = mine;
        EditorAsync.Track(SendAsync(async () =>
        {
            if (!ReferenceEquals(_waiting, mine)) return;
            _waiting = null;
            try
            {
                var patch = _options.Changes?.Invoke(_previewed.Has ? _previewed.Doc : _landed, mine.Doc);
                await Main.CallAsync("asset.preview", new JsonObject
                {
                    ["ref"] = Ref,
                    [patch is null ? "json" : "patch"] = patch ?? _options.Encode(mine.Doc).DeepClone(),
                });
                _previewed = (mine.Doc, true);
                NotifyGiven();
            }
            catch (Exception ex)
            {
                // Mid-drag preview data may be rejected by the App.
                EditorAsync.ReportIfUnexpected("asset_doc.preview", ex);
            }
        }), "asset_doc.preview");
    }

    /// <summary>
    /// Writes <paramref name="next"/> as a single undoable write after pending sends, failing with
    /// <see cref="IcicleErrorCodes.Conflict"/> if the file changed since it was last read/written.
    /// </summary>
    public async Task<bool> CommitAsync(T next, IUndoRecorder group, CommitOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (!_hasFile || !Editable) return false;
        _hasShown = false;
        _shown = default!;
        _waiting = null;
        _file = next;
        _hasFile = true;

        try
        {
            await SendAsync(async () =>
            {
                var beforeDoc = _landed;
                var beforeJson = _held is not null ? (JsonObject)_held.DeepClone() : new JsonObject();
                try
                {
                    var current = await PutAsync(beforeJson, _options.Encode(next), next);
                    _failed = false;

                    Task Step(T targetDoc, JsonObject targetJson, bool force, Action? then) =>
                        SendAsync(async () =>
                        {
                            current = await PutAsync(force ? null : current, (JsonObject)targetJson.DeepClone(), targetDoc);
                            if (then is not null)
                            {
                                try { then(); }
                                catch (Exception ex) { EditorAsync.ReportIfUnexpected("asset_doc.applied", ex); }
                            }
                        });

                    var encodedNext = (JsonObject)_options.Encode(next).DeepClone();
                    group.Record(UndoWrite.FromAction(new UndoFileAction(
                        undo: force => Step(beforeDoc, beforeJson, force, options?.Undone),
                        redo: force => Step(next, encodedNext, force, options?.Redone))));
                }
                catch (Exception ex)
                {
                    EditorAsync.ReportIfUnexpected("asset_doc.refresh", ex);
                    _failed = true;
                    _stale = true;
                    await ReloadAsync();
                    throw;
                }

                if (options?.Applied is { } applied)
                {
                    try { applied(); }
                    catch (Exception ex) { EditorAsync.ReportIfUnexpected("asset_doc.applied", ex); }
                }
            });
            return true;
        }
        catch (Exception ex)
        {
            if (options?.Rejects == true) throw;
            _options.Toast(new EditorToast(
                ToastKind.Error,
                m => m.Format(I18nKeys.AssetsNotSaved, ("name", _options.NameOf(Path))),
                Detail: ex.Message));
            return false;
        }
    }

    /// <summary>Drops preview data and reloads the file into the App.</summary>
    public Task RevertAsync()
    {
        _failed = false;
        _hasShown = false;
        _shown = default!;
        _waiting = null;
        return SendAsync(ReloadAsync);
    }

    private async Task<JsonObject> ReadJsonAsync()
    {
        var resp = await Main.CallAsync("asset.read", new JsonObject { ["path"] = Path }) as JsonObject;
        return resp?["json"] is JsonObject obj ? (JsonObject)obj.DeepClone() : new JsonObject();
    }

    private async Task<JsonObject> PutAsync(JsonObject? expected, JsonObject json, T doc)
    {
        if (expected is not null)
        {
            var onDisk = await ReadJsonAsync();
            if (!string.Equals(CanonicalJson(onDisk), CanonicalJson(expected), StringComparison.Ordinal))
                throw new IcicleError(IcicleErrorCodes.Conflict, $"\"{Path}\" changed since this edit.");
        }

        var resp = await Main.CallAsync("asset.write", new JsonObject
        {
            ["path"] = Path,
            ["json"] = json.DeepClone(),
        }) as JsonObject;

        _landed = doc;
        _hasLanded = true;
        _previewed = default;
        _generation = -1;
        if (resp?["reloaded"] is JsonArray reloaded)
        {
            foreach (var item in reloaded)
            {
                if (item is JsonObject ro &&
                    JsonNodeHelpers.TryGetString(ro["ref"], out var r) &&
                    string.Equals(r, _knownRef, StringComparison.Ordinal) &&
                    JsonNodeHelpers.TryGetInt64(ro["generation"], out var gen))
                {
                    _generation = gen;
                    break;
                }
            }
        }
        NotifyGiven();
        _held = await ReadJsonAsync();
        return (JsonObject)_held.DeepClone();
    }

    private async Task ReloadAsync()
    {
        try
        {
            await Main.CallAsync("asset.reload", new JsonObject { ["ref"] = Ref });
            _previewed = default;
            NotifyGiven();
        }
        catch (Exception ex)
        {
            // Ignore reload errors during recovery.
            EditorAsync.ReportIfUnexpected("asset_doc.reload", ex);
        }
    }

    private void NotifyGiven() => _options.Given?.Invoke(_knownRef);

    private Task SendAsync(Func<Task> run)
    {
        _edits++;
        _sends++;
        _options.Rebuild();
        var previous = _queue;
        var done = RunSerializedAsync(previous, run);
        _queue = EditorAsync.IgnoreForQueueAsync(done);
        return done;
    }

    private async Task RunSerializedAsync(Task previous, Func<Task> run)
    {
        await previous;
        try
        {
            await run();
        }
        finally
        {
            if (--_sends == 0)
            {
                _hasFile = _hasLanded;
                _file = _landed;
            }
            _options.Rebuild();
        }
    }

    /// <summary>Key-order-independent compact JSON string for external-edit conflict detection.</summary>
    internal static string CanonicalJson(JsonNode? node) =>
        JsonUtil.ToCompactJson(SortKeys(node));

    private static JsonNode? SortKeys(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var sorted = new JsonObject();
            foreach (var key in obj.Select(static kv => kv.Key).OrderBy(static k => k, StringComparer.Ordinal))
                sorted[key] = SortKeys(obj[key]);
            return sorted;
        }
        if (node is JsonArray arr)
        {
            var copy = new JsonArray();
            foreach (var item in arr) copy.Add(SortKeys(item));
            return copy;
        }
        return node?.DeepClone();
    }
}

/// <summary>The <see cref="AssetDocument{T}"/>s of one Asset Kind. One that is shown is read again after files of the Project changed, also when that was while it was not shown.</summary>
public sealed class AssetDocuments<T>
{
    private readonly AssetDocumentsOptions<T> _options;
    private readonly Dictionary<string, AssetDocument<T>> _entries = new(StringComparer.Ordinal);

    public AssetDocuments(AssetDocumentsOptions<T> options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        options.Assets.Main.OnReplaced(() =>
        {
            foreach (var entry in _entries.Values) entry.Forget();
        });
        // What a file loads to may also change with another one: its Import Settings, or a file that it is made of.
        options.Assets.OnChanged(() =>
        {
            foreach (var entry in _entries.Values) entry.MarkStale();
        });
    }

    /// <summary>Whether <paramref name="path"/> is a file of this Asset Kind, and not something that another file imports to.</summary>
    public bool Has(string path) => _options.Has(path);

    public AssetDocument<T> At(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!_entries.TryGetValue(path, out var entry))
        {
            entry = new AssetDocument<T>(_options, path);
            _entries[path] = entry;
        }
        return entry;
    }
}
