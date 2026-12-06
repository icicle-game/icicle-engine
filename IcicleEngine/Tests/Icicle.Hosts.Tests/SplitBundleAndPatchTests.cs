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
}
