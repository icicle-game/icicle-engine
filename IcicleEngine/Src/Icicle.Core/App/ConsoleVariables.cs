using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Icicle.Core;

/// <summary>
/// A number, switch or word that the Dev Console reads and changes by name. Without <c>read</c> and <c>write</c> it keeps its value
/// in <see cref="ConsoleValues"/>, from where the Systems of a game take it. With both it stands for something kept elsewhere.
/// </summary>
public sealed class ConsoleVariable : IDefinedEntry
{
    public static RegistryKind<ConsoleVariable> Kind { get; } = new(
        "icicle.console_variable",
        [Verb.Add, Verb.Replace, Verb.Disable],
        check: static v => ConsoleText.Takes(v.Field) ? null : $"its type {v.Field.Kind} cannot be typed");

    private readonly Func<World, object>? _read;
    private readonly Action<World, object>? _write;
    private readonly Action<World, object>? _check;

    /// <param name="read">What holds while nothing is set here; the default of <paramref name="field"/> without it.</param>
    /// <param name="write">Puts a value where <paramref name="read"/> finds it.</param>
    /// <param name="check">Throws for a value that the field takes but that cannot be had here.</param>
    /// <param name="description">What it does; that of <paramref name="field"/> without it.</param>
    public ConsoleVariable(
        string id, FieldSchema field, string? description = null, Func<World, object>? read = null, Action<World, object>? write = null, Action<World, object>? check = null)
    {
        if (write is not null && read is null) throw new ArgumentException($"Console Variable \"{id}\" is written where nothing reads it.", nameof(read));
        Id = id;
        Field = field;
        Description = description ?? field.Description ?? "";
        Default = field.Read(new uint[field.WordCount], 0);
        _read = read;
        _write = write;
        _check = check;
    }

    public string Id { get; }
    public FieldSchema Field { get; }
    public string Description { get; }
    public object Default { get; }
    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app) => app.Add(Kind, this);

    internal object Read(World world)
    {
        if (_write is null && Values(world).TryGet(this, out var set)) return set;
        return _read?.Invoke(world) ?? Default;
    }

    internal void Set(World world, object value)
    {
        _check?.Invoke(world, value);
        var values = Values(world);
        if (_write is null)
        {
            values.Keep(this, value);
            return;
        }
        // What held before is kept, for Reset.
        var before = _read!(world);
        _write(world, value);
        values.Keep(this, values.TryGet(this, out var first) ? first : before);
    }

    internal bool IsSet(World world) => Values(world).TryGet(this, out _);

    internal void Reset(World world)
    {
        var values = Values(world);
        if (!values.TryGet(this, out var before)) return;
        _write?.Invoke(world, before);
        values.Forget(this);
    }

    private static ConsoleValues Values(World world) => world.GetObjectResource(ConsoleValues.Resource)!;
}

/// <summary>Something the Dev Console does by name. Every parameter must be given.</summary>
public sealed class ConsoleCommand : IDefinedEntry
{
    public static RegistryKind<ConsoleCommand> Kind { get; } = new(
        "icicle.console_command",
        [Verb.Add, Verb.Replace, Verb.Disable],
        check: static c => c.Parameters.All(static p => ConsoleText.Takes(p.Field)) ? null : "one of its parameters has a type that cannot be typed");

    public ConsoleCommand(string id, string description, Action<ConsoleCall> run, params (string Name, FieldSchema Field)[] parameters)
    {
        Id = id;
        Description = description;
        Run = run;
        Parameters = parameters;
    }

    public string Id { get; }
    public string Description { get; }
    public IReadOnlyList<(string Name, FieldSchema Field)> Parameters { get; }
    internal Action<ConsoleCall> Run { get; }
    IRegistryKind IDefinedEntry.Kind => Kind;

    public void Apply(IAppBuilder app) => app.Add(Kind, this);
}

/// <summary>One call of a <see cref="ConsoleCommand"/>.</summary>
/// <param name="World">The World of the game that the command reads and changes.</param>
/// <param name="Arguments">One value per parameter, as its field reads it: a float, uint, bool, string or float[].</param>
/// <param name="Print">Adds a line to what the Dev Console shows.</param>
public sealed record ConsoleCall(World World, IReadOnlyList<object> Arguments, Action<string> Print);

/// <summary>What the Dev Console has set. In every App, so that a game without a Dev Console reads the defaults.</summary>
public sealed class ConsoleValues : IResource<ConsoleValues>
{
    static ResourceDefinition<ConsoleValues> IResource<ConsoleValues>.Definition => Resource;

    public static ResourceDefinition<ConsoleValues> Resource { get; } =
        ResourceDefinition.DefineObject<ConsoleValues>("icicle.ConsoleValues", state: false, threadSafe: true);

    // Written only by the Dev Console, while no other System runs.
    private readonly Dictionary<string, object> _set = new(StringComparer.Ordinal);

    /// <summary>The value of a <paramref name="variable"/> without <c>read</c>, as its field reads it.</summary>
    public T Get<T>(ConsoleVariable variable) => (T)(TryGet(variable, out var set) ? set : variable.Default);

    /// <summary>Another number after everything the Dev Console sets or undoes.</summary>
    public int Revision { get; private set; }

    /// <summary>Whether <paramref name="variable"/> was set, for one that is laid over something else.</summary>
    public bool TryGet<T>(ConsoleVariable variable, [MaybeNullWhen(false)] out T value)
    {
        var set = TryGet(variable, out var held);
        value = set ? (T)held! : default;
        return set;
    }

    internal bool TryGet(ConsoleVariable variable, [MaybeNullWhen(false)] out object value) => _set.TryGetValue(variable.Id, out value);

    internal void Keep(ConsoleVariable variable, object value)
    {
        _set[variable.Id] = value;
        Revision++;
    }

    internal void Forget(ConsoleVariable variable)
    {
        _set.Remove(variable.Id);
        Revision++;
    }
}

/// <summary>
/// A Console Variable for every field of some settings that can be typed. What is set is laid over what the Scene says where the
/// settings are used, so the Scene, its file and the World Hash stay as they are.
/// </summary>
public sealed class ConsoleOverrides
{
    private readonly (ConsoleVariable Variable, SchemaField Field)[] _fields;

    /// <param name="nameOf">The variable's name for a field.</param>
    /// <param name="scene">The settings as they are without anything set here, in words of <paramref name="schema"/>; null when the Scene has none.</param>
    public ConsoleOverrides(ComponentSchema schema, Func<string, string> nameOf, Func<World, uint[]?> scene)
    {
        _fields =
        [
            .. schema.Fields.Where(static f => ConsoleText.Takes(f.Field)).Select(f => (
                new ConsoleVariable(nameOf(f.Name), f.Field, read: world => f.Field.Read(scene(world) ?? new uint[schema.StrideWords], f.WordOffset)),
                f)),
        ];
        Variables = Array.ConvertAll(_fields, static f => f.Variable);
    }

    /// <summary>For the settings that <paramref name="resource"/> holds.</summary>
    public ConsoleOverrides(ResourceDefinition resource, Func<string, string> nameOf)
        : this(resource.Schema, nameOf, world => world.GetResourceWords(resource).ToArray())
    {
    }

    public IReadOnlyList<ConsoleVariable> Variables { get; }

    public bool Any(ConsoleValues values)
    {
        foreach (var (variable, _) in _fields)
        {
            if (values.TryGet(variable, out _)) return true;
        }
        return false;
    }

    /// <summary>Writes what is set into <paramref name="words"/>.</summary>
    public void Apply(ConsoleValues values, Span<uint> words)
    {
        foreach (var (variable, field) in _fields)
        {
            if (values.TryGet(variable, out var value)) field.Field.Write(words, field.WordOffset, value);
        }
    }

    /// <summary><paramref name="words"/>, or a copy of them with what is set.</summary>
    public ReadOnlySpan<uint> Over(ConsoleValues values, ReadOnlySpan<uint> words)
    {
        if (!Any(values)) return words;
        var copy = words.ToArray();
        Apply(values, copy);
        return copy;
    }
}

/// <summary>How the Dev Console reads and writes values as text.</summary>
internal static class ConsoleText
{
    internal readonly record struct Token(string Text, int Start, int End);

    public static bool Takes(FieldSchema field) => field.Kind switch
    {
        FieldKind.Vector => true,
        FieldKind.FixedString => !field.IsLazyAsset,
        FieldKind.F32 or FieldKind.F64 or FieldKind.I32 or FieldKind.U32 or FieldKind.Bool or FieldKind.Enum => true,
        _ => false,
    };

    /// <summary>How many words of a line a value takes.</summary>
    public static int Words(FieldSchema field) => Math.Max(1, field.ElementCount);

    /// <summary>The words of each command of <paramref name="line"/>: <c>;</c> ends a command, spaces, <c>=</c> and <c>,</c> part words, quotes keep them together.</summary>
    public static List<List<Token>> Split(string line)
    {
        var commands = new List<List<Token>> { new() };
        for (var i = 0; i < line.Length;)
        {
            if (line[i] == ';')
            {
                commands.Add([]);
                i++;
                continue;
            }
            if (Parts(line[i]))
            {
                i++;
                continue;
            }
            var start = i;
            var text = new StringBuilder();
            for (var quoted = false; i < line.Length && (quoted || !(Parts(line[i]) || line[i] == ';')); i++)
            {
                if (line[i] == '"') quoted = !quoted;
                else text.Append(line[i]);
            }
            commands[^1].Add(new Token(text.ToString(), start, i));
        }
        return commands;
    }

    private static bool Parts(char c) => char.IsWhiteSpace(c) || c is '=' or ',';

    /// <summary>The value that <paramref name="words"/> give <paramref name="field"/>, or null when they give none.</summary>
    public static object? Parse(FieldSchema field, ReadOnlySpan<Token> words)
    {
        if (words.Length != Words(field)) return null;
        if (field.Element is { } element)
        {
            var numbers = new double[words.Length];
            for (var i = 0; i < words.Length; i++)
            {
                if (Number(element, words[i].Text) is not { } number) return null;
                numbers[i] = number;
            }
            return Stored(field, numbers);
        }
        var text = words[0].Text;
        return field.Kind switch
        {
            FieldKind.Bool => Switch(text),
            FieldKind.Enum => field.EnumNames!.FirstOrDefault(name => string.Equals(name, text, StringComparison.OrdinalIgnoreCase)),
            FieldKind.FixedString => Encoding.UTF8.GetByteCount(text) <= field.Size ? text : null,
            _ => (Number(field, text) ?? (IsSwitch(field) && Switch(text) is { } on ? (on ? 1.0 : 0.0) : null)) is { } number ? Stored(field, number) : null,
        };
    }

    // As the field reads it back, so that a value is the same type whether it was set or not.
    private static object Stored(FieldSchema field, object value)
    {
        var words = new uint[field.WordCount];
        field.Write(words, 0, value);
        return field.Read(words, 0);
    }

    private static bool? Switch(string text) => text.ToLowerInvariant() switch
    {
        "true" or "on" or "1" => true,
        "false" or "off" or "0" => false,
        _ => null,
    };

    /// <summary>A whole number that is only 0 or 1.</summary>
    public static bool IsSwitch(FieldSchema field) => field is { Kind: FieldKind.U32 or FieldKind.I32, Minimum: 0, Maximum: 1 };

    /// <summary>Every value of <paramref name="field"/>, or none when there are too many to list.</summary>
    public static IReadOnlyList<string> Choices(FieldSchema field) =>
        field.Kind == FieldKind.Bool ? ["true", "false"] : field.EnumNames ?? (IsSwitch(field) ? ["1", "0"] : []);

    private static double? Number(FieldSchema field, string text)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number)) return null;
        if (field.Kind is FieldKind.I32 or FieldKind.U32 && number != Math.Truncate(number)) return null;
        if (field.Kind == FieldKind.F32 && !float.IsFinite((float)number)) return null;
        return number >= (field.Minimum ?? double.MinValue) && number <= (field.Maximum ?? double.MaxValue) ? number : null;
    }

    public static string Format(FieldSchema field, object value)
    {
        if (field.Element is { } element) return string.Join(' ', ((IList)value).Cast<object>().Select(item => Format(element, item)));
        return value switch
        {
            float f => ValueCodec.ShortestF32(f).ToString(CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            string s when field.Kind == FieldKind.FixedString => $"\"{s}\"",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        };
    }

    /// <summary>What <paramref name="field"/> takes, in words that follow "takes".</summary>
    public static string Describe(FieldSchema field)
    {
        if (field.Element is { } element)
            return $"{field.ElementCount} {(element.Kind == FieldKind.F32 ? "" : "whole ")}numbers{Range(element)}";
        return field.Kind switch
        {
            FieldKind.Bool => "true or false",
            FieldKind.Enum => field.EnumNames!.Count == 1 ? field.EnumNames[0] : $"{string.Join(", ", field.EnumNames.SkipLast(1))} or {field.EnumNames[^1]}",
            FieldKind.FixedString => $"a text of up to {field.Size} bytes",
            _ when IsSwitch(field) => "0 or 1",
            FieldKind.I32 or FieldKind.U32 => $"a whole number{Range(field)}",
            _ => $"a number{Range(field)}",
        };
    }

    private static string Range(FieldSchema number)
    {
        static string Text(double limit) => limit.ToString(CultureInfo.InvariantCulture);
        // The limits of the type itself go without saying.
        var min = number.Minimum is { } low && !(number.Kind == FieldKind.I32 && low == int.MinValue) && !(number.Kind == FieldKind.U32 && low == 0 && number.Maximum == uint.MaxValue) ? low : (double?)null;
        var max = number.Maximum is { } high && !(number.Kind == FieldKind.I32 && high == int.MaxValue) && !(number.Kind == FieldKind.U32 && high == uint.MaxValue) ? high : (double?)null;
        return (min, max) switch
        {
            ({ } from, { } to) => $" from {Text(from)} to {Text(to)}",
            ({ } from, null) => $" from {Text(from)}",
            (null, { } to) => $" up to {Text(to)}",
            _ => "",
        };
    }
}
