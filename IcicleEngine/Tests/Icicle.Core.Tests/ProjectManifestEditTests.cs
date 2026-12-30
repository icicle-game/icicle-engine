using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Core.Tests;

/// <summary>Writing the <c>[plugins]</c> of a Project Manifest that a person also edits.</summary>
public sealed class ProjectManifestEditTests
{
    private const string Head = """
        # My game.
        format = "icicle.project@2"
        game = "icicle.script:Src/Game.cs" # The entry.
        assets = "Assets"
        code = "Src"

        """;

    private const string Settings = """

        [settings]
        storageId = "0123456789abcdef0123456789abcdef"

        """;

    private static JsonObject Json(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Theory]
    // The first one, one after the others, and one that stays while its neighbour goes with the comment above it.
    [InlineData("", """{ "icicle.nav": {} }""", """

        [plugins."icicle.nav"]

        """)]
    [InlineData("""

        # Paths.
        [plugins."icicle.nav"]

        # Bodies.
        [plugins."icicle.physics.jolt"]

        """, """{ "icicle.physics.jolt": {}, "icicle.ui": {} }""", """

        # Bodies.
        [plugins."icicle.physics.jolt"]

        [plugins."icicle.ui"]

        """)]
    // Options change in their lines.
    [InlineData("""

        [plugins."icicle.physics.jolt"]
        # The pile needs many.
        maxBodies = 20000 # Not less.
        workerThreads = "auto"
        interpolate = false

        """, """{ "icicle.physics.jolt": { "maxBodies": 30000, "interpolate": false, "substeps": 2 } }""", """

        [plugins."icicle.physics.jolt"]
        # The pile needs many.
        maxBodies = 30000 # Not less.
        interpolate = false
        substeps = 2

        """)]
    // A value over several lines or a table inside goes as a whole.
    [InlineData("""

        [plugins."icicle.render"]
        layers = [
          "a",
        ]

        [plugins."icicle.render".fog]
        density = 1

        """, """{ "icicle.render": { "layers": ["b"], "fog": { "density": 2 } } }""", """

        [plugins."icicle.render"]
        layers = ["b"]

        [plugins."icicle.render".fog]
        density = 2

        """)]
    public void OnlyTheLinesOfWhatChangesChange(string tables, string plugins, string expected)
    {
        // Another table after or before them stays where it is.
        Assert.Equal(Head + Settings + expected, ProjectManifestCodec.WithPlugins(Head + Settings + tables, Json(plugins)));
        if (tables.Length > 0) Assert.Equal(Head + expected + Settings, ProjectManifestCodec.WithPlugins(Head + tables + Settings, Json(plugins)));
    }

    [Fact]
    public void WhatWasThereComesBackAsItWas()
    {
        const string Before = Head + Settings + "\n[plugins.\"icicle.nav\"]\n";
        var more = ProjectManifestCodec.WithPlugins(Before, Json("""{ "icicle.nav": {}, "icicle.ui": {} }"""));
        Assert.Equal(Before, ProjectManifestCodec.WithPlugins(more, Json("""{ "icicle.nav": {} }""")));
        Assert.Equal(Head + Settings, ProjectManifestCodec.WithPlugins(Before, []));
        Assert.Equal(Before.Replace("\n", "\r\n"), ProjectManifestCodec.WithPlugins((Head + Settings).Replace("\n", "\r\n"), Json("""{ "icicle.nav": {} }""")));
    }

    [Fact]
    public void TablesInAnotherFormAreLeftToThePersonWhoWroteThem()
    {
        var error = Assert.Throws<IcicleError>(() => ProjectManifestCodec.WithPlugins(Head + "plugins = { \"icicle.nav\" = {} }\n" + Settings, Json("""{ "icicle.ui": {} }""")));
        Assert.Equal("project.icicle writes its [plugins] in a form that cannot be changed in place.", error.Message);
        Assert.Equal("Give each Plugin a table of its own, like [plugins.\"icicle.nav\"].", error.Hint);
    }
}
