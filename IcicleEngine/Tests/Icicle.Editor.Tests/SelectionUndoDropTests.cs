using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Commands;
using Icicle.Editor.Dnd;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.Editor.Undo;

namespace Icicle.Editor.Tests;

public sealed class SelectionUndoDropTests
{
    private sealed class RecordingAction(List<string> log, string name) : IUndoAction
    {
        public Task UndoAsync(bool force)
        {
            log.Add($"undo:{name}:{force}");
            return Task.CompletedTask;
        }

        public Task RedoAsync(bool force)
        {
            log.Add($"redo:{name}:{force}");
            return Task.CompletedTask;
        }
    }

    private sealed class MinimalServices(ISelectionStore selection) : IEditorServices
    {
        public ISelectionStore Selection => selection;
        public string World => "main";
        public List<EditorToast> Toasts { get; } = [];
        public List<string> Statuses { get; } = [];

        public Task<JsonNode?> CallAsync(string appId, string method, JsonObject? parameters = null) =>
            Task.FromResult<JsonNode?>(null);
        public Task<(bool Picked, T? Value)> QuickPickAsync<T>(QuickPickSpec<T> spec) =>
            Task.FromResult((false, default(T)));
        public Task<string?> InputBoxAsync(InputBoxSpec spec) => Task.FromResult<string?>(null);
        public void Status(Func<MessageCatalog, string> receipt) => Statuses.Add(receipt(MessageCatalog.EnUs));
        public void Toast(EditorToast toast) => Toasts.Add(toast);
    }

    [Fact]
    public void SelectionModelDeduplicatesPreservesOrderTracksActiveAndListSelection()
    {
        var model = new SelectionModel();
        var changes = 0;
        model.Changed += () => changes++;

        model.Set(["a", "b", "a", "c"], active: "b");
        Assert.Equal<string>(["a", "b", "c"], model.Ids);
        Assert.Equal("b", model.ActiveEntity);

        model.Add(["d", "a"]);
        Assert.Equal<string>(["a", "b", "c", "d"], model.Ids);
        Assert.Equal("a", model.ActiveEntity);

        model.Remove(["a"]);
        Assert.Equal<string>(["b", "c", "d"], model.Ids);
        Assert.Equal("d", model.ActiveEntity);

        model.Prune(["missing"]);
        var beforePrune = changes;
        model.Prune(["d"]);
        Assert.Equal(beforePrune + 1, changes);
        Assert.Equal("c", model.ActiveEntity);

        var renamed = SelectionOps.WithRenamed(model.Current, s => s == "b" ? "b2" : s, StringComparer.Ordinal);
        Assert.Equal<string>(["b2", "c"], renamed.Ids);

        var boxed = SelectionOps.Boxed(SelectionOps.Of(["x", "y"]), ["y", "z"], InputModifier.Control);
        Assert.Equal<string>(["x"], boxed.Ids);

        // SelectionIds converts `#<entity>` into integer entity numbers.
        Assert.Equal("#42", SelectionIds.ForEntity(42, null));
        Assert.Equal("hero", SelectionIds.ForEntity(42, "hero"));
        var converted = (JsonObject)SelectionIds.WithEntityRefs(new JsonObject
        {
            ["entity"] = "#7",
            ["entities"] = new JsonArray("#8", "hero"),
        })!;
        Assert.Equal(7UL, converted["entity"]!.GetValue<ulong>());
        Assert.Equal(8UL, converted["entities"]![0]!.GetValue<ulong>());
        Assert.Equal("hero", converted["entities"]![1]!.GetValue<string>());

        // ListSelection Shift range & drag-safe press.
        string[] rows = ["r0", "r1", "r2", "r3"];
        var listModel = new SelectionModel();
        var list = new ListSelection<string>(() => rows, () => listModel.Current, listModel.Set, StringComparer.Ordinal);
        list.Press("r1", InputModifier.None);
        list.Press("r3", InputModifier.Shift);
        Assert.Equal<string>(["r1", "r2", "r3"], listModel.Ids);
        list.Press("r2", InputModifier.None);
        Assert.Equal(3, listModel.Current.Count); // deferred until release
        list.Release("r2", dragged: true);
        Assert.Equal(3, listModel.Current.Count);
        list.Press("r2", InputModifier.None);
        list.Release("r2", dragged: false);
        Assert.Equal<string>(["r2"], listModel.Ids);
    }

    [Fact]
    public async Task UndoStackCoalescesShiftsRefsHandlesActionsAndForceConflict()
    {
        var selection = new SelectionModel();
        var appliedBatches = new List<IReadOnlyList<JsonObject>>();
        var failWithConflict = false;
        var actionLog = new List<string>();

        var stack = new UndoStack(
            ops =>
            {
                if (failWithConflict && ops.Any(static o => o.ContainsKey("expect")))
                    throw IcicleError.Conflict("entity.Transform", "changed elsewhere");
                appliedBatches.Add(ops);
                // Return synthetic inverse preserving entity/op so redo works.
                return Task.FromResult<IReadOnlyList<JsonObject>>(ops.Select(static o => (JsonObject)o.DeepClone()).ToArray());
            },
            selection);

        static JsonObject InsertOp(string entity, double oldX, double newX) => new()
        {
            ["op"] = "insert",
            ["entity"] = entity,
            ["components"] = new JsonObject { ["icicle.Transform"] = oldX },
            ["expect"] = new JsonObject { ["icicle.Transform"] = newX },
        };

        // Consecutive inserts inside one group coalesce: keep first old value (0), expect latest (2).
        var clock = 0.0;
        var burst = KeyBurstTracker.Create(() => clock);
        selection.Set(["hero"]);
        await stack.GroupAsync(static _ => "Move", g =>
        {
            g.Record(UndoWrite.FromInverse([InsertOp("hero", 0, 1)]));
            return Task.CompletedTask;
        }, join: burst("move"));
        clock = 200.0; // within 500ms window -> joins top group
        await stack.GroupAsync(static _ => "Move", g =>
        {
            g.Record(UndoWrite.FromInverse([InsertOp("hero", 1, 2)]));
            g.Record(UndoWrite.FromAction(new RecordingAction(actionLog, "a1")));
            return Task.CompletedTask;
        }, join: burst("move"));

        Assert.Equal(1, stack.Depth);
        Assert.True(stack.CanUndo);
        var posAfterMove = stack.Position;

        // Pure action group leaves Position unchanged.
        await stack.GroupAsync(static _ => "File Only", g =>
        {
            g.Record(UndoWrite.FromAction(new RecordingAction(actionLog, "file")));
            return Task.CompletedTask;
        });
        Assert.Equal(posAfterMove, stack.Position);
        await stack.UndoAsync();
        Assert.Equal<string>(["undo:file:False"], actionLog);
        actionLog.Clear();

        // Register edit.* commands and exercise conflict -> force-undo -> redo.
        var services = new MinimalServices(selection);
        var registry = new EditorCommandRegistry(() => services, () => stack);
        UndoStack.RegisterCommands(registry, stack, () => false);

        failWithConflict = true;
        var conflictOutcome = await registry.RunAsync("edit.undo");
        Assert.False(conflictOutcome.Ok);
        Assert.Equal(CommandErrorCodes.CommandFailed, conflictOutcome.Code);
        Assert.Contains("edit.force-undo", services.Toasts[^1].Actions!);
        Assert.True(stack.CanUndo); // stack unchanged on failure

        var forced = await registry.RunAsync("edit.force-undo");
        Assert.True(forced.Ok);
        Assert.False(stack.CanUndo);
        Assert.True(stack.CanRedo);
        var undoneOp = Assert.Single(appliedBatches[^1]);
        Assert.Equal(0.0, undoneOp["components"]!["icicle.Transform"]!.GetValue<double>());
        Assert.False(undoneOp.ContainsKey("expect"));

        var redone = await registry.RunAsync("edit.redo");
        Assert.True(redone.Ok);
        Assert.True(stack.CanUndo);
        Assert.Equal("redo:a1:False", actionLog[^1]);

        // Shift `~k` references when prepending a new inverse batch.
        var refBatch = new JsonObject
        {
            ["op"] = "reparent",
            ["entity"] = "~0",
            ["parent"] = "root",
            ["expect"] = new JsonObject { ["icicle.Name"] = "~0" },
        };
        var secondBatch = new JsonObject
        {
            ["op"] = "despawn",
            ["entity"] = "other",
        };
        await stack.GroupAsync(static _ => "Compound", g =>
        {
            g.Record(UndoWrite.FromInverse([refBatch]));
            g.Record(UndoWrite.FromInverse([secondBatch]));
            return Task.CompletedTask;
        });
        failWithConflict = false;
        await stack.UndoAsync();
        Assert.Equal(2, appliedBatches[^1].Count);
        Assert.Equal("~1", appliedBatches[^1][1]["entity"]!.GetValue<string>());
        Assert.Equal("~0", appliedBatches[^1][1]["expect"]!["icicle.Name"]!.GetValue<string>());
    }

    [Fact]
    public async Task DropRecipesBuildsComponentsForPlaceableKindsAndGeneratesUniqueIds()
    {
        Assert.True(DropRecipes.IsPlaceable("icicle.scene"));
        Assert.True(DropRecipes.IsPlaceable("icicle.mesh"));
        Assert.True(DropRecipes.IsPlaceable("icicle.vfx"));
        Assert.False(DropRecipes.IsPlaceable("icicle.texture"));
        Assert.Null(DropRecipes.Build("icicle.texture", "a.png", 0, 0, 0));

        var vfx = DropRecipes.Build("icicle.vfx", "assets/vfx/fountain.vfx", 1.5, 2.0, -3.0)!;
        Assert.Equal("icicle.vfx:assets/vfx/fountain.vfx", vfx["icicle.ParticleSystem"]!["effect"]!.GetValue<string>());
        var t = (JsonArray)vfx["icicle.Transform"]!["translation"]!;
        Assert.Equal(1.5, t[0]!.GetValue<double>());
        Assert.Equal(2.0, t[1]!.GetValue<double>());
        Assert.Equal(-3.0, t[2]!.GetValue<double>());

        var mesh = DropRecipes.Build("icicle.mesh", "cube.glb", 0, 0, 0)!;
        Assert.Equal("icicle.mesh:cube.glb", mesh["icicle.MeshRenderer"]!["mesh"]!.GetValue<string>());

        var scene = DropRecipes.Build("icicle.scene", "sub.scene", 0, 0, 0)!;
        Assert.Equal("icicle.scene:sub.scene", scene["icicle.SceneInstance"]!["scene"]!.GetValue<string>());

        var taken = new HashSet<string>(StringComparer.Ordinal) { "crate", "crate-2" };
        Assert.Equal("crate-3", DropRecipes.UniqueSceneId("crate", taken.Contains));
        Assert.Equal("barrel", await DropRecipes.UniqueSceneIdAsync("barrel", id => Task.FromResult(taken.Contains(id))));
    }

    [Fact]
    public async Task ConcurrentFileCompletionsAllEnterUndoHistory()
    {
        var stack = new UndoStack(Task.FromResult, new SelectionModel());
        var fileLog = new List<string>();
        var groups = Enumerable.Range(0, 128).Select(i =>
        {
            var gesture = stack.Begin(static _ => "Asset");
            gesture.Record(UndoWrite.FromAction(new RecordingAction(fileLog, i.ToString())));
            return gesture;
        }).ToArray();
        Parallel.ForEach(groups, gesture => gesture.End());
        Assert.Equal(groups.Length, stack.Depth);
        while (stack.CanUndo) await stack.UndoAsync();
        Assert.Equal(groups.Length, fileLog.Distinct().Count());
    }

    [Fact]
    public async Task UndoingAllRetainedChangesReturnsToThePositionOfTheLastDroppedChange()
    {
        var stack = new UndoStack(Task.FromResult, new SelectionModel());
        var initial = stack.Position;
        void Change()
        {
            var gesture = stack.Begin(static _ => "Change");
            gesture.Record(UndoWrite.FromInverse([new JsonObject { ["op"] = "despawn", ["entity"] = "e" }]));
            gesture.End();
        }

        Change();
        var saved = stack.Position;
        for (var i = 0; i < UndoStack.MaxDepth; i++) Change();
        while (stack.CanUndo) await stack.UndoAsync();
        Assert.NotEqual(initial, stack.Position);
        Assert.Equal(saved, stack.Position);

        var file = stack.Begin(static _ => "Asset");
        file.Record(UndoWrite.FromAction(new RecordingAction([], "mat")));
        file.End();
        Assert.Equal(saved, stack.Position);
        stack.Clear();
        Assert.Equal(initial, stack.Position);
    }

    [Fact]
    public async Task UndoStackCapsDepthAt256CancelsGesturesAndForwardsFileActions()
    {
        var selection = new SelectionModel();
        var rolledBack = 0;
        var fileLog = new List<string>();
        var mainStack = new UndoStack(
            ops => Task.FromResult<IReadOnlyList<JsonObject>>(ops),
            selection);
        var playStack = new UndoStack(
            ops =>
            {
                rolledBack += ops.Count;
                return Task.FromResult<IReadOnlyList<JsonObject>>(ops);
            },
            selection,
            files: mainStack);

        for (var i = 0; i < 260; i++)
        {
            await mainStack.GroupAsync(static _ => "Step", g =>
            {
                g.Record(UndoWrite.FromInverse([new JsonObject { ["op"] = "despawn", ["entity"] = $"e{i}" }]));
                return Task.CompletedTask;
            });
        }
        Assert.Equal(UndoStack.MaxDepth, mainStack.Depth);

        // Play stack forwards file actions onto mainStack.
        await playStack.GroupAsync(static _ => "Edit Asset", g =>
        {
            g.Record(UndoWrite.FromAction(new RecordingAction(fileLog, "mat")));
            return Task.CompletedTask;
        });
        await mainStack.UndoAsync();
        Assert.Equal<string>(["undo:mat:False"], fileLog);

        // Cancelling an open gesture restores previous selection and rolls back inverse ops.
        selection.Set(["before"]);
        var stopped = false;
        var gesture = playStack.Begin(static _ => "Drag", new UndoBeginOptions(Stop: () =>
        {
            stopped = true;
            return Task.CompletedTask;
        }));
        selection.Set(["during"]);
        gesture.Record(UndoWrite.FromInverse([new JsonObject { ["op"] = "despawn", ["entity"] = "temp" }]));
        await playStack.CancelAsync();
        Assert.True(stopped);
        Assert.Equal<string>(["before"], selection.Ids);
        Assert.Equal(1, rolledBack);
        Assert.False(playStack.CanUndo);
    }

    [Fact]
    public void GestureEndedWithPendingWritePushesOnPumpThreadBeforeLaterUndo()
    {
        var pump = new EditorTaskPump();
        var selection = new SelectionModel();
        var testThread = Environment.CurrentManagedThreadId;
        var applied = new List<(string Entity, int Thread)>();
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UndoStack stack = null!;
        Task<UndoLabel?> undo = null!;

        static UndoWrite Despawn(string entity) =>
            UndoWrite.FromInverse([new JsonObject { ["op"] = "despawn", ["entity"] = entity }]);

        pump.RunScoped(() =>
        {
            stack = new UndoStack(ops =>
            {
                applied.Add((ops[0]["entity"]!.GetValue<string>(), Environment.CurrentManagedThreadId));
                return Task.FromResult<IReadOnlyList<JsonObject>>(ops);
            }, selection, post: pump.Post);

            var earlier = stack.Begin(static _ => "Earlier");
            earlier.Record(Despawn("earlier"));
            earlier.End();

            var drag = stack.Begin(static _ => "Drag");
            drag.Record(Despawn("dragged"));
            drag.End(write.Task);
            undo = stack.UndoAsync();
        });

        var completer = new Thread(() => write.SetResult());
        completer.Start();
        completer.Join();
        Assert.True(SpinWait.SpinUntil(() => pump.PendingContinuations > 0 || undo.IsCompleted, 5000));
        Assert.Equal(1, stack.Depth);
        for (var i = 0; i < 20 && !undo.IsCompleted; i++)
        {
            pump.Drain();
            SpinWait.SpinUntil(() => pump.PendingContinuations > 0 || undo.IsCompleted, 5000);
        }
        Assert.True(undo.IsCompletedSuccessfully);

        Assert.Equal<(string, int)>([("dragged", testThread)], applied);
        Assert.Equal("Earlier", stack.UndoLabel!(MessageCatalog.EnUs));
        Assert.Equal("Drag", stack.RedoLabel!(MessageCatalog.EnUs));
    }

    [Fact]
    public void GestureEndedFromAHandlerWithoutAContextPushesInTheNextPumpDrain()
    {
        var pump = new EditorTaskPump();
        var stack = new UndoStack(
            static ops => Task.FromResult<IReadOnlyList<JsonObject>>(ops),
            new SelectionModel(),
            post: pump.Post);
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            var drag = stack.Begin(static _ => "Drag");
            drag.Record(UndoWrite.FromInverse([new JsonObject { ["op"] = "despawn", ["entity"] = "dragged" }]));
            drag.End(write.Task);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prev);
        }

        var completer = new Thread(() => write.SetResult());
        completer.Start();
        completer.Join();
        Assert.True(SpinWait.SpinUntil(() => pump.PendingContinuations > 0 || stack.Depth > 0, 5000));
        Assert.Equal(0, stack.Depth);

        pump.Drain();
        Assert.Equal(1, stack.Depth);
    }

    [Fact]
    public async Task RepeatedPreviewWritesWithoutExpectKeepOnlyTheOldestInverse()
    {
        var selection = new SelectionModel();
        var appliedBatches = new List<IReadOnlyList<JsonObject>>();
        var stack = new UndoStack(ops =>
        {
            appliedBatches.Add(ops);
            return Task.FromResult<IReadOnlyList<JsonObject>>(ops);
        }, selection);

        var gesture = stack.Begin(static _ => "Move");
        for (var i = 0; i < 200; i++)
        {
            gesture.Record(UndoWrite.FromInverse([new JsonObject
            {
                ["op"] = "insert",
                ["entity"] = "#1",
                ["components"] = new JsonObject { ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray(i, 0, 0) } },
                ["restore"] = true,
            }]));
        }
        gesture.End();
        await stack.UndoAsync();

        var op = Assert.Single(Assert.Single(appliedBatches));
        Assert.Equal(0, op["components"]!["icicle.Transform"]!["translation"]![0]!.GetValue<int>());
        Assert.False(op.ContainsKey("expect"));
    }

    [Fact]
    public async Task SelectionCommandsUpdateStore()
    {
        var selection = new SelectionModel();
        var services = new MinimalServices(selection);
        var stack = new UndoStack(static _ => Task.FromResult<IReadOnlyList<JsonObject>>([]), selection);
        var registry = new EditorCommandRegistry(() => services, () => stack);
        selection.RegisterCommands(registry, () => Task.FromResult<IReadOnlyList<string>>(["a", "b", "c"]));

        Assert.True((await registry.RunAsync("selection.set", new JsonObject { ["entities"] = new JsonArray("a", "b"), ["active"] = "a" })).Ok);
        Assert.Equal("a", selection.ActiveEntity);
        Assert.True((await registry.RunAsync("selection.invert")).Ok);
        Assert.Equal<string>(["c"], selection.Ids);
        Assert.True((await registry.RunAsync("selection.all")).Ok);
        Assert.Equal<string>(["a", "b", "c"], selection.Ids);
        Assert.True((await registry.RunAsync("selection.none")).Ok);
        Assert.Empty(selection.Ids);
    }
}
