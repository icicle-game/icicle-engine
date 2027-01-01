using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed partial class GameplayRecordingTests
{
    private static App Game() => App.Create(new AppOptions([InputPlugin.Instance, InspectionPlugin.Instance]));

    [Fact]
    public async Task KeysTypedIntoAFieldStayPrivateThroughRepeatsAndRelease()
    {
        var typing = true;
        await using var app = App.Create(new AppOptions([
            InputPlugin.Instance,
            new PluginDefinition("game.field", register: [SystemDefinition.Define(
                "game.field", on: CoreSchedules.First, after: [HostInputPlugin.DrainSystemId], run: (InputFrameStore input) =>
                {
                    if (typing && input.Events.Count > 0) input.MarkTyped(0);
                })]),
        ]));
        await app.StartAsync();
        var input = app.World.Resource<InputFrameStore>();
        var recorder = new GameplayRecorder(app, seed: 4);
        var privateKey = new KeyInputEvent("main", KeyPhase.Down, "KeyP", "p");
        input.Queue([privateKey, new TextInputEvent("main", "p")]);
        app.Step(.01);
        typing = false;
        input.Queue([privateKey with { Repeat = true }, privateKey with { Phase = KeyPhase.Up }]);
        app.Step(.01);
        var snapshot = recorder.Snapshot();
        Assert.DoesNotContain("KeyP", RunScriptCodec.Emit(snapshot));
        Assert.Equal(4, snapshot.Recording!.Omitted);
        input.Queue([privateKey, privateKey with { Phase = KeyPhase.Up }]);
        app.Step(.01);
        Assert.Contains("KeyP", RunScriptCodec.Emit(recorder.Snapshot()));
    }

    [Fact]
    public async Task ARecordingHoldsTheKeyAndNeverWhatItTypes()
    {
        await using var app = Game();
        await app.StartAsync();
        var input = app.World.Resource<InputFrameStore>();
        var recorder = new GameplayRecorder(app, seed: 0);
        var enter = new KeyInputEvent("main", KeyPhase.Down, "Enter", "Enter");
        input.Queue([
            new KeyInputEvent("main", KeyPhase.Down, "KeyE", "é", Modifiers: InputModifier.Shift),
            new KeyInputEvent("main", KeyPhase.Down, "KeyB", "لا"),
            new KeyInputEvent("main", KeyPhase.Down, "Space", " "),
            enter,
        ]);
        app.OnStep(() => input.Consume(3));
        app.Step(.01);
        var recorded = Assert.Single(recorder.Snapshot().Steps).Params!["events"]!.AsArray().Select(static e => HostInputCodec.Decode(new JsonFields((JsonObject)e!)));
        Assert.Equal([
            new KeyInputEvent("main", KeyPhase.Down, "KeyE", "", Modifiers: InputModifier.Shift),
            new KeyInputEvent("main", KeyPhase.Down, "KeyB", ""),
            new KeyInputEvent("main", KeyPhase.Down, "Space", " "),
            // A menu that the UI has handled needs it again.
            enter,
        ], recorded);
        Assert.Equal(0, recorder.Snapshot().Recording!.Omitted);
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

    [Theory]
    [InlineData(false, AssetState.Ready)]
    [InlineData(true, AssetState.Loading)]
    public async Task AGameThatGoesAnotherWayGetsItsAssetsWhenTheyAreReadyUnlessItIsThePublishedOne(bool published, AssetState comes)
    {
        static App Create() => App.Create(new AppOptions([InspectionPlugin.Instance, new PluginDefinition("game.test", register: [
            MemoryAssetSource.FromText("game.files", new Dictionary<string, string> { ["old.bin"] = "abc", ["new.bin"] = "def" }),
            AssetKindDefinition.DefineSync("game.text", static (_, _) => "ok")])]));
        await using var original = Create();
        await original.StartAsync();
        var recorder = new GameplayRecorder(original, 0);
        original.Assets.Load("game.text:old.bin");
        for (var step = 0; step < 4; step++)
        {
            await original.Assets.SettledAsync();
            original.Step(.01);
        }
        var script = recorder.Snapshot();
        if (published) script = script with { Recording = script.Recording! with { Machine = new("", "", "", "", 1) } };

        await using var changed = Create();
        await changed.StartAsync();
        var runner = new ScriptRunner(changed, script, new RunScriptOptions(GoOn: true));
        await runner.StepFrameAsync();
        Assert.Equal(1, runner.Differs);
        var other = changed.Assets.Load("game.text:new.bin");
        await runner.StepFrameAsync();

        Assert.Equal(comes, changed.Assets.GetState(other));
    }

    /// <summary>Nothing of the World shows it, so the run comes out the same while the game waits.</summary>
    [Fact]
    public async Task AnAssetThatTheRecordingDoesNotNameIsToldOf()
    {
        static App Create() => App.Create(new AppOptions([InspectionPlugin.Instance, new PluginDefinition("game.test", register: [
            MemoryAssetSource.FromText("game.files", new Dictionary<string, string> { ["old.bin"] = "abc", ["new.bin"] = "def" }),
            AssetKindDefinition.DefineSync("game.text", static (_, _) => "ok")])]));
        await using var original = Create();
        await original.StartAsync();
        var recorder = new GameplayRecorder(original, 0);
        original.Assets.Load("game.text:old.bin");
        for (var step = 0; step < 4; step++)
        {
            await original.Assets.SettledAsync();
            original.Step(.01);
        }

        await using var changed = Create();
        await changed.StartAsync();
        changed.Assets.Load("game.text:old.bin");
        var added = changed.Assets.Load("game.text:new.bin");
        var runner = new ScriptRunner(changed, recorder.Snapshot(), new RunScriptOptions(GoOn: true));
        await runner.RunToAsync(4);

        Assert.Equal((null, AssetState.Loading), (runner.Differs, changed.Assets.GetState(added)));
        Assert.Equal(["game.text:new.bin"], runner.LeftOut);

        // After the recording it comes.
        await runner.StepFrameAsync();
        Assert.Equal(AssetState.Ready, changed.Assets.GetState(added));
        Assert.Empty(runner.LeftOut);
    }

    /// <summary>Assets are there earlier than when it was recorded, for a replay waits for each.</summary>
    [Fact]
    public async Task AnAssetThatComesLaterInTheRecordingIsNotToldOfWhenTheRunEndsBefore()
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        static App Create(Task read) => App.Create(new AppOptions([InspectionPlugin.Instance, new PluginDefinition("game.test", register: [
            MemoryAssetSource.FromText("game.files", new Dictionary<string, string> { ["slow.bin"] = "abc" }),
            AssetKindDefinition.DefineAsync<string>("game.text", async (_, _) => { await read; return "ok"; })])]));
        await using var original = Create(read.Task);
        await original.StartAsync();
        var recorder = new GameplayRecorder(original, 0);
        original.Assets.Load("game.text:slow.bin");
        for (var step = 0; step < 3; step++) original.Step(.01);
        read.SetResult();
        await original.Assets.SettledAsync();
        original.Step(.01);

        await using var again = Create(Task.CompletedTask);
        await again.StartAsync();
        var slow = again.Assets.Load("game.text:slow.bin");
        var runner = new ScriptRunner(again, recorder.Snapshot(), new RunScriptOptions(GoOn: true));
        await runner.RunToAsync(2);
        Assert.Equal(AssetState.Loading, again.Assets.GetState(slow));
        Assert.Empty(runner.LeftOut);
        await runner.RunToAsync(4);
        Assert.Equal((null, AssetState.Ready), (runner.Differs, again.Assets.GetState(slow)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARunThatIsInterruptedOnItsWayStopsThere(bool inACall)
    {
        using var interrupt = new CancellationTokenSource();
        await using var app = App.Create(new AppOptions([InspectionPlugin.Instance]));
        await app.StartAsync();
        var script = inACall ? new RunScript(RunScript.CurrentFormat, [new(3, "world.hash"), new(3, "world.hash")]) : new RunScript(RunScript.CurrentFormat, []);
        var runner = new ScriptRunner(app, script);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunToAsync(1_000, new ScriptRunnerHooks(AfterStep: step =>
        {
            if (step == 3) interrupt.Cancel();
            return ValueTask.CompletedTask;
        }), interrupt.Token));
        Assert.Equal(3, runner.Frame);
        Assert.All(runner.GetReport().Steps, static call => Assert.Null(call.Error));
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
            e => Assert.Equal(new KeyInputEvent("main", KeyPhase.Down, "KeyE", ""), e),
            e => Assert.Equal(new KeyInputEvent("main", KeyPhase.Up, "KeyE", ""), e));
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

    private sealed class BrokenDoorException(string message) : Exception(message);

    /// <summary>A game that fails in the Step in which the player presses B: in Update, or before that, where the UI handles input.</summary>
    private static App Breaking(bool early = false) => App.Create(new AppOptions([
        InputPlugin.Instance, InspectionPlugin.Instance,
        new PluginDefinition("game.door", register: [SystemDefinition.Define(
            "game.door",
            on: early ? CoreSchedules.First : CoreSchedules.Update,
            after: early ? [HostInputPlugin.DrainSystemId] : [],
            run: static (InputFrameStore input) =>
            {
                if (input.Events.OfType<KeyInputEvent>().Any(static key => key.Code == "KeyB")) throw new BrokenDoorException("private-message");
            })]),
    ]));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheStepThatFailsIsRecordedAndFailsAgain(bool early)
    {
        await using var app = Breaking(early);
        await app.StartAsync();
        var recorder = new GameplayRecorder(app, seed: 0);
        var input = app.World.Resource<InputFrameStore>();
        app.Step(.01);
        input.Queue([new KeyInputEvent("main", KeyPhase.Down, "KeyE", "e")]);
        app.Step(.02);
        input.Queue([new KeyInputEvent("main", KeyPhase.Down, "KeyB", "b")]);
        Assert.Throws<BrokenDoorException>(() => app.Step(.03));

        var recording = RunScriptCodec.Read(RunScriptCodec.Emit(recorder.Snapshot()));
        Assert.Equal([.01, .02, .03], recording.Recording!.Deltas);
        Assert.Equal([1, 2], recording.Steps.Select(static step => step.Frame));

        await using var copy = Breaking(early);
        await copy.StartAsync();
        var runner = new ScriptRunner(copy, recording);
        Assert.Equal(1, await runner.StepFrameAsync());
        Assert.Equal(2, await runner.StepFrameAsync());
        await Assert.ThrowsAsync<BrokenDoorException>(() => runner.StepFrameAsync());
    }

    [Fact]
    public async Task AStepThatFailsBeforeItTakesInputDoesNotRepeatThatOfTheLast()
    {
        var fail = false;
        await using var app = App.Create(new AppOptions([
            InputPlugin.Instance,
            new PluginDefinition("game.early", register: [SystemDefinition.Define("game.early", on: CoreSchedules.First, before: [HostInputPlugin.DrainSystemId], run: _ =>
            {
                if (fail) throw new BrokenDoorException("");
            })]),
        ]));
        await app.StartAsync();
        var recorder = new GameplayRecorder(app, seed: 0);
        app.World.Resource<InputFrameStore>().Queue([new KeyInputEvent("main", KeyPhase.Down, "KeyE", "e")]);
        app.Step(.01);
        fail = true;
        Assert.Throws<BrokenDoorException>(() => app.Step(.01));
        Assert.Equal(0, Assert.Single(recorder.Snapshot().Steps).Frame);
        Assert.Equal(2, recorder.Snapshot().Recording!.Deltas.Count);
    }

    [Fact]
    public async Task DrawingAgainIsNotAStep()
    {
        await using var app = Game();
        await app.StartAsync();
        var recorder = new GameplayRecorder(app, seed: 0);
        app.Step(.01);
        Assert.True(app.Redraw());
        app.Step(.01);
        Assert.Equal(2, recorder.Snapshot().Recording!.Deltas.Count);
    }

    [Fact]
    public async Task ARecordingWrittenPieceByPieceReadsLikeOneWrittenAtOnce()
    {
        await using var app = Breaking();
        await app.StartAsync();
        var input = app.World.Resource<InputFrameStore>();
        var whole = new GameplayRecorder(app, seed: 7, scene: "Assets/Door.scene", hashEvery: 2);
        var pieces = new GameplayRecorder(app, seed: 7, scene: "Assets/Door.scene", hashEvery: 2);
        var text = "";
        void Write() => text += RunScriptCodec.Emit(pieces.Take()(), continues: text.Length > 0);

        // Nothing is pressed at first, so that the file begins without any input.
        app.Step(.01);
        Write();
        input.Queue([new KeyInputEvent("main", KeyPhase.Down, "KeyE", "e"), new TextInputEvent("main", "e")]);
        app.Step(.02);
        app.Step(.03);
        app.Step(.04);
        Write();
        // One without a Step says nothing.
        Write();
        input.Queue([new KeyInputEvent("main", KeyPhase.Down, "KeyB", "b")]);
        Assert.Throws<BrokenDoorException>(() => app.Step(.05));
        Write();

        var read = RunScriptCodec.Read(text);
        var expected = RunScriptCodec.Read(RunScriptCodec.Emit(whole.Snapshot()));
        Assert.Equal(RunScriptCodec.Emit(expected), RunScriptCodec.Emit(read));
        Assert.Equal([.01, .02, .03, .04, .05], read.Recording!.Deltas);
        Assert.Equal([2, 4], read.Recording.Hashes.Index().Where(static h => h.Item.Length > 0).Select(static h => h.Index + 1));
        Assert.Equal([1, 4], read.Steps.Select(static step => step.Frame));
        Assert.Equal((7u, "Assets/Door.scene", 1), (read.Recording.Seed, read.Recording.Scene, read.Recording.Omitted));
        Assert.Null(read.Recording.Machine);
        Assert.Null(read.Recording.Failure);
    }

    [Fact]
    public void ARecordingSaysWhereItRanAndHowItEnded()
    {
        var recording = new RunRecording(1, "", "linux-x64 aot 5", "", [.01, .02], ["", ""], 0)
        {
            Machine = new("Unix 6.8.0.0", "x64 Avx2 Fma", "Some GPU", "parallel", 14),
            Failure = new("ICICLE-STEP-1", 2, "Game.BrokenDoorException", ["Game.Door.Open", "Game.Door.Step"]),
        };
        var read = RunScriptCodec.Read(RunScriptCodec.Emit(new RunScript(RunScript.CurrentFormat, [], recording))).Recording!;
        Assert.Equal(recording.Machine, read.Machine);
        Assert.Equal(("ICICLE-STEP-1", 2, "Game.BrokenDoorException"), (read.Failure!.Code, read.Failure.Step, read.Failure.Exception));
        Assert.Equal(["Game.Door.Open", "Game.Door.Step"], read.Failure.Stack);
    }

    [Theory]
    [InlineData("deltas = [0.1]\nhashes = [\"\", \"\"]")]
    [InlineData("deltas = [-0.1]")]
    [InlineData("deltas = [0.1]\nhashes = [\"short\"]")]
    [InlineData("deltas = [0.1]\nomitted = -1")]
    [InlineData("deltas = [0.1]\nassets = [{ frame = 1, handle = 1, outcome = \"loaded\" }]")]
    public void ABrokenRecordingIsRefused(string part)
    {
        var text = $"format = \"icicle.run@1\"\n[recording]\nseed = 0\nscene = \"\"\nbuild = \"\"\ncontent = \"\"\n[[recording.parts]]\n{part}\n";
        Assert.StartsWith("Invalid gameplay recording:", Assert.Throws<IcicleError>(() => RunScriptCodec.Read(text)).Message);
    }

    [IcicleResource("game.Purse")]
    private partial struct Purse
    {
        public uint Coins;
    }

    /// <summary>A game without Inspection that counts the steps to the right, from what it saved before, and fails at the third.</summary>
    private static async Task<App> WalkingAsync(uint coins)
    {
        var app = App.Create(new AppOptions([
            InputPlugin.Instance,
            new PluginDefinition("game.walk", register: [Purse.Definition, SystemDefinition.Define(
                "game.walk", on: CoreSchedules.Update, run: static (InputFrameStore input, ResMut<Purse> purse) =>
                {
                    var steps = purse.Value.Coins % 10 + (uint)input.Events.OfType<KeyInputEvent>().Count();
                    if (steps == 3) throw new BrokenDoorException("");
                    purse.Value = new Purse { Coins = purse.Value.Coins / 10 * 10 + steps };
                })],
                startSync: (ctx, _) => ctx.World.SetResource(new Purse { Coins = coins })),
        ]));
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task AGameWithoutInspectionPlaysARecordingUpToItsFailure()
    {
        await using var app = await WalkingAsync(coins: 0);
        var size = (Width: 320, Height: 200, Scale: 1.5f);
        var recorder = new GameplayRecorder(app, seed: 0, windowSize: () => size);
        var input = app.World.Resource<InputFrameStore>();
        var right = new KeyInputEvent("main", KeyPhase.Down, "ArrowRight", "ArrowRight");
        app.Step(.01);
        input.Queue([right]);
        app.Step(.02);
        size = (640, 400, 2f);
        app.Step(.03);
        input.Queue([right, right]);
        Assert.Throws<BrokenDoorException>(() => app.Step(.04));
        var recording = RunScriptCodec.Read(RunScriptCodec.Emit(recorder.Snapshot()));

        await using var same = await WalkingAsync(coins: 0);
        var sizes = new List<(int Step, int Width, int Height, float Scale)>();
        RecordingPlayer? playing = null;
        var player = playing = new RecordingPlayer(same, recording, (width, height, scale) => sizes.Add((playing!.Done, width, height, scale)));
        Assert.Equal(4, player.Count);
        for (var i = 0; i < 3; i++) await player.StepAsync();
        await Assert.ThrowsAsync<BrokenDoorException>(() => player.StepAsync());
        Assert.Equal((3, null), (player.Done, player.Differs));
        Assert.Equal([(0, 320, 200, 1.5f), (2, 640, 400, 2f)], sizes);

        // Another purse makes another World from the first Step on, and the game still fails at the same one.
        await using var richer = await WalkingAsync(coins: 50);
        player = new RecordingPlayer(richer, recording);
        for (var i = 0; i < 3; i++) await player.StepAsync();
        await Assert.ThrowsAsync<BrokenDoorException>(() => player.StepAsync());
        Assert.Equal(1, player.Differs);
    }

    [Fact]
    public async Task ARecordingWithOtherCallsIsNotPlayedWithoutInspection()
    {
        await using var app = await WalkingAsync(coins: 0);
        var script = new RunScript(RunScript.CurrentFormat, [new RunScriptStep(0, "world.despawn")], new RunRecording(0, "", "", "", [.01], [""], 0));
        Assert.Contains("world.despawn", Assert.Throws<IcicleError>(() => new RecordingPlayer(app, script)).Message);
    }
}
