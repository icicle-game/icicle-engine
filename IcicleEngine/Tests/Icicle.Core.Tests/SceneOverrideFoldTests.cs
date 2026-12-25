using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

/// <summary>Where each Scene Overrides entry ends up: in a Scene document when it is applied, and in the source file when it is written back.</summary>
public sealed class SceneOverrideFoldTests
{
    private static readonly ComponentDefinition Armor = ComponentDefinition.Define(
        "game.Armor",
        ComponentSchema.Create(("value", FieldSchema.I32.Default(10))));

    private static readonly ComponentDefinition Link = ComponentDefinition.Define(
        "game.Link",
        ComponentSchema.Create(("target", FieldSchema.EntityRef)));

    private const string Versions = """
        "components": { "game.Armor": 1, "game.Link": 1, "icicle.ChildOf": 1, "icicle.SceneInstance": 1, "icicle.SceneOverrides": 1 }
        """;

    // "gun" is a Scene Instance with overrides of its own.
    private const string Soldier = $$"""
        {
          "format": "icicle.scene@1", {{Versions}},
          "entities": [
            { "id": "sight", "components": { "game.Armor": { "value": 50 } } },
            { "id": "gun", "components": {
              "icicle.SceneInstance": { "scene": "icicle.scene:assets/gun.scene" },
              "icicle.SceneOverrides": { "versions": { "game.Armor": 1 }, "entities": { "mount": { "set": { "game.Armor": { "value": 5 } } } } }
            } }
          ]
        }
        """;

    private const string Gun = $$"""
        { "format": "icicle.scene@1", {{Versions}}, "entities": [{ "id": "mount", "components": { "game.Armor": { "value": 1 } } }] }
        """;

    // "hull" holds "arm", "watcher" points at "arm", "rig" is a Scene Instance and "door" one whose Scene does not exist.
    private const string Squad = $$"""
        {
          "format": "icicle.scene@1", {{Versions}},
          "entities": [
            { "id": "hull", "components": { "game.Armor": { "value": 1 } } },
            { "id": "arm", "components": { "icicle.ChildOf": { "parent": "hull" }, "game.Armor": { "value": 2 } } },
            { "id": "watcher", "components": { "game.Link": { "target": "arm" } } },
            { "id": "rig", "components": { "icicle.SceneInstance": { "scene": "icicle.scene:assets/soldier.scene" } } },
            { "id": "door", "components": { "icicle.SceneInstance": { "scene": "icicle.scene:assets/missing.scene" } } }
          ]
        }
        """;

    // Its own Entities hang on "hull", on each other and on nothing, and "own_rig" is a Scene Instance of its own.
    private const string Variant = $$"""
        {
          "format": "icicle.scene@1", "base": "icicle.scene:assets/squad.scene", {{Versions}},
          "overrides": { "versions": { "game.Armor": 1 }, "entities": { "hull": { "set": { "game.Armor": { "value": 11 } } } } },
          "entities": [
            { "id": "badge", "components": { "icicle.ChildOf": { "parent": "arm" }, "game.Armor": { "value": 3 } } },
            { "id": "pin", "components": { "icicle.ChildOf": { "parent": "badge" }, "game.Armor": { "value": 4 } } },
            { "id": "free", "components": { "game.Link": { "target": "arm" } } },
            { "id": "own_rig", "components": { "icicle.SceneInstance": { "scene": "icicle.scene:assets/soldier.scene" } } }
          ]
        }
        """;

    // A Scene Variant of a Scene Variant: "badge" and "own_rig" are inherited here.
    private const string VariantOfVariant = $$"""
        {
          "format": "icicle.scene@1", "base": "icicle.scene:assets/variant.scene", {{Versions}},
          "entities": [
            { "id": "medal", "components": { "icicle.ChildOf": { "parent": "pin" }, "game.Armor": { "value": 6 } } },
            { "id": "lamp", "components": { "game.Link": { "target": "badge" } } }
          ]
        }
        """;

    // Its overrides add "flag" below "arm", and its own Entities hang on "flag" and point at it.
    private const string Flagged = $$"""
        {
          "format": "icicle.scene@1", "base": "icicle.scene:assets/squad.scene", {{Versions}},
          "overrides": { "versions": { "game.Armor": 1 }, "addedEntities": [{ "id": "flag", "parent": "arm", "components": { "game.Armor": { "value": 1 } } }] },
          "entities": [
            { "id": "tag", "components": { "icicle.ChildOf": { "parent": "flag" } } },
            { "id": "eye", "components": { "game.Link": { "target": "flag" } } }
          ]
        }
        """;

    private static async Task<App> StartAsync()
    {
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/gun.scene"] = Gun,
            ["assets/soldier.scene"] = Soldier,
            ["assets/squad.scene"] = Squad,
            ["assets/variant.scene"] = Variant,
            ["assets/variant2.scene"] = VariantOfVariant,
            ["assets/flagged.scene"] = Flagged,
        });
        var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("game.folds", requires: [InspectionPlugin.Instance], register: [Armor, Link, source])],
            Mode: AppMode.Edit));
        await app.StartAsync();
        foreach (var scene in new[] { "soldier", "squad", "variant", "variant2", "flagged" }) app.Assets.Load($"icicle.scene:assets/{scene}.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        return app;
    }

    // One line per Entity, "id < parent {components}", without quotes and Component namespaces.
    private static string Lines(JsonObject scene)
    {
        static string Short(JsonNode node) => node.ToJsonString()
            .Replace("\"", "", StringComparison.Ordinal)
            .Replace("game.", "", StringComparison.Ordinal)
            .Replace("icicle.scene:assets/", "", StringComparison.Ordinal)
            .Replace("icicle.", "", StringComparison.Ordinal);

        var lines = new StringBuilder();
        foreach (var item in scene["entities"] as JsonArray ?? [])
        {
            var components = (JsonObject)item!["components"]!.DeepClone();
            var parent = components["icicle.ChildOf"]?["parent"]?.GetValue<string>();
            components.Remove("icicle.ChildOf");
            lines.Append(item["id"]!.GetValue<string>()).Append(parent is null ? "" : $" < {parent}").Append(' ').Append(Short(components)).Append('\n');
        }
        if (scene["overrides"] is { } overrides) lines.Append("overrides ").Append(Short(overrides)).Append('\n');
        return lines.ToString().TrimEnd();
    }

    private static SceneOverrideSet Parse(string json) => SceneOverrideSet.FromJson(JsonNode.Parse(json));

    [Theory]
    [InlineData("""{ "removedEntities": ["hull"] }""", """
        watcher {Link:{target:}}
        rig {SceneInstance:{scene:soldier.scene}}
        door {SceneInstance:{scene:missing.scene}}
        """)]
    [InlineData("""{ "removedEntities": ["rig"], "entities": { "rig/sight": { "set": { "game.Armor": { "value": 33 } } } } }""", """
        hull {Armor:{value:1}}
        arm < hull {Armor:{value:2}}
        watcher {Link:{target:arm}}
        door {SceneInstance:{scene:missing.scene}}
        """)]
    [InlineData("""
        { "removedEntities": ["rig/gun/mount"], "entities": { "rig/sight": { "set": { "game.Armor": { "value": 33 } } }, "arm": { "set": { "game.Armor": { "value": 22 } } } } }
        """, """
        hull {Armor:{value:1}}
        arm < hull {Armor:{value:22}}
        watcher {Link:{target:arm}}
        rig {SceneInstance:{scene:soldier.scene},SceneOverrides:{versions:{Armor:1},entities:{sight:{set:{Armor:{value:33}}}},removedEntities:[gun/mount]}}
        door {SceneInstance:{scene:missing.scene}}
        """)]
    [InlineData("""
        { "addedEntities": [
          { "id": "a", "parent": "rig" }, { "id": "b", "parent": "a", "components": { "game.Armor": {} } },
          { "id": "rig/c", "parent": "rig/gun/mount" }, { "id": "d", "parent": "e" }, { "id": "e", "parent": "arm" }, { "id": "f" }] }
        """, """
        hull {Armor:{value:1}}
        arm < hull {Armor:{value:2}}
        watcher {Link:{target:arm}}
        rig {SceneInstance:{scene:soldier.scene},SceneOverrides:{versions:{Armor:1},addedEntities:[{id:a},{id:b,parent:a,components:{Armor:{}}},{id:c,parent:gun/mount}]}}
        door {SceneInstance:{scene:missing.scene}}
        d < e {}
        e < arm {}
        f {}
        """)]
    [InlineData("""
        { "removedEntities": ["door/a/b"], "entities": { "door/c": { "set": { "game.Armor": { "value": 7 } } } }, "addedEntities": [{ "id": "g", "parent": "door/a/b" }] }
        """, """
        hull {Armor:{value:1}}
        arm < hull {Armor:{value:2}}
        watcher {Link:{target:arm}}
        rig {SceneInstance:{scene:soldier.scene}}
        door {SceneInstance:{scene:missing.scene},SceneOverrides:{versions:{Armor:1},entities:{c:{set:{Armor:{value:7}}}},removedEntities:[a/b],addedEntities:[{id:g,parent:a/b}]}}
        """)]
    [InlineData("""
        { "entities": {
          "arm": { "add": { "icicle.SceneInstance": { "scene": "icicle.scene:assets/soldier.scene" } } },
          "arm/sight": { "set": { "game.Armor": { "value": 7 } } } } }
        """, """
        hull {Armor:{value:1}}
        arm < hull {Armor:{value:2},SceneInstance:{scene:soldier.scene},SceneOverrides:{versions:{Armor:1},entities:{sight:{set:{Armor:{value:7}}}}}}
        watcher {Link:{target:arm}}
        rig {SceneInstance:{scene:soldier.scene}}
        door {SceneInstance:{scene:missing.scene}}
        """)]
    [InlineData("""
        { "removedEntities": ["arm/sight"],
          "entities": { "arm": { "add": { "icicle.SceneInstance": { "scene": "icicle.scene:assets/soldier.scene" } } } },
          "addedEntities": [{ "id": "a", "parent": "b" }, { "id": "b", "parent": "rig" }] }
        """, """
        hull {Armor:{value:1}}
        arm < hull {Armor:{value:2},SceneInstance:{scene:soldier.scene},SceneOverrides:{removedEntities:[sight]}}
        watcher {Link:{target:arm}}
        rig {SceneInstance:{scene:soldier.scene},SceneOverrides:{addedEntities:[{id:a,parent:b},{id:b}]}}
        door {SceneInstance:{scene:missing.scene}}
        """)]
    [InlineData("""{ "removedEntities": ["ghost"], "entities": { "hull/ghost": { "set": { "game.Armor": { "value": 7 } } } } }""", """
        hull {Armor:{value:1}}
        arm < hull {Armor:{value:2}}
        watcher {Link:{target:arm}}
        rig {SceneInstance:{scene:soldier.scene}}
        door {SceneInstance:{scene:missing.scene}}
        """)]
    [InlineData("""{ "removedEntities": ["hull"], "addedEntities": [{ "id": "a", "parent": "arm" }] }""", "overrides.addedEntities[0].parent refers to removed entity \"arm\"")]
    [InlineData("""{ "removedEntities": ["rig"], "addedEntities": [{ "id": "a", "parent": "rig/sight" }] }""", "overrides.addedEntities[0].parent refers to missing entity \"rig/sight\"")]
    [InlineData("""{ "addedEntities": [{ "id": "a", "parent": "b" }, { "id": "b", "parent": "a" }] }""", "overrides.addedEntities[0].parent forms a cycle")]
    [InlineData("""{ "addedEntities": [{ "id": "arm" }] }""", "overrides.addedEntities[0].id duplicates existing entity \"arm\"")]
    public async Task ApplyingOverridesToASceneSettlesEachEntryAtItsOwner(string overrides, string expected)
    {
        await using var app = await StartAsync();

        string actual;
        try { actual = Lines(SceneOverrides.ApplyToDocument(app.World, SceneCodec.ParseRaw(Squad), Parse(overrides))); }
        catch (SceneError error) { actual = error.Message; }

        Assert.Equal(expected.ReplaceLineEndings("\n"), actual);
    }

    [Theory]
    [InlineData("squad", """{ "removedEntities": ["arm"], "entities": { "rig/gun/mount": { "set": { "game.Armor": { "value": 9 } } } } }""", """
        hull {Armor:{value:1}}
        watcher {Link:{target:}}
        rig {SceneInstance:{scene:soldier.scene},SceneOverrides:{versions:{Armor:1},entities:{gun/mount:{set:{Armor:{value:9}}}}}}
        door {SceneInstance:{scene:missing.scene}}
        """)]
    [InlineData("variant", """
        { "entities": {
          "hull": { "set": { "game.Armor": { "value": 21 } } }, "badge": { "set": { "game.Armor": { "value": 22 } } },
          "rig/sight": { "set": { "game.Armor": { "value": 23 } } }, "own_rig/gun/mount": { "set": { "game.Armor": { "value": 24 } } } } }
        """, """
        badge < arm {Armor:{value:22}}
        pin < badge {Armor:{value:4}}
        free {Link:{target:arm}}
        own_rig {SceneInstance:{scene:soldier.scene},SceneOverrides:{versions:{Armor:1},entities:{gun/mount:{set:{Armor:{value:24}}}}}}
        overrides {versions:{Armor:1},entities:{hull:{set:{Armor:{value:21}}},rig/sight:{set:{Armor:{value:23}}}}}
        """)]
    [InlineData("variant", """{ "removedEntities": ["hull"] }""", """
        free {Link:{target:}}
        own_rig {SceneInstance:{scene:soldier.scene}}
        overrides {removedEntities:[hull]}
        """)]
    [InlineData("variant", """{ "removedEntities": ["badge", "own_rig/sight", "rig/sight"] }""", """
        free {Link:{target:arm}}
        own_rig {SceneInstance:{scene:soldier.scene},SceneOverrides:{removedEntities:[sight]}}
        overrides {removedEntities:[rig/sight],versions:{Armor:1},entities:{hull:{set:{Armor:{value:11}}}}}
        """)]
    [InlineData("variant", """
        { "addedEntities": [
          { "id": "a", "parent": "b" }, { "id": "b", "parent": "pin" }, { "id": "c", "parent": "own_rig/gun/mount" },
          { "id": "d", "parent": "e" }, { "id": "e", "parent": "arm" }, { "id": "f", "parent": "rig/gun/mount" }, { "id": "g" }] }
        """, """
        badge < arm {Armor:{value:3}}
        pin < badge {Armor:{value:4}}
        free {Link:{target:arm}}
        own_rig {SceneInstance:{scene:soldier.scene},SceneOverrides:{addedEntities:[{id:c,parent:gun/mount}]}}
        a < b {}
        b < pin {}
        overrides {versions:{Armor:1},entities:{hull:{set:{Armor:{value:11}}}},addedEntities:[{id:d,parent:e},{id:e,parent:arm},{id:f,parent:rig/gun/mount},{id:g}]}
        """)]
    [InlineData("variant2", """{ "removedEntities": ["hull"] }""", """
        lamp {Link:{target:}}
        overrides {removedEntities:[hull]}
        """)]
    [InlineData("variant2", """
        { "removedEntities": ["badge"], "entities": { "own_rig/sight": { "set": { "game.Armor": { "value": 23 } } } }, "addedEntities": [{ "id": "a", "parent": "lamp" }] }
        """, """
        lamp {Link:{target:}}
        a < lamp {}
        overrides {removedEntities:[badge],entities:{own_rig/sight:{set:{Armor:{value:23}}}}}
        """)]
    [InlineData("flagged", """{ "removedEntities": ["arm"] }""", """
        eye {Link:{target:}}
        overrides {removedEntities:[arm]}
        """)]
    [InlineData("flagged", """{ "removedEntities": ["hull"] }""", """
        eye {Link:{target:}}
        overrides {removedEntities:[hull]}
        """)]
    [InlineData("variant", """
        { "addedEntities": [{ "id": "t", "parent": "pin", "components": { "icicle.SceneInstance": { "scene": "icicle.scene:assets/soldier.scene" } } }],
          "entities": { "t/sight": { "set": { "game.Armor": { "value": 25 } } } }, "removedEntities": ["t/gun/mount"] }
        """, """
        badge < arm {Armor:{value:3}}
        pin < badge {Armor:{value:4}}
        free {Link:{target:arm}}
        own_rig {SceneInstance:{scene:soldier.scene}}
        t < pin {SceneInstance:{scene:soldier.scene},SceneOverrides:{removedEntities:[gun/mount],versions:{Armor:1},entities:{sight:{set:{Armor:{value:25}}}}}}
        overrides {versions:{Armor:1},entities:{hull:{set:{Armor:{value:11}}}}}
        """)]
    public async Task WritingOverridesBackSettlesEachEntryInTheFileThatDeclaresItsOwner(string scene, string overrides, string expected)
    {
        await using var app = await StartAsync();
        var instance = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            SceneComponents.SceneInstance.Init(("scene", app.Assets.Lookup($"icicle.scene:assets/{scene}.scene")!.Value)),
            SceneComponents.SceneOverrides.Init(Parse(overrides)));

        await SceneOverrides.ApplyToSourceAsync(new InspectionContext(app, InspectionConnection.None), instance, null, null);

        var written = Encoding.UTF8.GetString(await app.Assets.ReadFileAsync($"assets/{scene}.scene"));
        Assert.Equal(expected.ReplaceLineEndings("\n"), Lines(SceneCodec.ParseRaw(written)));

        // The written file spawns what the overrides made of the instance.
        app.Step(1.0 / 60.0);
        Assert.NotEqual(0u, app.World.Get(instance, SceneComponents.SpawnedScene)!["spawn"]);
    }

    [Fact]
    public async Task WritingARemovalBackAlsoRemovesWhatTheFileNowDeclaresBelowIt()
    {
        await using var app = await StartAsync();
        var instance = app.World.Spawn(
            CoreComponents.SceneId.Init("inst"),
            SceneComponents.SceneInstance.Init(("scene", app.Assets.Lookup("icicle.scene:assets/variant.scene")!.Value)),
            SceneComponents.SceneOverrides.Init(Parse("""{ "removedEntities": ["hull"] }""")));

        // The loaded Scene does not hold "late" yet.
        var newer = Variant.Replace("""{ "id": "free",""", """{ "id": "late", "components": { "icicle.ChildOf": { "parent": "pin" } } }, { "id": "free",""", StringComparison.Ordinal);
        await app.Assets.WriteFileAsync("assets/variant.scene", Encoding.UTF8.GetBytes(newer));

        await SceneOverrides.ApplyToSourceAsync(new InspectionContext(app, InspectionConnection.None), instance, null, null);

        var written = SceneCodec.ParseRaw(Encoding.UTF8.GetString(await app.Assets.ReadFileAsync("assets/variant.scene")));
        Assert.Equal(["free", "own_rig"], written["entities"]!.AsArray().Select(static e => e!["id"]!.GetValue<string>()));
    }
}
