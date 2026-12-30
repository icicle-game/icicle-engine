using System.Runtime.CompilerServices;

namespace Icicle.Core;

/// <summary>
/// What a System can ask for as a parameter of its body: the type says what is read and written, so the Schedule can
/// order the System and the compiler can check it.
/// </summary>
public interface ISystemParam<TSelf> where TSelf : ISystemParam<TSelf>
{
    /// <summary>What a System with this parameter reads and writes; null for nothing.</summary>
    static abstract SystemParam? Declare();

    /// <summary>The value for one run. <paramref name="name"/> is the one the parameter was declared under.</summary>
    static abstract TSelf Bind(SystemContext context, string name);
}

/// <summary>How a term of a <see cref="Query"/> uses its Component.</summary>
public enum TermAccess
{
    Read,
    Write,
    Optional,
    With,
    Without,
    Changed,
}

/// <summary>One term of a typed Query: a Component by its own type to read it, or <see cref="Mut{T}"/>, <see cref="Opt{T}"/>, <see cref="With{T}"/>, <see cref="Without{T}"/> or <see cref="Changed{T}"/> of one.</summary>
public interface IQueryTerm<TSelf> where TSelf : IQueryTerm<TSelf>, allows ref struct
{
    static abstract ComponentDefinition Component { get; }
    static abstract TermAccess Access { get; }

    /// <summary>The value of the term for one row. <paramref name="column"/> is not valid when the Chunk has no words of the Component.</summary>
    static abstract TSelf At(scoped in ColumnView column, int row);
}

/// <summary>A Component as a type: what <see cref="IcicleComponentAttribute"/> makes of a partial struct.</summary>
public interface IComponent<TSelf> : IQueryTerm<TSelf> where TSelf : unmanaged, IComponent<TSelf>
{
    static abstract ComponentDefinition<TSelf> Definition { get; }
    static abstract TSelf ReadRow(ReadOnlySpan<uint> words, int baseWord);
    static abstract void WriteRow(Span<uint> words, int baseWord, in TSelf value);

    static ComponentDefinition IQueryTerm<TSelf>.Component => TSelf.Definition;
    static TermAccess IQueryTerm<TSelf>.Access => TermAccess.Read;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static TSelf IQueryTerm<TSelf>.At(scoped in ColumnView column, int row) => column.IsValid ? TSelf.ReadRow(column.RowWords(row), 0) : default;
}

/// <summary>A Resource as a type: a class with its Definition, or what <see cref="IcicleResourceAttribute"/> makes of a partial struct. A System reads it by naming the type as a parameter.</summary>
public interface IResource<TSelf> : ISystemParam<TSelf> where TSelf : IResource<TSelf>
{
    static abstract ResourceDefinition<TSelf> Definition { get; }

    static SystemParam? ISystemParam<TSelf>.Declare() => SystemParam.Res(TSelf.Definition);
    static TSelf ISystemParam<TSelf>.Bind(SystemContext context, string name) => context.Resource<TSelf>(name);
}

/// <summary>A Message as a type: what <see cref="IcicleMessageAttribute"/> makes of a partial struct.</summary>
public interface IMessage<TSelf> where TSelf : unmanaged, IMessage<TSelf>
{
    static abstract MessageDefinition<TSelf> Definition { get; }
}

/// <summary>
/// A Component that a Query writes. Each set of <see cref="Value"/> writes the whole Component. It is a place in the World and not
/// a value, so it cannot be kept beyond the loop: keep the Entity, or a copy of <see cref="Value"/>.
/// </summary>
public readonly ref struct Mut<T> : IQueryTerm<Mut<T>> where T : unmanaged, IComponent<T>
{
    private readonly ColumnView _column;
    private readonly int _row;

    private Mut(scoped in ColumnView column, int row)
    {
        _column = column;
        _row = row;
    }

    /// <summary>A copy of the Component: take it, change it and set it to write it back.</summary>
    public T Value
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _column.IsValid ? T.ReadRow(_column.RowWords(_row), 0) : default;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            if (!_column.IsValid) return;
            var words = _column.RowWords(_row);
            T.WriteRow(words, 0, in value);
            _column.Component.Schema.RefuseTemporary(words, _column.Component.Id);
        }
    }

    static ComponentDefinition IQueryTerm<Mut<T>>.Component => T.Definition;
    static TermAccess IQueryTerm<Mut<T>>.Access => TermAccess.Write;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static Mut<T> IQueryTerm<Mut<T>>.At(scoped in ColumnView column, int row) => new(in column, row);
}

/// <summary>A Component that a row of a Query may lack.</summary>
public readonly struct Opt<T> : IQueryTerm<Opt<T>> where T : unmanaged, IComponent<T>
{
    private readonly T _value;

    private Opt(T value)
    {
        _value = value;
        HasValue = true;
    }

    /// <summary>Whether the Entity has the Component.</summary>
    public bool HasValue { get; }

    /// <summary>The Component; false when the Entity has none, and then the value is zeros and not to be used.</summary>
    public bool TryGet(out T value)
    {
        value = _value;
        return HasValue;
    }

    static ComponentDefinition IQueryTerm<Opt<T>>.Component => T.Definition;
    static TermAccess IQueryTerm<Opt<T>>.Access => TermAccess.Optional;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static Opt<T> IQueryTerm<Opt<T>>.At(scoped in ColumnView column, int row) =>
        column.Component is null ? default : new(column.IsValid ? T.ReadRow(column.RowWords(row), 0) : default);
}

/// <summary>Keeps the rows that have a <typeparamref name="T"/>, without reading it.</summary>
public readonly struct With<T> : IQueryTerm<With<T>> where T : unmanaged, IComponent<T>
{
    static ComponentDefinition IQueryTerm<With<T>>.Component => T.Definition;
    static TermAccess IQueryTerm<With<T>>.Access => TermAccess.With;
    static With<T> IQueryTerm<With<T>>.At(scoped in ColumnView column, int row) => default;
}

/// <summary>Leaves out the rows that have a <typeparamref name="T"/>.</summary>
public readonly struct Without<T> : IQueryTerm<Without<T>> where T : unmanaged, IComponent<T>
{
    static ComponentDefinition IQueryTerm<Without<T>>.Component => T.Definition;
    static TermAccess IQueryTerm<Without<T>>.Access => TermAccess.Without;
    static Without<T> IQueryTerm<Without<T>>.At(scoped in ColumnView column, int row) => default;
}

/// <summary>Keeps the Chunks where a <typeparamref name="T"/> may have been written since the System last ran.</summary>
public readonly struct Changed<T> : IQueryTerm<Changed<T>> where T : unmanaged, IComponent<T>
{
    static ComponentDefinition IQueryTerm<Changed<T>>.Component => T.Definition;
    static TermAccess IQueryTerm<Changed<T>>.Access => TermAccess.Changed;
    static Changed<T> IQueryTerm<Changed<T>>.At(scoped in ColumnView column, int row) => default;
}

/// <summary>A Resource that a System writes.</summary>
public readonly struct ResMut<T> : ISystemParam<ResMut<T>> where T : IResource<T>
{
    private readonly World _world;

    private ResMut(World world) => _world = world;

    /// <summary>The Resource; setting it replaces it, and reading it throws while nothing has been inserted.</summary>
    public T Value
    {
        get => T.Definition.Of(_world) ?? throw new InvalidOperationException($"Resource \"{T.Definition.Id}\" has not been inserted.");
        set => T.Definition.Put(_world, value);
    }

    static SystemParam? ISystemParam<ResMut<T>>.Declare() => SystemParam.ResMut(T.Definition);
    static ResMut<T> ISystemParam<ResMut<T>>.Bind(SystemContext context, string name) => new(context.UndeclaredWorld);
}

/// <summary>A Resource that may not have been inserted, or that no Plugin of the App registers.</summary>
public readonly struct ResOpt<T> : ISystemParam<ResOpt<T>> where T : class, IResource<T>
{
    private ResOpt(T? value) => Value = value;

    /// <summary>The Resource, or null when nobody inserted it or no Plugin of the game registers it.</summary>
    public T? Value { get; }

    static SystemParam? ISystemParam<ResOpt<T>>.Declare() => SystemParam.ResOpt(T.Definition);
    static ResOpt<T> ISystemParam<ResOpt<T>>.Bind(SystemContext context, string name) => new(context.UndeclaredWorld.FindObjectResource<T>(T.Definition));
}

/// <summary>The Messages of type <typeparamref name="T"/> that this System has not read yet.</summary>
public readonly struct MessageReader<T> : ISystemParam<MessageReader<T>> where T : unmanaged, IMessage<T>
{
    private readonly MessageReader _reader;

    private MessageReader(MessageReader reader) => _reader = reader;

    public TypedMessageEnumerable<T> GetEnumerator() => _reader.Read<T>();

    /// <summary>Reads them all, and says whether there was one.</summary>
    public bool Any() => _reader.DrainCount() > 0;

    static SystemParam? ISystemParam<MessageReader<T>>.Declare() => SystemParam.ReadMessages(T.Definition);
    static MessageReader<T> ISystemParam<MessageReader<T>>.Bind(SystemContext context, string name) => new(context.MessagesReader(name));
}

/// <summary>Sends Messages of type <typeparamref name="T"/>.</summary>
public readonly struct MessageWriter<T> : ISystemParam<MessageWriter<T>> where T : unmanaged, IMessage<T>
{
    private readonly MessageWriter _writer;

    private MessageWriter(MessageWriter writer) => _writer = writer;

    /// <summary>
    /// Sends the Message: Systems that run later read it in this Step, the others in the next. One with a value out of its bounds,
    /// or without an Asset it needs, throws.
    /// </summary>
    public void Write(in T message) => _writer.Write(T.Definition, in message);

    static SystemParam? ISystemParam<MessageWriter<T>>.Declare() => SystemParam.WriteMessages(T.Definition);
    static MessageWriter<T> ISystemParam<MessageWriter<T>>.Bind(SystemContext context, string name) => new(context.MessagesWriter(name));
}

/// <summary>The Entities that gained a <typeparamref name="T"/> since this System last read them. The Component has to be tracked.</summary>
public readonly struct Added<T> : ISystemParam<Added<T>> where T : unmanaged, IComponent<T>
{
    private readonly MessageReader _reader;

    private Added(MessageReader reader) => _reader = reader;

    public EntityMessageEnumerable GetEnumerator() => _reader.ReadEntities();

    static SystemParam? ISystemParam<Added<T>>.Declare() => SystemParam.ReadMessages(LifecycleMessage.Added(T.Definition));
    static Added<T> ISystemParam<Added<T>>.Bind(SystemContext context, string name) => new(context.MessagesReader(name));
}

/// <summary>The Entities that lost a <typeparamref name="T"/> since this System last read them, despawned ones included. The Component has to be tracked.</summary>
public readonly struct Removed<T> : ISystemParam<Removed<T>> where T : unmanaged, IComponent<T>
{
    private readonly MessageReader _reader;

    private Removed(MessageReader reader) => _reader = reader;

    public EntityMessageEnumerable GetEnumerator() => _reader.ReadEntities();

    static SystemParam? ISystemParam<Removed<T>>.Declare() => SystemParam.ReadMessages(LifecycleMessage.Removed(T.Definition));
    static Removed<T> ISystemParam<Removed<T>>.Bind(SystemContext context, string name) => new(context.MessagesReader(name));
}
