using System.Xml;
using System.Xml.Linq;
using Icicle.Core;
using Icicle.IO;

namespace Icicle.Host.Native;

/// <summary>
/// A class library a Game uses through <c>&lt;ProjectReference&gt;</c>. It is compiled from its own <c>.cs</c> files together
/// with the Game, without MSBuild, so it can only hold what that can compile.
/// </summary>
/// <param name="Uses">The libraries it references, directly or through another one, each after the ones it uses itself.</param>
public sealed record LibraryProject(string ProjectFile, bool ImplicitUsings, bool AllowUnsafe, IReadOnlyList<LibraryProject> Uses)
{
    /// <summary>The file whose properties MSBuild gives to every project below it.</summary>
    internal const string SharedProps = "Directory.Build.props";

    private const string EngineRootProperty = "$(IcicleEngineRoot)";

    // What MSBuild would act on and a compile from the library's own .cs files cannot.
    private static readonly string[] Unsupported =
        ["PackageReference", "Reference", "FrameworkReference", "Compile", "Using", "EmbeddedResource", "DefineConstants"];

    public string Name => Path.GetFileNameWithoutExtension(ProjectFile);

    public string Directory => Path.GetDirectoryName(ProjectFile)!;

    /// <summary>
    /// The libraries the top-level <c>.csproj</c> files of <paramref name="projectDir"/> reference, directly or through another
    /// library, each after the ones it references itself. Engine projects and analyzers are left out.
    /// </summary>
    /// <param name="visited">Receives every project file the answer depends on, also when this throws.</param>
    public static IReadOnlyList<LibraryProject> ReferencedBy(string projectDir, ICollection<string>? visited = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectDir);
        var libraries = new List<LibraryProject>();
        var read = new Dictionary<string, LibraryProject?>(PathCase.Comparer); // null while its own references are read
        foreach (var file in System.IO.Directory.EnumerateFiles(Path.GetFullPath(projectDir), "*.csproj").Order(StringComparer.Ordinal))
        {
            visited?.Add(file);
            VisitReferences(file, Load(file));
        }
        return libraries;

        IReadOnlyList<LibraryProject> VisitReferences(string from, XDocument project)
        {
            var uses = new List<LibraryProject>();
            foreach (var file in References(from, project))
            {
                if (!read.TryGetValue(file, out var library))
                {
                    visited?.Add(file);
                    read[file] = null;
                    if (!File.Exists(file)) throw Invalid($"Project \"{file}\", referenced by \"{from}\", does not exist.");
                    var xml = Load(file);
                    library = Read(file, xml, VisitReferences(file, xml), visited);
                    libraries.Add(library);
                    read[file] = library;
                }
                if (library is null) throw Invalid($"Library \"{file}\" references itself through \"{from}\".");
                uses.AddRange([.. library.Uses, library]);
            }
            return [.. uses.Distinct()];
        }
    }

    private static LibraryProject Read(string file, XDocument project, IReadOnlyList<LibraryProject> uses, ICollection<string>? visited)
    {
        // MSBuild imports the nearest shared properties before the project, which can override them.
        XDocument[] parts = [.. ReadSharedProps(file, visited), project];
        foreach (var element in parts.SelectMany(static p => p.Descendants()))
        {
            if (!Unsupported.Contains(element.Name.LocalName)) continue;
            var what = element.Attribute("Include") ?? element.Attribute("Update") ?? element.Attribute("Remove");
            throw new IcicleError(
                IcicleErrorCodes.InvalidInput,
                $"The Game cannot use the library \"{file}\": it has <{element.Name.LocalName}{(what is null ? "" : $" {what.Name}=\"{what.Value}\"")}>.",
                hint: "A library is compiled with the Game from its own .cs files and the libraries it references. NuGet packages are not restored.");
        }
        bool IsOn(string property) => parts.SelectMany(p => p.Descendants()).LastOrDefault(e => e.Name.LocalName == property)?.Value.Trim() is { } value &&
            (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("enable", StringComparison.OrdinalIgnoreCase));
        return new LibraryProject(file, IsOn("ImplicitUsings"), IsOn("AllowUnsafeBlocks"), uses);
    }

    private static XDocument[] ReadSharedProps(string file, ICollection<string>? visited)
    {
        for (var dir = Path.GetDirectoryName(file); dir is not null; dir = Path.GetDirectoryName(dir))
        {
            var props = Path.Combine(dir, SharedProps);
            if (!File.Exists(props)) continue;
            visited?.Add(props);
            return [Load(props)];
        }
        return [];
    }

    private static IEnumerable<string> References(string file, XDocument project)
    {
        foreach (var element in project.Descendants().Where(static e => e.Name.LocalName == "ProjectReference"))
        {
            var isLinked = element.Attribute("ReferenceOutputAssembly")?.Value
                ?? element.Elements().FirstOrDefault(static e => e.Name.LocalName == "ReferenceOutputAssembly")?.Value;
            var include = element.Attribute("Include")?.Value.Trim().Replace('\\', '/');
            if (string.IsNullOrEmpty(include) ||
                string.Equals(isLinked?.Trim(), "false", StringComparison.OrdinalIgnoreCase) ||
                include.StartsWith(EngineRootProperty + "Src/", StringComparison.Ordinal))
            {
                continue;
            }
            var full = Path.GetFullPath(include, Path.GetDirectoryName(file)!);
            var isEngine = File.Exists(Path.Combine(Path.GetDirectoryName(full)!, "..", "Icicle.Core", "Icicle.Core.csproj"));
            if (!isEngine) yield return full;
        }
    }

    private static XDocument Load(string file)
    {
        try
        {
            return XDocument.Load(file);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            throw Invalid($"Cannot read \"{file}\": {ex.Message}");
        }
    }

    private static IcicleError Invalid(string message) => new(IcicleErrorCodes.InvalidInput, message);
}
