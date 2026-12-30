using System.Collections.Frozen;

namespace Icicle.Editor.Assets;

/// <summary>Generates starter C# script files containing a Component and an Update System.</summary>
public static class ScriptTemplate
{
    public const string Extension = ".cs";

    // What the script itself and the code generated for its struct name, the class every Game has, and the members of every class,
    // which hide a struct of their name.
    private static readonly FrozenSet<string> TakenNames =
        new[]
        {
            "CoreSchedules", "Definition", "Game", "Icicle", "Lift", "Mut", "Query", "ReadRow", "Speed", "System", "SystemDefinition", "TimeData", "Transform", "Vector3", "WriteRow",
            "Equals", "Finalize", "GetHashCode", "GetType", "MemberwiseClone", "ReferenceEquals", "ToString",
        }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Returns starter C# source for a script located at <paramref name="stem"/> (path without extension).</summary>
    public static string Generate(string stem)
    {
        ArgumentNullException.ThrowIfNull(stem);
        var name = string.Concat(Paths.BaseName(stem).Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries).Select(static word => char.ToUpperInvariant(word[0]) + word[1..]));
        if (name.Length == 0) name = "Script";
        if (TakenNames.Contains(name)) name += "Component";

        return $$"""
            using System.Numerics;
            using Icicle.Core;

            /// <summary>Lifts its Entity. Add <c>{{name}}.Definition</c> and <c>{{name}}.Lift</c> to what the Plugin of the Game registers.</summary>
            [IcicleComponent("game.{{name}}")]
            public partial struct {{name}}
            {
                /// <summary>Meters per second.</summary>
                public float Speed = 1f;

                public static SystemDefinition Lift { get; } = SystemDefinition.Define(
                    "game.{{char.ToLowerInvariant(name[0]) + name[1..]}}.lift",
                    on: CoreSchedules.Update,
                    run: static (TimeData time, Query<{{name}}, Mut<Transform>> rows) =>
                    {
                        foreach (var (lift, transform) in rows)
                        {
                            var at = transform.Value;
                            at.Translation.Y += lift.Speed * time.Dt;
                            transform.Value = at;
                        }
                    });
            }
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }
}
