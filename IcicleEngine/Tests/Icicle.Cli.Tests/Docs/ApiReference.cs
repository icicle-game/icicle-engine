using System.Text;
using System.Xml.Linq;
using Icicle.Host.Native;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Icicle.Cli.Tests.Docs;

/// <summary>
/// The C# types a Game uses, read from the sources of the engine: those that a Template or an Example names, and the
/// definitions of Components, Resources and Messages.
/// </summary>
internal static class ApiReference
{
    public static readonly string[] Modules =
        ["Icicle.Core", "Icicle.Render", "Icicle.UI", "Icicle.Physics", "Icicle.Animation", "Icicle.Audio", "Icicle.Cutscenes", "Icicle.Nature", "Icicle.Net", "Icicle.Particles", "Icicle.Text"];

    private static readonly SymbolDisplayFormat TypeName = SymbolDisplayFormat.MinimallyQualifiedFormat;

    private static readonly SymbolDisplayFormat Signature = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeRef | SymbolDisplayMemberOptions.IncludeConstantValue,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeParamsRefOut | SymbolDisplayParameterOptions.IncludeDefaultValue | SymbolDisplayParameterOptions.IncludeExtensionThis,
        propertyStyle: SymbolDisplayPropertyStyle.NameOnly,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier | SymbolDisplayMiscellaneousOptions.CollapseTupleTypes);

    /// <summary>The sources of one module as the compiler sees them, without what the generators add.</summary>
    public static CSharpCompilation Compile(string engineRoot, string module)
    {
        var options = new CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.Parse);
        var folder = Path.Combine(engineRoot, "Src", module);
        var trees = GameSource.FilesUnder(folder).Where(file => !Path.GetRelativePath(folder, file).Split('/', '\\').Any(static part => part is "bin" or "obj"))
            .Select(file => CSharpSyntaxTree.ParseText(File.ReadAllText(file), options, file))
            .Append(CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;", options));
        return CSharpCompilation.Create(module, trees, References().Where(path => Path.GetFileNameWithoutExtension(path) != module).Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
    }

    public static IEnumerable<string> References() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The public types of a module, nested ones after the one around them.</summary>
    public static IEnumerable<INamedTypeSymbol> TypesIn(INamespaceOrTypeSymbol container) => container.GetMembers().OfType<INamespaceOrTypeSymbol>()
        .SelectMany(static inner => inner is INamedTypeSymbol type ? IsPublic(type) ? TypesIn(type).Prepend(type) : [] : TypesIn(inner));

    public static string Page(string engineRoot, string module, IReadOnlyDictionary<string, SortedSet<string>> use)
    {
        var compilation = Compile(engineRoot, module);
        var types = TypesIn(compilation.Assembly.GlobalNamespace)
            .Where(type => use.ContainsKey(type.GetDocumentationCommentId()!))
            .OrderBy(static type => type.ToDisplayString(TypeName), StringComparer.Ordinal).ToArray();

        var text = new StringBuilder($"# {module}\n\nThe types of `{module}` that a Game uses. Written by a test from the comments in the sources, do not edit.\n\n");
        foreach (var type in types) text.Append($"- [{Escape(type.ToDisplayString(TypeName))}](#{Anchor(type)}): {FirstSentence(Summary(type, compilation) ?? "")}\n");
        foreach (var type in types) Append(text, type, use[type.GetDocumentationCommentId()!], compilation);
        return text.ToString();
    }

    private static void Append(StringBuilder text, INamedTypeSymbol type, SortedSet<string> projects, Compilation compilation)
    {
        text.Append($"\n## {Escape(type.ToDisplayString(TypeName))}\n\n`{Declaration(type)}`\n\n{Summary(type, compilation)}\n\nUsed in: {string.Join(", ", projects)}.\n");
        if (type.TypeKind == TypeKind.Delegate) return;
        var members = type.GetMembers().Where(static m => IsPublic(m) && !m.IsImplicitlyDeclared && !m.IsOverride && m is not INamedTypeSymbol &&
            m is not IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.Constructor) }).ToArray();
        var lines = new List<string>();
        // Overloads that say the same are one entry: Define and Query exist once for every number of parameters.
        foreach (var group in members.GroupBy(m => (m.Name, Text: Summary(m, compilation))))
        {
            var first = group.First();
            var more = group.Count() - 1;
            var name = type.TypeKind == TypeKind.Enum ? first.Name : (first.IsStatic && !type.IsStatic ? "static " : "") + first.ToDisplayString(Signature);
            lines.Add($"- `{name}`{(more > 0 ? $" and {more} more" : "")}{(group.Key.Text is { } summary ? $": {summary}" : "")}\n");
        }
        if (lines.Count > 0) text.Append('\n').AppendJoin("", lines);
    }

    private static string Declaration(INamedTypeSymbol type)
    {
        var kind = type switch
        {
            { TypeKind: TypeKind.Enum } => "enum",
            { TypeKind: TypeKind.Interface } => "interface",
            { TypeKind: TypeKind.Delegate } => "delegate",
            { IsRecord: true, IsValueType: true } => "record struct",
            { IsRecord: true } => "record",
            { IsValueType: true } => "struct",
            { IsStatic: true } => "static class",
            { IsAbstract: true } => "abstract class",
            _ => "class",
        };
        if (type.DelegateInvokeMethod is { } invoke) return $"delegate {invoke.ReturnType.ToDisplayString(TypeName)} {type.ToDisplayString(TypeName)}({string.Join(", ", invoke.Parameters.Select(static p => p.ToDisplayString(Signature)))})";
        var bases = type.Interfaces.Where(IsPublic).ToList();
        if (type.TypeKind == TypeKind.Class && type.BaseType is { SpecialType: SpecialType.None } parent) bases.Insert(0, parent);
        return $"{kind} {type.ToDisplayString(TypeName)}{(bases.Count > 0 ? " : " + string.Join(", ", bases.Select(static b => b.ToDisplayString(TypeName))) : "")}";
    }

    private static bool IsPublic(ISymbol symbol) =>
        symbol.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected && (symbol.ContainingType is null || IsPublic(symbol.ContainingType));

    /// <summary>The summary of a symbol as Markdown on one line, or null. That of a record's property may be a parameter of the record.</summary>
    public static string? Summary(ISymbol symbol, Compilation compilation)
    {
        var said = Comment(symbol);
        if (said?.Element("inheritdoc")?.Attribute("cref")?.Value is { } from && DocumentationCommentId.GetFirstSymbolForDeclarationId(from, compilation) is { } source) return Summary(source, compilation);
        if ((said?.Element("summary") ?? (symbol is IPropertySymbol { ContainingType: { IsRecord: true } record }
                ? Comment(record)?.Elements("param").FirstOrDefault(param => param.Attribute("name")?.Value == symbol.Name) : null)) is not { } summary) return null;
        var text = string.Join(' ', string.Concat(summary.Nodes().Select(Markdown)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Length == 0 ? null : text;
    }

    private static XElement? Comment(ISymbol symbol) => symbol.GetDocumentationCommentXml() is { Length: > 0 } xml
        ? XElement.Parse(xml.StartsWith("<member", StringComparison.Ordinal) ? xml : $"<member>{xml}</member>") : null;

    private static string Markdown(XNode node) => node switch
    {
        XText plain => plain.Value.Replace("<", "\\<", StringComparison.Ordinal).Replace("*", "\\*", StringComparison.Ordinal),
        XElement { Name.LocalName: "c" or "code" } code => $"`{code.Value}`",
        XElement { IsEmpty: true } reference when (reference.Attribute("cref") ?? reference.Attribute("name") ?? reference.Attribute("langword"))?.Value is { } target => $"`{ShortName(target)}`",
        XElement other => string.Concat(other.Nodes().Select(Markdown)),
        _ => "",
    };

    /// <summary><c>M:Icicle.Core.World.Set``1(…)</c> is <c>World.Set</c>, <c>T:Icicle.Core.Mut`1</c> is <c>Mut</c>.</summary>
    private static string ShortName(string target)
    {
        var parts = target.Split('(')[0].Split(':')[^1].Split('.').Select(static part => part.Split('`')[0]).ToArray();
        return target.Length > 1 && target[1] == ':' && target[0] is 'M' or 'P' or 'F' && parts.Length > 1 ? $"{parts[^2]}.{parts[^1]}" : parts[^1];
    }

    private static string FirstSentence(string text)
    {
        var end = text.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? text : text[..(end + 1)];
    }

    private static string Escape(string text) => text.Replace("<", "\\<", StringComparison.Ordinal);

    // As GitHub makes it of the heading: lower case, only letters, digits and hyphens, and spaces as hyphens.
    private static string Anchor(INamedTypeSymbol type) =>
        string.Concat(type.ToDisplayString(TypeName).ToLowerInvariant().Replace(' ', '-').Where(static c => char.IsLetterOrDigit(c) || c is '-' or '_'));
}
