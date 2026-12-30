namespace Icicle.Host.Native;

/// <summary>
/// The C# settings a Game compiles with: the dev loader, a published build and the <c>.csproj</c> of a new Project all take
/// them from here, so code that one accepts the others accept too.
/// </summary>
public static class GameCompileSettings
{
    /// <summary>The namespaces the .NET 11 SDK imports for <c>&lt;ImplicitUsings&gt;enable&lt;/ImplicitUsings&gt;</c>.</summary>
    public static IReadOnlyList<string> ImplicitUsings { get; } =
    [
        "System",
        "System.Collections.Generic",
        "System.IO",
        "System.Linq",
        "System.Net.Http",
        "System.Net.Http.Json",
        "System.Threading",
        "System.Threading.Tasks",
    ];

    /// <summary>The settings as lines of an MSBuild <c>&lt;PropertyGroup&gt;</c>.</summary>
    public const string MsBuildProperties = """
            <LangVersion>latest</LangVersion>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
            <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
        """;
}
