namespace Icicle.Core;

/// <summary>The rows of one schema in a single row of another, which has a list in the place of each field: how a Resource holds the same for several.</summary>
/// <param name="suffix">What the name of a list has after that of the field.</param>
internal sealed class ListedRows(ComponentSchema rows, ComponentSchema lists, string suffix = "")
{
    private readonly record struct Place(int Row, int Words, int List, int Step);

    private readonly Place[] _places = [.. rows.Fields.Select(field => (Of: field, In: lists.GetField(field.Name + suffix)))
        .Select(static field => new Place(field.Of.WordOffset, field.Of.Field.Size / 4, field.In.WordOffset, field.In.Field.ItemWordOffset(1)))];

    public void Read(ReadOnlySpan<uint> lists, int index, Span<uint> row)
    {
        foreach (var place in _places) lists.Slice(place.List + index * place.Step, place.Words).CopyTo(row[place.Row..]);
    }

    public void Write(Span<uint> lists, int index, ReadOnlySpan<uint> row)
    {
        foreach (var place in _places) row.Slice(place.Row, place.Words).CopyTo(lists[(place.List + index * place.Step)..]);
    }
}
