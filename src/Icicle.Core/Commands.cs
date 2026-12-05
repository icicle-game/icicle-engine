namespace Icicle.Core;

/// <summary>
/// Deferred structural command buffer replayed deterministically at Sync Points.
/// Supports temporary entities resolved in scalar <see cref="FieldSchema.EntityRef"/> fields,
/// with per-Slice <see cref="Mark"/> boundaries keeping temporary IDs independent across Slices.
/// </summary>
public sealed class Commands
{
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
        ComponentInit[]? Inits,
        int WordOffset = 0,
        int WordCount = 0);

    private readonly List<Record> _records = [];
    private readonly List<Entity> _reals = [];
    private uint[] _wordSlab = [];
    private int _wordLen;
    private uint _nextTemp;

    public bool IsEmpty => _records.Count == 0;

    /// <summary>Records a deferred entity spawn and returns a temporary <see cref="Entity"/> handle.</summary>
    public Entity Spawn(params ComponentInit[] inits)
    {
        var temp = Entity.Temporary(_nextTemp++);
        var copy = inits.Length == 0 ? [] : (ComponentInit[])inits.Clone();
        _records.Add(new Record(OpKind.Spawn, temp, null, null, copy));
        return temp;
    }

    public void Insert(Entity entity, ComponentInit init) =>
        _records.Add(new Record(OpKind.Insert, entity, init.Component, init.Value, null));

    public void Insert(Entity entity, ComponentDefinition component, object? value = null) =>
        _records.Add(new Record(OpKind.Insert, entity, component, value, null));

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
        _records.Add(new Record(OpKind.SetWords, entity, component, null, null, offset, stride));
    }

    public void Remove(Entity entity, ComponentDefinition component) =>
        _records.Add(new Record(OpKind.Remove, entity, component, null, null));

    public void Despawn(Entity entity) =>
        _records.Add(new Record(OpKind.Despawn, entity, null, null, null));

    /// <summary>Starts a fresh temporary-entity numbering scope (used between Slices).</summary>
    public void Mark()
    {
        _nextTemp = 0;
        _records.Add(new Record(OpKind.Mark, default, null, null, null));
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

        void ResolveEntityWords(ComponentSchema schema, Span<uint> words)
        {
            if (!schema.HasEntityLeaves) return;
            foreach (var leaf in schema.HandleLeaves)
            {
                if (!leaf.IsEntity) continue;
                var lo = words[leaf.WordOffset] ^ leaf.Mask0;
                var hi = words[leaf.WordOffset + 1] ^ leaf.Mask1;
                var ent = new Entity(lo | ((ulong)hi << 32));
                if (!ent.IsTemporary) continue;
                var resolved = Resolve(ent);
                words[leaf.WordOffset] = (uint)(resolved.Raw & 0xFFFF_FFFFUL) ^ leaf.Mask0;
                words[leaf.WordOffset + 1] = (uint)(resolved.Raw >> 32) ^ leaf.Mask1;
            }
        }

        object? ResolveValue(ComponentDefinition c, object? value)
        {
            if (c.IsObject || c.IsTag) return value;
            if (value is ITypedComponentInit typedInit)
            {
                if (!c.Schema.HasEntityLeaves) return value;
                var buf = new uint[c.Schema.StrideWords];
                typedInit.WriteTo(buf, 0);
                ResolveEntityWords(c.Schema, buf);
                return new RawWordsComponentInit(buf);
            }
            // shortcut: resolves scalar EntityRef fields only; arrays of EntityRef remain unchanged for untyped dicts.
            if (value is not IReadOnlyDictionary<string, object?> dict)
                return value;
            Dictionary<string, object?>? cloned = null;
            foreach (var field in c.Schema.Fields)
            {
                if (!field.Field.IsEntity) continue;
                if (dict.TryGetValue(field.Name, out var raw) && raw is Entity ent && ent.IsTemporary)
                {
                    cloned ??= new Dictionary<string, object?>(dict, StringComparer.Ordinal);
                    cloned[field.Name] = Resolve(ent);
                }
            }
            return cloned ?? value;
        }

        try
        {
            foreach (var rec in _records)
            {
                switch (rec.Kind)
                {
                    case OpKind.Mark:
                        realBase = reals.Count;
                        break;
                    case OpKind.Spawn:
                    {
                        var inits = rec.Inits!;
                        var resolved = inits.Length == 0 ? inits : new ComponentInit[inits.Length];
                        for (var i = 0; i < inits.Length; i++)
                        {
                            resolved[i] = new ComponentInit(
                                inits[i].Component,
                                ResolveValue(inits[i].Component, inits[i].Value));
                        }
                        reals.Add(world.Spawn(resolved));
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
        _wordLen = 0;
        _nextTemp = 0;
    }
}
