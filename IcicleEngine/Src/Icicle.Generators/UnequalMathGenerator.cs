using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Icicle.Generators;

/// <summary>
/// Warns of mathematics that gives other last bits on another machine, and of hashes that are others in every run. It is off, because it only matters to a Game whose World has
/// to be the same on several: a project turns it on with <c>IcicleSameOnEveryMachine</c>, made visible to the compiler.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class UnequalMathGenerator(bool isOn) : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor Unequal = new("ICICLE010", "Another result on another machine",
        "{0}.{1} gives other last bits on another machine, so the Worlds of two players differ; use {2}", "Icicle.Generators", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor Hash = new("ICICLE010", "Another result on another machine",
        "{0}.{1} gives another number in every run, so the Worlds of two players differ, which two in the Editor do not show; work the number out yourself", "Icicle.Generators", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private static readonly HashSet<(string Type, string Method)> Hashes = [("String", "GetHashCode"), ("HashCode", "Combine"), ("HashCode", "ToHashCode")];

    private static readonly HashSet<string> Names = [.. UnequalMath.Instead.Keys.Concat(Hashes).Select(static key => key.Method), "Transform"];

    public UnequalMathGenerator() : this(isOn: false) { }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var asked = context.AnalyzerConfigOptionsProvider.Select((options, _) =>
            isOn || (options.GlobalOptions.TryGetValue("build_property.IcicleSameOnEveryMachine", out var value) && value == "true"));
        // A name decides first, so that a project in which this is off has next to nothing to do.
        var calls = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is InvocationExpressionSyntax call && Names.Contains(NameOf(call)),
            static (at, cancel) => at.SemanticModel.GetSymbolInfo(at.Node, cancel).Symbol is IMethodSymbol method
                && method.ContainingNamespace.ToDisplayString() is "System" or "System.Numerics" or "System.Runtime.Intrinsics"
                && (Instead(method) ?? (Hashes.Contains((method.ContainingType.Name, method.Name)) ? "" : null)) is { } instead ? (at.Node, method, instead) : default);
        context.RegisterSourceOutput(calls.Where(static call => call.Node is not null).Combine(asked), static (output, found) =>
        {
            var ((node, method, instead), isAsked) = found;
            if (isAsked) output.ReportDiagnostic(Diagnostic.Create(instead.Length == 0 ? Hash : Unequal, node.GetLocation(), method.ContainingType.Name, method.Name, instead));
        });
    }

    private static string? Instead(IMethodSymbol method) =>
        UnequalMath.Instead.TryGetValue((method.ContainingType.Name, method.Name), out var instead) ? instead
        : method.Name == "Transform" && method.Parameters.Any(static p => p.Type.Name is "Matrix4x4" or "Matrix3x2") ? "Transform with a Quaternion"
        : null;

    private static string NameOf(InvocationExpressionSyntax call) => call.Expression switch
    {
        MemberAccessExpressionSyntax member => member.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => "",
    };
}
