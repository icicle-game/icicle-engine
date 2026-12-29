using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

public sealed class DevConsoleTests
{
    private static readonly ConsoleVariable EnemySpeed =
        new("mygame.enemySpeed", FieldSchema.F32.Default(4f).Bounds(0, 20), "How fast enemies walk, in metres a second.");
    private static readonly ConsoleVariable GodMode = new("mygame.godMode", FieldSchema.Bool, "Nothing hurts the player.");
    private static readonly ConsoleVariable Difficulty = new("mygame.difficulty", FieldSchema.EnumOf("easy", "normal", "hard").Default("normal"));
    private static readonly ConsoleVariable Wind = new("mygame.wind", FieldSchema.Vec3f.Default(new[] { 1f, 0f, 0f }));
    private static readonly ConsoleVariable Waves = new("mygame.waves", FieldSchema.U32.Default(3u));
    private static readonly ConsoleVariable Motto = new("mygame.motto", FieldSchema.FixedString(32));

    private sealed class Game(App app, List<string> calls, HostInputQueue input) : IAsyncDisposable
    {
        public App App => app;
        public World World => app.World;
        public List<string> Calls => calls;
        public HostInputQueue Input => input;
        public ConsoleValues Values => app.World.GetObjectResource(ConsoleValues.Resource)!;
        public DevConsole Console => app.World.GetObjectResource(DevConsole.Resource)!;

        public string Run(string line) => string.Join("\n", Console.Run(line).Select(static l => (l.IsError ? "! " : "") + l.Text));

        public InputStateStore State => app.World.GetObjectResource<InputStateStore>(InputPlugin.InputState)!;

        public void Step(params HostInputEvent[] events)
        {
            input.Push(events);
            app.Step(0.01);
        }

        /// <summary>Presses and lifts keys as a keyboard does: each with the text it types, if any.</summary>
        public void Type(params string[] keys) => Step([.. keys.SelectMany(static key => Key(key))]);

        // "`", "Tab", "Ctrl+KeyV", or any other text, which is typed letter by letter.
        private static IEnumerable<HostInputEvent> Key(string key)
        {
            if (key == "`") return [Down("Backquote"), new TextInputEvent("main", "`"), Up("Backquote")];
            var control = key.StartsWith("Ctrl+", StringComparison.Ordinal);
            var code = control ? key[5..] : key;
            if (code is "Tab" or "Enter" or "Escape" or "Backspace" or "Delete" or "Home" or "End" or "PageUp" or "PageDown" || control || code.StartsWith("Arrow", StringComparison.Ordinal))
                return [Down(code, control ? InputModifier.Control : InputModifier.None), Up(code)];
            return key.SelectMany(static c => new HostInputEvent[] { Down($"Key{char.ToUpperInvariant(c)}"), new TextInputEvent("main", $"{c}"), Up($"Key{char.ToUpperInvariant(c)}") });
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    private static KeyInputEvent Down(string code, InputModifier modifiers = InputModifier.None) => new("main", KeyPhase.Down, code, "", Modifiers: modifiers);

    private static KeyInputEvent Up(string code) => new("main", KeyPhase.Up, code, "");

    private static async Task<Game> StartAsync(params IRegistrable[] more)
    {
        var calls = new List<string>();
        var spawn = new ConsoleCommand(
            "mygame.spawn",
            "Spawns enemies.",
            call =>
            {
                calls.Add($"{call.Arguments[0]} x{call.Arguments[1]}");
                call.Print($"{call.Arguments[1]} spawned");
            },
            ("kind", FieldSchema.EnumOf("bat", "wolf")),
            ("count", FieldSchema.U32.Bounds(1, 50)));
        var input = new HostInputQueue();
        var app = App.Create(new AppOptions(
            [new PluginDefinition("mygame", requires: [InputPlugin.Instance, DevConsolePlugin.Instance], register: [EnemySpeed, GodMode, Difficulty, Wind, Waves, Motto, spawn, .. more])],
            Host: new MultithreadedHost(input: input)));
        await app.StartAsync();
        return new Game(app, calls, input);
    }

    [Fact]
    public async Task AVariableIsSetByNameAndReadByTheGame()
    {
        await using var game = await StartAsync();
        Assert.Equal(4f, game.Values.Get<float>(EnemySpeed));
        Assert.Equal("mygame.enemySpeed = 7.5", game.Run("mygame.enemySpeed 7.5"));
        Assert.Equal(7.5f, game.Values.Get<float>(EnemySpeed));

        // The name in any case, and "=" as people write it.
        Assert.Equal("mygame.enemySpeed = 3", game.Run("MyGame.EnemySpeed=3"));
        game.Run("mygame.godMode on; mygame.difficulty HARD; mygame.wind 0, 2.5, -1; mygame.waves 9");
        Assert.True(game.Values.Get<bool>(GodMode));
        Assert.Equal("hard", game.Values.Get<string>(Difficulty));
        Assert.Equal([0f, 2.5f, -1f], game.Values.Get<float[]>(Wind));
        Assert.Equal(9u, game.Values.Get<uint>(Waves));
        Assert.Equal("mygame.motto = \"to; the = end\"", game.Run("mygame.motto \"to; the = end\""));
        Assert.Equal("to; the = end", game.Values.Get<string>(Motto));
    }

    [Fact]
    public async Task ANameAloneTellsTheValueAndWhatItTakes()
    {
        await using var game = await StartAsync();
        Assert.Equal(
            "mygame.enemySpeed = 4\n  a number from 0 to 20, default 4\n  How fast enemies walk, in metres a second.",
            game.Run("mygame.enemySpeed"));
        Assert.Equal("mygame.godMode = false\n  true or false, default false\n  Nothing hurts the player.", game.Run("mygame.godMode"));
        Assert.Equal("mygame.difficulty = normal\n  easy, normal or hard, default normal", game.Run("mygame.difficulty"));
        Assert.Equal("mygame.wind = 1 0 0\n  3 numbers, default 1 0 0", game.Run("mygame.wind"));
        game.Run("mygame.waves 4");
        Assert.Equal("mygame.waves = 4\n  a whole number, default 3, set here", game.Run("mygame.waves"));
    }

    [Theory]
    [InlineData("mygame.enemySpeed 21", "mygame.enemySpeed takes a number from 0 to 20, not \"21\".")]
    [InlineData("mygame.enemySpeed fast", "mygame.enemySpeed takes a number from 0 to 20, not \"fast\".")]
    [InlineData("mygame.enemySpeed NaN", "mygame.enemySpeed takes a number from 0 to 20, not \"NaN\".")]
    [InlineData("mygame.enemySpeed 1 2", "mygame.enemySpeed takes a number from 0 to 20, not \"1 2\".")]
    [InlineData("mygame.godMode maybe", "mygame.godMode takes true or false, not \"maybe\".")]
    [InlineData("mygame.difficulty hrad", "mygame.difficulty takes easy, normal or hard, not \"hrad\".")]
    [InlineData("mygame.waves 2.5", "mygame.waves takes a whole number, not \"2.5\".")]
    [InlineData("mygame.waves -1", "mygame.waves takes a whole number, not \"-1\".")]
    [InlineData("mygame.wind 1 2", "mygame.wind takes 3 numbers, not \"1 2\".")]
    [InlineData("mygame.motto \"longer than the thirty-two bytes there are\"", "mygame.motto takes a text of up to 32 bytes, not \"longer than the thirty-two bytes there are\".")]
    [InlineData("mygame.enemySped 5", "There is no \"mygame.enemySped\". Did you mean mygame.enemySpeed?")]
    [InlineData("xyzzy", "There is no \"xyzzy\". \"help <text>\" lists the names that contain a text.")]
    [InlineData("mygame.spawn bat", "mygame.spawn takes: kind (bat or wolf), count (a whole number from 1 to 50).")]
    [InlineData("mygame.spawn bat 90", "mygame.spawn: count takes a whole number from 1 to 50, not \"90\".")]
    [InlineData("reset", "reset takes the name of a variable, or all.")]
    [InlineData("reset mygame.spawn", "There is no variable \"mygame.spawn\".")]
    public async Task WhatCannotBeDoneIsSaidAndChangesNothing(string line, string error)
    {
        await using var game = await StartAsync();
        Assert.Equal("! " + error, game.Run(line));
        Assert.Equal(4f, game.Values.Get<float>(EnemySpeed));
        Assert.Empty(game.Calls);
    }

    [Fact]
    public async Task ResetBringsBackWhatHeldBefore()
    {
        await using var game = await StartAsync();
        game.App.Clock.Scale = 0.5;
        game.Run("mygame.enemySpeed 9; mygame.waves 8; app.timeScale 2; app.timeScale 3");
        Assert.Equal(3, game.App.Clock.Scale);
        Assert.Equal("mygame.enemySpeed = 4", game.Run("reset mygame.enemySpeed"));
        Assert.Equal(4f, game.Values.Get<float>(EnemySpeed));
        Assert.Equal(8u, game.Values.Get<uint>(Waves));
        Assert.Equal("app.timeScale = 0.5\nmygame.waves = 3", game.Run("reset all"));
        Assert.Equal(0.5, game.App.Clock.Scale);
        Assert.Equal(3u, game.Values.Get<uint>(Waves));
        Assert.Equal("Nothing is set here.", game.Run("reset all"));
    }

    [Fact]
    public async Task ACommandOfTheGameRunsWithItsArguments()
    {
        await using var game = await StartAsync();
        Assert.Equal("12 spawned", game.Run("mygame.spawn wolf 12"));
        Assert.Equal(["wolf x12"], game.Calls);
    }

    [Fact]
    public async Task ACommandThatThrowsIsAnErrorAndTheRestOfTheLineRuns()
    {
        await using var game = await StartAsync(new ConsoleCommand("mygame.fail", "Fails.", static _ => throw new InvalidOperationException("No enemies here.")));
        Assert.Equal("! No enemies here.\nmygame.waves = 5", game.Run("mygame.fail; mygame.waves 5"));
    }

    [Fact]
    public async Task HelpListsTheNamesThatContainAText()
    {
        await using var game = await StartAsync();
        Assert.Equal(
            "mygame.enemySpeed = 4   a number from 0 to 20. How fast enemies walk, in metres a second.\nmygame.spawn <kind> <count>   Spawns enemies.",
            game.Run("help SP"));
        Assert.Equal("! No name contains \"qqq\".", game.Run("help qqq"));
        Assert.Contains("reset <name>", game.Run("help"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WhatWasRunAndSaidStaysUntilClear()
    {
        await using var game = await StartAsync();
        game.Run("mygame.waves 5");
        game.Run("nope.x");
        Assert.Equal(["> mygame.waves 5", "mygame.waves = 5", "> nope.x", game.Console.Output[3].Text], game.Console.Output.Select(static l => l.Text));
        Assert.True(game.Console.Output[3].IsError);
        for (var i = 0; i < DevConsole.MaxOutput; i++) game.Run("mygame.waves 6");
        Assert.Equal(DevConsole.MaxOutput, game.Console.Output.Count);
        game.Run("clear");
        Assert.Empty(game.Console.Output);
    }

    // "|" marks the caret in a line, and where the suggestion goes in the expected one.
    private static string[] Suggested(Game game, string line)
    {
        var caret = line.IndexOf('|');
        return [.. game.Console.Complete(line.Remove(caret, 1), caret).Items.Select(static s => s.Text)];
    }

    [Theory]
    // Those that begin with the text come first, then those that contain it.
    [InlineData("MYGAME.W|", "mygame.waves,mygame.wind")]
    [InlineData("e|", "app.paused,app.timeScale,clear,help,mygame.difficulty,mygame.enemySpeed,mygame.godMode,mygame.motto,mygame.spawn,mygame.waves,mygame.wind,reset")]
    [InlineData("app|", "app.paused,app.timeScale")]
    [InlineData("s|", "app.paused,app.timeScale,mygame.enemySpeed,mygame.spawn,mygame.waves,reset")]
    [InlineData("|", "")]
    [InlineData("mygame.waves 3; app.p|", "app.paused")]
    [InlineData("app.p|; mygame.waves 3", "app.paused")]
    [InlineData("mygame.godMode |", "true,false")]
    [InlineData("mygame.godMode t|", "true")]
    [InlineData("mygame.difficulty |", "easy,normal,hard")]
    [InlineData("mygame.difficulty HA|", "hard")]
    [InlineData("mygame.spawn |", "bat,wolf")]
    [InlineData("mygame.spawn bat |", "")]
    [InlineData("mygame.enemySpeed |", "7,4")]
    [InlineData("mygame.enemySpeed 1|", "")]
    [InlineData("mygame.wind |", "1 0 0")]
    [InlineData("reset |", "all,mygame.enemySpeed")]
    [InlineData("help mygame.w|", "mygame.waves,mygame.wind")]
    [InlineData("nope |", "")]
    public async Task WhatCanFollowIsSuggested(string line, string expected)
    {
        await using var game = await StartAsync();
        game.Run("mygame.enemySpeed 7");
        Assert.Equal(expected.Split(',', StringSplitOptions.RemoveEmptyEntries), Suggested(game, line));
    }

    [Fact]
    public async Task ASuggestionTellsTheValueAndWhatItIsFor()
    {
        await using var game = await StartAsync();
        var speed = Assert.Single(game.Console.Complete("enemyS", 6).Items);
        Assert.Equal(("mygame.enemySpeed", "4", "a number from 0 to 20. How fast enemies walk, in metres a second."), (speed.Text, speed.Value, speed.Hint));
        var spawn = Assert.Single(game.Console.Complete("spawn", 5).Items);
        Assert.Equal(("mygame.spawn", "", "<kind> <count>. Spawns enemies."), (spawn.Text, spawn.Value, spawn.Hint));
        game.Run("mygame.enemySpeed 7");
        Assert.Equal([("7", "now"), ("4", "default")], game.Console.Complete("mygame.enemySpeed ", 18).Items.Select(static s => (s.Text, s.Hint)));
    }

    [Fact]
    public async Task TheKeyOpensAndClosesItAndNeverTypes()
    {
        await using var game = await StartAsync();
        Assert.Null(game.Console.Window);
        game.Type("`");
        Assert.Equal("main", game.Console.Window);
        Assert.Equal("", game.Console.Line);
        game.Type("app", "`");
        Assert.Null(game.Console.Window);
        // The line it had is still there.
        game.Type("`", ".");
        Assert.Equal("app.", game.Console.Line);

        // Held down it opens or closes once, and the text can come a Step later than the key.
        game.Step(Down("Backquote"), new TextInputEvent("main", "`"), Down("Backquote") with { Repeat = true }, new TextInputEvent("main", "`"));
        Assert.Null(game.Console.Window);
        game.Step(Up("Backquote"), Down("Backquote"));
        game.Step(new TextInputEvent("main", "·"), Up("Backquote"));
        Assert.Equal(("main", "app."), (game.Console.Window, game.Console.Line));
    }

    [Theory]
    [InlineData(InputModifier.Control)]
    [InlineData(InputModifier.Alt)]
    [InlineData(InputModifier.Meta)]
    public async Task AShortcutWithTheKeyIsNotTheKey(InputModifier modifier)
    {
        await using var game = await StartAsync();
        game.Step(Down("Backquote", modifier));
        Assert.Null(game.Console.Window);
        game.Step(Down("Backquote", InputModifier.Shift));
        Assert.Equal("main", game.Console.Window);
    }

    [Fact]
    public async Task AnInputMethodKeepsTheKeyWhileItComposes()
    {
        await using var game = await StartAsync();
        game.Type("`");
        game.Step(new ImeInputEvent("main", ImePhase.Start, ""), new ImeInputEvent("main", ImePhase.Update, "ni"), Down("Backquote"), Up("Backquote"));
        Assert.Equal("main", game.Console.Window);
        game.Step(new ImeInputEvent("main", ImePhase.Commit, "你"));
        Assert.Equal("你", game.Console.Line);
        game.Type("`");
        Assert.Null(game.Console.Window);
    }

    [Fact]
    public async Task TheHostIsAskedForTextWhileItIsOpen()
    {
        await using var game = await StartAsync();
        game.Type("`");
        Assert.True(game.Input.ImeStates["main"]!.Latin);
        game.Type("Escape");
        Assert.Null(game.Console.Window);
        Assert.Null(game.Input.ImeStates["main"]);
    }

    [Fact]
    public async Task TheGameGetsNoInputWhileItIsOpenButEveryRelease()
    {
        await using var game = await StartAsync();
        var click = new PointerInputEvent("main", PointerPhase.Down, 1, 5, 5, 0, 1);
        game.Step(Down("KeyW"), click);
        Assert.True(game.State.IsKeyDown("KeyW"));
        game.Type("`");
        game.Step(Up("KeyW"), click with { Phase = PointerPhase.Up }, Down("KeyA"), click with { Phase = PointerPhase.Move, X = 50 },
            new WheelInputEvent("main", 5, 5, 0, 40), new GamepadInputEvent("main", 0, true, GamepadButton.A, [1f, 0f]));
        Assert.Empty(game.State.PressedKeys());
        Assert.Empty(game.State.PressedMouseButtons());
        Assert.Equal((0.0, 0.0), game.State.MouseDelta);
        Assert.Equal((0.0, 0.0), game.State.WheelDelta);
        Assert.All(game.State.ConnectedGamepads(), static pad => Assert.True(pad.Buttons == GamepadButton.None && pad.Axes.All(static a => a == 0f)));
        game.Type("`");
        game.Step(Down("KeyD"));
        Assert.Equal(["KeyD"], game.State.PressedKeys());
    }

    [Fact]
    public async Task ALineIsEditedRunAndCalledBack()
    {
        await using var game = await StartAsync();
        game.Type("`", "mygame.waves 78", "ArrowLeft", "Backspace", "End", "Enter");
        Assert.Equal(8u, game.Values.Get<uint>(Waves));
        Assert.Equal("", game.Console.Line);
        game.Type("app.x", "Enter", "ab", "ArrowUp");
        Assert.Equal(("app.x", 5), (game.Console.Line, game.Console.Caret));
        game.Type("ArrowUp", "ArrowUp");
        Assert.Equal("mygame.waves 8", game.Console.Line);
        game.Type("ArrowDown");
        Assert.Equal("app.x", game.Console.Line);
        // Back to what was being typed.
        game.Type("ArrowDown", "ArrowDown");
        Assert.Equal("ab", game.Console.Line);
        game.Type("Home", "Delete", "x", "ArrowRight", "ArrowRight", "y");
        Assert.Equal("xby", game.Console.Line);
        game.Type(" one two", "Ctrl+ArrowLeft", "Ctrl+Backspace");
        Assert.Equal(("xby two", 4), (game.Console.Line, game.Console.Caret));
    }

    [Fact]
    public async Task ACharacterOfTwoUnitsIsOneToTheKeys()
    {
        await using var game = await StartAsync();
        game.Type("`");
        game.Step(new TextInputEvent("main", "a😀b\a"));
        Assert.Equal("a😀b", game.Console.Line);
        game.Type("ArrowLeft", "ArrowLeft");
        Assert.Equal(1, game.Console.Caret);
        game.Type("Delete");
        Assert.Equal("ab", game.Console.Line);
    }

    [Fact]
    public async Task SuggestionsArePickedWithTheKeys()
    {
        await using var game = await StartAsync();
        game.Type("`", "mygame.w");
        Assert.Equal(["mygame.waves", "mygame.wind"], game.Console.Suggestions.Items.Select(static s => s.Text));
        Assert.Equal(-1, game.Console.Picked);
        game.Type("ArrowDown", "ArrowDown", "ArrowDown");
        Assert.Equal((1, "mygame.wind"), (game.Console.Picked, game.Console.Line));
        // The list stays the one of what was typed.
        Assert.Equal(2, game.Console.Suggestions.Items.Count);
        game.Type("ArrowUp", "ArrowUp");
        Assert.Equal((-1, "mygame.w"), (game.Console.Picked, game.Console.Line));

        // Tab takes the picked one, or the first, and goes on to its values.
        game.Type("Tab");
        Assert.Equal("mygame.waves ", game.Console.Line);
        Assert.Equal(["3"], game.Console.Suggestions.Items.Select(static s => s.Text));
        game.Type("Tab", "Enter");
        Assert.Equal("mygame.waves = 3", game.Console.Output[^1].Text);

        game.Type("cle", "Tab");
        Assert.Equal("clear", game.Console.Line);
        game.Type("Enter");
        Assert.Empty(game.Console.Output);
    }

    [Fact]
    public async Task WhatItSaidScrolls()
    {
        await using var game = await StartAsync();
        game.Type("`");
        for (var i = 0; i < 20; i++) game.Run("app.paused");
        game.Type("PageUp");
        Assert.Equal(10, game.Console.Scroll);
        game.Step(new WheelInputEvent("main", 0, 0, 0, 100));
        Assert.Equal(7, game.Console.Scroll);
        game.Type("PageDown");
        Assert.Equal(0, game.Console.Scroll);
        game.Type("PageUp", "app.paused", "Enter");
        Assert.Equal(0, game.Console.Scroll);
    }

    [Fact]
    public async Task ItWorksWhileTheGameIsStopped()
    {
        await using var game = await StartAsync();
        game.Type("`", "app.paused on", "Enter");
        Assert.True(game.App.Clock.Paused);
        game.Type("app.paused off", "Enter");
        Assert.False(game.App.Clock.Paused);
    }

    private sealed class ClipboardInput(string text) : IHostInput
    {
        private readonly HostInputQueue _queue = new();
        public void Push(params HostInputEvent[] events) => _queue.Push(events);
        public IReadOnlyList<HostInputEvent> Drain() => _queue.Drain();
        public Task<string> ReadClipboardAsync(CancellationToken cancellationToken = default) => Task.FromResult(text);
    }

    [Fact]
    public async Task ItPastesTheClipboardAndOpensInAnEditApp()
    {
        var input = new ClipboardInput("app.timeScale\n2");
        await using var app = App.Create(new AppOptions([DevConsolePlugin.Instance], Host: new MultithreadedHost(input: input), Mode: AppMode.Edit));
        await app.StartAsync();
        input.Push(Down("Backquote"), Up("Backquote"), Down("KeyV", InputModifier.Control), Up("KeyV"));
        app.Step(0);
        app.Step(0);
        Assert.Equal("app.timeScale 2", app.World.GetObjectResource(DevConsole.Resource)!.Line);
    }

    [Fact]
    public async Task ALineRunsOverTheProtocol()
    {
        await using var app = App.Create(new AppOptions([InspectionPlugin.Instance, DevConsolePlugin.Instance]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        var result = await client.CallAsync("console.run", new JsonObject { ["line"] = "app.timeScale 2; nope.x" });
        Assert.Equal(2, app.Clock.Scale);
        Assert.Equal(
            """[{"text":"app.timeScale = 2","error":false},{"text":"There is no \"nope.x\". \"help <text>\" lists the names that contain a text.","error":true}]""",
            JsonUtil.ToCompactJson(result!["lines"]));
    }

    [Fact]
    public async Task ItOpensAndClosesOverTheProtocolWithoutTheKeyThatAskedForItBeingTyped()
    {
        var input = new HostInputQueue();
        await using var app = App.Create(new AppOptions([InspectionPlugin.Instance, DevConsolePlugin.Instance], Host: new MultithreadedHost(input: input)));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        async Task<string?> Open() => (await client.CallAsync("console.state"))!["window"]?.GetValue<string>();
        Assert.Null(await Open());
        await client.CallAsync("console.open", new JsonObject { ["window"] = "viewport-2" });
        Assert.Equal("viewport-2", await Open());
        input.Push(new TextInputEvent("viewport-2", "`"), Down("KeyA") with { Window = "viewport-2" }, new TextInputEvent("viewport-2", "a"));
        app.Step(0.01);
        Assert.Equal("a", app.World.GetObjectResource(DevConsole.Resource)!.Line);
        await client.CallAsync("console.open", new JsonObject { ["window"] = null });
        Assert.Null(await Open());
    }

    [Fact]
    public async Task ARecordingKeepsNothingThatTheConsoleTook()
    {
        await using var game = await StartAsync();
        var recorder = new GameplayRecorder(game.App, seed: 1);
        game.Type("`");
        game.Step(
            new PointerInputEvent("main", PointerPhase.Down, 1, 10, 10, 0, 1),
            new WheelInputEvent("main", 10, 10, 0, 1),
            new TouchInputEvent("main", TouchPhase.Start, 7, 10, 10));
        Assert.DoesNotContain("input.send", RunScriptCodec.Emit(recorder.Snapshot()), StringComparison.Ordinal);
        game.Type("`");
        game.Step(new PointerInputEvent("main", PointerPhase.Down, 1, 10, 10, 0, 1));
        Assert.Contains("input.send", RunScriptCodec.Emit(recorder.Snapshot()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AVariableThatCannotBeReadOrResetNowLeavesTheOthersAlone()
    {
        var broken = false;
        var speed = 1f;
        object Read() => broken ? throw new InvalidOperationException("No car.") : speed;
        var car = new ConsoleVariable("mygame.car", FieldSchema.F32, "", _ => Read(), (_, value) => speed = broken ? throw new InvalidOperationException("No car.") : (float)value);
        await using var game = await StartAsync(car);
        game.Run("mygame.car 5; mygame.waves 7");
        broken = true;
        game.Type("`", "mygame.car");
        Assert.Equal(("mygame.car", "(No car.)"), (game.Console.Suggestions.Items[0].Text, game.Console.Suggestions.Items[0].Value));
        Assert.Equal("mygame.waves = 3\n! mygame.car: No car.", game.Run("reset all"));
        // It can still be undone later.
        broken = false;
        Assert.Equal("mygame.car = 1", game.Run("reset all"));
    }

    [Fact]
    public async Task TheUiOfTheGameDoesNotTakeTheTypingAway()
    {
        await using var game = await StartAsync();
        game.Type("`");
        game.Input.SetImeState("main", null);
        game.Step();
        Assert.True(game.Input.ImeStates["main"]!.Latin);
        game.Type("`");
        game.Step();
        Assert.Null(game.Input.ImeStates["main"]);
    }

    [Fact]
    public async Task AVectorIsCompletedAsAWholeAndANumberTooLargeForItIsRefused()
    {
        await using var game = await StartAsync();
        game.Run("mygame.wind 0 -3 0");
        var line = "help; mygame.wind 0 5 6; mygame.waves";
        var at = line.IndexOf(" 5", StringComparison.Ordinal);
        var completion = game.Console.Complete(line, at);
        Assert.Equal(("0 5 6", "0 -3 0"), (line[completion.Start..completion.End], completion.Items[0].Text));
        Assert.Equal("! mygame.wind takes 3 numbers, not \"0 -1e39 0\".", game.Run("mygame.wind 0 -1e39 0"));
    }

    [Fact]
    public async Task AGameWithoutTheConsoleReadsTheDefaults()
    {
        await using var app = App.Create(new AppOptions([new PluginDefinition("mygame", register: [EnemySpeed])]));
        await app.StartAsync();
        Assert.Equal(4f, app.World.GetObjectResource(ConsoleValues.Resource)!.Get<float>(EnemySpeed));
    }
}
