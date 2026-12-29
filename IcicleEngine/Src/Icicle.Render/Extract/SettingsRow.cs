using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Render.Extract;

/// <summary>
/// The settings on one row of a Component, taken out of the World. The Component Schema is the only list of the fields: new
/// settings hold its defaults, and settings are compared, blended and reported by it. A subclass gives the fields C# names.
/// </summary>
public abstract record SettingsRow
{
    private readonly ComponentDefinition _component;
    private readonly uint[] _words;

    private protected SettingsRow(ComponentDefinition component)
    {
        _component = component;
        _words = new uint[component.Schema.StrideWords];
    }

    // What `with` starts from: its own words, or it would change the original.
    protected SettingsRow(SettingsRow other)
    {
        _component = other._component;
        _words = [.. other._words];
    }

    internal static T Read<T>(in ColumnView column, int row) where T : SettingsRow, new()
    {
        var settings = new T();
        column.Words.Slice(row * column.StrideWords, column.StrideWords).CopyTo(settings._words);
        return settings;
    }

    internal static T Blend<T>(T under, T over, float weight) where T : SettingsRow, new()
    {
        var blended = new T();
        VolumeMath.BlendRow(under._component.Schema, under._words, over._words, weight, blended._words);
        return blended;
    }

    /// <summary><paramref name="settings"/>, or the defaults without any, with what the Dev Console set; as they are when it set nothing.</summary>
    internal static T? Overridden<T>(T? settings, ConsoleOverrides console, World world) where T : SettingsRow, new()
    {
        if (world.FindObjectResource<ConsoleValues>(ConsoleValues.Resource) is not { } values || !console.Any(values)) return settings;
        var next = new T();
        settings?._words.CopyTo(next._words, 0);
        console.Apply(values, next._words);
        return next;
    }

    internal static uint[]? WordsOf(SettingsRow? settings) => settings is null ? null : [.. settings._words];

    /// <summary>The settings as the Component is written in a Scene, with every field.</summary>
    internal JsonNode? ToJson(World world) =>
        ValueCodec.EncodeComponent(world, _component, _component.Schema.ReadRecord(_words, 0), ValueCodec.EncodeEntityId);

    private protected T Get<T>(in ColumnField<T> field) where T : unmanaged => field.Read(_words, 0);

    private protected void Set<T>(in ColumnField<T> field, T value) where T : unmanaged => field.Write(_words, 0, value);

    public virtual bool Equals(SettingsRow? other) =>
        other is not null && EqualityContract == other.EqualityContract && _words.AsSpan().SequenceEqual(other._words);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.AddBytes(MemoryMarshal.AsBytes<uint>(_words));
        return hash.ToHashCode();
    }
}
