using System.Text;

namespace Icicle.Core.Tests;

/// <summary>What a machine does with Assets for itself, in a game that others play too.</summary>
public sealed class AssetsForAllTests
{
    private sealed record Thing(string Says);

    /// <summary>How a machine plays, and whether it reads a file at once or only when the Step is over that asks for it.</summary>
    [Flags]
    public enum Plays { WithOthers = 0, DoesItsOwn = 1, ReadsAtOnce = 2, Alone = 4 }

    /// <summary>A machine with two Systems that do what they are told: its own one, and then the one that every player has.</summary>
    private sealed class Machine : IAsyncDisposable
    {
        private readonly Retakes? _retakes;
        private readonly App _app;
        private string _own = "", _all = "";
        private bool _isBroken;
        private TaskCompletionSource _stepIsOver = new();

        private Machine(Plays plays)
        {
            _app = App.Create(new AppOptions([new PluginDefinition("all", register:
            [
                AssetKindDefinition.DefineAsync<Thing>("all.thing", async (bytes, context) =>
                {
                    if (!plays.HasFlag(Plays.ReadsAtOnce)) await _stepIsOver.Task;
                    var needs = Encoding.UTF8.GetString(bytes);
                    if (needs.Length > 0) context.Load(RefOf(needs));
                    if (_isBroken) throw new FormatException("It is broken.");
                    var thing = new Thing(needs);
                    lock (Read) Read.Add(new(thing));
                    return thing;
                }),
                MemoryAssetSource.FromText("all.files", new Dictionary<string, string> { ["a"] = "b", ["b"] = "", ["c"] = "d", ["d"] = "", ["e"] = "a" }),
                SystemDefinition.Define("all.own", on: CoreSchedules.Update, before: ["all.play"], local: true,
                    paramsMap: new() { ["assets"] = SystemParam.ResMut(AssetStore.Resource) },
                    run: ctx => Do(ctx.Resource<AssetStore>("assets"), _own, static (_, _) => { })),
                SystemDefinition.Define("all.play", on: CoreSchedules.Update, run: (AssetStore assets, MessageReader<AssetEvent> events) =>
                {
                    foreach (var one in events) Seen.Add($"{assets.GetRef(one.Asset)} {one.Event}");
                    foreach (var info in assets.GetEntries("all.thing")) Look("There is", info.Ref);
                    Do(assets, _all, Look);

                    void Look(string what, string reference)
                    {
                        var info = assets.GetInfo(reference)!;
                        Seen.Add($"{what} {reference} {info.State} {assets.GetData<Thing>(info.Handle)} {string.Join(' ', assets.DependsOn(info.Handle).Select(assets.GetRef))}");
                        Counted.Add($"{what} {reference} {info.Generation} {info.Pending} {(assets.TryGetGeneration(info.Handle, out var generation) ? generation : null)}");
                    }
                }),
            ])]));
            _app.StartAsync().GetAwaiter().GetResult();
            if (!plays.HasFlag(Plays.Alone)) _retakes = _app.GoOver(8);
        }

        /// <summary>All that the System sees that every player has.</summary>
        public List<string> Seen { get; } = [];
        /// <summary>What it sees of how often an Asset was asked for.</summary>
        public List<string> Counted { get; } = [];
        public List<WeakReference> Read { get; } = [];

        /// <param name="steps">For each Step, with a semicolon between them, what its own System does and, after a bar, the one of all.</param>
        public static async Task<Machine> PlayAsync(string steps, Plays plays)
        {
            var machine = new Machine(plays);
            foreach (var step in $"{steps};|;|".Split(';'))
            {
                var parts = step.Split('|', StringSplitOptions.TrimEntries);
                (machine._own, machine._all) = (plays.HasFlag(Plays.DoesItsOwn) ? parts[0] : "", parts[1]);
                machine._stepIsOver = new();
                if (machine._retakes is { } retakes) retakes.Step(new(1.0 / 60));
                else machine._app.Step(1.0 / 60);
                machine._stepIsOver.SetResult();
                await machine._app.Assets.SettledAsync();
            }
            return machine;
        }

        private static string RefOf(string name) => $"all.thing:{name}";

        private void Do(AssetStore assets, string all, Action<string, string> look)
        {
            foreach (var what in all.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var said = what;
                switch (what.Split(' '))
                {
                    case ["break"]: _isBroken = true; continue;
                    case ["mend"]: _isBroken = false; continue;
                    case ["load", var name]: assets.Load(RefOf(name)); break;
                    case ["reload", var name]: assets.Reload(RefOf(name)); break;
                    case ["replace", var name, "needing", var needs]: assets.Replace(RefOf(name), new Thing("its own"), [assets.Lookup(RefOf(needs))!.Value]); break;
                    case ["release", var name]: said = $"{what}: {assets.Release(RefOf(name))}"; break;
                }
                look(said, RefOf(what.Split(' ')[1]));
            }
        }

        /// <summary>Releases it with all that only it needs.</summary>
        public IReadOnlyList<string> ReleaseChain(string name) => AssetReferrers.CascadeRelease(_app.World, RefOf(name));

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    /// <summary>The System that every player has sees the same on a machine that also does something for itself and on one that does not.</summary>
    [Theory]
    // All release it and ask for it again in the Step in which this machine has put something in its place,
    [InlineData("load c | load a; replace a needing c | release a, load a")]
    // or after this machine alone could not read it again,
    [InlineData("| load a; break, reload a |; mend | release a, load a")]
    // or while what it needs here could not be read and is released.
    [InlineData("break, load c |; mend | load a; replace a needing c |; release c | release a, load a")]
    // This machine had it with what it needs, and releases that right before all ask for it; or all do that.
    [InlineData("load a |; release b | load a")]
    [InlineData("| load b; load a |; | release b, load a")]
    [InlineData("| load b; load a |; | load a, release b")]
    [InlineData("| load a; load e |; | release b, load e, release a")]
    // This machine alone could read it at last, and releases it in the same Step as all.
    [InlineData("| break, load a; | mend; load a |; release a | release a")]
    // This machine had read some of what all ask for in one Step.
    [InlineData("load a |; | load a, load c")]
    [InlineData("load d |; | load c, load a; | release c, release a")]
    // It has asked for it more often than the game.
    [InlineData("load c | load a; replace a needing c |; reload a |; | load c; | reload a")]
    public async Task WhatAMachineDoesForItselfIsNotSeenByTheGame(string steps)
    {
        await using var other = await Machine.PlayAsync(steps, Plays.WithOthers);
        Assert.NotEmpty(other.Seen);
        foreach (var plays in new[] { Plays.DoesItsOwn, Plays.ReadsAtOnce, Plays.DoesItsOwn | Plays.ReadsAtOnce })
        {
            await using var one = await Machine.PlayAsync(steps, plays);
            Assert.Equal(other.Seen, one.Seen);
            Assert.Equal(other.Counted, one.Counted);
        }
    }

    /// <summary>It does not matter whether the file was read before the release was asked for or after it.</summary>
    [Theory]
    [InlineData("| load b; | load a, release b", true)]
    [InlineData("| load b; | release b, load a", true)]
    // Through another one that is there.
    [InlineData("| load a; | load e, release b", true)]
    [InlineData("| load a; | release a, load e, release b", true)]
    // It cannot be read, which shows after it has asked for what it needs.
    [InlineData("| load b; | break, load a, release b", true)]
    // Nothing is on its way that needs it.
    [InlineData("| load a; | release b", false)]
    [InlineData("| load a; | load c, release b", false)]
    public async Task WhatAnAssetNeedsThatIsOnItsWayIsNotReleased(string steps, bool isKept)
    {
        foreach (var plays in new[] { Plays.WithOthers, Plays.ReadsAtOnce, Plays.Alone, Plays.Alone | Plays.ReadsAtOnce })
        {
            await using var machine = await Machine.PlayAsync(steps, plays);
            Assert.Equal((plays, isKept ? "" : "all.thing:b Released"), (plays, string.Join(", ", machine.Seen.Where(static line => line.EndsWith("Released", StringComparison.Ordinal)))));
        }
    }

    [Theory]
    [InlineData("| load b; | break, load a, release b")]
    [InlineData("| load a; | break, reload a")]
    public async Task WhatAnUnreadableAssetAskedForGoesWithIt(string steps)
    {
        await using var machine = await Machine.PlayAsync(steps, Plays.Alone);
        Assert.Equal(["all.thing:a", "all.thing:b"], machine.ReleaseChain("a"));
    }

    [Fact]
    public async Task NothingIsKeptOfAnAssetThatCouldNotBeReadAgainOnceItIsReleased()
    {
        await using var machine = await Machine.PlayAsync("| load a; | break, reload a; mend, load a |; release a |", Plays.DoesItsOwn);
        for (var i = 0; i < 20 && machine.Read.Count(static thing => thing.IsAlive) > 1; i++)
        {
            await Task.Delay(20);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        // What it needed is still there.
        Assert.Equal((3, 1), (machine.Read.Count, machine.Read.Count(static thing => thing.IsAlive)));
    }
}
