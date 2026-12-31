using Icicle.Core;

namespace Icicle.Cutscenes;

/// <summary>
/// The way of Cutscenes to set Components. While a Scene is edited a value is only lent: it is in the World from here until the picture
/// is drawn, and what the author reads, changes and saves between two Steps is untouched.
/// </summary>
internal sealed class ShownValues
{
    private Dictionary<(Entity Entity, ComponentDefinition Component), (uint[] Own, uint[] Lent)> _last = [];
    private Dictionary<(Entity Entity, ComponentDefinition Component), (uint[] Own, uint[] Lent)> _now = [];
    private bool _isOut;

    /// <summary>Whether values are only lent.</summary>
    public bool Lends { get; set; }

    public void Set<T>(World world, Entity entity, in T value) where T : unmanaged, IComponent<T>
    {
        if (!Lends)
        {
            world.Set(entity, value);
            return;
        }
        var words = new uint[T.Definition.Schema.StrideWords];
        T.Definition.WriteRow(words, 0, in value);
        SetWords(world, entity, T.Definition, words);
    }

    /// <summary>Sets a Component that <paramref name="entity"/> has to <paramref name="value"/>, in the layout of its schema.</summary>
    public void SetWords(World world, Entity entity, ComponentDefinition component, uint[] value)
    {
        if (!Lends)
        {
            world.SetRawWords(entity, component, value);
            return;
        }
        var words = world.GetRawWords(entity, component);
        _now[(entity, component)] = (_now.TryGetValue((entity, component), out var before) ? before.Own : words.ToArray(), value);
        value.CopyTo(words);
        _isOut = true;
    }

    /// <summary>
    /// After all were set: marks what is another value than in the Step before, and what is the author's again. One that stays the same
    /// is no change, or the picture would never come to rest.
    /// </summary>
    public void End(World world)
    {
        foreach (var (key, (_, lent)) in _now)
        {
            if (!_last.Remove(key, out var before) || !before.Lent.AsSpan().SequenceEqual(lent)) Mark(world, key.Entity, key.Component);
        }
        foreach (var (entity, component) in _last.Keys) Mark(world, entity, component);
        (_last, _now) = (_now, _last);
        _now.Clear();
    }

    /// <summary>Takes back what was lent, but for what somebody has changed since.</summary>
    public void TakeBack(World world)
    {
        if (!_isOut) return;
        _isOut = false;
        // A Step that failed halfway has not come to its End.
        foreach (var ((entity, component), (own, lent)) in _now.Count > 0 ? _now : _last)
        {
            if (!world.Has(entity, component)) continue;
            var words = world.GetRawWords(entity, component);
            for (var i = 0; i < words.Length; i++)
            {
                if (words[i] == lent[i]) words[i] = own[i];
            }
        }
        _now.Clear();
    }

    private static void Mark(World world, Entity entity, ComponentDefinition component)
    {
        if (!world.TryLocate(entity, out var archetype, out var chunk, out _) || !archetype.TryGetSlot(component, out var slot)) return;
        chunk.Ticks[slot] = world.Tick;
        world.BumpStamp(component);
    }
}
