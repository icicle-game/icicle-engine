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
        var componentType = pascal.EndsWith("Component", StringComparison.Ordinal) ? $"{pascal}Data" : $"{pascal}Component";
        var camel = char.ToLowerInvariant(pascal[0]) + pascal[1..];

        return $$"""
            using System;
            using System.Numerics;
            using Icicle.Core;

            namespace Game;

            /// <summary>Component data for <see cref="{{pascal}}"/>.</summary>
            [IcicleComponent("game.{{pascal}}")]
            public partial struct {{componentType}}
            {
                public float Speed;
            }

            /// <summary>Register <see cref="Component"/> and <see cref="System"/> in your game plugin.</summary>
            public static class {{pascal}}
            {
                public static ComponentDefinition<{{componentType}}> Component => {{componentType}}.Definition;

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
                        var dt = BitConverter.UInt32BitsToSingle(ctx.ReadResourceWords("time")[0]);
                        ctx.Query("q").ForEachChunk((chunk, from, to) =>
                        {
                            if (!chunk.TryGetColumn(Component, out var col) ||
                                !chunk.TryGetColumn(CoreComponents.Transform, out var txCol))
                            {
                                return;
                            }
                            var items = col.AsSpan<{{componentType}}>();
                            for (var i = from; i < to; i++)
                            {
                                var tx = txCol.Get<TransformData>(i);
                                txCol.Set(i, tx with { Translation = tx.Translation + new Vector3(0f, items[i].Speed * dt, 0f) });
                            }
                        });
                    });
            }
            """.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }
}
