using System.Runtime.InteropServices;
using Icicle.Core;

namespace Icicle.Net;

/// <summary>
/// Makes a <c>partial struct</c> what one player does in a tick, the only thing that travels to the others: at most 32 bytes. It says
/// what is held and where one looks, never what happened: the last one is repeated for a player whose next comes late, and nobody
/// may jump twice for that. The bounds of its fields hold for whatever comes from the others.
/// </summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class IcicleInputAttribute(string id) : Attribute
{
    public string Id { get; } = id;
}

/// <summary>What one player does in a tick, as a type: what <see cref="IcicleInputAttribute"/> makes of a partial struct.</summary>
public interface IInput<TSelf> where TSelf : unmanaged, IInput<TSelf>
{
    static abstract InputDefinition<TSelf> Definition { get; }
}

/// <summary>The input of a player, and the Resource in which the World has that of all.</summary>
public abstract class InputDefinition : IDefinedEntry
{
    internal const int MostPlayers = 8;
    internal const int MostBytes = 32;

    private readonly BoundedLeaf[] _floats;
    private readonly ListedRows _now;
    private readonly ListedRows _before;
    private readonly ColumnField<uint> _here;
    private readonly ColumnField<uint> _hereBefore;

    public static RegistryKind<InputDefinition> Kind { get; } = new("icicle.playerInput", [Verb.Add]);

    private protected InputDefinition(string id, ComponentSchema schema)
    {
        (Id, Schema, _floats) = (id, schema, schema.Floats());
        (string, uint)[] numbers = [.. Enumerable.Range(1, MostPlayers).Select(static n => ($"player{n}", 1u << (n - 1)))];
        var row = ComponentSchema.Create(
        [
            ("here", FieldSchema.FlagsOf(numbers)),
            ("hereBefore", FieldSchema.FlagsOf(numbers)),
            .. schema.Fields.SelectMany(static f => new[] { (f.Name, FieldSchema.Array(f.Field, MostPlayers)), ($"{f.Name}Before", FieldSchema.Array(f.Field, MostPlayers)) }),
        ]);
        Players = ResourceDefinition.Define(id, row.Describe(ComponentSchema.KeepsDescriptions ? "What each player does in this tick and did in the one before, the first of a list for player 1." : null));
        (_now, _before) = (new(schema, row), new(schema, row, "Before"));
        (_here, _hereBefore) = (row.Column<uint>("here"), row.Column<uint>("hereBefore"));
    }

    public string Id { get; }

    /// <summary>The fields of the input of one player.</summary>
    public ComponentSchema Schema { get; }

    /// <summary>The Resource that has the input of all players.</summary>
    public ResourceDefinition Players { get; }

    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app) => app.Add(Kind, this).Add(ResourceDefinition.Kind, Players);

    /// <summary>Makes the words of an input those it would have been written with, and all 0 when no field may hold what one does.</summary>
    internal void Correct(Span<uint> row)
    {
        if (!WriteAgain(row) || Problem(row) is not null) row.Clear();
    }

    /// <summary>What no field may hold: a value out of its bounds, or a number that is none, with which a World cannot go on.</summary>
    private protected string? Problem(ReadOnlySpan<uint> row)
    {
        foreach (var number in _floats)
            if (number.Problem(row) is { } problem) return problem;
        return Schema.OutOfBounds(row);
    }

    /// <summary>False when a value is none that its field can have.</summary>
    private protected abstract bool WriteAgain(Span<uint> row);

    internal (uint Now, uint Before) Here(World world)
    {
        var words = world.GetResourceWords(Players);
        return (_here.Read(words, 0), _hereBefore.Read(words, 0));
    }

    /// <summary>The input of a player, that of nobody when there is no such player.</summary>
    internal void Read(World world, uint player, bool before, Span<uint> row)
    {
        row.Clear();
        if (player is > 0 and <= MostPlayers) (before ? _before : _now).Read(world.GetResourceWords(Players), (int)player - 1, row);
    }

    /// <summary>Who is here, as the words of <see cref="Players"/> say.</summary>
    internal uint HereIn(ReadOnlySpan<uint> words) => _here.Read(words, 0);

    /// <summary>Goes on by a tick: whoever is not here does nothing, and of the others <paramref name="tick"/> says what has changed.</summary>
    /// <param name="words">Those of <see cref="Players"/>.</param>
    internal void Next(Span<uint> words, in Tick tick)
    {
        _hereBefore.Write(words, 0, _here.Read(words, 0));
        _here.Write(words, 0, tick.Here);
        Span<uint> row = stackalloc uint[MostBytes / 4];
        var inputs = tick.Inputs;
        for (var i = 0; i < MostPlayers; i++)
        {
            _now.Read(words, i, row);
            _before.Write(words, i, row);
            if ((tick.Changed >> i & 1) != 0)
            {
                inputs[..Schema.Size].CopyTo(MemoryMarshal.AsBytes(row));
                inputs = inputs[Schema.Size..];
                Correct(row[..Schema.StrideWords]);
            }
            if ((tick.Here >> i & 1) == 0) row.Clear();
            _now.Write(words, i, row);
        }
    }

    /// <summary>What <see cref="IcicleInputAttribute"/> calls.</summary>
    public static InputDefinition<T> Define<T>(string id, ComponentSchema schema, ReadRow<T> readRow, WriteRow<T> writeRow) where T : unmanaged, IInput<T> =>
        new(id, schema, readRow, writeRow);
}

/// <inheritdoc cref="InputDefinition"/>
public sealed class InputDefinition<T> : InputDefinition where T : unmanaged, IInput<T>
{
    private readonly ReadRow<T> _read;
    private readonly WriteRow<T> _write;

    internal InputDefinition(string id, ComponentSchema schema, ReadRow<T> read, WriteRow<T> write) : base(id, schema) => (_read, _write) = (read, write);

    internal T Read(World world, uint player, bool before)
    {
        Span<uint> row = stackalloc uint[MostBytes / 4];
        Read(world, player, before, row);
        return _read(row, 0);
    }

    internal T Read(ReadOnlySpan<uint> row) => _read(row, 0);

    /// <summary>Throws for a value that the others would not take.</summary>
    internal void Write(Span<uint> row, in T value)
    {
        _write(row, 0, in value);
        if (Problem(row) is { } problem) throw new InvalidOperationException($"The input \"{Id}\" is not sent: {problem}.");
    }

    private protected override bool WriteAgain(Span<uint> row)
    {
        try { _write(row, 0, _read(row, 0)); }
        catch (ArgumentOutOfRangeException) { return false; }
        return true;
    }
}

/// <summary>Numbers of players, from 1 up.</summary>
public readonly struct PlayerNumbers
{
    private readonly uint _bits;

    internal PlayerNumbers(uint bits) => _bits = bits;

    /// <summary>How many there are.</summary>
    public int Count => System.Numerics.BitOperations.PopCount(_bits);

    /// <summary>Whether the player with this number is among them.</summary>
    public bool Contains(uint player) => player is > 0 and <= InputDefinition.MostPlayers && (_bits >> (int)(player - 1) & 1) != 0;

    public Enumerator GetEnumerator() => new(_bits);

    public struct Enumerator
    {
        private uint _left;

        internal Enumerator(uint bits) => _left = bits;

        public uint Current { get; private set; }

        public bool MoveNext()
        {
            if (_left == 0) return false;
            Current = (uint)System.Numerics.BitOperations.TrailingZeroCount(_left) + 1;
            _left &= _left - 1;
            return true;
        }
    }
}

/// <summary>
/// What every player does in this tick, as a parameter of a System: the same on every machine. Played alone it holds the one player
/// there is.
/// </summary>
public readonly struct Players<T> : ISystemParam<Players<T>> where T : unmanaged, IInput<T>
{
    private readonly World _world;

    private Players(World world) => _world = world;

    /// <summary>What the player does now. One who is not here, and player 0, does nothing.</summary>
    public T this[uint player] => T.Definition.Read(_world, player, before: false);

    /// <summary>What the player did in the tick before: what is held now and was not then has just been pressed.</summary>
    public T Before(uint player) => T.Definition.Read(_world, player, before: true);

    /// <summary>Who is here.</summary>
    public PlayerNumbers Here => new(T.Definition.Here(_world).Now);

    /// <summary>Who has come in this tick, for the first time or again.</summary>
    public PlayerNumbers Joined
    {
        get
        {
            var (now, before) = T.Definition.Here(_world);
            return new(now & ~before);
        }
    }

    public static Players<T> In(World world) => new(world);

    static SystemParam? ISystemParam<Players<T>>.Declare() => SystemParam.Res(T.Definition.Players);
    static Players<T> ISystemParam<Players<T>>.Bind(SystemContext context, string name) => new(context.UndeclaredWorld);
}

/// <summary>What the player at this machine does, until it goes into the World with that of the others.</summary>
internal sealed class LocalInput : IResource<LocalInput>, IGoesBack
{
    public static ResourceDefinition<LocalInput> Definition { get; } = ResourceDefinition.DefineObject<LocalInput>("icicle.net.LocalInput", state: false);

    public uint[] Row { get; } = new uint[InputDefinition.MostBytes / 4];

    bool IGoesBack.IsLocal => true;

    object IGoesBack.Capture() => Row.Clone();

    void IGoesBack.GoBack(object image) => ((uint[])image).CopyTo(Row, 0);
}

/// <summary>Works out what the player at this machine does. <paramref name="input"/> still is what it was in the tick before.</summary>
public delegate void ReadInput<TInput, T1>(ref TInput input, T1 a);

/// <inheritdoc cref="ReadInput{TInput, T1}"/>
public delegate void ReadInput<TInput, T1, T2>(ref TInput input, T1 a, T2 b);

/// <inheritdoc cref="ReadInput{TInput, T1}"/>
public delegate void ReadInput<TInput, T1, T2, T3>(ref TInput input, T1 a, T2 b, T3 c);

/// <inheritdoc cref="ReadInput{TInput, T1}"/>
public delegate void ReadInput<TInput, T1, T2, T3, T4>(ref TInput input, T1 a, T2 b, T3 c, T4 d);

/// <summary>
/// The one place where a game for several goes by the keys, the mouse, the window or the picture of this machine: it makes an input of
/// them, and every System reads that from <see cref="Players{T}"/>.
/// </summary>
public static class PlayerInput
{
    /// <summary>
    /// Runs <paramref name="read"/> in each tick, before every System that reads <see cref="Players{T}"/>. A key that was only tapped
    /// counts as held in it. Its parameters are those of a System. A game registers one.
    /// </summary>
    public static IRegistrable Define<TInput, T1>(string id, ReadInput<TInput, T1> read)
        where TInput : unmanaged, IInput<TInput> where T1 : ISystemParam<T1> =>
        Of<TInput>(SystemDefinition.Define(id, (LocalInput local, InputStateStore keys, T1 a) => Read(local, keys, (ref TInput input) => read(ref input, a)),
            CoreSchedules.First, before: [NetPlugin.SealSystemId], after: [InputPlugin.StepSystemId]));

    /// <inheritdoc cref="Define{TInput, T1}"/>
    public static IRegistrable Define<TInput, T1, T2>(string id, ReadInput<TInput, T1, T2> read)
        where TInput : unmanaged, IInput<TInput> where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> =>
        Of<TInput>(SystemDefinition.Define(id, (LocalInput local, InputStateStore keys, T1 a, T2 b) => Read(local, keys, (ref TInput input) => read(ref input, a, b)),
            CoreSchedules.First, before: [NetPlugin.SealSystemId], after: [InputPlugin.StepSystemId]));

    /// <inheritdoc cref="Define{TInput, T1}"/>
    public static IRegistrable Define<TInput, T1, T2, T3>(string id, ReadInput<TInput, T1, T2, T3> read)
        where TInput : unmanaged, IInput<TInput> where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> where T3 : ISystemParam<T3> =>
        Of<TInput>(SystemDefinition.Define(id, (LocalInput local, InputStateStore keys, T1 a, T2 b, T3 c) => Read(local, keys, (ref TInput input) => read(ref input, a, b, c)),
            CoreSchedules.First, before: [NetPlugin.SealSystemId], after: [InputPlugin.StepSystemId]));

    /// <inheritdoc cref="Define{TInput, T1}"/>
    public static IRegistrable Define<TInput, T1, T2, T3, T4>(string id, ReadInput<TInput, T1, T2, T3, T4> read)
        where TInput : unmanaged, IInput<TInput> where T1 : ISystemParam<T1> where T2 : ISystemParam<T2> where T3 : ISystemParam<T3> where T4 : ISystemParam<T4> =>
        Of<TInput>(SystemDefinition.Define(id, (LocalInput local, InputStateStore keys, T1 a, T2 b, T3 c, T4 d) => Read(local, keys, (ref TInput input) => read(ref input, a, b, c, d)),
            CoreSchedules.First, before: [NetPlugin.SealSystemId], after: [InputPlugin.StepSystemId]));

    private delegate void Change<T>(ref T input);

    private static void Read<T>(LocalInput local, InputStateStore keys, Change<T> read) where T : unmanaged, IInput<T>
    {
        var input = T.Definition.Read(local.Row);
        keys.TapsAreHeld = true;
        try { read(ref input); }
        finally { keys.TapsAreHeld = false; }
        T.Definition.Write(local.Row, in input);
    }

    private static Registered Of<T>(SystemDefinition system) where T : unmanaged, IInput<T> => new(T.Definition, system);

    private sealed class Registered(InputDefinition input, SystemDefinition system) : IRegistrable
    {
        public void Apply(IAppBuilder app) => app.Register(input, system);
    }
}
