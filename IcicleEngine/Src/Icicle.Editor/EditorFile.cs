using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;

namespace Icicle.Editor;

/// <summary>Where an <see cref="EditorFile"/> is kept.</summary>
/// <param name="Read">The stored document, or <see langword="null"/> when there is none. Throws when it cannot be read.</param>
/// <param name="Write">Replaces the stored document.</param>
public sealed record EditorFileStore(Func<Task<JsonObject?>> Read, Func<JsonObject, Task> Write)
{
    /// <summary>A Project's file; a blank one holds nothing.</summary>
    public static EditorFileStore? Of(ILayoutStore? store) => store is null ? null : new(
        async () => await store.ReadAsync() is { } text && !string.IsNullOrWhiteSpace(text) ? TomlCodec.Parse(text) : null,
        doc => store.WriteAsync(TomlCodec.Emit(doc)));

    /// <summary>One of the user's own files.</summary>
    public static EditorFileStore? Of(IUserPreferenceStore? preferences, PreferenceFile file) => preferences is null ? null : new(
        async () => await preferences.ReadSettingsAsync(file),
        doc => preferences.WriteSettingsAsync(doc, file));
}

/// <param name="Name">The file's name, for the log and the toast.</param>
/// <param name="Store">The store of the Project that is open, asked once per load; <see langword="null"/> keeps nothing.</param>
/// <param name="Read">Takes over a stored document. Throws, before it takes over any of it, when the document is unusable.</param>
/// <param name="Write">The document that stands for the present state; <see langword="null"/> when the owner writes single entries itself instead of calling <see cref="EditorFile.Save"/>.</param>
/// <param name="Unreadable">What the toast says; by default that the file is not saved until the Project opens again.</param>
/// <param name="SaveDelayMs">How long the state must stay as it is before it is written.</param>
public sealed record EditorFileOptions(
    string Name,
    Func<EditorFileStore?> Store,
    Action<JsonObject> Read,
    Func<JsonObject>? Write,
    Action<EditorToast> Toast,
    Func<MessageCatalog, string>? Unreadable = null,
    int SaveDelayMs = 0);

/// <summary>
/// State the Editor reads once from a file and writes back as it changes. A file that fails to read is toasted once
/// with the reason and left alone until a later load reads it. A change made while the file is read is written after
/// what the file holds was taken over. Writes land in the order of the changes, in the store the state was read from.
/// The first of several failed writes in a row since a load is toasted with the reason; the next change writes again.
/// </summary>
public sealed class EditorFile(EditorFileOptions options)
{
    private readonly Lock _gate = new();
    private (EditorFileStore Store, JsonObject Doc)? _waiting;
    private Task _written = Task.CompletedTask;
    private Timer? _timer;
    private EditorFileStore? _store;
    private SynchronizationContext? _frame;
    private bool _changed;
    private bool _unwritten;
    private int _loads;

    /// <summary>Reads the file into state the caller has just reset; a newer load drops the answer of an older one.</summary>
    public async Task LoadAsync()
    {
        var load = ++_loads;
        var store = options.Store();
        _store = null;
        _changed = false;
        await FlushAsync();
        _unwritten = false;
        if (store is null) return;
        try
        {
            var doc = await store.Read();
            if (load != _loads) return;
            if (doc is not null) options.Read(doc);
        }
        catch (Exception ex)
        {
            if (load != _loads) return;
            options.Toast(new EditorToast(
                ToastKind.Error,
                options.Unreadable ?? (m => m.Format(I18nKeys.ShellFileUnreadable, ("file", options.Name))),
                Detail: ex.Message));
            return;
        }
        _store = store;
        if (_changed) Save();
    }

    /// <summary>The state changed.</summary>
    public void Save()
    {
        _changed = true;
        if (_store is not { } store) return;
        _frame = SynchronizationContext.Current ?? _frame;
        var doc = options.Write!();
        lock (_gate)
        {
            _waiting = (store, doc);
            if (options.SaveDelayMs > 0)
            {
                _timer ??= new Timer(_ => FlushAsync(), null, Timeout.Infinite, Timeout.Infinite);
                _timer.Change(options.SaveDelayMs, Timeout.Infinite);
                return;
            }
        }
        FlushAsync();
    }

    /// <summary>Writes what still waits; done when every change so far is in the file.</summary>
    public Task FlushAsync()
    {
        lock (_gate)
        {
            if (_waiting is { } next)
            {
                _waiting = null;
                _written = WriteAfterAsync(_written, next.Store, next.Doc);
            }
            return _written;
        }
    }

    private async Task WriteAfterAsync(Task before, EditorFileStore store, JsonObject doc)
    {
        await before.ConfigureAwait(false);
        try
        {
            await store.Write(doc).ConfigureAwait(false);
            _unwritten = false;
        }
        catch (Exception ex)
        {
            if (_unwritten) return;
            _unwritten = true;
            var toast = Unwritable(options.Name, ex);
            if (_frame is { } frame) frame.Post(_ => options.Toast(toast), null);
            else options.Toast(toast);
        }
    }

    /// <summary>Says that the Editor could not write its own file <paramref name="name"/>, and why.</summary>
    internal static EditorToast Unwritable(string name, Exception ex) =>
        new(ToastKind.Error, m => m.Format(I18nKeys.ShellFileUnwritable, ("file", name)), Detail: ex.Message);
}
