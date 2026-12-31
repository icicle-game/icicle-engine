using Icicle.Core;
using Icicle.Host.Native;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Icicle.Hosts.Tests;

public sealed class SplitBundleAndPatchTests
{
    private static byte[] CompileAssembly(string assemblyName, string source, params (string Name, byte[] Bytes)[] extraRefs) =>
        CompileAssembly(assemblyName, [source], extraRefs);

    internal static byte[] CompileAssembly(string assemblyName, string[] sources, params (string Name, byte[] Bytes)[] extraRefs)
    {
#pragma warning disable IL3000
        var refs = new List<MetadataReference>
        {
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(IPlugin).Assembly.Location),
        };
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
#pragma warning restore IL3000
        foreach (var coreName in new[] { "System.Runtime.dll", "netstandard.dll", "System.Text.Json.dll", "System.Collections.dll", "System.Linq.dll", "System.Net.Http.dll", "System.Net.Http.Json.dll" })
        {
            var p = Path.Combine(runtimeDir, coreName);
            if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
        }
        foreach (var (_, bytes) in extraRefs)
            refs.Add(MetadataReference.CreateFromImage(bytes));

        var comp = CSharpCompilation.Create(
            assemblyName,
            sources.Select(static source => CSharpSyntaxTree.ParseText(source)),
            refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release, allowUnsafe: true));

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
        Assert.Equal("multi-helper", loaded.CreatePlugin().Name);
    }

    [Theory]
    [InlineData("private")]
    [InlineData("private protected")]
    public void SplitGameLoaderRejectsAnEntryTheAssemblyItselfCannotReach(string access)
    {
        var dll = CompileAssembly("Hidden.Game", $$"""
            using Icicle.Core;
            public class Hidden { {{access}} static IPlugin CreatePlugin() => new PluginDefinition("secret"); }
            """);
        Assert.Throws<InvalidDataException>(() => SplitGameLoader.Load(
            new Dictionary<string, byte[]> { ["Hidden.Game.dll"] = dll },
            new ContentGameEntry("Hidden.Game.dll", "Hidden", "CreatePlugin")));
    }
}
