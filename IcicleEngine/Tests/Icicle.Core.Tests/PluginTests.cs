using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class PluginTests
{
    private static PluginDefinition Make(
        string name,
        JsonObject? defaults = null,
        IReadOnlyList<PluginRef>? requires = null,
        string? provides = null) =>
        new(name, defaults: defaults, requires: requires, provides: provides);

    [Fact]
    public void ResolvesDfsPostOrderAndDetectsCyclesAndDuplicateNames()
    {
        var a = Make("game.a");
        var b = Make("game.b", requires: [a]);
        var c = Make("game.c", requires: [b]);

        var res = PluginResolver.Resolve([c]);
        Assert.Equal(["game.a", "game.b", "game.c"], res.Plugins.Select(p => p.Plugin.Name));
        Assert.Equal("app", res.Plugins[2].AddedBy);
        Assert.Equal("requires of game.c", res.Plugins[1].AddedBy);

        var dup = Make("game.a");
        var dupEx = Assert.Throws<AppBuildError>(() => PluginResolver.Resolve([a, dup]));
        Assert.Contains(dupEx.Issues, i => i.Code == "plugin/duplicate-name");

        PluginDefinition? cycB = null;
        var cycA = new PluginDefinition("game.x", requiresFactory: () => [cycB!]);
        cycB = new PluginDefinition("game.y", requires: [cycA]);
        var cycEx = Assert.Throws<AppBuildError>(() => PluginResolver.Resolve([cycA]));
        Assert.Contains(cycEx.Issues, i => i.Code == "plugin/cycle");
    }

    [Fact]
    public void PluginGroupIsImmutableAndSupportsWithoutConfigureReplaceAdd()
    {
        var a = Make("game.a", defaults: new JsonObject { ["v"] = 1, ["keep"] = true });
        var b = Make("game.b");
        var c = Make("game.c");
        var b2 = Make("game.b2");
        var d = Make("game.d");

        var original = new PluginGroup("defaults", [a, b, c]);
        var modified = original
            .Without("game.c")
            .Configure("game.a", new JsonObject { ["v"] = 99 })
            .Replace("game.b", b2)
            .Add(d, before: "game.b2");

        Assert.Equal(3, original.Members.Count);
        var res = PluginResolver.Resolve([modified]);
        Assert.Equal(["game.a", "game.d", "game.b2"], res.Plugins.Select(p => p.Plugin.Name));
        Assert.Equal(99, res.Plugins[0].Config["v"]!.GetValue<int>());
        Assert.True(res.Plugins[0].Config["keep"]!.GetValue<bool>());

        var missing = original.Without("game.nope");
        var ex = Assert.Throws<AppBuildError>(() => PluginResolver.Resolve([missing]));
        Assert.Contains(ex.Issues, i => i.Code == "plugin/unknown-member");
    }

    [Fact]
    public void RemovedButRequiredAndUnknownAppOptionFailBuild()
    {
        var dep = Make("game.dep");
        var consumer = Make("game.consumer", requires: [dep]);
        var group = new PluginGroup("g", [dep, consumer]).Without("game.dep");

        var ex = Assert.Throws<AppBuildError>(() =>
            PluginResolver.Resolve([group], new PluginResolveOptions(Without: ["game.ghost"])));
        Assert.Contains(ex.Issues, i => i.Code == "plugin/removed-but-required" && i.EntryId == "game.dep");
        Assert.Contains(ex.Issues, i => i.Code == "plugin/unknown" && i.EntryId == "game.ghost");
    }

    [Fact]
    public void BackendContractsResolveGraphAndDetectMissingOrDuplicateProviders()
    {
        var backend1 = Make("phys.jolt", provides: "icicle.backend.physics");
        var backend2 = Make("phys.alt", provides: "icicle.backend.physics");
        var consumer = Make("game.play", requires: ["icicle.backend.physics"]);

        var ok = PluginResolver.Resolve([backend1, consumer]);
        Assert.Equal("phys.jolt", ok.Backends["icicle.backend.physics"]);
        Assert.Contains("phys.jolt", ok.Graph["game.play"]);

        var missingEx = Assert.Throws<AppBuildError>(() => PluginResolver.Resolve([consumer]));
        Assert.Contains(missingEx.Issues, i => i.Code == "plugin/missing-provider");

        var dupEx = Assert.Throws<AppBuildError>(() => PluginResolver.Resolve([backend1, backend2, consumer]));
        Assert.Contains(dupEx.Issues, i => i.Code == "plugin/duplicate-provider");
    }

    [Fact]
    public void ConfigArbitrationPrefersOuterRejectsPeerDisagreementAndNonJson()
    {
        var target = Make("game.t", defaults: new JsonObject { ["a"] = 1, ["b"] = 2 });
        var peer1 = Make("game.p1", requires: [(target, new JsonObject { ["a"] = 10 })]);
        var peer2 = Make("game.p2", requires: [(target, new JsonObject { ["a"] = 20 })]);

        var conflict = Assert.Throws<AppBuildError>(() => PluginResolver.Resolve([peer1, peer2]));
        Assert.Contains(conflict.Issues, i => i.Code == "plugin/config-conflict");

        // Outer app option resolves peer disagreement.
        var resolved = PluginResolver.Resolve(
            [peer1, peer2],
            new PluginResolveOptions(Configure: new Dictionary<string, JsonObject>
            {
                ["game.t"] = new JsonObject { ["a"] = 42 },
            }));
        var cfg = resolved.Plugins.Single(p => p.Plugin.Name == "game.t").Config;
        Assert.Equal(42, cfg["a"]!.GetValue<int>());
        Assert.Equal(2, cfg["b"]!.GetValue<int>());

        // Rejects NaN and Infinity.
        var bad = Make("game.bad", defaults: new JsonObject { ["x"] = double.NaN });
        var badEx = Assert.Throws<AppBuildError>(() => PluginResolver.Resolve([bad]));
        Assert.Contains(badEx.Issues, i => i.Code == "plugin/config-not-json");

        // Rejects reserved namespace & invalid plugin name.
        var reserved = Make("render.custom");
        var invalid = Make("BadName");
        var nameEx = Assert.Throws<AppBuildError>(() => PluginResolver.Resolve([reserved, invalid]));
        Assert.Contains(nameEx.Issues, i => i.Code == "plugin/reserved-namespace");
        Assert.Contains(nameEx.Issues, i => i.Code == "plugin/invalid-name");
    }

    [Fact]
    public void RegistryReportGeneratesDeterministicHash()
    {
        var p = Make("game.p", defaults: new JsonObject { ["seed"] = 7 });
        var res = PluginResolver.Resolve([p]);
        var reg = new RegistryBuilder(res.Graph).Build();
        var choice = new ExecutorChoice("single", "Requested.");
        var r1 = RegistryReport.Create(reg, res.Plugins, res.Backends, choice);
        var r2 = RegistryReport.Create(reg, res.Plugins, res.Backends, choice);
        Assert.Equal(16, r1.Hash.Length);
        Assert.Equal(r1.Hash, r2.Hash);
    }
}
