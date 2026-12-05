namespace Icicle.Gpu;

public readonly record struct ShaderLocation(string Module, int Line, int Column);

public sealed record ShaderDiagnostic(
    string Message,
    string? Module = null,
    int? Line = null,
    int? Column = null);

/// <summary>WGSL shader code with offset-to-source location mapping.</summary>
public sealed class ShaderSource
{
    private readonly Func<int, ShaderLocation> _locate;

    public string Code { get; }

    public ShaderSource(string code, Func<int, ShaderLocation> locate)
    {
        Code = code;
        _locate = locate;
    }

    public ShaderLocation Locate(int offset) => _locate(offset);

    /// <summary>Creates a shader source written directly in WGSL, attributing diagnostics to <paramref name="id"/>.</summary>
    public static ShaderSource RawShader(string id, string code) =>
        new(code, offset =>
        {
            var clamped = Math.Clamp(offset, 0, code.Length);
            var line = 1;
            var lastNewLine = -1;
            for (var i = 0; i < clamped; i++)
            {
                if (code[i] == '\n')
                {
                    line++;
                    lastNewLine = i;
                }
            }
            return new ShaderLocation(id, line, clamped - lastNewLine);
        });
}
