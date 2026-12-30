using System.Runtime.InteropServices;

namespace Icicle.Core;

/// <summary>
/// Spawns, changes and removes Entities from a System; what it asks for happens in order at the next Sync Point, when the running
/// Schedule ends.
/// </summary>
public sealed class Commands : ISystemParam<Commands>
{
    static SystemParam? ISystemParam<Commands>.Declare() => SystemParam.Commands();
    static Commands ISystemParam<Commands>.Bind(SystemContext context, string name) => context.CommandsOf(name);

    private enum OpKind : byte
    {
        Spawn,
        Insert,
        SetWords,
        Remove,
        Despawn,
        Mark,
    }

    private readonly record struct Record(
        OpKind Kind,
        Entity Target,
        ComponentDefinition? Component,
        object? Value,
        int WordOffset = 0,
        int WordCount = 0);

    private readonly List<Record> _records = [];
    private readonly List<Entity> _reals = [];
    private ComponentInit[] _initSlab = [];
    private int _initLen;
    private uint[] _wordSlab = [];
    private int _wordLen;
    private uint _nextTemp;

    public bool IsEmpty => _records.Count == 0;

    /// <summary>Records a deferred entity spawn and returns a temporary <see cref="Entity"/> handle.</summary>
    public Entity Spawn(params ComponentInit[] inits)
    {
        var temp = Entity.Temporary(_nextTemp++);
        var count = inits.Length;
        var offset = _initLen;
        if (count > 0)
        {
            var needed = offset + count;
            if (needed > _initSlab.Length)
            {
                Array.Resize(ref _initSlab, Math.Max(Math.Max(64, _initSlab.Length * 2), needed));
            }
            inits.AsSpan().CopyTo(_initSlab.AsSpan(offset, count));
            _initLen = needed;
        }
        _records.Add(new Record(OpKind.Spawn, temp, null, null, offset, count));
        return temp;
    }

    public void Insert(Entity entity, ComponentInit init) =>
        _records.Add(new Record(OpKind.Insert, entity, init.Component, init.Value));

    public void Insert(Entity entity, ComponentDefinition component, object? value = null) =>
        _records.Add(new Record(OpKind.Insert, entity, component, value));

    /// <summary>Records a zero-boxing deferred typed component write (inserts if absent on replay).</summary>
    public void Set<T>(Entity entity, ComponentDefinition<T> component, in T value) where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(component);
        var stride = component.Schema.StrideWords;
        var offset = _wordLen;
        if (stride > 0)
        {
            var needed = offset + stride;
            if (needed > _wordSlab.Length)
            {
                Array.Resize(ref _wordSlab, Math.Max(Math.Max(64, _wordSlab.Length * 2), needed));
            }
            var dst = _wordSlab.AsSpan(offset, stride);
            dst.Clear();
            component.WriteRow(dst, 0, in value);
            _wordLen = needed;
        }
        _records.Add(new Record(OpKind.SetWords, entity, component, null, offset, stride));
    }

    /// <summary>Writes the <typeparamref name="T"/> of <paramref name="entity"/>, which gains one when it has none.</summary>
    public void Set<T>(Entity entity, in T value) where T : unmanaged, IComponent<T> => Set(entity, T.Definition, in value);

    public void Remove<T>(Entity entity) where T : unmanaged, IComponent<T> => Remove(entity, T.Definition);

    public void Remove(Entity entity, ComponentDefinition component) =>
        _records.Add(new Record(OpKind.Remove, entity, component, null));

    /// <summary>Removes the Entity and everything below it at the next Sync Point; nothing happens when it is gone by then.</summary>
    public void Despawn(Entity entity) =>
        _records.Add(new Record(OpKind.Despawn, entity, null, null));

    /// <summary>Starts a fresh temporary-entity numbering scope (used between Slices).</summary>
    public void Mark()
    {
        _nextTemp = 0;
        _records.Add(new Record(OpKind.Mark, default, null, null));
    }

    /// <summary>Replays all recorded commands against <paramref name="world"/> and clears the buffer.</summary>
    public void Replay(World world)
    {
        if (_records.Count == 0) return;
        _reals.Clear();
        var reals = _reals;
        var realBase = 0;

        Entity Resolve(Entity e)
        {
            if (!e.IsTemporary) return e;
            var idx = realBase + (int)e.TempId;
            if ((uint)idx >= (uint)reals.Count)
            {
                throw new InvalidOperationException($"Unknown temporary Entity {e}.");
            }
            return reals[idx];
        }

        // True when the words held a temporary Entity.
        bool ResolveEntityWords(ComponentSchema schema, Span<uint> words)
        {
            if (!schema.HasEntityLeaves) return false;
            var found = false;
            foreach (var leaf in schema.HandleLeaves)
            {
                if (!leaf.IsEntity) continue;
                var ent = leaf.ReadEntity(words);
                if (!ent.IsTemporary) continue;
                var resolved = Resolve(ent);
                words[leaf.WordOffset] = (uint)(resolved.Raw & 0xFFFF_FFFFUL) ^ leaf.Mask0;
                words[leaf.WordOffset + 1] = (uint)(resolved.Raw >> 32) ^ leaf.Mask1;
                found = true;
            }
            return found;
        }

        object? ResolveValue(ComponentDefinition c, object? value)
        {
            if (value is null || c.IsObject || c.IsTag || !c.Schema.HasEntityLeaves) return value;
            var words = new uint[c.Schema.StrideWords];
            if (value is ITypedComponentInit typedInit)
            {
                typedInit.WriteTo(words, 0);
                ResolveEntityWords(c.Schema, words);
                return new RawWordsComponentInit(words);
            }
            if (value is not IReadOnlyDictionary<string, object?> given) return value;
            c.Schema.ClearRecord(words);
            c.Schema.WriteRecord(words, 0, given);
            if (!ResolveEntityWords(c.Schema, words)) return value;
            // Still a dictionary: the fields it leaves out keep their values on an Entity that has the Component.
            var resolved = new Dictionary<string, object?>(given, StringComparer.Ordinal);
            foreach (var field in c.Schema.Fields)
            {
                if (given.TryGetValue(field.Name, out var raw) && raw is not null && ValueCodec.RefersToEntities(field.Field))
                    resolved[field.Name] = field.Field.Read(words, field.WordOffset);
            }
            return resolved;
        }

        try
        {
            var records = CollectionsMarshal.AsSpan(_records);
            for (var ri = 0; ri < records.Length; ri++)
            {
                ref readonly var rec = ref records[ri];
                switch (rec.Kind)
                {
                    case OpKind.Mark:
                        realBase = reals.Count;
                        break;
                    case OpKind.Spawn:
                    {
                        var span = rec.WordCount > 0
                            ? _initSlab.AsSpan(rec.WordOffset, rec.WordCount)
                            : Span<ComponentInit>.Empty;
                        for (var i = 0; i < span.Length; i++)
                        {
                            ref var init = ref span[i];
                            var resolvedVal = ResolveValue(init.Component, init.Value);
                            if (!ReferenceEquals(resolvedVal, init.Value))
                            {
                                init = new ComponentInit(init.Component, resolvedVal);
                            }
                        }
                        reals.Add(world.Spawn((ReadOnlySpan<ComponentInit>)span));
                        break;
                    }
                    case OpKind.Insert:
                    {
                        var target = Resolve(rec.Target);
                        if (!world.Alive(target)) break;
                        world.Insert(target, rec.Component!, ResolveValue(rec.Component!, rec.Value));
                        break;
                    }
                    case OpKind.SetWords:
                    {
                        var target = Resolve(rec.Target);
                        if (!world.Alive(target)) break;
                        var span = rec.WordCount > 0 ? _wordSlab.AsSpan(rec.WordOffset, rec.WordCount) : Span<uint>.Empty;
                        ResolveEntityWords(rec.Component!.Schema, span);
                        world.SetRawWords(target, rec.Component, span);
                        break;
                    }
                    case OpKind.Remove:
                    {
                        var target = Resolve(rec.Target);
                        if (!world.Alive(target)) break;
                        world.Remove(target, rec.Component!);
                        break;
                    }
                    case OpKind.Despawn:
                    {
                        var target = Resolve(rec.Target);
                        if (!world.Alive(target)) break;
                        world.Despawn(target);
                        break;
                    }
                }
            }
        }
        finally
        {
            Clear();
        }
    }

    public void Clear()
    {
        _records.Clear();
        _reals.Clear();
        if (_initLen > 0)
        {
            Array.Clear(_initSlab, 0, _initLen);
            _initLen = 0;
        }
        _wordLen = 0;
        _nextTemp = 0;
    }
}
