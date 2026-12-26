using Icicle.Core;
using Icicle.Host.Native;
using Icicle.IO;

namespace Icicle.Hosts.Tests;

/// <summary>Every way to write a Game's entry gives the same Plugin, or the same error, in the dev loader and in a published build.</summary>
public sealed class GameEntryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("icicle-entry-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private const string Plugin = """
        namespace Demo
        {
            public class MyPlugin(string name) : Icicle.Core.IPlugin
            {
                public string Name => name;
                public void Build(Icicle.Core.IAppBuilder app, System.Text.Json.Nodes.JsonObject config) { }
            }
        }

        """;

    public static TheoryData<string, string, string> Entries => new()
    {
        { "static CreatePlugin", "Game", "public static class Game { public static Icicle.Core.IPlugin CreatePlugin() => new Demo.MyPlugin(\"it\"); }" },
        { "CreatePlugin of a concrete type", "Game", "public static class Game { public static Demo.MyPlugin CreatePlugin() => new(\"it\"); }" },
        { "internal CreatePlugin", "Game", "static class Game { internal static Icicle.Core.IPlugin CreatePlugin() => new Demo.MyPlugin(\"it\"); }" },
        { "static readonly field", "Game", "public static class Game { public static readonly Icicle.Core.PluginDefinition Default = new(\"it\"); }" },
        { "static property", "Demo.Game", "namespace Demo; static class Game { internal static MyPlugin Default => new(\"it\"); }" },
        { "constructor", "Demo.Game", "namespace Demo; public sealed class Game() : MyPlugin(\"it\");" },
        { "nested type, keyword namespace", "Demo.event.Outer+Inner", "namespace Demo.@event; static class Outer { internal sealed class Inner : MyPlugin { internal Inner() : base(\"it\") { } } }" },
        {
            "a class that needs arguments is no entry", "Factory", """
            public sealed class Game(int level) : Demo.MyPlugin("level " + level);
            public static class Factory { public static Icicle.Core.IPlugin CreatePlugin() => new Demo.MyPlugin("it"); }
            """
        },
        {
            "the type named after the script goes first", "GamePlugin", """
            public static class Another { public static Icicle.Core.IPlugin CreatePlugin() => new Demo.MyPlugin("another"); }
            public sealed class GamePlugin() : Demo.MyPlugin("it");
            """
        },
        {
            "comments and strings", "Demo.Sub.Real", """
            namespace Demo.Sub
            {
                public static class Decoy
                {
                    /* { public static Icicle.Core.IPlugin CreatePlugin() => null!; */
                    public const string Fake = "public static IPlugin CreatePlugin() { }";
                }
                public static class Real { public static Icicle.Core.IPlugin CreatePlugin() => new MyPlugin("it"); }
            }
            """
        },
        {
            "implicit usings and unsafe code", "Game", """
            public static class Game
            {
                public static unsafe Icicle.Core.IPlugin CreatePlugin()
                {
                    var letters = new List<char> { 't', 'i' };
                    var name = string.Concat(letters.AsEnumerable().Reverse());
                    fixed (char* first = name) return new Demo.MyPlugin(*first == 'i' ? name : throw new InvalidOperationException());
                }
            }
            """
        },
    };

    [Theory]
    [MemberData(nameof(Entries))]
    public void EveryEntryGivesTheSamePluginInTheDevLoaderAndInAPublishedBuild(string _, string type, string code)
    {
        var source = Write(code);

        using (var dev = RoslynGameLoader.Load(source))
            Assert.Equal("it", dev.Plugin.Name);

        var entry = RoslynGameLoader.FindEntry(source);
        Assert.Equal(type, entry.Type);
        Assert.Equal("it", LoadPublished(entry.Type, entry.Member).Name);
        Assert.Equal("it", LoadPublished("Published.Boot", "Game", $"namespace Published {{ static class Boot {{ internal static Icicle.Core.IPlugin Game() => {entry.Expression}; }} }}").Name);

        IPlugin LoadPublished(string entryType, string member, string program = "")
        {
            var usings = string.Concat(GameCompileSettings.ImplicitUsings.Select(static ns => $"global using {ns};\n"));
            var dll = SplitBundleAndPatchTests.CompileAssembly("Demo.Game", [usings, Plugin, code, program]);
            using var loaded = SplitGameLoader.Load(
                new Dictionary<string, byte[]> { ["Demo.Game.dll"] = dll },
                new ContentGameEntry("Demo.Game.dll", entryType, member));
            return loaded.Plugin;
        }
    }

    [Theory]
    [InlineData("private", "public static class Game { private static Icicle.Core.IPlugin CreatePlugin() => new Demo.MyPlugin(\"it\"); }")]
    [InlineData("private protected", "public class Game { private protected static Icicle.Core.IPlugin CreatePlugin() => new Demo.MyPlugin(\"it\"); }")]
    [InlineData("nested in a private type", "public class Game { private class Inner { public class Entry() : Demo.MyPlugin(\"it\"); } }")]
    [InlineData("file-local", "file class Game() : Demo.MyPlugin(\"it\");")]
    [InlineData("abstract", "public abstract class Game() : Demo.MyPlugin(\"it\");")]
    [InlineData("generic", "public class Game<T>() : Demo.MyPlugin(\"it\");")]
    [InlineData("needs arguments", "public class Game(string name) : Demo.MyPlugin(name);")]
    [InlineData("private constructor", "public class Game : Demo.MyPlugin { private Game() : base(\"it\") { } }")]
    [InlineData("no plugin type", "public static class Game { public static object CreatePlugin() => new Demo.MyPlugin(\"it\"); }")]
    public void ACodeRootWithoutAnUsableEntryFailsTheSameWayInBoth(string _, string code) =>
        Assert.StartsWith("Cannot find the entry of the Game", FailureOf(Write(code)), StringComparison.Ordinal);

    [Fact]
    public void TwoEntriesOfTheSameRankAreAmbiguousInBoth()
    {
        var failure = FailureOf(Write("""
            public sealed class Second() : Demo.MyPlugin("2");
            public sealed class First() : Demo.MyPlugin("1");
            """));
        Assert.EndsWith("between new global::First() and new global::Second().", failure, StringComparison.Ordinal);
    }

    [Fact]
    public void AGameIsEveryCsFileOfItsCodeRootAndItsEntryScript()
    {
        var root = Path.Combine(_dir, "Src");
        foreach (var file in new[] { "B.cs", "Sub/A.cs", "bin/Skip.cs", "obj/Skip.cs", ".hidden/Skip.cs", "Notes.txt" })
        {
            var full = Path.Combine(root, file);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "");
        }
        var entry = Path.Combine(_dir, "Game.cs");
        File.WriteAllText(entry, "");
        Assert.Equal(
            new[] { entry, Path.Combine(root, "B.cs"), Path.Combine(root, "Sub", "A.cs") }.Order(StringComparer.Ordinal),
            new GameSource(root, entry).CollectFiles());
    }

    private GameSource Write(string code)
    {
        File.WriteAllText(Path.Combine(_dir, "Plugin.cs"), Plugin);
        var entry = Path.Combine(_dir, "Game.cs");
        File.WriteAllText(entry, code);
        return new GameSource(_dir, entry);
    }

    private static string FailureOf(GameSource source)
    {
        var dev = Assert.Throws<IcicleError>(() => RoslynGameLoader.Load(source));
        var published = Assert.Throws<IcicleError>(() => RoslynGameLoader.FindEntry(source));
        Assert.Equal(dev.Message, published.Message);
        return dev.Message;
    }
}
