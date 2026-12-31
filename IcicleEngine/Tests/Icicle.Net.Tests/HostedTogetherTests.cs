using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;
using Icicle.Net;

namespace Icicle.Net.Tests;

/// <summary>Several players in the Apps of one Host, as the Editor asks for them.</summary>
public sealed class HostedTogetherTests
{
    private static Task<NativeAppHost> OpenAsync(PluginDefinition game) => NativeAppHost.CreateAsync(new NativeAppHostOptions
    {
        Launch = new AppLaunchInputs { GamePlugin = game, Engine = new EnginePlugins([], [NetPlugin.Instance]), Mode = AppMode.Edit, Seed = 4 },
        RequestFrame = static _ => { },
    });

    private static JsonObject Two(double delay) => new()
    {
        ["appId"] = "play", ["mode"] = "play", ["sceneFrom"] = "main",
        ["together"] = new JsonObject { ["appIds"] = new JsonArray("play2"), ["delay"] = delay },
    };

    [Fact]
    public async Task TwoAppsPlayOneGameAndPauseAndStepTogether()
    {
        await using var host = await OpenAsync(RunnerGame.Plugin);
        var call = new ProtocolClient(host.Connect("main"));
        await call.CallAsync("host.create_app", Two(delay: 50));
        var (one, two) = (host.TryGetApp("play")!, host.TryGetApp("play2")!);
        Assert.Equal((1u, 2u, 4u, 4u), (one.World.Resource<LocalPlayer>().Number, two.World.Resource<LocalPlayer>().Number, one.Seed, two.Seed));
        var now = 1000.0;
        for (var i = 0; i < 120; i++) host.Tick(now += 1000.0 / 60);
        // There and back again takes six ticks, which a player is ahead or waits.
        Assert.InRange(two.World.Resource<NetSession>().Ahead + two.World.Resource<NetSession>().Delay, 6, 9);
        two.World.Resource<InputFrameStore>().Queue([new KeyInputEvent("main", KeyPhase.Down, "Space", " ")]);
        for (var i = 0; i < 30; i++) host.Tick(now += 1000.0 / 60);
        foreach (var app in new[] { one, two })
        {
            var jumps = 0u;
            foreach (Runner runner in Query<Runner>.In(app.World)) jumps += runner.Jumps;
            Assert.Equal((1u, NetState.Playing), (jumps, app.World.Resource<NetSession>().State));
        }

        foreach (var id in new[] { "play", "play2" }) await new ProtocolClient(host.Connect(id)).CallAsync("app.pause");
        var frame = one.World.Resource<TimeData>().Frame;
        for (var i = 0; i < 1000; i++) host.Tick(now += 1000.0 / 60);
        foreach (var id in new[] { "play", "play2" }) await new ProtocolClient(host.Connect(id)).CallAsync("app.step");
        Assert.InRange(one.World.Resource<TimeData>().Frame - frame, 1u, 1u);
        Assert.Equal(NetState.Playing, two.World.Resource<NetSession>().State);
    }

    [Fact]
    public async Task WhenTheGameIsForOnePlayerNoAppStays()
    {
        await using var host = await OpenAsync(new PluginDefinition("game"));
        var error = await Assert.ThrowsAsync<IcicleError>(async () => await new ProtocolClient(host.Connect("main")).CallAsync("host.create_app", Two(delay: 0)));
        Assert.Equal("The game is for one player.", error.Message);
        Assert.Equal(["main"], host.Apps().Select(static app => app.AppId));
    }
}
