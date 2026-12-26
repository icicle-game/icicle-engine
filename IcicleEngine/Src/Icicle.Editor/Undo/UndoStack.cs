using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.UI.Icons;

namespace Icicle.Editor.Undo;

/// <summary>Produces a localized label for an undo group (for example, <c>Change Position</c>).</summary>
public delegate string UndoLabel(MessageCatalog messages);

/// <summary>Reversible write outside the ECS World (such as an Asset file write).</summary>
public interface IUndoAction
{
    Task UndoAsync(bool force);
    Task RedoAsync(bool force);
}

/// <summary>An <see cref="IUndoAction"/> that runs <paramref name="undo"/> and <paramref name="redo"/>, forced or not.</summary>
internal sealed class DelegateUndoAction(Func<Task> undo, Func<Task> redo) : IUndoAction
{
    public Task UndoAsync(bool force) => undo();
    public Task RedoAsync(bool force) => redo();
}

/// <summary>One recorded write: either World <c>inverse</c> ops or an external <see cref="IUndoAction"/>.</summary>
public readonly struct UndoWrite
{
    public IReadOnlyList<JsonObject>? InverseOps { get; }
    public IUndoAction? Action { get; }
    public bool IsWorldWrite => InverseOps is not null;

    private UndoWrite(IReadOnlyList<JsonObject>? inverseOps, IUndoAction? action)
    {
        InverseOps = inverseOps;
        Action = action;
    }

    public static UndoWrite FromInverse(IReadOnlyList<JsonObject> inverseOps)
    {
        ArgumentNullException.ThrowIfNull(inverseOps);
        return new(inverseOps, null);
    }

    public static UndoWrite FromInverse(JsonArray inverseArray)
    {
        ArgumentNullException.ThrowIfNull(inverseArray);
        var list = new List<JsonObject>(inverseArray.Count);
        foreach (var node in inverseArray)
        {
            if (node is JsonObject obj) list.Add((JsonObject)obj.DeepClone());
        }
        return new(list, null);
    }

    public static UndoWrite FromAction(IUndoAction action)
    {
        ArgumentNullException.ThrowIfNull(action);
        return new(null, action);
    }
}

/// <summary>Receives writes belonging to a single undo group.</summary>
public interface IUndoRecorder
{
    void Record(UndoWrite write);
}

/// <summary>An open undo group (command run or drag gesture).</summary>
public interface IUndoGesture : IUndoRecorder
{
    void End(Task? last = null);
    Task CancelAsync();

    /// <summary>Whether the stack was cleared since this group opened: the App it wrote is gone.</summary>
    bool Dropped { get; }
}

/// <summary>
/// Options when opening an undo group. <paramref name="Toast"/> tells the user when a cancelled group cannot be put back
/// because what it wrote was changed elsewhere since; the group is then the next one to undo.
/// </summary>
public sealed record UndoBeginOptions(string? Join = null, Func<Task>? Stop = null, Action<EditorToast>? Toast = null);

/// <summary>Produces join keys that merge repeated steps occurring within a time window.</summary>
public static class KeyBurstTracker
{
    public const double DefaultWindowMs = 500.0;

    public static Func<string, string> Create(Func<double> nowMs, Func<double>? gapMs = null)
    {
        ArgumentNullException.ThrowIfNull(nowMs);
        Func<double> window = gapMs ?? (static () => DefaultWindowMs);
        var lastKey = string.Empty;
        var lastAt = double.NegativeInfinity;
        var id = 0;

        return key =>
        {
            var at = nowMs();
            var joins = string.Equals(lastKey, key, StringComparison.Ordinal) && at - lastAt < window();
            lastKey = key;
            lastAt = at;
            id = joins ? id : id + 1;
            return string.Create(CultureInfo.InvariantCulture, $"{key}#{id}");
        };
    }
}

/// <summary>
/// Inverse-op undo/redo stack with maximum depth 256, consecutive insert coalescing,
/// <c>~k</c> spawn-reference shifting, gesture cancellation, file-action forwarding, and optimistic-lock force stepping.
/// </summary>
public sealed class UndoStack
{
    public const int MaxDepth = 256;

    private sealed class WritesBuffer
    {
        public List<JsonObject> Ops { get; set; } = [];
        public int Newest { get; set; }
        public List<IUndoAction> Actions { get; set; } = [];
    }

    private sealed record UndoGroup(
        int Id,
        UndoLabel Label,
        Selection<string> Before,
        Selection<string> After,
        ImmutableArray<JsonObject> Ops,
        int Newest,
        ImmutableArray<IUndoAction> Actions);

    private sealed class OpenGroup
    {
        public required UndoLabel Label { get; init; }
        public string? Join { get; init; }
        public required Selection<string> Before { get; init; }
        public WritesBuffer Writes { get; } = new();
    }

    private enum GestureState
    {
        Open,
        Ending,
        Cancelled,
        Closed,
    }

    private readonly Func<IReadOnlyList<JsonObject>, Task<IReadOnlyList<JsonObject>>> _apply;
    private readonly ISelectionStore _selection;
    private readonly UndoStack? _files;
    private readonly List<UndoGroup> _undos = [];
    private readonly List<UndoGroup> _redos = [];
    private readonly List<IUndoGesture> _gestures = [];
    private int _made;
    private int _basePosition;
    private string? _joinable;
    private int _era;
    private Task _queue = Task.CompletedTask;
    private bool _stepping;

    public UndoStack(
        Func<IReadOnlyList<JsonObject>, Task<IReadOnlyList<JsonObject>>> apply,
        ISelectionStore selection,
        UndoStack? files = null)
    {
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));
        _files = files;
    }

    public bool CanUndo => _undos.Count > 0;
    public bool CanRedo => _redos.Count > 0;
    public UndoLabel? UndoLabel => _undos.Count > 0 ? _undos[^1].Label : null;
    public UndoLabel? RedoLabel => _redos.Count > 0 ? _redos[^1].Label : null;
    public int Depth => _undos.Count;
    public int Position => _undos.Count > 0 ? _undos[^1].Id : _basePosition;

    /// <summary>Drops all groups and stops active gestures without restoring them.</summary>
    public void Clear()
    {
        _era++;
        _undos.Clear();
        _basePosition = 0;
        _redos.Clear();
        _joinable = null;
        _queue = Task.CompletedTask;
        _stepping = false;
        var active = _gestures.ToArray();
        foreach (var gesture in active)
            EditorAsync.Track(gesture.CancelAsync(), "undo.clear_gesture");
    }

    /// <summary>Cancels active gestures in reverse order and waits for queued steps to settle.</summary>
    public async Task CancelAsync()
    {
        var active = _gestures.ToArray();
        for (var i = active.Length - 1; i >= 0; i--)
            EditorAsync.Track(active[i].CancelAsync(), "undo.cancel_gesture");
        await _queue;
    }

    public IUndoGesture Begin(UndoLabel label, UndoBeginOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(label);
        var began = _era;
        var state = GestureState.Open;
        var stop = options?.Stop;
        Task? stopped = null;
        Func<Task>? stopOnce = stop is null
            ? null
            : () => stopped ??= stop();

        var fileGesture = _files?.Begin(label, new UndoBeginOptions(options?.Join, stopOnce, options?.Toast));
        var group = new OpenGroup
        {
            Label = label,
            Join = options?.Join,
            Before = _selection.Current,
        };

        void Close()
        {
            if (state != GestureState.Ending) return;
            state = GestureState.Closed;
            if (began != _era) return;
            if (_stepping)
            {
                EditorAsync.Track(SerialAsync(() =>
                {
                    if (began == _era) Push(group);
                    return Task.CompletedTask;
                }), "undo.push_gesture");
            }
            else
            {
                Push(group);
            }
        }

        IUndoGesture? handleRef = null;
        var handle = new GestureHandle(
            dropped: () => began != _era,
            record: write =>
            {
                if (!write.IsWorldWrite && fileGesture is not null)
                {
                    fileGesture.Record(write);
                    return;
                }
                if (state == GestureState.Closed || began != _era) return;
                if (write.InverseOps is { } inv)
                    AddOps(group.Writes, inv, inv.Count);
                else if (write.Action is { } action)
                    group.Writes.Actions.Add(action);
            },
            end: last =>
            {
                fileGesture?.End(last);
                if (stop is not null && handleRef is not null) _gestures.Remove(handleRef);
                if (state != GestureState.Open) return;
                state = GestureState.Ending;
                if (last is null)
                {
                    Close();
                    return;
                }
                // Queued so a step requested after End undoes this group; it closes on the context End was called on.
                EditorAsync.Track(SerialAsync(async () =>
                {
                    await last.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
                    Close();
                }), "undo.close_gesture");
            },
            cancel: async () =>
            {
                if (stop is not null && handleRef is not null) _gestures.Remove(handleRef);
                if (state is GestureState.Cancelled or GestureState.Closed) return;
                state = GestureState.Cancelled;

                var stopTask = SafeAwait(stopOnce?.Invoke());
                var fileTask = SafeAwait(fileGesture?.CancelAsync());
                if (began != _era) return;

                SelectIfChanged(group.Before);
                await SerialAsync(async () =>
                {
                    await Task.WhenAll(stopTask, fileTask);
                    state = GestureState.Closed;
                    if (began != _era) return;
                    try
                    {
                        while (group.Writes.Actions.Count > 0)
                        {
                            var lastAction = group.Writes.Actions[^1];
                            await lastAction.UndoAsync(force: true);
                            group.Writes.Actions.RemoveAt(group.Writes.Actions.Count - 1);
                        }
                        if (group.Writes.Ops.Count > 0)
                            await _apply(CloneOps(group.Writes.Ops));
                    }
                    catch (Exception ex)
                    {
                        EditorAsync.ReportIfUnexpected("undo.cancel_revert", ex);
                        if (began != _era) return;
                        Push(group);
                        if (ex is IcicleError { Code: IcicleErrorCodes.Conflict }) options?.Toast?.Invoke(ConflictToast(label, ex, redo: false));
                    }
                });
            });

        handleRef = handle;
        if (stop is not null) _gestures.Add(handle);
        return handle;
    }

    public async Task<T> GroupAsync<T>(UndoLabel label, Func<IUndoGesture, Task<T>> run, string? join = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        var gesture = Begin(label, join is null ? null : new UndoBeginOptions(Join: join));
        try
        {
            return await run(gesture);
        }
        finally
        {
            gesture.End();
        }
    }

    public async Task GroupAsync(UndoLabel label, Func<IUndoGesture, Task> run, string? join = null)
    {
        await GroupAsync<int>(label, async g =>
        {
            await run(g);
            return 0;
        }, join);
    }

    public Task<UndoLabel?> UndoAsync(bool force = false) => StepAsync(redo: false, force);

    public Task<UndoLabel?> RedoAsync(bool force = false) => StepAsync(redo: true, force);

    /// <summary>Registers <c>edit.undo</c>, <c>edit.redo</c>, <c>edit.force-undo</c>, <c>edit.force-redo</c>, and <c>edit.cancel-force</c>.</summary>
    public static void RegisterCommands(
        EditorCommandRegistry registry,
        UndoStack undo,
        Func<bool> isPlaying,
        Action? onDone = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(undo);
        ArgumentNullException.ThrowIfNull(isPlaying);

        Func<CommandContext, Func<MessageCatalog, string>?> MakeEnabled(bool redo) => _ =>
            isPlaying()
                ? static m => m.Get(I18nKeys.CommandsAvailableWhileNotPlaying)
                : redo
                    ? undo.CanRedo ? null : static m => m.Get(I18nKeys.CommandsNothingToRedo)
                    : undo.CanUndo ? null : static m => m.Get(I18nKeys.CommandsNothingToUndo);

        Func<CommandContext, JsonNode?, Task<JsonNode?>> MakeRun(bool redo, bool force) => async (ctx, _) =>
        {
            try
            {
                var label = await (redo ? undo.RedoAsync(force) : undo.UndoAsync(force));
                onDone?.Invoke();
                if (label is not null)
                {
                    var key = redo ? "redid" : "undid";
                    ctx.Status(m => m.Format("commands", key, ("label", label(m))));
                }
                return null;
            }
            catch (IcicleError ex) when (ex.Code == IcicleErrorCodes.Conflict)
            {
                var label = redo ? undo.RedoLabel : undo.UndoLabel;
                if (label is null) throw;
                throw new CommandException(ex.Message, ConflictToast(label, ex, redo));
            }
        };

        registry.Register(new EditorCommand(
            Id: "edit.undo",
            Title: m => undo.UndoLabel is { } lbl ? m.Format(I18nKeys.CommandsUndoGroup, ("label", lbl(m))) : m.Get(I18nKeys.CommandsEditUndo),
            Run: MakeRun(redo: false, force: false))
        {
            Icon = IconName.Undo,
            Enabled = MakeEnabled(redo: false),
        });

        registry.Register(new EditorCommand(
            Id: "edit.redo",
            Title: m => undo.RedoLabel is { } lbl ? m.Format(I18nKeys.CommandsRedoGroup, ("label", lbl(m))) : m.Get(I18nKeys.CommandsEditRedo),
            Run: MakeRun(redo: true, force: false))
        {
            Icon = IconName.Redo,
            Enabled = MakeEnabled(redo: true),
        });

        registry.Register(new EditorCommand(
            Id: "edit.force-undo",
            Title: static m => m.Get(I18nKeys.CommandsEditForceUndo),
            Run: MakeRun(redo: false, force: true))
        {
            Palette = false,
            Enabled = MakeEnabled(redo: false),
        });

        registry.Register(new EditorCommand(
            Id: "edit.force-redo",
            Title: static m => m.Get(I18nKeys.CommandsEditForceRedo),
            Run: MakeRun(redo: true, force: true))
        {
            Palette = false,
            Enabled = MakeEnabled(redo: true),
        });

        registry.Register(new EditorCommand(
            Id: "edit.cancel-force",
            Title: static m => m.Get(I18nKeys.CommandsEditCancelForce),
            Run: static (_, _) => Task.FromResult<JsonNode?>(null))
        {
            Palette = false,
        });
    }

    private static EditorToast ConflictToast(UndoLabel label, Exception conflict, bool redo) => new(
        ToastKind.Error,
        m => m.Format("commands", redo ? "redoConflict" : "undoConflict", ("label", label(m))),
        Detail: conflict.Message,
        Actions: [redo ? "edit.force-redo" : "edit.force-undo", "edit.cancel-force"]);

    private Task<UndoLabel?> StepAsync(bool redo, bool force) => SerialAsync(async () =>
    {
        var from = redo ? _redos : _undos;
        var to = redo ? _undos : _redos;
        if (from.Count == 0) return null;

        var group = from[^1];
        var at = _era;
        _joinable = null;
        _stepping = true;
        try
        {
            var inverse = await StepWritesAsync(group, redo, force);
            if (at != _era) return group.Label;
            from.RemoveAt(from.Count - 1);
            to.Add(group with { Ops = [.. CloneOps(inverse)] });
        }
        finally
        {
            if (at == _era) _stepping = false;
        }

        SelectIfChanged(redo ? group.After : group.Before);
        return group.Label;
    });

    /// <summary>Steps all writes of <paramref name="group"/> and answers the inverse of its World ops; when one fails, steps the others back and throws.</summary>
    private async Task<IReadOnlyList<JsonObject>> StepWritesAsync(UndoGroup group, bool redo, bool force)
    {
        static Task Step(IUndoAction action, bool redo, bool force) => redo ? action.RedoAsync(force) : action.UndoAsync(force);

        // The World is what conflicts most, so it is asked before any file changes.
        var ops = force ? StripExpect(group.Ops) : CloneOps(group.Ops);
        var inverse = ops.Count > 0 ? await _apply(ops) : [];
        IUndoAction[] actions = [.. group.Actions];
        if (!redo) Array.Reverse(actions);
        var stepped = 0;
        try
        {
            for (; stepped < actions.Length; stepped++) await Step(actions[stepped], redo, force);
        }
        catch
        {
            while (stepped-- > 0) await Step(actions[stepped], !redo, force: true);
            if (inverse.Count > 0) await _apply(CloneOps(inverse));
            throw;
        }
        return inverse;
    }

    private void Push(OpenGroup group)
    {
        var ops = group.Writes.Ops;
        var actions = group.Writes.Actions;
        if (ops.Count == 0 && actions.Count == 0) return;

        var top = _undos.Count > 0 ? _undos[^1] : null;
        var into = group.Join is not null && string.Equals(group.Join, _joinable, StringComparison.Ordinal) ? top : null;

        var merged = new WritesBuffer();
        if (into is not null)
        {
            merged.Ops.AddRange(CloneOps(into.Ops));
            merged.Newest = into.Newest;
            merged.Actions.AddRange(into.Actions);
        }
        AddOps(merged, ops, group.Writes.Newest);
        merged.Actions.AddRange(actions);

        var done = new UndoGroup(
            Id: ops.Count > 0 ? ++_made : Position,
            Label: into?.Label ?? group.Label,
            Before: into?.Before ?? group.Before,
            After: _selection.Current,
            Ops: [.. merged.Ops],
            Newest: merged.Newest,
            Actions: [.. merged.Actions]);

        if (into is not null)
            _undos[^1] = done;
        else
            _undos.Add(done);

        if (_undos.Count > MaxDepth)
        {
            _basePosition = _undos[0].Id;
            _undos.RemoveAt(0);
        }

        _redos.Clear();
        _joinable = group.Join;
    }

    private void SelectIfChanged(Selection<string> next)
    {
        if (!next.SequenceEquals(_selection.Current, StringComparer.Ordinal))
            _selection.Set(next);
    }

    private Task<T> SerialAsync<T>(Func<Task<T>> run)
    {
        var previous = _queue;
        var next = RunAfterAsync(previous, run);
        _queue = EditorAsync.IgnoreForQueueAsync(next);
        return next;
    }

    private Task SerialAsync(Func<Task> run) => SerialAsync(async () =>
    {
        await run();
        return 0;
    });

    private static async Task<T> RunAfterAsync<T>(Task previous, Func<Task<T>> run)
    {
        await previous;
        return await run();
    }

    private static async Task SafeAwait(Task? task)
    {
        if (task is null) return;
        try { await task; }
        catch (Exception ex)
        {
            // Cancel proceeds even if stop callback threw.
            EditorAsync.ReportIfUnexpected("undo.stop_callback", ex);
        }
    }

    private static void AddOps(WritesBuffer target, IReadOnlyList<JsonObject> inverse, int newest)
    {
        if (inverse.Count == 0) return;
        if (newest == inverse.Count && newest == target.Newest && target.Ops.Count >= newest)
        {
            var canCoalesce = true;
            for (var i = 0; i < newest; i++)
            {
                if (!ResetsSameInsert(target.Ops[i], inverse[i]))
                {
                    canCoalesce = false;
                    break;
                }
            }
            if (canCoalesce)
            {
                for (var i = 0; i < newest; i++)
                {
                    if (inverse[i]["expect"] is not { } expect) continue;
                    var updated = (JsonObject)target.Ops[i].DeepClone();
                    updated["expect"] = expect.DeepClone();
                    target.Ops[i] = updated;
                }
                return;
            }
        }

        target.Ops = WorldOpBatch.Combine([inverse, target.Ops]);
        target.Newest = newest;
    }

    private static bool ResetsSameInsert(JsonObject existing, JsonObject next)
    {
        if (!JsonNodeHelpers.TryGetString(existing["op"], out var opA) || opA != "insert") return false;
        if (!JsonNodeHelpers.TryGetString(next["op"], out var opB) || opB != "insert") return false;
        if (!JsonNode.DeepEquals(existing["entity"], next["entity"])) return false;
        if (existing["components"] is not JsonObject compA || next["components"] is not JsonObject compB) return false;
        if (!SameKeys(compA, compB)) return false;
        var expA = existing["expect"];
        var expB = next["expect"];
        return (expA is null && expB is null)
            || (expA is JsonObject a && expB is JsonObject b && SameKeys(a, b));
    }

    private static bool SameKeys(JsonObject a, JsonObject b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (key, _) in a)
        {
            if (!b.ContainsKey(key)) return false;
        }
        return true;
    }

    private static List<JsonObject> CloneOps(IEnumerable<JsonObject> ops)
    {
        var list = new List<JsonObject>();
        foreach (var op in ops) list.Add((JsonObject)op.DeepClone());
        return list;
    }

    private static List<JsonObject> StripExpect(IEnumerable<JsonObject> ops)
    {
        var list = new List<JsonObject>();
        foreach (var op in ops)
        {
            var copy = (JsonObject)op.DeepClone();
            copy.Remove("expect");
            list.Add(copy);
        }
        return list;
    }

    private sealed class GestureHandle(
        Func<bool> dropped,
        Action<UndoWrite> record,
        Action<Task?> end,
        Func<Task> cancel) : IUndoGesture
    {
        public void Record(UndoWrite write) => record(write);
        public void End(Task? last = null) => end(last);
        public Task CancelAsync() => cancel();
        public bool Dropped => dropped();
    }
}
