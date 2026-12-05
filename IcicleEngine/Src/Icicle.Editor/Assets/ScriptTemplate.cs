using System.Collections.Frozen;
using System.Text;

namespace Icicle.Editor.Assets;

/// <summary>Generates starter C# script files containing a Component and an Update System.</summary>
public static class ScriptTemplate
{
    public const string Extension = ".cs";

    private static readonly FrozenSet<string> ReservedNames =
        new[]
        {
            "ComponentDefinition",
            "ComponentSchema",
            "CoreComponents",
            "CoreResources",
            "CoreSchedules",
            "FieldSchema",
            "QueryTerm",
            "SystemDefinition",
            "SystemParam",
            "Time",
            "Transform",
            "Update",
        }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Returns starter C# source for a script located at <paramref name="stem"/> (path without extension).</summary>
    public static string Generate(string stem)
    {
        ArgumentNullException.ThrowIfNull(stem);
        var words = Paths.BaseName(stem).Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries);
        var sb = new StringBuilder();
        foreach (var w in words)
        {
            if (w.Length == 0) continue;
            sb.Append(char.ToUpperInvariant(w[0]));
            if (w.Length > 1) sb.Append(w.AsSpan(1));
        }
        var raw = sb.Length > 0 ? sb.ToString() : "Script";
        var pascal = ReservedNames.Contains(raw) ? $"{raw}Component" : raw;
        var camel = char.ToLowerInvariant(pascal[0]) + pascal[1..];

        return $$"""
            using Icicle.Core;

            namespace Game;

            /// <summary>Register <see cref="Component"/> and <see cref="System"/> in your game plugin.</summary>
            public static class {{pascal}}
            {
                public static ComponentDefinition Component { get; } = ComponentDefinition.Define(
                    "game.{{pascal}}",
                    ComponentSchema.Create(("speed", FieldSchema.F32.Default(0f))));

                public static SystemDefinition System { get; } = SystemDefinition.Define(
                    "game.{{camel}}",
                    on: CoreSchedules.Update,
                    paramsMap: new()
                    {
                        ["q"] = SystemParam.Query([QueryTerm.Read(Component), QueryTerm.Write(CoreComponents.Transform)]),
                        ["time"] = SystemParam.Res(CoreResources.Time),
                    },
                    run: static ctx =>
                    {
                        var dt = (float)ctx.ReadResource("time")["dt"]!;
                        ctx.Query("q").ForEach((_, row) =>
                        {
                            var speed = row.GetField<float>(Component, "speed");
                            var pos = row.GetField<float[]>(CoreComponents.Transform, "translation");
                            pos[1] += speed * dt;
                            row.SetField(CoreComponents.Transform, "translation", pos);
                        });
                    });
            }
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }
}
