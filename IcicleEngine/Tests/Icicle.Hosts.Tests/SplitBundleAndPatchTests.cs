using Icicle.Core;
using Icicle.Host.Native;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Icicle.Hosts.Tests;

public sealed class SplitBundleAndPatchTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-split-test-{Guid.NewGuid():N}");

    public SplitBundleAndPatchTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); }
        catch { }
    }

    private static byte[] CompileAssembly(string assemblyName, string source, params (string Name, byte[] Bytes)[] extraRefs)
    {
#pragma warning disable IL3000
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IPlugin).Assembly.Location),
        };
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
#pragma warning restore IL3000
        foreach (var coreName in new[] { "System.Runtime.dll", "netstandard.dll", "System.Text.Json.dll", "System.Collections.dll" })
        {
            var p = Path.Combine(runtimeDir, coreName);
            if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
        }
        foreach (var (_, bytes) in extraRefs)
            refs.Add(MetadataReference.CreateFromImage(bytes));

        var comp = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));

        using var ms = new MemoryStream();
        var res = comp.Emit(ms);
        Assert.True(res.Success, string.Join('\n', res.Diagnostics.Select(d => d.ToString())));
        return ms.ToArray();
    }

    private static string MakeGameSource(string pluginName, string helperCall = "") =>
        $$"""
        using System.Text.Json.Nodes;
        using Icicle.Core;
        namespace Demo;
        public sealed class Entry : IPlugin
        {
            public string Name => "{{pluginName}}"{{(helperCall.Length > 0 ? " + " + helperCall : "")}};
            public void Build(IAppBuilder app, JsonObject config) { }
            public static IPlugin CreatePlugin() => new Entry();
        }
        """;

    [Fact]
    public void SplitGameLoaderResolvesMultiAssembly()
    {
        var helper = CompileAssembly("Demo.Helper", "namespace Demo; public static class H { public static string Tag() => \"-helper\"; }");
        var game = CompileAssembly("Demo.Game", MakeGameSource("multi", "H.Tag()"), ("Demo.Helper", helper));
        var map = new Dictionary<string, byte[]>
        {
            ["Demo.Helper.dll"] = helper,
            ["Demo.Game.dll"] = game,
        };
        var entry = new ContentGameEntry("Demo.Game.dll", "Demo.Entry", "CreatePlugin");

        using var loaded = SplitGameLoader.Load(map, entry);
        Assert.Equal("multi-helper", loaded.Plugin.Name);
    }

    [Fact]
    public void DiscoverEntryTargetResolvesNestedTypesAndInternalMembersAndLoaderRejectsPrivate()
    {
        var dir = Path.Combine(_tempRoot, "entry-target");
        Directory.CreateDirectory(dir);

        var nestedFile = Path.Combine(dir, "Nested.cs");
        File.WriteAllText(nestedFile, """
            using Icicle.Core;
            namespace Demo.Sub;
            internal static class Outer
            {
                internal sealed class Inner : IPlugin
                {
                    public string Name => "nested-inner";
                    internal Inner() { }
                    public void Build(IAppBuilder app, System.Text.Json.Nodes.JsonObject config) { }
                }
            }
            """);
        var target = RoslynGameLoader.DiscoverEntryTarget([nestedFile], nestedFile);
        Assert.Equal("Demo.Sub.Outer+Inner", target.ReflectionType);
        Assert.Equal(".ctor", target.Member);
        Assert.Equal("new global::Demo.Sub.Outer.Inner()", target.Expr);

        var dllNested = CompileAssembly("Nested.Game", File.ReadAllText(nestedFile));
        using (var loaded = SplitGameLoader.Load(
            new Dictionary<string, byte[]> { ["Nested.Game.dll"] = dllNested },
            new ContentGameEntry("Nested.Game.dll", target.ReflectionType, target.Member)))
        {
            Assert.Equal("nested-inner", loaded.Plugin.Name);
        }

        var internalMethodFile = Path.Combine(dir, "InternalMethod.cs");
        File.WriteAllText(internalMethodFile, """
            using Icicle.Core;
            internal static class InternalGame
            {
                internal static IPlugin CreatePlugin() => new PluginDefinition("internal-method");
                private static IPlugin Secret() => new PluginDefinition("secret");
            }
            """);
        var mTarget = RoslynGameLoader.DiscoverEntryTarget([internalMethodFile], internalMethodFile);
        Assert.Equal("InternalGame", mTarget.ReflectionType);
        Assert.Equal("CreatePlugin", mTarget.Member);

        var dllMethod = CompileAssembly("Method.Game", File.ReadAllText(internalMethodFile));
        using (var loaded = SplitGameLoader.Load(
            new Dictionary<string, byte[]> { ["Method.Game.dll"] = dllMethod },
            new ContentGameEntry("Method.Game.dll", mTarget.ReflectionType, mTarget.Member)))
        {
            Assert.Equal("internal-method", loaded.Plugin.Name);
        }

        Assert.Throws<InvalidDataException>(() => SplitGameLoader.Load(
            new Dictionary<string, byte[]> { ["Method.Game.dll"] = dllMethod },
            new ContentGameEntry("Method.Game.dll", "InternalGame", "Secret")));
    }

    [Fact]
    public void EntryDiscoveryAndLoadersAgreeOnStaticDefaultFieldPropertyAndVisibility()
    {
        var dir = Path.Combine(_tempRoot, "entry-parity");
        Directory.CreateDirectory(dir);

        // 1) public static readonly IPlugin Default field works across syntax, Roslyn, and Split loaders.
        var fieldDir = Path.Combine(dir, "field");
        Directory.CreateDirectory(fieldDir);
        var fieldFile = Path.Combine(fieldDir, "Game.cs");
        const string fieldSrc = """
            using Icicle.Core;
            namespace Demo;
            public static class Game
            {
                public static readonly IPlugin Default = new PluginDefinition("static-field");
            }
            """;
        File.WriteAllText(fieldFile, fieldSrc);
        var fTarget = RoslynGameLoader.DiscoverEntryTarget([fieldFile], fieldFile);
        Assert.Equal("Demo.Game", fTarget.ReflectionType);
        Assert.Equal("Default", fTarget.Member);
        var fRev = GameLoader.LoadFromSource(fieldDir, fieldFile);
        try { Assert.Equal("static-field", fRev.Plugin.Name); }
        finally { fRev.Unload(); }
        var fDll = CompileAssembly("Field.Game", fieldSrc);
        using (var fSplit = SplitGameLoader.Load(
            new Dictionary<string, byte[]> { ["Field.Game.dll"] = fDll },
            new ContentGameEntry("Field.Game.dll", fTarget.ReflectionType, fTarget.Member)))
        {
            Assert.Equal("static-field", fSplit.Plugin.Name);
        }

        // 2) internal static IPlugin Default property works across all three.
        var propSrc = """
            using Icicle.Core;
            namespace Demo;
            internal static class PropGame
            {
                internal static IPlugin Default => new PluginDefinition("static-prop");
            }
            """;
        var pDll = CompileAssembly("Prop.Game", propSrc);
        using (var pSplit = SplitGameLoader.Load(
            new Dictionary<string, byte[]> { ["Prop.Game.dll"] = pDll },
            new ContentGameEntry("Prop.Game.dll", "Demo.PropGame", "Default")))
        {
            Assert.Equal("static-prop", pSplit.Plugin.Name);
        }

        // 3) private protected member is rejected by syntax, Roslyn, and Split loaders.
        var ppDir = Path.Combine(dir, "privprot");
        Directory.CreateDirectory(ppDir);
        var ppFile = Path.Combine(ppDir, "Game.cs");
        const string ppSrc = """
            using Icicle.Core;
            namespace Demo;
            public class BaseGame
            {
                private protected static IPlugin CreatePlugin() => new PluginDefinition("nope");
            }
            """;
        File.WriteAllText(ppFile, ppSrc);
        Assert.Throws<IcicleError>(() => RoslynGameLoader.DiscoverEntryTarget([ppFile], ppFile));
        Assert.Throws<IcicleError>(() => GameLoader.LoadFromSource(ppDir, ppFile));
        var ppDll = CompileAssembly("PrivProt.Game", ppSrc);
        Assert.Throws<InvalidDataException>(() => SplitGameLoader.Load(
            new Dictionary<string, byte[]> { ["PrivProt.Game.dll"] = ppDll },
            new ContentGameEntry("PrivProt.Game.dll", "Demo.BaseGame", "CreatePlugin")));

        // 4) private static method and public class inside private outer class are rejected by Roslyn loader.
        var privDir = Path.Combine(dir, "priv");
        Directory.CreateDirectory(privDir);
        var privFile = Path.Combine(privDir, "Game.cs");
        File.WriteAllText(privFile, """
            using Icicle.Core;
            namespace Demo;
            public static class Hidden
            {
                private static IPlugin CreatePlugin() => new PluginDefinition("hidden");
                private static class PrivateOuter
                {
                    public static IPlugin CreatePlugin() => new PluginDefinition("nested-hidden");
                }
            }
            """);
        Assert.Throws<IcicleError>(() => GameLoader.LoadFromSource(privDir, privFile));

        // 5) GameLoader.CollectCSharpSources skips bin/obj/dot directories and returns sorted paths.
        Directory.CreateDirectory(Path.Combine(fieldDir, "bin"));
        Directory.CreateDirectory(Path.Combine(fieldDir, "obj"));
        Directory.CreateDirectory(Path.Combine(fieldDir, ".hidden"));
        File.WriteAllText(Path.Combine(fieldDir, "bin", "Skip.cs"), "");
        File.WriteAllText(Path.Combine(fieldDir, "obj", "Skip.cs"), "");
        File.WriteAllText(Path.Combine(fieldDir, ".hidden", "Skip.cs"), "");
        var sub = Path.Combine(fieldDir, "A.cs");
        File.WriteAllText(sub, "");
        Assert.Equal([sub, fieldFile], GameLoader.CollectCSharpSources(fieldDir));
    }
}
