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
    private bool _paused;

    public SeveralPlayersTests()
    {
        _rpc.Handler = (app, method, _) => Task.FromResult<JsonNode?>(method switch
        {
            "host.project" => new JsonObject { ["root"] = "/game", ["baked"] = false, ["manifest"] = new JsonObject { ["name"] = "Game", ["plugins"] = new JsonObject { ["icicle.net"] = new JsonObject() } } },
            "app.info" => new JsonObject { ["time"] = 1.0, ["frame"] = 60, ["paused"] = _paused },
            "host.apps" => new JsonArray(new JsonObject { ["appId"] = "main", ["lastError"] = "Old." }, new JsonObject { ["appId"] = "play" }, new JsonObject { ["appId"] = "play2", ["lastError"] = "The Worlds are not the same." }),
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
    public async Task WhenAStepOfOneFailsTheOthersPauseToo()
    {
        await StartAsync(players: 2);
        _paused = true;
        for (var now = 0.0; now < 1000 && _play.Session.State != PlayState.Paused; now += 50)
        {
            _play.Session.Frame(now);
            await Task.Yield();
        }
        Assert.Equal(PlayState.Paused, _play.Session.State);
        Assert.Contains("play2", Sent("app.pause"));
        var toast = Assert.Single(_play.Toasts);
        Assert.Equal(("The game has stopped for all players.", "The Worlds are not the same."), (toast.Text(MessageCatalog.EnUs), toast.Detail));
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
        }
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
