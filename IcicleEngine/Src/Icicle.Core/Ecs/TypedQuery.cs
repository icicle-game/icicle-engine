using System.Runtime.CompilerServices;

namespace Icicle.Core;

internal static class TypedQuery
{
    /// <summary>The <see cref="QuerySpec"/> of a list of terms: what each reads or writes, and which rows the others keep.</summary>
    public static QuerySpec Spec(params ReadOnlySpan<(ComponentDefinition Component, TermAccess Access)> terms)
    {
        List<QueryTerm> rows = [];
        List<ComponentDefinition> with = [], without = [], changed = [];
        foreach (var (component, access) in terms)
        {
            switch (access)
            {
                case TermAccess.Read: rows.Add(QueryTerm.Read(component)); break;
                case TermAccess.Write: rows.Add(QueryTerm.Write(component)); break;
                case TermAccess.Optional: rows.Add(QueryTerm.Opt(component)); break;
                case TermAccess.With: with.Add(component); break;
                case TermAccess.Without: without.Add(component); break;
                case TermAccess.Changed: changed.Add(component); break;
            }
        }
        return new QuerySpec(rows, with.Count + without.Count + changed.Count == 0 ? null : new QueryFilter(With: with, Without: without, Changed: changed));
    }

    /// <summary>The column of <paramref name="component"/>: without words for a tag, and without a Component when the Chunk has none.</summary>
    public static ColumnView Column(Chunk chunk, ComponentDefinition component) =>
        chunk.TryGetColumn(component, out var view) ? view : chunk.Archetype.Has(component) ? ColumnView.Tag(component) : default;
}
/// <summary>One row of a typed Query: its Entity and the value of each term, in the order of the terms.</summary>
public readonly ref struct Row<T1>(Entity entity, T1 item1)
    where T1 : allows ref struct
{
    public Entity Entity { get; } = entity;
    public T1 Item1 { get; } = item1;

    public void Deconstruct(out Entity owner, out T1 value1)
    {
        owner = Entity;
        value1 = Item1;
    }

    /// <summary>Lets a loop that needs no Entity name the term alone: <c>foreach (Transform place in places)</c>.</summary>
    public static implicit operator T1(Row<T1> row) => row.Item1;
}

/// <summary>
/// The Entities that have the Components of every term. A System takes it as a parameter; other code asks for one <see cref="In"/> a World.
/// A term is a Component by its own type to read it, or <see cref="Mut{T}"/>, <see cref="Opt{T}"/>, <see cref="With{T}"/>, <see cref="Without{T}"/> or <see cref="Changed{T}"/> of one.
/// </summary>
public readonly struct Query<T1> : ISystemParam<Query<T1>>
    where T1 : IQueryTerm<T1>, allows ref struct
{
    private static readonly QuerySpec Spec = TypedQuery.Spec((T1.Component, T1.Access));

    private Query(Query rows) => Rows = rows;

    /// <summary>The same rows a Chunk at a time, for code that reads columns itself.</summary>
    public Query Rows { get; }

    /// <summary>A Query of its own over <paramref name="world"/>. Keep it when it is asked again: finding the Archetypes is what it costs.</summary>
    public static Query<T1> In(World world) => new(world.Query(Spec));

    /// <summary>Whether any Entity matches now.</summary>
    public bool Any() => Rows.Any();

    /// <summary>How many rows there are now.</summary>
    public int Count() => Rows.Count();

    /// <summary>Whether the Entity is one of those that match now.</summary>
    public bool Has(Entity entity) => Rows.Has(entity);

    /// <summary>
    /// The terms of <paramref name="entity"/>; false when it is not one of this Query's. Then do not use the terms: they are zeros
    /// and not the defaults of their Components, and a zeroed Entity field names the first Entity of the World.
    /// </summary>
    public bool TryGet(Entity entity, out T1 value1)
    {
        var at = default(RowLocation);
        if (!Rows.Locate(entity, ref at))
        {
            value1 = default!;
            return false;
        }
        var chunk = at.Chunk!;
        value1 = T1.At(TypedQuery.Column(chunk, T1.Component), at.Row);
        return true;
    }

    /// <summary>
    /// The terms of the first row, for what a World has one of; false when it has none, and then the terms are not to be used, as with
    /// <see cref="TryGet"/>.
    /// </summary>
    public bool TryFirst(out T1 value1)
    {
        foreach (var row in this)
        {
            value1 = row.Item1;
            return true;
        }
        value1 = default!;
        return false;
    }

    public Enumerator GetEnumerator() => new(Rows);

    static SystemParam? ISystemParam<Query<T1>>.Declare() => SystemParam.Query(Spec);
    static Query<T1> ISystemParam<Query<T1>>.Bind(SystemContext context, string name) => new(context.Query(name));

    public struct Enumerator
    {
        private Query.ChunkWalk _chunks;
        private Chunk _chunk;
        private int _row;
        private int _to;
        private ColumnView _column1;

        internal Enumerator(Query rows)
        {
            _chunks = rows.Walk();
            _chunk = null!;
        }

        public readonly Row<T1> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_chunk.AllEntities[_row], T1.At(in _column1, _row));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _chunks.Unmoved() && (++_row < _to || NextChunk());

        private bool NextChunk()
        {
            if (!_chunks.MoveNext()) return false;
            _chunk = _chunks.Chunk;
            (_row, _to) = (_chunks.From, _chunks.To);
            _column1 = TypedQuery.Column(_chunk, T1.Component);
            return true;
        }
    }
}

/// <inheritdoc cref="Row{T1}"/>
public readonly ref struct Row<T1, T2>(Entity entity, T1 item1, T2 item2)
    where T1 : allows ref struct
    where T2 : allows ref struct
{
    public Entity Entity { get; } = entity;
    public T1 Item1 { get; } = item1;
    public T2 Item2 { get; } = item2;

    public void Deconstruct(out T1 value1, out T2 value2)
    {
        value1 = Item1;
        value2 = Item2;
    }

    public void Deconstruct(out Entity owner, out T1 value1, out T2 value2)
    {
        owner = Entity;
        value1 = Item1;
        value2 = Item2;
    }
}

/// <inheritdoc cref="Query{T1}"/>
public readonly struct Query<T1, T2> : ISystemParam<Query<T1, T2>>
    where T1 : IQueryTerm<T1>, allows ref struct
    where T2 : IQueryTerm<T2>, allows ref struct
{
    private static readonly QuerySpec Spec = TypedQuery.Spec((T1.Component, T1.Access), (T2.Component, T2.Access));

    private Query(Query rows) => Rows = rows;

    /// <summary>The same rows a Chunk at a time, for code that reads columns itself.</summary>
    public Query Rows { get; }

    /// <summary>A Query of its own over <paramref name="world"/>. Keep it when it is asked again: finding the Archetypes is what it costs.</summary>
    public static Query<T1, T2> In(World world) => new(world.Query(Spec));

    /// <inheritdoc cref="Query{T1}.Any"/>
    public bool Any() => Rows.Any();

    /// <summary>How many rows there are now.</summary>
    public int Count() => Rows.Count();

    /// <inheritdoc cref="Query{T1}.Has"/>
    public bool Has(Entity entity) => Rows.Has(entity);

    /// <inheritdoc cref="Query{T1}.TryGet"/>
    public bool TryGet(Entity entity, out T1 value1, out T2 value2)
    {
        var at = default(RowLocation);
        if (!Rows.Locate(entity, ref at))
        {
            value1 = default!;
            value2 = default!;
            return false;
        }
        var chunk = at.Chunk!;
        value1 = T1.At(TypedQuery.Column(chunk, T1.Component), at.Row);
        value2 = T2.At(TypedQuery.Column(chunk, T2.Component), at.Row);
        return true;
    }

    /// <inheritdoc cref="Query{T1}.TryFirst"/>
    public bool TryFirst(out T1 value1, out T2 value2)
    {
        foreach (var row in this)
        {
            value1 = row.Item1;
            value2 = row.Item2;
            return true;
        }
        value1 = default!;
        value2 = default!;
        return false;
    }

    public Enumerator GetEnumerator() => new(Rows);

    static SystemParam? ISystemParam<Query<T1, T2>>.Declare() => SystemParam.Query(Spec);
    static Query<T1, T2> ISystemParam<Query<T1, T2>>.Bind(SystemContext context, string name) => new(context.Query(name));

    public struct Enumerator
    {
        private Query.ChunkWalk _chunks;
        private Chunk _chunk;
        private int _row;
        private int _to;
        private ColumnView _column1;
        private ColumnView _column2;

        internal Enumerator(Query rows)
        {
            _chunks = rows.Walk();
            _chunk = null!;
        }

        public readonly Row<T1, T2> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_chunk.AllEntities[_row], T1.At(in _column1, _row), T2.At(in _column2, _row));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _chunks.Unmoved() && (++_row < _to || NextChunk());

        private bool NextChunk()
        {
            if (!_chunks.MoveNext()) return false;
            _chunk = _chunks.Chunk;
            (_row, _to) = (_chunks.From, _chunks.To);
            _column1 = TypedQuery.Column(_chunk, T1.Component);
            _column2 = TypedQuery.Column(_chunk, T2.Component);
            return true;
        }
    }
}

/// <inheritdoc cref="Row{T1}"/>
public readonly ref struct Row<T1, T2, T3>(Entity entity, T1 item1, T2 item2, T3 item3)
    where T1 : allows ref struct
    where T2 : allows ref struct
    where T3 : allows ref struct
{
    public Entity Entity { get; } = entity;
    public T1 Item1 { get; } = item1;
    public T2 Item2 { get; } = item2;
    public T3 Item3 { get; } = item3;

    public void Deconstruct(out T1 value1, out T2 value2, out T3 value3)
    {
        value1 = Item1;
        value2 = Item2;
        value3 = Item3;
    }

    public void Deconstruct(out Entity owner, out T1 value1, out T2 value2, out T3 value3)
    {
        owner = Entity;
        value1 = Item1;
        value2 = Item2;
        value3 = Item3;
    }
}

/// <inheritdoc cref="Query{T1}"/>
public readonly struct Query<T1, T2, T3> : ISystemParam<Query<T1, T2, T3>>
    where T1 : IQueryTerm<T1>, allows ref struct
    where T2 : IQueryTerm<T2>, allows ref struct
    where T3 : IQueryTerm<T3>, allows ref struct
{
    private static readonly QuerySpec Spec = TypedQuery.Spec((T1.Component, T1.Access), (T2.Component, T2.Access), (T3.Component, T3.Access));

    private Query(Query rows) => Rows = rows;

    /// <summary>The same rows a Chunk at a time, for code that reads columns itself.</summary>
    public Query Rows { get; }

    /// <summary>A Query of its own over <paramref name="world"/>. Keep it when it is asked again: finding the Archetypes is what it costs.</summary>
    public static Query<T1, T2, T3> In(World world) => new(world.Query(Spec));

    /// <inheritdoc cref="Query{T1}.Any"/>
    public bool Any() => Rows.Any();

    /// <summary>How many rows there are now.</summary>
    public int Count() => Rows.Count();

    /// <inheritdoc cref="Query{T1}.Has"/>
    public bool Has(Entity entity) => Rows.Has(entity);

    /// <inheritdoc cref="Query{T1}.TryGet"/>
    public bool TryGet(Entity entity, out T1 value1, out T2 value2, out T3 value3)
    {
        var at = default(RowLocation);
        if (!Rows.Locate(entity, ref at))
        {
            value1 = default!;
            value2 = default!;
            value3 = default!;
            return false;
        }
        var chunk = at.Chunk!;
        value1 = T1.At(TypedQuery.Column(chunk, T1.Component), at.Row);
        value2 = T2.At(TypedQuery.Column(chunk, T2.Component), at.Row);
        value3 = T3.At(TypedQuery.Column(chunk, T3.Component), at.Row);
        return true;
    }

    /// <inheritdoc cref="Query{T1}.TryFirst"/>
    public bool TryFirst(out T1 value1, out T2 value2, out T3 value3)
    {
        foreach (var row in this)
        {
            value1 = row.Item1;
            value2 = row.Item2;
            value3 = row.Item3;
            return true;
        }
        value1 = default!;
        value2 = default!;
        value3 = default!;
        return false;
    }

    public Enumerator GetEnumerator() => new(Rows);

    static SystemParam? ISystemParam<Query<T1, T2, T3>>.Declare() => SystemParam.Query(Spec);
    static Query<T1, T2, T3> ISystemParam<Query<T1, T2, T3>>.Bind(SystemContext context, string name) => new(context.Query(name));

    public struct Enumerator
    {
        private Query.ChunkWalk _chunks;
        private Chunk _chunk;
        private int _row;
        private int _to;
        private ColumnView _column1;
        private ColumnView _column2;
        private ColumnView _column3;

        internal Enumerator(Query rows)
        {
            _chunks = rows.Walk();
            _chunk = null!;
        }

        public readonly Row<T1, T2, T3> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_chunk.AllEntities[_row], T1.At(in _column1, _row), T2.At(in _column2, _row), T3.At(in _column3, _row));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _chunks.Unmoved() && (++_row < _to || NextChunk());

        private bool NextChunk()
        {
            if (!_chunks.MoveNext()) return false;
            _chunk = _chunks.Chunk;
            (_row, _to) = (_chunks.From, _chunks.To);
            _column1 = TypedQuery.Column(_chunk, T1.Component);
            _column2 = TypedQuery.Column(_chunk, T2.Component);
            _column3 = TypedQuery.Column(_chunk, T3.Component);
            return true;
        }
    }
}

/// <inheritdoc cref="Row{T1}"/>
public readonly ref struct Row<T1, T2, T3, T4>(Entity entity, T1 item1, T2 item2, T3 item3, T4 item4)
    where T1 : allows ref struct
    where T2 : allows ref struct
    where T3 : allows ref struct
    where T4 : allows ref struct
{
    public Entity Entity { get; } = entity;
    public T1 Item1 { get; } = item1;
    public T2 Item2 { get; } = item2;
    public T3 Item3 { get; } = item3;
    public T4 Item4 { get; } = item4;

    public void Deconstruct(out T1 value1, out T2 value2, out T3 value3, out T4 value4)
    {
        value1 = Item1;
        value2 = Item2;
        value3 = Item3;
        value4 = Item4;
    }

    public void Deconstruct(out Entity owner, out T1 value1, out T2 value2, out T3 value3, out T4 value4)
    {
        owner = Entity;
        value1 = Item1;
        value2 = Item2;
        value3 = Item3;
        value4 = Item4;
    }
}

/// <inheritdoc cref="Query{T1}"/>
public readonly struct Query<T1, T2, T3, T4> : ISystemParam<Query<T1, T2, T3, T4>>
    where T1 : IQueryTerm<T1>, allows ref struct
    where T2 : IQueryTerm<T2>, allows ref struct
    where T3 : IQueryTerm<T3>, allows ref struct
    where T4 : IQueryTerm<T4>, allows ref struct
{
    private static readonly QuerySpec Spec = TypedQuery.Spec((T1.Component, T1.Access), (T2.Component, T2.Access), (T3.Component, T3.Access), (T4.Component, T4.Access));

    private Query(Query rows) => Rows = rows;

    /// <summary>The same rows a Chunk at a time, for code that reads columns itself.</summary>
    public Query Rows { get; }

    /// <summary>A Query of its own over <paramref name="world"/>. Keep it when it is asked again: finding the Archetypes is what it costs.</summary>
    public static Query<T1, T2, T3, T4> In(World world) => new(world.Query(Spec));

    /// <inheritdoc cref="Query{T1}.Any"/>
    public bool Any() => Rows.Any();

    /// <summary>How many rows there are now.</summary>
    public int Count() => Rows.Count();

    /// <inheritdoc cref="Query{T1}.Has"/>
    public bool Has(Entity entity) => Rows.Has(entity);

    /// <inheritdoc cref="Query{T1}.TryGet"/>
    public bool TryGet(Entity entity, out T1 value1, out T2 value2, out T3 value3, out T4 value4)
    {
        var at = default(RowLocation);
        if (!Rows.Locate(entity, ref at))
        {
            value1 = default!;
            value2 = default!;
            value3 = default!;
            value4 = default!;
            return false;
        }
        var chunk = at.Chunk!;
        value1 = T1.At(TypedQuery.Column(chunk, T1.Component), at.Row);
        value2 = T2.At(TypedQuery.Column(chunk, T2.Component), at.Row);
        value3 = T3.At(TypedQuery.Column(chunk, T3.Component), at.Row);
        value4 = T4.At(TypedQuery.Column(chunk, T4.Component), at.Row);
        return true;
    }

    /// <inheritdoc cref="Query{T1}.TryFirst"/>
    public bool TryFirst(out T1 value1, out T2 value2, out T3 value3, out T4 value4)
    {
        foreach (var row in this)
        {
            value1 = row.Item1;
            value2 = row.Item2;
            value3 = row.Item3;
            value4 = row.Item4;
            return true;
        }
        value1 = default!;
        value2 = default!;
        value3 = default!;
        value4 = default!;
        return false;
    }

    public Enumerator GetEnumerator() => new(Rows);

    static SystemParam? ISystemParam<Query<T1, T2, T3, T4>>.Declare() => SystemParam.Query(Spec);
    static Query<T1, T2, T3, T4> ISystemParam<Query<T1, T2, T3, T4>>.Bind(SystemContext context, string name) => new(context.Query(name));

    public struct Enumerator
    {
        private Query.ChunkWalk _chunks;
        private Chunk _chunk;
        private int _row;
        private int _to;
        private ColumnView _column1;
        private ColumnView _column2;
        private ColumnView _column3;
        private ColumnView _column4;

        internal Enumerator(Query rows)
        {
            _chunks = rows.Walk();
            _chunk = null!;
        }

        public readonly Row<T1, T2, T3, T4> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_chunk.AllEntities[_row], T1.At(in _column1, _row), T2.At(in _column2, _row), T3.At(in _column3, _row), T4.At(in _column4, _row));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _chunks.Unmoved() && (++_row < _to || NextChunk());

        private bool NextChunk()
        {
            if (!_chunks.MoveNext()) return false;
            _chunk = _chunks.Chunk;
            (_row, _to) = (_chunks.From, _chunks.To);
            _column1 = TypedQuery.Column(_chunk, T1.Component);
            _column2 = TypedQuery.Column(_chunk, T2.Component);
            _column3 = TypedQuery.Column(_chunk, T3.Component);
            _column4 = TypedQuery.Column(_chunk, T4.Component);
            return true;
        }
    }
}

/// <inheritdoc cref="Row{T1}"/>
public readonly ref struct Row<T1, T2, T3, T4, T5>(Entity entity, T1 item1, T2 item2, T3 item3, T4 item4, T5 item5)
    where T1 : allows ref struct
    where T2 : allows ref struct
    where T3 : allows ref struct
    where T4 : allows ref struct
    where T5 : allows ref struct
{
    public Entity Entity { get; } = entity;
    public T1 Item1 { get; } = item1;
    public T2 Item2 { get; } = item2;
    public T3 Item3 { get; } = item3;
    public T4 Item4 { get; } = item4;
    public T5 Item5 { get; } = item5;

    public void Deconstruct(out T1 value1, out T2 value2, out T3 value3, out T4 value4, out T5 value5)
    {
        value1 = Item1;
        value2 = Item2;
        value3 = Item3;
        value4 = Item4;
        value5 = Item5;
    }

    public void Deconstruct(out Entity owner, out T1 value1, out T2 value2, out T3 value3, out T4 value4, out T5 value5)
    {
        owner = Entity;
        value1 = Item1;
        value2 = Item2;
        value3 = Item3;
        value4 = Item4;
        value5 = Item5;
    }
}

/// <inheritdoc cref="Query{T1}"/>
public readonly struct Query<T1, T2, T3, T4, T5> : ISystemParam<Query<T1, T2, T3, T4, T5>>
    where T1 : IQueryTerm<T1>, allows ref struct
    where T2 : IQueryTerm<T2>, allows ref struct
    where T3 : IQueryTerm<T3>, allows ref struct
    where T4 : IQueryTerm<T4>, allows ref struct
    where T5 : IQueryTerm<T5>, allows ref struct
{
    private static readonly QuerySpec Spec = TypedQuery.Spec((T1.Component, T1.Access), (T2.Component, T2.Access), (T3.Component, T3.Access), (T4.Component, T4.Access), (T5.Component, T5.Access));

    private Query(Query rows) => Rows = rows;

    /// <summary>The same rows a Chunk at a time, for code that reads columns itself.</summary>
    public Query Rows { get; }

    /// <summary>A Query of its own over <paramref name="world"/>. Keep it when it is asked again: finding the Archetypes is what it costs.</summary>
    public static Query<T1, T2, T3, T4, T5> In(World world) => new(world.Query(Spec));

    /// <inheritdoc cref="Query{T1}.Any"/>
    public bool Any() => Rows.Any();

    /// <summary>How many rows there are now.</summary>
    public int Count() => Rows.Count();

    /// <inheritdoc cref="Query{T1}.Has"/>
    public bool Has(Entity entity) => Rows.Has(entity);

    /// <inheritdoc cref="Query{T1}.TryGet"/>
    public bool TryGet(Entity entity, out T1 value1, out T2 value2, out T3 value3, out T4 value4, out T5 value5)
    {
        var at = default(RowLocation);
        if (!Rows.Locate(entity, ref at))
        {
            value1 = default!;
            value2 = default!;
            value3 = default!;
            value4 = default!;
            value5 = default!;
            return false;
        }
        var chunk = at.Chunk!;
        value1 = T1.At(TypedQuery.Column(chunk, T1.Component), at.Row);
        value2 = T2.At(TypedQuery.Column(chunk, T2.Component), at.Row);
        value3 = T3.At(TypedQuery.Column(chunk, T3.Component), at.Row);
        value4 = T4.At(TypedQuery.Column(chunk, T4.Component), at.Row);
        value5 = T5.At(TypedQuery.Column(chunk, T5.Component), at.Row);
        return true;
    }

    /// <inheritdoc cref="Query{T1}.TryFirst"/>
    public bool TryFirst(out T1 value1, out T2 value2, out T3 value3, out T4 value4, out T5 value5)
    {
        foreach (var row in this)
        {
            value1 = row.Item1;
            value2 = row.Item2;
            value3 = row.Item3;
            value4 = row.Item4;
            value5 = row.Item5;
            return true;
        }
        value1 = default!;
        value2 = default!;
        value3 = default!;
        value4 = default!;
        value5 = default!;
        return false;
    }

    public Enumerator GetEnumerator() => new(Rows);

    static SystemParam? ISystemParam<Query<T1, T2, T3, T4, T5>>.Declare() => SystemParam.Query(Spec);
    static Query<T1, T2, T3, T4, T5> ISystemParam<Query<T1, T2, T3, T4, T5>>.Bind(SystemContext context, string name) => new(context.Query(name));

    public struct Enumerator
    {
        private Query.ChunkWalk _chunks;
        private Chunk _chunk;
        private int _row;
        private int _to;
        private ColumnView _column1;
        private ColumnView _column2;
        private ColumnView _column3;
        private ColumnView _column4;
        private ColumnView _column5;

        internal Enumerator(Query rows)
        {
            _chunks = rows.Walk();
            _chunk = null!;
        }

        public readonly Row<T1, T2, T3, T4, T5> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_chunk.AllEntities[_row], T1.At(in _column1, _row), T2.At(in _column2, _row), T3.At(in _column3, _row), T4.At(in _column4, _row), T5.At(in _column5, _row));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _chunks.Unmoved() && (++_row < _to || NextChunk());

        private bool NextChunk()
        {
            if (!_chunks.MoveNext()) return false;
            _chunk = _chunks.Chunk;
            (_row, _to) = (_chunks.From, _chunks.To);
            _column1 = TypedQuery.Column(_chunk, T1.Component);
            _column2 = TypedQuery.Column(_chunk, T2.Component);
            _column3 = TypedQuery.Column(_chunk, T3.Component);
            _column4 = TypedQuery.Column(_chunk, T4.Component);
            _column5 = TypedQuery.Column(_chunk, T5.Component);
            return true;
        }
    }
}

/// <inheritdoc cref="Row{T1}"/>
public readonly ref struct Row<T1, T2, T3, T4, T5, T6>(Entity entity, T1 item1, T2 item2, T3 item3, T4 item4, T5 item5, T6 item6)
    where T1 : allows ref struct
    where T2 : allows ref struct
    where T3 : allows ref struct
    where T4 : allows ref struct
    where T5 : allows ref struct
    where T6 : allows ref struct
{
    public Entity Entity { get; } = entity;
    public T1 Item1 { get; } = item1;
    public T2 Item2 { get; } = item2;
    public T3 Item3 { get; } = item3;
    public T4 Item4 { get; } = item4;
    public T5 Item5 { get; } = item5;
    public T6 Item6 { get; } = item6;

    public void Deconstruct(out T1 value1, out T2 value2, out T3 value3, out T4 value4, out T5 value5, out T6 value6)
    {
        value1 = Item1;
        value2 = Item2;
        value3 = Item3;
        value4 = Item4;
        value5 = Item5;
        value6 = Item6;
    }

    public void Deconstruct(out Entity owner, out T1 value1, out T2 value2, out T3 value3, out T4 value4, out T5 value5, out T6 value6)
    {
        owner = Entity;
        value1 = Item1;
        value2 = Item2;
        value3 = Item3;
        value4 = Item4;
        value5 = Item5;
        value6 = Item6;
    }
}

/// <inheritdoc cref="Query{T1}"/>
public readonly struct Query<T1, T2, T3, T4, T5, T6> : ISystemParam<Query<T1, T2, T3, T4, T5, T6>>
    where T1 : IQueryTerm<T1>, allows ref struct
    where T2 : IQueryTerm<T2>, allows ref struct
    where T3 : IQueryTerm<T3>, allows ref struct
    where T4 : IQueryTerm<T4>, allows ref struct
    where T5 : IQueryTerm<T5>, allows ref struct
    where T6 : IQueryTerm<T6>, allows ref struct
{
    private static readonly QuerySpec Spec = TypedQuery.Spec((T1.Component, T1.Access), (T2.Component, T2.Access), (T3.Component, T3.Access), (T4.Component, T4.Access), (T5.Component, T5.Access), (T6.Component, T6.Access));

    private Query(Query rows) => Rows = rows;

    /// <summary>The same rows a Chunk at a time, for code that reads columns itself.</summary>
    public Query Rows { get; }

    /// <summary>A Query of its own over <paramref name="world"/>. Keep it when it is asked again: finding the Archetypes is what it costs.</summary>
    public static Query<T1, T2, T3, T4, T5, T6> In(World world) => new(world.Query(Spec));

    /// <inheritdoc cref="Query{T1}.Any"/>
    public bool Any() => Rows.Any();

    /// <summary>How many rows there are now.</summary>
    public int Count() => Rows.Count();

    /// <inheritdoc cref="Query{T1}.Has"/>
    public bool Has(Entity entity) => Rows.Has(entity);

    /// <inheritdoc cref="Query{T1}.TryGet"/>
    public bool TryGet(Entity entity, out T1 value1, out T2 value2, out T3 value3, out T4 value4, out T5 value5, out T6 value6)
    {
        var at = default(RowLocation);
        if (!Rows.Locate(entity, ref at))
        {
            value1 = default!;
            value2 = default!;
            value3 = default!;
            value4 = default!;
            value5 = default!;
            value6 = default!;
            return false;
        }
        var chunk = at.Chunk!;
        value1 = T1.At(TypedQuery.Column(chunk, T1.Component), at.Row);
        value2 = T2.At(TypedQuery.Column(chunk, T2.Component), at.Row);
        value3 = T3.At(TypedQuery.Column(chunk, T3.Component), at.Row);
        value4 = T4.At(TypedQuery.Column(chunk, T4.Component), at.Row);
        value5 = T5.At(TypedQuery.Column(chunk, T5.Component), at.Row);
        value6 = T6.At(TypedQuery.Column(chunk, T6.Component), at.Row);
        return true;
    }

    /// <inheritdoc cref="Query{T1}.TryFirst"/>
    public bool TryFirst(out T1 value1, out T2 value2, out T3 value3, out T4 value4, out T5 value5, out T6 value6)
    {
        foreach (var row in this)
        {
            value1 = row.Item1;
            value2 = row.Item2;
            value3 = row.Item3;
            value4 = row.Item4;
            value5 = row.Item5;
            value6 = row.Item6;
            return true;
        }
        value1 = default!;
        value2 = default!;
        value3 = default!;
        value4 = default!;
        value5 = default!;
        value6 = default!;
        return false;
    }

    public Enumerator GetEnumerator() => new(Rows);

    static SystemParam? ISystemParam<Query<T1, T2, T3, T4, T5, T6>>.Declare() => SystemParam.Query(Spec);
    static Query<T1, T2, T3, T4, T5, T6> ISystemParam<Query<T1, T2, T3, T4, T5, T6>>.Bind(SystemContext context, string name) => new(context.Query(name));

    public struct Enumerator
    {
        private Query.ChunkWalk _chunks;
        private Chunk _chunk;
        private int _row;
        private int _to;
        private ColumnView _column1;
        private ColumnView _column2;
        private ColumnView _column3;
        private ColumnView _column4;
        private ColumnView _column5;
        private ColumnView _column6;

        internal Enumerator(Query rows)
        {
            _chunks = rows.Walk();
            _chunk = null!;
        }

        public readonly Row<T1, T2, T3, T4, T5, T6> Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => new(_chunk.AllEntities[_row], T1.At(in _column1, _row), T2.At(in _column2, _row), T3.At(in _column3, _row), T4.At(in _column4, _row), T5.At(in _column5, _row), T6.At(in _column6, _row));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext() => _chunks.Unmoved() && (++_row < _to || NextChunk());

        private bool NextChunk()
        {
            if (!_chunks.MoveNext()) return false;
            _chunk = _chunks.Chunk;
            (_row, _to) = (_chunks.From, _chunks.To);
            _column1 = TypedQuery.Column(_chunk, T1.Component);
            _column2 = TypedQuery.Column(_chunk, T2.Component);
            _column3 = TypedQuery.Column(_chunk, T3.Component);
            _column4 = TypedQuery.Column(_chunk, T4.Component);
            _column5 = TypedQuery.Column(_chunk, T5.Component);
            _column6 = TypedQuery.Column(_chunk, T6.Component);
            return true;
        }
    }
}
