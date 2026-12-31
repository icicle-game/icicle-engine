using Icicle.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Icicle.Hosts.Tests;

public sealed class UnequalMathWarningTests
{
    private static string[] WarningsOf(string body, bool isOn = true)
    {
        var compilation = CSharpCompilation.Create("game",
            [CSharpSyntaxTree.ParseText($$"""
                using System;
                using System.Numerics;
                using static System.MathF;
                using Wide = System.Math;
                public static class Game { public static object Walk(float a, Vector3 v, Quaternion q, Matrix4x4 m) => {{body}}; }
                """)],
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Where(static path => Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal)).Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        CSharpGeneratorDriver.Create(new UnequalMathGenerator(isOn)).RunGeneratorsAndUpdateCompilation(compilation, out var result, out var diagnostics);
        Assert.DoesNotContain(result.GetDiagnostics(), static d => d.Severity == DiagnosticSeverity.Error);
        return [.. diagnostics.Select(static d => $"{d.Id} {d.Location.GetLineSpan().StartLinePosition.Line + 1} {d.GetMessage()}")];
    }

    [Theory]
    [InlineData("MathF.Sin(a)", "MathF.Sin", "SimMath.Sin")]
    [InlineData("Exp(a)", "MathF.Exp", "SimMath.Exp")]
    [InlineData("Wide.Pow(a, 2)", "Math.Pow", "SimMath.Pow")]
    [InlineData("float.Lerp(a, 1f, a)", "Single.Lerp", "SimMath.Lerp")]
    [InlineData("Vector3.Lerp(v, v, a)", "Vector3.Lerp", "SimMath.Lerp")]
    [InlineData("Quaternion.CreateFromAxisAngle(v, a)", "Quaternion.CreateFromAxisAngle", "SimMath.AxisAngle")]
    [InlineData("System.Runtime.Intrinsics.Vector256.Sin(System.Runtime.Intrinsics.Vector256.Create(a))", "Vector256.Sin", "SimMath for each lane, or sums and products")]
    [InlineData("Vector3.Transform(v, m)", "Vector3.Transform", "Transform with a Quaternion")]
    public void NamesTheFunctionAndWhatToWriteInstead(string body, string function, string instead)
    {
        var warning = Assert.Single(WarningsOf(body));
        Assert.StartsWith($"ICICLE010 5 {function} ", warning);
        Assert.EndsWith("use " + instead, warning);
        Assert.Empty(WarningsOf(body, isOn: false));
    }

    /// <summary>Two players in one process get the same number, so neither the Editor nor a run finds it.</summary>
    [Theory]
    [InlineData("\"red\".GetHashCode()", "String.GetHashCode")]
    [InlineData("HashCode.Combine(1, a)", "HashCode.Combine")]
    [InlineData("new HashCode().ToHashCode()", "HashCode.ToHashCode")]
    public void NamesWhatIsAnotherNumberInEveryRun(string body, string function)
    {
        Assert.Equal($"ICICLE010 5 {function} gives another number in every run, so the Worlds of two players differ, which two in the Editor do not show; work the number out yourself", Assert.Single(WarningsOf(body)));
        Assert.Empty(WarningsOf(body, isOn: false));
    }

    [Theory]
    [InlineData("a.GetHashCode()")]
    [InlineData("Sqrt(a) + MathF.Abs(a) + Wide.Floor(a) + MathF.Min(a, 1f)")]
    [InlineData("Vector3.Transform(Vector3.Normalize(v), q * Quaternion.Normalize(q)) * Vector3.Dot(v, v)")]
    public void SaysNothingOfWhatIsTheSameEverywhere(string body) => Assert.Empty(WarningsOf(body));
}
