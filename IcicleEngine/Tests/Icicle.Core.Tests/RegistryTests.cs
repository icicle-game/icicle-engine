using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class RegistryTests
{
    private sealed record Item(string Id, int Tag = 0) : IIdentified;

    [Fact]
    public void EnforcesIdPatternAndReservedNamespaces()
    {
        var kind = new RegistryKind<Item>("icicle.item", [Verb.Add]);
        var builder = new RegistryBuilder();

        builder.Add("game", kind, new Item("badid"));
        builder.Add("game", kind, new Item("other.thing"));
        builder.Add("game", kind, new Item("render.thing"));
        builder.Add("icicle.core", kind, new Item("render.ok"));
        builder.Add("game", kind, new Item("game.ok"));

        var ex = Assert.Throws<AppBuildError>(() => builder.Build());
        Assert.Contains(ex.Issues, i => i.Code == "registry/invalid-id" && i.EntryId == "badid");
        Assert.Contains(ex.Issues, i => i.Code == "registry/namespace" && i.EntryId == "other.thing");
        Assert.Contains(ex.Issues, i => i.Code == "registry/namespace" && i.EntryId == "render.thing");
        Assert.Equal(29, RegistryRules.ReservedNamespaces.Count);
    }

    [Fact]
    public void RejectsTwoKindInstancesWithSameIdImmediately()
    {
        var kindA = new RegistryKind<Item>("icicle.item", [Verb.Add]);
        var kindB = new RegistryKind<Item>("icicle.item", [Verb.Add]);
        var builder = new RegistryBuilder();
        builder.Add("a", kindA, new Item("a.one"));
        builder.Add("b", kindB, new Item("b.two"));

        var ex = Assert.Throws<AppBuildError>(() => builder.Build());
        Assert.Single(ex.Issues);
        Assert.Equal("registry/two-engines", ex.Issues[0].Code);
        Assert.Equal(ex.Issues[0].Message, ex.Message);
    }

    [Fact]
    public void RejectsDisallowedVerbsDuplicatesAndFailedCheck()
    {
        var kind = new RegistryKind<Item>(
            "icicle.item",
            [Verb.Add],
            check: v => v.Tag < 0 ? "tag must be non-negative" : null);
        var builder = new RegistryBuilder();
        builder.Add("game", kind, new Item("game.ok", 1));
        builder.Add("game.two", kind, new Item("game.ok", 2));
        builder.Add("game", kind, new Item("game.neg", -1));
        builder.Disable("game", kind, "game.ok");

        var ex = Assert.Throws<AppBuildError>(() => builder.Build());
        Assert.Contains(ex.Issues, i => i.Code == "registry/duplicate-id" && i.EntryId == "game.ok");
        Assert.Contains(ex.Issues, i => i.Code == "registry/invalid-entry" && i.EntryId == "game.neg");
        Assert.Contains(ex.Issues, i => i.Code == "registry/verb-not-allowed" && i.EntryId == "game.ok");
    }

    [Fact]
    public void ResolvesOverridesByRequiresGraphRegardlessOfRecordingOrder()
    {
        var kind = new RegistryKind<Item>("icicle.item", [Verb.Add, Verb.Replace, Verb.Disable, Verb.Order]);
        var requires = new Dictionary<string, IReadOnlyList<string>>
        {
            ["outer"] = ["mid"],
            ["mid"] = ["base"],
        };
        var outerVal = new Item("outer.v", 3);
        var midVal = new Item("mid.v", 2);

        // Record outer BEFORE mid to prove order independence.
        var builder = new RegistryBuilder(requires);
        builder.Replace("outer", kind, "base.x", outerVal);
        builder.Replace("mid", kind, "base.x", midVal);
        builder.Add("base", kind, new Item("base.x", 1));

        var reg = builder.Build();
        var entry = reg.GetEntry(kind, "base.x");
        Assert.NotNull(entry);
        Assert.Same(outerVal, entry!.Value);
        Assert.Equal("outer", entry.OverriddenBy);
        Assert.True(entry.Enabled);
    }

    [Fact]
    public void PeerOverrideConflictReportsErrorWhileMutualCycleCountsAsPeers()
    {
        var kind = new RegistryKind<Item>("icicle.item", [Verb.Add, Verb.Replace, Verb.Disable]);
        var requires = new Dictionary<string, IReadOnlyList<string>>
        {
            ["peerA"] = ["peerB", "base"],
            ["peerB"] = ["peerA", "base"],
        };
        var builder = new RegistryBuilder(requires);
        builder.Add("base", kind, new Item("base.x", 0));
        builder.Replace("peerA", kind, "base.x", new Item("peerA.v", 1));
        builder.Replace("peerB", kind, "base.x", new Item("peerB.v", 2));

        var ex = Assert.Throws<AppBuildError>(() => builder.Build());
        Assert.Contains(ex.Issues, i => i.Code == "registry/override-conflict" && i.EntryId == "base.x");
    }

    [Fact]
    public void SamePluginOverridingTwiceFailsAndCheckReplaceEnforcesContract()
    {
        var kind = new RegistryKind<Item>(
            "icicle.item",
            [Verb.Add, Verb.Replace, Verb.Disable],
            checkReplace: (oldV, nextV) => oldV.Tag != nextV.Tag ? "tag mismatch" : null);
        var builder = new RegistryBuilder();
        builder.Add("base", kind, new Item("base.a", 10));
        builder.Add("base", kind, new Item("base.b", 10));
        builder.Disable("mod", kind, "base.a");
        builder.Replace("mod", kind, "base.a", new Item("mod.a", 10));
        builder.Replace("mod", kind, "base.b", new Item("mod.b", 99));

        var ex = Assert.Throws<AppBuildError>(() => builder.Build());
        Assert.Contains(ex.Issues, i => i.Code == "registry/override-conflict" && i.EntryId == "base.a");
        Assert.Contains(ex.Issues, i => i.Code == "registry/contract" && i.EntryId == "base.b");
    }

    [Fact]
    public void OrderAccumulatesAnchorsAndAcceptsAnchorKinds()
    {
        var setKind = new RegistryKind<Item>("icicle.set", [Verb.Add]);
        var sysKind = new RegistryKind<Item>("icicle.sys", [Verb.Add, Verb.Order], anchorKinds: [setKind]);
        var builder = new RegistryBuilder();
        builder.Add("game", setKind, new Item("game.phase"));
        builder.Add("game", sysKind, new Item("game.a"));
        builder.Add("game", sysKind, new Item("game.b"));
        builder.Order("game", sysKind, "game.a", new Anchors(Before: ["game.phase"]));
        builder.Order("mod", sysKind, "game.a", new Anchors(After: ["game.b"]));

        var reg = builder.Build();
        var a = reg.GetEntry(sysKind, "game.a")!;
        Assert.Equal(["game.phase"], a.Before);
        Assert.Equal(["game.b"], a.After);
    }
}
