using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;
using Icicle.Net;

namespace Icicle.Net.Tests;

/// <summary>What can be the input of a player.</summary>
public sealed class InputTests
{
    [Theory]
    [InlineData("public Vector4 A, B; public float C;", "ICICLE011: 'Pad' takes 48 bytes, and what a player does in a tick may take 32: send what is held and where one looks, and work out the rest in the Systems")]
    [InlineData("public AssetHandle Hat;", "ICICLE009: 'Hat' of 'Pad' is an AssetHandle, which is another number at each player: send which of the choices it is, and look the Asset up in the World")]
    public void WhatCannotBeSentDoesNotCompile(string fields, string text)
    {
        var folder = Directory.CreateTempSubdirectory("icicle-net-").FullName;
        try
        {
            var file = Path.Combine(folder, "Game.cs");
            File.WriteAllText(file, $$"""
                using System.Numerics;
                using Icicle.Core;
                using Icicle.Net;

                [IcicleInput("game.Pad")]
                public partial struct Pad { {{fields}} }

                public static class Game
                {
                    public static IPlugin CreatePlugin() => new PluginDefinition("game", register: [Pad.Definition]);
                }
                """);
            var said = Assert.Throws<IcicleError>(() => RoslynGameLoader.Load(GameSource.OfFile(file), revision: 1)).Message;
            Assert.True(said.Contains($"error {text}"), said);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task AValueThatTheOthersWouldNotTakeIsSaidWhereItIsMade()
    {
        await using var table = new Table();
        var one = table.Sit(new PluginDefinition("game", register: [PlayerInput.Define("game.pad", static (ref Pad pad, InputStateStore _) => pad.Look = 3)], requires: [PluginRef.From(NetPlugin.Instance)]));
        table.Frames(1);
        Assert.Contains("The input \"game.Pad\" is not sent: ", Assert.Single(one.App.Log.Read(minLevel: LogLevel.Error).Records).Message);
    }

    [Fact]
    public async Task TheKeysOfOneWhoHasLeftAreLetGo()
    {
        await using var table = new Table();
        var world = table.Sit().World;
        byte[] right = [(byte)PadKeys.Right, 0, 0, 0, 0, 0, 0, 0];
        Pad.Definition.Next(world, new Tick(3, 3, [.. right, .. right]));
        Pad.Definition.Next(world, new Tick(1, 0, default));
        var players = Players<Pad>.In(world);
        Assert.Equal((PadKeys.Right, PadKeys.None, PadKeys.Right), (players[1].Held, players[2].Held, players.Before(2).Held));
    }

    [Fact]
    public async Task OneWhoIsNotHereHasTheValuesThatTheFieldsBeginWith()
    {
        await using var table = new Table();
        var world = table.Sit(new PluginDefinition("game", register: [View.Definition], requires: [PluginRef.From(NetPlugin.Instance)])).World;
        Assert.Equal((0u, 1f), (Players<View>.In(world)[2].Held, Players<View>.In(world)[2].Zoom));
        table.Frames(1);
        Assert.Equal((0u, 1f), (Players<View>.In(world)[1].Held, Players<View>.In(world).Before(1).Zoom));
    }

    [Fact]
    public async Task ARecordingOfAGameWithOthersPlaysAgainWithoutThem()
    {
        await using var table = new Table(delay: 30);
        var two = table.Sit();
        two.Records = true;
        var one = table.SitTogether(1)[0];
        one.Session.Leave();
        table.Frames(1);
        one.Session.Create("ws://relay", "sea", 2);
        table.Until(() => one.Session.State == NetState.Playing);
        two.Session.Join("ws://relay", "sea");
        table.Until(() => two.Session.State == NetState.Playing);
        var random = new Random(4);
        for (var i = 0; i < 300; i++)
        {
            one.Play(random);
            two.Play(random);
            table.Frames(1);
        }
        Assert.Equal(2, two.Runners.Length);

        var script = RunScriptCodec.Read(RunScriptCodec.Emit(two.Recorder!.Snapshot()));
        await using var again = App.Create(new AppOptions([InspectionPlugin.Instance, RunnerGame.Plugin], ExecutorMode: ExecutorMode.Single, Start: script.Recording!.Start));
        await again.StartAsync();
        var report = await new ScriptRunner(again, script).RunToAsync((int)two.Tick);
        Assert.True(report.Ok);
        Assert.Equal(two.Tick, (uint)again.World.Resource<TimeData>().Frame);
        Assert.Equal(two.Hash, WorldHasher.Compute(again.World).Hash);
        Assert.Equal(2u, again.World.Resource<LocalPlayer>().Number);
    }
}

[IcicleInput("game.View")]
public partial struct View
{
    public uint Held;
    public float Zoom = 1f;

    public View() { }
}
