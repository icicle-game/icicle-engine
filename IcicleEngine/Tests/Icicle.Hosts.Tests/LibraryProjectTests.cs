using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

public sealed class LibraryProjectTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("icicle-library-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Write(string path, string text)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
        return full;
    }

    private static string References(params string[] includes) =>
        $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{string.Concat(includes.Select(static i => $"<ProjectReference Include=\"{i}\" />"))}</ItemGroup></Project>";

    /// <summary>A Project whose Game uses the library Rules, which uses the library Numbers.</summary>
    private string WriteProject()
    {
        Write("Numbers/Numbers.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write("Numbers/Numbers.cs", "namespace Numbers; public static class Lucky { public const int Number = 7; }");
        Write("Numbers/obj/Generated.cs", "this does not compile");
        Write("Rules/Rules.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
              <ItemGroup><ProjectReference Include="..\Numbers\Numbers.csproj" /></ItemGroup>
            </Project>
            """);
        Write("Rules/BaseGame.cs", """
            using Icicle.Core;
            namespace Rules;
            [IcicleComponent("rules.Score")]
            public partial struct Score { public int Points; }
            public abstract class BaseGame : IPlugin
            {
                public string Name => $"rules.n{string.Join('-', new List<int> { Numbers.Lucky.Number })}";
                public void Build(IAppBuilder app, System.Text.Json.Nodes.JsonObject config) => app.Register(Score.Definition);
            }
            """);
        Write("Trail/Trail.csproj", References("$(IcicleEngineRoot)Src/Icicle.Core/Icicle.Core.csproj", "../Rules/Rules.csproj"));
        return TestProject.Write(Path.Combine(_root, "Trail"), "public sealed class Game : Rules.BaseGame;");
    }

    [Fact]
    public async Task AGameCompilesWithTheLibrariesItsProjectReferences()
    {
        var project = (await GameLoader.OpenProjectAsync(WriteProject(), baked: false))!;
        var source = GameSource.Of(project, "Src/Game.cs");

        Assert.Equal("new global::Game()", RoslynGameLoader.FindEntry(source).Expression);
        using (var revision = GameLoader.LoadFromSource(source))
            Assert.Equal("rules.n7", revision.Plugin.Name);

        await using var started = await OpenedLaunch.StartAsync(new AppLaunchInputs { GamePath = project.Root });
        Assert.Contains(started.App.GetRegistryReport().Plugins, static p => p.Name == "rules.n7");
        var baked = await ProjectBaker.BakeAsync(project.Root, Path.Combine(_root, "out"));
        Assert.Empty(baked.Problems);
        Assert.NotNull(baked.PackPath);
    }

    [Fact]
    public void ALibraryNamedLikeTheEngineIsNoPartOfIt()
    {
        Write("Icicle.Extras/Icicle.Extras.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write("Icicle.Extras/Extras.cs", "namespace Icicle.Extras; public static class Lucky { public const string Name = \"extras.n7\"; public static string Of() => Name; }");
        Write("Trail/Trail.csproj", References("../Icicle.Extras/Icicle.Extras.csproj"));
        var dir = TestProject.Write(Path.Combine(_root, "Trail"), """
            using Icicle.Core;
            using Icicle.Extras;
            public static class Game { public static IPlugin CreatePlugin() => new PluginDefinition(Lucky.Of()); }
            """);
        var source = new GameSource(Path.Combine(dir, "Src"), Path.Combine(dir, "Src", "Game.cs"), dir);

        Assert.Equal(["Icicle.Core"], RoslynGameLoader.FindEntry(source).EngineUse.Keys);
        using var revision = GameLoader.LoadFromSource(source);
        Assert.Equal("extras.n7", revision.Plugin.Name);
    }

    [Fact]
    public async Task EditingALibraryAndAddingAMissingFileAreCodeChangesARebuildPicksUp()
    {
        var dir = WriteProject();
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = dir },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = true,
        });
        var client = new ProtocolClient(host.Connect("main"));
        async Task<string> PluginName() => (await client.CallAsync("registry.report"))!.ToJsonString();
        int Changes()
        {
            host.PollCodeChanges();
            host.PollCodeChanges();
            return host.Apps().Single(static a => a.AppId == "main").CodeChanges ?? 0;
        }
        Assert.Contains("rules.n7", await PluginName());
        var changes = Changes();

        Write("Numbers/Numbers.cs", "namespace Numbers; public static class Lucky { public const int Number = 13 ; }");
        Assert.True(Changes() > changes);
        await host.RebuildAsync("main");
        Assert.Contains("rules.n13", await PluginName());

        // The build fails because Bonus.cs is missing; adding it is the change that repairs the build.
        Write("Numbers/Numbers.cs", "namespace Numbers; public static class Lucky { public const int Number = Bonus.Number; }");
        await Assert.ThrowsAsync<IcicleError>(() => host.RebuildAsync("main"));
        changes = Changes();
        Write("Numbers/Bonus.cs", "namespace Numbers; static class Bonus { public const int Number = 21; }");
        Assert.True(Changes() > changes);
        await host.RebuildAsync("main");
        Assert.Contains("rules.n21", await PluginName());

        // What a library takes from the shared properties is part of its code too.
        Write("Directory.Build.props", "<Project><ItemGroup><Using Include=\"System.Text\" /></ItemGroup></Project>");
        Write("Numbers/Numbers.cs", "namespace Numbers; public static class Lucky { public const int Number = 34; }");
        await Assert.ThrowsAsync<IcicleError>(() => host.RebuildAsync("main"));
        changes = Changes();
        Write("Directory.Build.props", "<Project />");
        Assert.True(Changes() > changes);
        await host.RebuildAsync("main");
        Assert.Contains("rules.n34", await PluginName());
    }

    [Fact]
    public void AGameThatIsOneFileListsNoFolder()
    {
        // The name of the file is a folder here, so a source that lists what is under it finds Other.cs.
        var other = Write("Game.cs/Other.cs", "");
        var file = Path.GetDirectoryName(other)!;
        Assert.Equal([file], GameSource.OfFile(file).CollectFiles());
    }

    [Fact]
    public void ALibraryUsesOnlyTheLibrariesItsProjectReferences()
    {
        var dir = WriteProject();
        Write("Trail/Trail.csproj", References("../Numbers/Numbers.csproj", "../Rules/Rules.csproj"));
        var source = new GameSource(Path.Combine(dir, "Src"), Path.Combine(dir, "Src", "Game.cs"), dir);
        using (var revision = GameLoader.LoadFromSource(source))
            Assert.Equal("rules.n7", revision.Plugin.Name);

        // Publishing refuses this too: the Game knows Numbers, but Rules does not.
        Write("Rules/Rules.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>");
        Assert.Contains("'Numbers'", Assert.Throws<IcicleError>(() => GameLoader.LoadFromSource(source)).Message);
    }

    [Theory]
    [InlineData("<PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" />", "<PackageReference Include=\"Newtonsoft.Json\">")]
    [InlineData("<Compile Remove=\"Old/**\" />", "<Compile Remove=\"Old/**\">")]
    public void ALibraryThatNeedsMoreThanItsOwnFilesIsRefusedByNameInDevAndInPublish(string item, string named)
    {
        var dir = WriteProject();
        Write("Numbers/Numbers.csproj", $"<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup>{item}</ItemGroup></Project>");
        var source = new GameSource(Path.Combine(dir, "Src"), Path.Combine(dir, "Src", "Game.cs"), dir);

        var error = Assert.Throws<IcicleError>(() => GameLoader.LoadFromSource(source));
        Assert.Equal($"The Game cannot use the library \"{Path.Combine(_root, "Numbers", "Numbers.csproj")}\": it has {named}.", error.Message);
        Assert.Equal(error.Message, Assert.Throws<IcicleError>(source.CollectLibraries).Message);
    }

    [Fact]
    public void LibrariesComeInDependencyOrderWithoutEngineProjectsAndAnalyzers()
    {
        var engineCore = Write("engine/Src/Icicle.Core/Icicle.Core.csproj", "<Project />");
        Write("engine/Src/Icicle.Render/Icicle.Render.csproj", "<Project />");
        Write("Directory.Build.props", "<Project><PropertyGroup><ImplicitUsings>enable</ImplicitUsings><AllowUnsafeBlocks>true</AllowUnsafeBlocks></PropertyGroup></Project>");
        var util = Write("Shared/Zeta.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><AllowUnsafeBlocks>false</AllowUnsafeBlocks></PropertyGroup></Project>");
        var shared = Write("Shared/Alpha.csproj", References("Zeta.csproj"));
        Write("Shared/MyAnalyzer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        Write("Game/Game.csproj", $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <ProjectReference Include="{engineCore}" />
                <ProjectReference Include="../engine/Src/Icicle.Render/Icicle.Render.csproj" />
                <ProjectReference Include="$(IcicleEngineRoot)Src/Icicle.Audio/Icicle.Audio.csproj" />
                <ProjectReference Include="../Shared/Alpha.csproj" />
                <ProjectReference Include="../Shared/MyAnalyzer.csproj" ReferenceOutputAssembly="false" OutputItemType="Analyzer" />
              </ItemGroup>
            </Project>
            """);

        var libraries = LibraryProject.ReferencedBy(Path.Combine(_root, "Game"));
        Assert.Equal(
            [(util, true, false, ""), (shared, true, true, "Zeta")],
            libraries.Select(static l => (l.ProjectFile, l.ImplicitUsings, l.AllowUnsafe, string.Join(",", l.Uses.Select(static u => u.Name)))));
    }

    [Theory]
    [InlineData("missing engine project", "<ProjectReference Include=\"../../Src/Icicle.Render/Icicle.Render.csproj\" />", "does not exist")]
    [InlineData("unevaluated property", "<ProjectReference Include=\"$(Shared)/Shared.csproj\" />", "does not exist")]
    [InlineData("reference to itself", "<ProjectReference Include=\"Game.csproj\" />", "references itself")]
    [InlineData("broken XML", "<unclosed>", "Cannot read")]
    public void ABrokenProjectReferenceIsAnError(string _, string item, string expected)
    {
        Write("Game/Game.csproj", $"<Project><ItemGroup>{item}</ItemGroup></Project>");
        var error = Assert.Throws<IcicleError>(() => LibraryProject.ReferencedBy(Path.Combine(_root, "Game")));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }
}
