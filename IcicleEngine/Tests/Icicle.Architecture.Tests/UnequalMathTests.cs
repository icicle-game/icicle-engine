using System.Text.RegularExpressions;
using Icicle.Generators;

namespace Icicle.Architecture.Tests;

/// <summary>What writes the World uses mathematics that is the same on every machine; what is drawn or heard need not.</summary>
public sealed class UnequalMathTests
{
    /// <summary>The projects of Src that write the World. Files of the others are named one by one.</summary>
    private static readonly string[] WriteTheWorld =
    [
        "Icicle.Animation", "Icicle.Audio", "Icicle.Core", "Icicle.Cutscenes", "Icicle.Nature", "Icicle.Net", "Icicle.Particles", "Icicle.Physics", "Icicle.Physics.Jolt", "Icicle.Vrm",
    ];

    /// <summary>The projects whose results nobody keeps in the World, or only as a derived Component.</summary>
    private static readonly string[] DoNotWriteTheWorld =
    [
        "Icicle.Cli", "Icicle.Editor", "Icicle.Generators", "Icicle.Gpu", "Icicle.Host.Browser", "Icicle.Host.Desktop", "Icicle.Host.Native",
        "Icicle.Importers", "Icicle.Render", "Icicle.Text", "Icicle.Text.Fonts", "Icicle.UI", "Icicle.WebGpu.Native", "Icicle.WebRunner",
    ];

    private static readonly string[] AlsoWriteTheWorld =
    [
        "Src/Icicle.Importers/RootTrackExtractor.cs", // the way a clip walks, which moves the character
        "Src/Icicle.Render/Scene/Camera.cs", // the lens, by which a game finds what is under the pointer
    ];

    private static readonly string[] OnlyShown =
    [
        "Src/Icicle.Audio/AudioRoom.cs", // the echo of a room
        "Src/Icicle.Audio/AudioSpace.cs", // how loud each ear hears a sound
        "Src/Icicle.Core/Data/Upscale.cs", // which size of a texture is drawn
        "Src/Icicle.Nature/PlantDrawing.cs", // which plants the graphics card draws, and where
        "Examples/LanternTrail/Src/Art.cs", // paints pictures
        "Examples/TidalStation/Src/Geometry.cs", // meshes for its own shader
        "Examples/TidalStation/Src/Weathering.cs", // paints textures
    ];

    private static readonly Regex Call = new(@"\b(\w+)\.(\w+)\(", RegexOptions.CultureInvariant);

    /// <summary>These would hide a function behind its bare name or another one.</summary>
    private static readonly Regex Hidden = new(@"using (static|\w+ =) System\.(Math|MathF|Single|Double|Numerics\.\w+);", RegexOptions.CultureInvariant);

    /// <summary>Two of them are multiplied by *, and a point by one of them with Transform, neither of which shows that it is a matrix.</summary>
    private static readonly Regex Matrix = new(@"\bMatrix(4x4|3x2)\b", RegexOptions.CultureInvariant);

    /// <summary>A matrix is only what these are given or give away.</summary>
    private static readonly string[] MayNameAMatrix = ["Src/Icicle.Core/Spatial/SimMath.cs", "Src/Icicle.Render/Scene/Camera.cs"];

    [Fact]
    public void EveryProjectSaysWhetherItWritesTheWorld()
    {
        var projects = Directory.GetFiles(Path.Combine(PackageGraphTests.FindRepoRoot(), "Src"), "*.csproj", SearchOption.AllDirectories)
            .Select(static file => Path.GetFileNameWithoutExtension(file));
        Assert.Equal(projects.Order(StringComparer.Ordinal), WriteTheWorld.Concat(DoNotWriteTheWorld).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void WhatWritesTheWorldComputesTheSameOnEveryMachine()
    {
        var root = PackageGraphTests.FindRepoRoot();
        var docs = Path.Combine(root, "..", "docs");
        string[] files =
        [
            .. WriteTheWorld.Select(static project => "Src/" + project).Concat(["Templates", "Examples"])
                .SelectMany(folder => PackageGraphTests.EnumerateCSharpFiles(Path.Combine(root, folder))),
            .. AlsoWriteTheWorld.Select(file => Path.Combine(root, file)),
            .. new[] { "concepts", "guides", "tutorial" }.SelectMany(folder => Directory.GetFiles(Path.Combine(docs, folder), "*.md")),
        ];
        var shown = OnlyShown.Select(file => Path.GetFullPath(Path.Combine(root, file))).ToHashSet(StringComparer.Ordinal);
        Assert.All(shown, static file => Assert.True(File.Exists(file), file));

        var mayNameAMatrix = MayNameAMatrix.Select(file => Path.Combine(root, file)).ToHashSet(StringComparer.Ordinal);

        var problems = new List<string>();
        foreach (var file in files.Where(file => !shown.Contains(Path.GetFullPath(file))))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var place = $"{Path.GetRelativePath(root, file)}({i + 1})";
                if (Hidden.Match(lines[i]) is { Success: true } hidden) problems.Add($"{place}: \"{hidden.Value}\" hides where a function comes from");
                if (Matrix.Match(lines[i]) is { Success: true } matrix && !mayNameAMatrix.Contains(file)) problems.Add($"{place}: {matrix.Value} -> Transform or a Quaternion");
                foreach (Match call in Call.Matches(lines[i]))
                {
                    var type = call.Groups[1].Value switch { "float" => "Single", "double" => "Double", var name => name };
                    if (UnequalMath.Instead.TryGetValue((type, call.Groups[2].Value), out var instead)) problems.Add($"{place}: {call.Value[..^1]} -> {instead}");
                }
            }
        }
        Assert.True(problems.Count == 0, "These give other last bits on another machine, and with them another World Hash:\n" + string.Join('\n', problems));
    }
}
