using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.Dock;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;
using Icicle.UI;

namespace Icicle.Editor.Tests;

/// <summary>Play with several players, each in an App and a picture of their own.</summary>
public sealed class SeveralPlayersTests
{
    private readonly CorePanelTestHarness.RecordingRpc _rpc = new();
    private readonly CorePanelTestHarness.PlayDriver _play;
    private readonly UiTree _tree;
    private readonly UiSurface _surface;
    private readonly GameViewPanel _panel;
    private string? _paused;
    private string? _gone;
    private string _inputOf = "editor";
    private readonly Dictionary<string, (int Ahead, int Tick, int Corrections)> _net = [];

    public SeveralPlayersTests()
    {
        _rpc.Handler = (app, method, _) => Task.FromResult<JsonNode?>(method switch
        {
            "host.project" => new JsonObject { ["root"] = "/game", ["baked"] = false, ["manifest"] = new JsonObject { ["name"] = "Game", ["plugins"] = new JsonObject { ["icicle.net"] = new JsonObject() } } },
            "app.info" when app == _gone => throw new IcicleError(IcicleErrorCodes.Disconnected, "The App is gone."),
            "app.info" => new JsonObject { ["time"] = 1.0, ["frame"] = 60, ["paused"] = app == _paused },
            "host.apps" => new JsonArray(new JsonObject { ["appId"] = "main", ["lastError"] = "Old." }, new JsonObject { ["appId"] = "play", ["lastError"] = _paused == "play" ? "The Worlds are not the same." : null }, new JsonObject { ["appId"] = "play2", ["lastError"] = "The Worlds are not the same." }),
            "host.window" => new JsonObject { ["inputFocus"] = new JsonObject { ["appId"] = _inputOf } },
            "net.state" => _net.TryGetValue(app, out var net) ? new JsonObject { ["ahead"] = net.Ahead, ["tick"] = net.Tick, ["corrections"] = net.Corrections } : new JsonObject { ["ahead"] = 0 },
            _ => new JsonObject(),
        });
        var selection = new SelectionModel();
        AppSession App(string id) => new(new AppSessionOptions(id, _rpc.Connect, selection, static () => 0.0));
        UiSurface? surface = null;
        _play = new(App("main"), App("play"), () => surface, App("play2"), App("play3"), App("play4"));
        _panel = new GameViewPanel(new GameViewOptions(_play.Session, () => surface, () => { }));
        (_tree, _surface) = CorePanelTestHarness.CreateMemoizedSurface(_panel, PanelIds.Game);
        surface = _surface;
    }

    private IEnumerable<string> Sent(string method) => _rpc.Calls.Where(call => call.Method == method).Select(static call => call.App);

    private async Task StartAsync(int players)
    {
        await _play.Session.ReadProjectAsync();
        _play.Session.Configure(new JsonObject { ["play"] = new JsonObject { ["players"] = players, ["delay"] = 40, ["jitter"] = 9, ["loss"] = 1 } });
        await _play.ToggleAsync();
        CorePanelTestHarness.BuildTwoFrames(_tree);
    }

    [Fact]
    public async Task TheyStartPauseStepAndStopTogether()
    {
        await StartAsync(players: 2);
        var asked = _rpc.Calls.Single(static call => call.Method == "host.create_app").Params!;
        Assert.Equal("""{"appIds":["play2"],"delay":40,"jitter":9,"loss":1}""", asked["together"]!.ToJsonString());
        Assert.False(asked["history"]!.GetValue<bool>());

        Assert.True((await _play.RunAsync("play.pause")).Ok);
        Assert.Equal(["play", "play2"], Sent("app.pause").Order());
        Assert.True((await _play.RunAsync("play.step")).Ok);
        Assert.Equal(["play", "play2"], Sent("app.step").Order());
        Assert.Equal("With several players there are no past Steps", (await _play.RunAsync("play.step-back")).Message);
        await _play.ToggleAsync();
        Assert.Equal(["play", "play2"], _rpc.Calls.Where(static call => call.Method == "host.dispose_app").Select(static call => call.Params!["appId"]!.GetValue<string>()).Order());
        Assert.Empty(_rpc.Rejected);
    }

    [Fact]
    public async Task HowManyPlayAndHowGoodTheNetworkIsAreKeptAndCountFromTheNextPlay()
    {
        await StartAsync(players: 2);
        Assert.False((await _play.RunAsync("play.players", new JsonObject { ["players"] = 3 })).Ok);
        await _play.ToggleAsync();
        Assert.True((await _play.RunAsync("play.players", new JsonObject { ["players"] = 3 })).Ok);
        _play.Session.SetNetwork("delay", 70);
        _play.Session.SetNetwork("jitter", 5);
        _play.Session.SetNetwork("loss", 3);
        Assert.Equal(["players = 3", "delay = 70", "jitter = 5", "loss = 3"], _play.Saved);
        await _play.ToggleAsync();
        Assert.Equal("""{"appIds":["play2","play3"],"delay":70,"jitter":5,"loss":3}""", _rpc.Calls.Last(static call => call.Method == "host.create_app").Params!["together"]!.ToJsonString());
    }

    [Fact]
    public async Task WhatTheSettingsCannotMeanIsTheNearestThatTheyCan()
    {
        await _play.Session.ReadProjectAsync();
        _play.Session.Configure(new JsonObject { ["play"] = new JsonObject { ["players"] = 99, ["delay"] = -5, ["jitter"] = 5000, ["loss"] = 100 } });
        Assert.Equal((4, new PlayNetwork(0, 1000, 50)), (_play.Session.Players, _play.Session.Network));
    }

    [Fact]
    public async Task WhenOneOfThemIsGoneThePlayEndsForAll()
    {
        await StartAsync(players: 2);
        _gone = "play2";
        for (var now = 0.0; now < 1000 && _play.Session.State != PlayState.Stopped; now += 50)
        {
            _play.Session.Frame(now);
            await Task.Yield();
        }
        Assert.Equal(PlayState.Stopped, _play.Session.State);
        Assert.Equal("The App is gone.", Assert.Single(_play.Toasts).Detail);
    }

    [Theory]
    [InlineData("play", "The Worlds are not the same.")]
    [InlineData("play2", "Player 2: The Worlds are not the same.")]
    public async Task WhenAStepOfOneFailsTheOthersPauseToo(string fails, string why)
    {
        await StartAsync(players: 2);
        _paused = fails;
        for (var now = 0.0; now < 1000 && _play.Session.State != PlayState.Paused; now += 50)
        {
            _play.Session.Frame(now);
            await Task.Yield();
        }
        Assert.Equal(PlayState.Paused, _play.Session.State);
        Assert.Equal(["play", "play2"], Sent("app.pause").Order());
        var toast = Assert.Single(_play.Toasts);
        Assert.Equal(("The game has stopped for all players.", why), (toast.Text(MessageCatalog.EnUs), toast.LocalizedDetail!(MessageCatalog.EnUs)));
    }

    [Theory]
    [InlineData(1, "game-picture")]
    [InlineData(2, "game-picture game-picture-2")]
    [InlineData(4, "game-picture game-picture-2 game-picture-3 game-picture-4")]
    public async Task EachPlayerHasAPicture(int players, string pictures)
    {
        await StartAsync(players);
        Assert.Equal(pictures.Split(' '), Enumerable.Range(1, 4).Select(static n => n == 1 ? "game-picture" : $"game-picture-{n}").Where(key => _tree.FindKey(key) is not null));
        Assert.Equal(players == 1, _tree.FindKey("play-timeline") is not null);
        _panel.Frame(new PanelFrame(0.016, 16.0, true));
        CorePanelTestHarness.BuildTwoFrames(_tree);
        var rects = pictures.Split(' ').Select(key => _tree.FindKey(key)!.Rect).ToArray();
        // As large as each other, and none over another.
        Assert.Single(rects.Select(static rect => (Math.Round(rect.Width), Math.Round(rect.Height))).Distinct());
        Assert.All(rects, rect => Assert.DoesNotContain(rects, other => other != rect &&
            other.X < rect.X + rect.Width && rect.X < other.X + other.Width && other.Y < rect.Y + rect.Height && rect.Y < other.Y + other.Height));
    }

    /// <summary>Two are beside each other, or one below the other in a high panel, and more of them two by two.</summary>
    [Theory]
    [InlineData(2, 1600, 600, "1 2")]
    [InlineData(2, 500, 900, "1 | 2")]
    [InlineData(4, 1600, 600, "1 2 | 3 4")]
    public async Task EachPictureIsThatOfItsPlayerAndAsLargeAsItCanBe(int players, double width, double height, string rows)
    {
        await StartAsync(players);
        _tree.SetViewport(width, height);
        for (var i = 1; i < 4; i++)
        {
            _panel.Frame(new PanelFrame(0.016, 16.0 * i, true));
            CorePanelTestHarness.BuildTwoFrames(_tree);
        }
        var shown = Enumerable.Range(1, players).Select(n => (Number: n, Picture: _tree.FindKey(n == 1 ? "game-picture" : $"game-picture-{n}")!)).ToArray();
        Assert.Equal(rows, string.Join(" | ", shown.GroupBy(static one => Math.Round(one.Picture.Rect.Y))
            .Select(static row => string.Join(" ", row.OrderBy(static one => one.Picture.Rect.X).Select(static one => one.Number)))));
        foreach (var (number, picture) in shown)
        {
            var app = number == 1 ? "play" : $"play{number}";
            Assert.Equal(app, picture.Node.Image!.Source.WindowTexture!.Value.App);
            var size = _rpc.Calls.Last(call => call.App == app && call.Method == "render.set_window_size").Params!;
            Assert.Equal((picture.Rect.Width, picture.Rect.Height), (size["width"]!.GetValue<int>(), size["height"]!.GetValue<int>()));
        }
    }

    /// <summary>They are the numbers of player 1.</summary>
    [Fact]
    public async Task TheStatsAreOnThePictureTheyBelongTo()
    {
        await StartAsync(players: 2);
        _play.Register(_panel);
        Assert.True((await _play.RunAsync("game.toggle-stats", new JsonObject { ["visible"] = true })).Ok);
        for (var now = 0.0; now < 2000 && _tree.FindKey("stats-corner") is null; now += 100)
        {
            _panel.Frame(new PanelFrame(0.1, now, true));
            await Task.Yield();
            CorePanelTestHarness.BuildTwoFrames(_tree);
        }
        var (stats, picture) = (_tree.FindKey("stats-corner")!.Rect, _tree.FindKey("game-picture")!.Rect);
        Assert.InRange(stats.X + stats.Width, picture.X, picture.X + picture.Width);
    }

    [Fact]
    public async Task BelowEachPictureStandsHowFarAheadItIs()
    {
        await StartAsync(players: 2);
        var now = 0.0;
        async Task<string[]> ReadAsync()
        {
            _play.Session.Frame(now += 1000);
            await Task.Yield();
            CorePanelTestHarness.BuildTwoFrames(_tree);
            return [.. new[] { "player-1", "player-2" }.Select(player => _tree.FindKey(player)!.Node.Children!.Last().Children!.ElementAtOrDefault(1)?.Text?.Text ?? "")];
        }

        // Those who wait for each other are not ahead.
        Assert.Equal(["", ""], await ReadAsync());
        _net["play"] = (6, 600, 10);
        _net["play2"] = (4, 600, 0);
        await ReadAsync();
        // Two seconds later.
        _net["play"] = (7, 720, 16);
        _net["play2"] = (4, 720, 0);
        Assert.Equal(["Ahead by 7 · corrected 3/s", "Ahead by 4 · corrected 0/s"], await ReadAsync());
    }

    [Fact]
    public async Task TheKeysGoToThePlayerWhosePictureWasPressed()
    {
        await StartAsync(players: 2);
        foreach (var (key, app) in new[] { ("game-picture-2", "play2"), ("game-picture", "play") })
        {
            var picture = _tree.FindKey(key)!;
            picture.Node.OnPointerDown!(new UiPointerEvent(picture.Id, picture.Id, picture.Id, 10, 10, 0, InputModifier.None, 1, () => { }, _ => { }));
            Assert.Equal(app, _rpc.Calls.Last(static call => call.Method == "host.set_input_focus").Params!["appId"]!.GetValue<string>());
            CorePanelTestHarness.BuildTwoFrames(_tree);
            // The name below it says so.
            Assert.Equal(app == "play" ? "Player 1" : "Player 2", Assert.Single(_tree.PaintList, static shown => shown.Node.Text?.Text?.StartsWith("Player ", StringComparison.Ordinal) == true && shown.Node.Style?.Background is not null).Node.Text!.Text);
        }
    }

    /// <summary>The window may be made larger while somebody plays, and the pointer has to be where it is seen.</summary>
    [Fact]
    public async Task ThePointerStaysOnAPictureThatChangesItsSize()
    {
        await StartAsync(players: 2);
        var picture = _tree.FindKey("game-picture-2")!;
        picture.Node.OnPointerDown!(new UiPointerEvent(picture.Id, picture.Id, picture.Id, 10, 10, 0, InputModifier.None, 1, () => { }, _ => { }));
        _inputOf = "play2";
        JsonNode[] Told() => [.. _rpc.Calls.Where(static call => call.Method == "host.set_input_focus").Select(static call => call.Params!)];
        async Task FramesAsync(double from)
        {
            for (var now = from; now < from + 1000; now += 50)
            {
                _panel.Frame(new PanelFrame(0.05, now, true));
                CorePanelTestHarness.BuildTwoFrames(_tree);
                await Task.Yield();
            }
        }
        await FramesAsync(0);
        _tree.SetViewport(_tree.Width * 2, _tree.Height * 2);
        await FramesAsync(1000);
        var (last, rect) = (Told()[^1], _tree.FindKey("game-picture-2")!.Rect);
        Assert.Equal("play2", last["appId"]!.GetValue<string>());
        Assert.Equal((rect.X, rect.Y, rect.Width, rect.Height), (last["rect"]!["x"]!.GetValue<double>(), last["rect"]!["y"]!.GetValue<double>(), last["rect"]!["width"]!.GetValue<double>(), last["rect"]!["height"]!.GetValue<double>()));
        var told = Told().Length;
        await FramesAsync(2000);
        Assert.Equal(told, Told().Length);
    }

    [Fact]
    public async Task AGameForOneHasOnePlayerWhateverWasChosenBefore()
    {
        _play.Session.Configure(new JsonObject { ["play"] = new JsonObject { ["players"] = 3 } });
        Assert.Equal(1, _play.Session.Players);
        Assert.Equal("The game is for one player. Turn on “Several Players” in the Project Settings.", (await _play.RunAsync("play.players", new JsonObject { ["players"] = 2 })).Message);
        await _play.Session.ReadProjectAsync();
        Assert.Equal(3, _play.Session.Players);
        Assert.True((await _play.RunAsync("play.players", new JsonObject { ["players"] = 2 })).Ok);
        Assert.Equal(2, _play.Session.Players);
    }
}
