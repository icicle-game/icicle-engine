using Icicle.Core;
using Icicle.Net;

namespace Icicle.Net.Tests;

public sealed class Notes : IResource<Notes>
{
    public static ResourceDefinition<Notes> Definition { get; } = ResourceDefinition.DefineObject<Notes>("game.Notes", state: false);
    public int Count { get; set; }
}

/// <summary>What would make the Worlds of the players come apart, said before the game begins or as soon as they do.</summary>
public sealed class SharedWorldTests
{
    private static PluginDefinition With(params IRegistrable[] more) =>
        new("game", register: [Runner.Definition, Notes.Definition, RunnerGame.Keys, .. more], requires: [PluginRef.From(NetPlugin.Instance)],
            startSync: static (context, _) => context.World.InsertObjectResource(Notes.Definition, new Notes()));

    private static BuildIssue IssueOf(params IRegistrable[] more)
    {
        var table = new Table();
        return Assert.Single(Assert.Throws<AppBuildError>(() => table.Sit(With(more))).Issues);
    }

    [Fact]
    public void ASystemThatMovesTheWorldByTheKeysIsRefused()
    {
        var issue = IssueOf(SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (InputStateStore keys, Query<Mut<Runner>> runners) => { }));
        Assert.Equal(("net/not-shared", "game.walk"), (issue.Code, issue.EntryId));
        Assert.Equal("The System \"game.walk\" takes icicle.InputState, which is another on the machine of each player, and writes game.Runner: the Worlds of the players would come apart.", issue.Message);
        Assert.Equal("Read it in PlayerInput.Define and put what follows from it into the input, or leave the writing to another System.", issue.Hint);
    }

    [Fact]
    public void ASystemThatSpawnsByAnObjectOutsideTheWorldIsRefused()
    {
        var issue = IssueOf(SystemDefinition.Define("game.note", on: CoreSchedules.Update, run: static (Notes notes, Commands commands) => { }));
        Assert.Equal("The System \"game.note\" takes game.Notes, an object that is no part of the World, and writes through Commands: the Worlds of the players would come apart.", issue.Message);
        Assert.Equal("Keep what it holds in a Component or a Resource. If it is only for the picture or the sound, read it in a System that writes nothing of the game.", issue.Hint);
    }

    /// <summary>A table that the game never changes, for one.</summary>
    [Fact]
    public async Task AnObjectThatIsTheSameForAllAsItsDefinitionSaysMayMoveTheWorld()
    {
        var rules = ResourceDefinition.DefineObject<Rules>("game.Rules", state: false, local: false);
        await using var table = new Table();
        table.Sit(With(rules, SystemDefinition.Define("game.rule", ctx => ctx.Commands.Spawn(new Runner()), new() { ["rules"] = SystemParam.Res(rules), ["commands"] = SystemParam.Commands() }, on: CoreSchedules.Startup)));
        table.Frames(3);
    }

    private sealed class Rules;

    /// <summary>Whoever reads it changes the World by it, on one machine only.</summary>
    [Fact]
    public void ASystemThatTellsTheOthersOfTheKeysIsRefused()
    {
        var issue = IssueOf(Shout.Definition, SystemDefinition.Define("game.shout", on: CoreSchedules.Update, run: static (InputStateStore keys, MessageWriter<Shout> shouts) => { }));
        Assert.Equal("The System \"game.shout\" takes icicle.InputState, which is another on the machine of each player, and writes the Message game.Shout: the Worlds of the players would come apart.", issue.Message);
    }

    [Fact]
    public async Task ASystemThatOnlyShowsMayReadTheKeysAndObjects()
    {
        await using var table = new Table();
        table.Sit(With(
            SystemDefinition.Define("game.show", on: CoreSchedules.Update, run: static (InputStateStore keys, Notes notes, ScreenPrinter screen, Query<Runner> runners) => { }),
            SystemDefinition.Define("game.move", on: CoreSchedules.Update, run: static (Players<Pad> players, TimeData time, Rng random, AssetStore assets, Query<Mut<Runner>> runners) => { })));
        table.Frames(3);
    }

    [Fact]
    public void AGameHasOneInput()
    {
        var issue = IssueOf(PlayerInput.Define("game.other", static (ref Other other, InputStateStore keys) => { }));
        Assert.Equal("The game has the inputs \"game.Pad\" and \"game.Other\", and a player has one.", issue.Message);
    }
}

[IcicleMessage("game.Shout")]
public partial struct Shout
{
    public uint Player;
}

[IcicleInput("game.Other")]
public partial struct Other
{
    public uint Held;
}
