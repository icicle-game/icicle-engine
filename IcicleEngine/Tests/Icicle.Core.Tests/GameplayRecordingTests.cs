using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class GameplayRecordingTests
{
    private static App Game() => App.Create(new AppOptions([InputPlugin.Instance, InspectionPlugin.Instance]));

    [Fact]
    public async Task UiConsumedKeysStayPrivateThroughRepeatsAndRelease()
    {
        await using var app = Game();
        await app.StartAsync();
        var input = app.World.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame)!;
        var consuming = true;
        app.OnStep(() => { if (consuming) input.Consume(0); });
        var recorder = new GameplayRecorder(app, seed: 4);
        var privateKey = new KeyInputEvent("main", KeyPhase.Down, "KeyP", "p");
        input.Queue([privateKey, new TextInputEvent("main", "p")]);
        app.Step(.01);
        consuming = false;
        input.Queue([privateKey with { Repeat = true }, privateKey with { Phase = KeyPhase.Up }]);
        app.Step(.01);
        var snapshot = recorder.Snapshot();
        Assert.DoesNotContain("KeyP", RunScriptCodec.Emit(snapshot));
        Assert.Equal(4, snapshot.Recording!.Omitted);
        input.Queue([privateKey, privateKey with { Phase = KeyPhase.Up }]);
        app.Step(.01);
        Assert.Contains("KeyP", RunScriptCodec.Emit(recorder.Snapshot()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplayHonorsTheRecordedAssetCommitStepAndOutcome(bool fail)
    {
        static App Create(Task ready, bool fail)
        {
            var asset = AssetKindDefinition.DefineAsync<string>("game.async", async (_, _) =>
            {
                await ready;
                return fail ? throw new InvalidDataException("private") : "ok";
            });
            var source = MemoryAssetSource.FromText("game.files", new Dictionary<string, string> { ["test.bin"] = "abc" });
            return App.Create(new AppOptions([InspectionPlugin.Instance, new PluginDefinition("game.test", register: [source, asset])]));
        }
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var original = Create(gate.Task, fail);
        await original.StartAsync();
        var recorder = new GameplayRecorder(original, 0);
        var handle = original.Assets.Load("game.async:test.bin");
        original.Step(.02);
        Assert.Equal(AssetState.Loading, original.Assets.GetState(handle));
        gate.SetResult();
        await original.Assets.SettledAsync();
        original.Step(.01);
        var expected = fail ? AssetState.Failed : AssetState.Ready;
        Assert.Equal(expected, original.Assets.GetState(handle));
        var text = RunScriptCodec.Emit(recorder.Snapshot());
        Assert.DoesNotContain("private", text);
        await using var copy = Create(Task.CompletedTask, fail);
        await copy.StartAsync();
        var replay = new ScriptRunner(copy, RunScriptCodec.Read(text));
        var reloaded = copy.Assets.Load("game.async:test.bin");
        await replay.StepFrameAsync();
        Assert.Equal(AssetState.Loading, copy.Assets.GetState(reloaded));
        await replay.StepFrameAsync();
        Assert.Equal(expected, copy.Assets.GetState(reloaded));
        Assert.False(copy.Assets.HasPendingWork);
    }


    [Fact]
    public async Task OrderedInputAndUnequalStepsRoundTripWithoutPrivateHostData()
    {
        await using var app = Game();
        await app.StartAsync();
        var input = app.World.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame)!;
        var recording = new GameplayRecorder(app, seed: 17);
        input.Queue([
            new KeyInputEvent("main", KeyPhase.Down, "KeyE", "é"),
            new KeyInputEvent("main", KeyPhase.Up, "KeyE", "é"),
            new TextInputEvent("main", "private-text"),
            new ImeInputEvent("main", ImePhase.Commit, "private-ime"),
            new DropInputEvent("main", 1, 2, ["private-file"]),
        ]);
        app.Step(0);
        input.Queue([new GamepadInputEvent("main", 4, true, GamepadButton.A, [.2f, -.3f])]);
        app.Step(.03125);
        app.Step(1.0 / 60.0);
        var toml = RunScriptCodec.Emit(recording.Snapshot());
        Assert.DoesNotContain("private", toml);
        var restored = RunScriptCodec.Read(toml);
        Assert.Equal(17u, restored.Recording!.Seed);
        Assert.Equal(3, restored.Recording.Omitted);
        Assert.Equal([0.0, .03125, 1.0 / 60.0], restored.Recording.Deltas);
        Assert.Equal(3, restored.Recording.Hashes.Count);
        await using var play = Game();
        await play.StartAsync();
        var frames = play.World.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame)!;
        var runner = new ScriptRunner(play, restored);
        await runner.StepFrameAsync();
        Assert.Collection(frames.Events,
            e => Assert.Equal(new KeyInputEvent("main", KeyPhase.Down, "KeyE", "é"), e),
            e => Assert.Equal(new KeyInputEvent("main", KeyPhase.Up, "KeyE", "é"), e));
        await runner.StepFrameAsync();
        Assert.Equal(.03125, play.Clock.UnscaledDelta);
        Assert.Equal(4, Assert.IsType<GamepadInputEvent>(Assert.Single(frames.Events)).GamepadId);
        await runner.StepFrameAsync();
        Assert.Empty(frames.Events);
        Assert.Equal(app.Clock.UnscaledElapsed, play.Clock.UnscaledElapsed);
        Assert.Equal(restored.Recording.Hashes[^1], WorldHasher.Compute(play.World).Hash);
    }

    [Fact]
    public async Task AWholeRecordingKeepsWhatWasTypedAndRunsUpToAnyOfItsStepsWithoutDrawingThemAll()
    {
        var drawn = new List<string>();
        App Create(string name) => App.Create(new AppOptions([
            InputPlugin.Instance, InspectionPlugin.Instance,
            new PluginDefinition("game.draw", register: [SystemDefinition.Define("game.draw", on: CoreSchedules.Render, run: _ => drawn.Add(name))]),
        ]));
        await using var app = Create("first");
        await app.StartAsync();
        var input = app.World.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame)!;
        var recorder = new GameplayRecorder(app, seed: 0, whole: true, hashEvery: 60);
        for (var step = 1; step <= 130; step++)
        {
            if (step == 65) input.Queue([new TextInputEvent("main", "typed"), new KeyInputEvent("main", KeyPhase.Down, "KeyE", "e")]);
            app.Step(.01);
        }
        var whole = recorder.Snapshot();
        Assert.Equal([60, 120], whole.Recording!.Hashes.Index().Where(static h => h.Item.Length > 0).Select(static h => h.Index + 1));
        Assert.Equal(0, whole.Recording.Omitted);

        await using var copy = Create("copy");
        await copy.StartAsync();
        var part = recorder.Snapshot(70);
        Assert.Equal(70, part.Recording!.Deltas.Count);
        drawn.Clear();
        var runner = new ScriptRunner(copy, part, new RunScriptOptions(DrawEvery: 30));
        var frames = copy.World.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame)!;
        while (runner.Frame < 65) await runner.StepFrameAsync();
        Assert.Equal(["typed"], frames.Events.OfType<TextInputEvent>().Select(static text => text.Text));
        while (runner.Frame < 70) await runner.StepFrameAsync();
        // The 30th and the 60th, the one before what was typed, and the last.
        Assert.Equal(4, drawn.Count);
        Assert.Equal(70u, copy.World.GetResource(CoreResources.Time).Frame);
    }
}
