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
        Remove,
        Despawn,
        Mark,
    }

    private readonly record struct Record(
        OpKind Kind,
        Entity Target,
        ComponentDefinition? Component,
        object? Value,
        ComponentInit[]? Inits);

    private readonly List<Record> _records = [];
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
        var reals = new List<Entity>();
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

        // shortcut: resolves scalar EntityRef fields (matches TS WordCommands limit; arrays of EntityRef unchanged).
        object? ResolveValue(ComponentDefinition c, object? value)
        {
            if (c.IsObject || c.IsTag || value is not IReadOnlyDictionary<string, object?> dict)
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
        _nextTemp = 0;
    }
}
