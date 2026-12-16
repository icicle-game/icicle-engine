using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Editor.Dock;

/// <summary>Snapshot of layout state including the applied base and saved named layout names.</summary>
public sealed record LayoutStateSnapshot(
    string Base,
    bool IsPreset,
    bool Modified,
    ImmutableArray<string> Named);

/// <summary>
/// Validation and <c>layouts.toml</c> persistence for user Named Layouts (1..64 trimmed Unicode scalar values).
/// </summary>
public static class NamedLayouts
{
    public const int MaxNameLength = 64;

    /// <summary>Trims <paramref name="text"/> and returns it when its Unicode scalar length is in <c>[1, 64]</c>; otherwise <see langword="null"/>.</summary>
    public static string? ValidateName(string? text)
    {
        if (text is null) return null;
        var trimmed = text.Trim();
        var count = 0;
        foreach (var _ in trimmed.EnumerateRunes())
        {
            count++;
            if (count > MaxNameLength) return null;
        }
        return count >= 1 ? trimmed : null;
    }

    /// <summary>Reads valid named layouts from a <c>layouts.toml</c> document table, preserving entry order.</summary>
    public static ImmutableArray<(string Name, DockLayout Layout)> ReadLayouts(
        JsonObject doc,
        Func<string, bool> isKnown)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(isKnown);
        if (doc["layouts"] is not JsonObject table)
            return [];

        var result = ImmutableArray.CreateBuilder<(string Name, DockLayout Layout)>(table.Count);
        foreach (var (name, value) in table)
        {
            if (!string.Equals(ValidateName(name), name, StringComparison.Ordinal))
                continue;
            if (value is not JsonObject layoutObj)
                continue;
            var layout = DockModel.FromDoc(layoutObj, isKnown, out _);
            if (layout is not null)
                result.Add((name, layout));
        }
        return result.ToImmutable();
    }

    /// <summary>Parses <c>layouts.toml</c> text, returning empty when the text cannot be parsed.</summary>
    public static ImmutableArray<(string Name, DockLayout Layout)> ParseLayoutsToml(
        string text,
        Func<string, bool> isKnown)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        JsonObject doc;
        try { doc = TomlCodec.Parse(text); }
        catch (TomlSyntaxError) { return []; }
        return ReadLayouts(doc, isKnown);
    }

    /// <summary>Builds a <c>layouts.toml</c> <see cref="JsonObject"/> containing <c>[layouts]</c>.</summary>
    public static JsonObject ToDoc(IEnumerable<(string Name, DockLayout Layout)> layouts)
    {
        ArgumentNullException.ThrowIfNull(layouts);
        var table = new JsonObject();
        foreach (var (name, layout) in layouts)
        {
            var valid = ValidateName(name)
                ?? throw new ArgumentException($"Named layout \"{name}\" must be 1 to {MaxNameLength} characters once trimmed.", nameof(layouts));
            table[valid] = DockModel.ToDoc(layout);
        }
        return new JsonObject { ["layouts"] = table };
    }

    /// <summary>Serializes named layouts into canonical <c>layouts.toml</c> text.</summary>
    public static string ToToml(IEnumerable<(string Name, DockLayout Layout)> layouts) =>
        TomlCodec.Emit(ToDoc(layouts));
}
