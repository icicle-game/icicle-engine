using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor.Commands;
using Icicle.Editor.I18n;

namespace Icicle.Editor.Selection;

/// <summary>Ordered deduplicated set of selected ids and its active element (null iff empty).</summary>
public sealed record Selection<T>(ImmutableArray<T> Ids, T? Active) where T : notnull
{
    public static readonly Selection<T> Empty = new([], default);

    public bool IsEmpty => Ids.IsEmpty;
    public int Count => Ids.Length;

    public bool Contains(T id, IEqualityComparer<T>? comparer = null)
    {
        var eq = comparer ?? EqualityComparer<T>.Default;
        foreach (var item in Ids)
        {
            if (eq.Equals(item, id)) return true;
        }
        return false;
    }

    public bool SequenceEquals(Selection<T>? other, IEqualityComparer<T>? comparer = null)
    {
        if (other is null) return false;
        var eq = comparer ?? EqualityComparer<T>.Default;
        if (Ids.Length != other.Ids.Length) return false;
        if (Active is null != other.Active is null) return false;
        if (Active is not null && !eq.Equals(Active, other.Active!)) return false;
        for (var i = 0; i < Ids.Length; i++)
        {
            if (!eq.Equals(Ids[i], other.Ids[i])) return false;
        }
        return true;
    }
}

/// <summary>Pure operations on <see cref="Selection{T}"/>.</summary>
public static class SelectionOps
{
    public static readonly Selection<string> Empty = Selection<string>.Empty;

    /// <summary>Deduplicates <paramref name="ids"/> preserving first-seen order; keeps <paramref name="active"/> if present, else last.</summary>
    public static Selection<T> Of<T>(IEnumerable<T> ids, T? active = default, IEqualityComparer<T>? comparer = null)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(ids);
        var eq = comparer ?? EqualityComparer<T>.Default;
        var seen = new HashSet<T>(eq);
        var list = ImmutableArray.CreateBuilder<T>();
        foreach (var id in ids)
        {
            if (seen.Add(id)) list.Add(id);
        }
        var unique = list.ToImmutable();
        var kept = active is not null && seen.Contains(active)
            ? active
            : unique.Length > 0 ? unique[^1] : default;
        return new Selection<T>(unique, kept);
    }

    /// <summary>Appends <paramref name="ids"/>; the last supplied id becomes active whether already selected or not.</summary>
    public static Selection<T> WithAdded<T>(Selection<T> selection, IEnumerable<T> ids, IEqualityComparer<T>? comparer = null)
        where T : notnull
    {
        var added = ids as IReadOnlyList<T> ?? ids.ToArray();
        var nextActive = added.Count > 0 ? added[^1] : selection.Active;
        return Of(selection.Ids.Concat(added), nextActive, comparer);
    }

    /// <summary>Removes <paramref name="ids"/>; if active was removed, the last remaining id becomes active.</summary>
    public static Selection<T> WithRemoved<T>(Selection<T> selection, IEnumerable<T> ids, IEqualityComparer<T>? comparer = null)
        where T : notnull
    {
        var eq = comparer ?? EqualityComparer<T>.Default;
        var drop = new HashSet<T>(ids, eq);
        return Of(selection.Ids.Where(id => !drop.Contains(id)), selection.Active, eq);
    }

    /// <summary>Renames each id with <paramref name="rename"/>; returns <paramref name="selection"/> unchanged when no id changes.</summary>
    public static Selection<T> WithRenamed<T>(Selection<T> selection, Func<T, T> rename, IEqualityComparer<T>? comparer = null)
        where T : notnull
    {
        var eq = comparer ?? EqualityComparer<T>.Default;
        var changed = false;
        var mapped = new T[selection.Ids.Length];
        for (var i = 0; i < selection.Ids.Length; i++)
        {
            mapped[i] = rename(selection.Ids[i]);
            if (!eq.Equals(mapped[i], selection.Ids[i])) changed = true;
        }
        if (!changed) return selection;
        var nextActive = selection.Active is null ? default : rename(selection.Active);
        return Of(mapped, nextActive, eq);
    }

    /// <summary>Adds <paramref name="id"/> (making it active), or removes it if already selected.</summary>
    public static Selection<T> WithToggled<T>(Selection<T> selection, T id, IEqualityComparer<T>? comparer = null)
        where T : notnull =>
        selection.Contains(id, comparer)
            ? WithRemoved(selection, [id], comparer)
            : WithAdded(selection, [id], comparer);

    /// <summary>Applies a viewport click: plain replaces, Shift adds/activates, Ctrl toggles.</summary>
    public static Selection<T> Clicked<T>(Selection<T> selection, T? id, InputModifier modifiers, IEqualityComparer<T>? comparer = null)
        where T : notnull
    {
        const InputModifier mask = InputModifier.Shift | InputModifier.Control;
        if (id is null) return (modifiers & mask) != 0 ? selection : Selection<T>.Empty;
        if ((modifiers & InputModifier.Shift) != 0) return WithAdded(selection, [id], comparer);
        if ((modifiers & InputModifier.Control) != 0) return WithToggled(selection, id, comparer);
        return Of([id], comparer: comparer);
    }

    /// <summary>Applies a viewport box selection (most-pixels-first): plain replaces, Shift adds, Ctrl subtracts.</summary>
    public static Selection<T> Boxed<T>(Selection<T> selection, IReadOnlyList<T> ids, InputModifier modifiers, IEqualityComparer<T>? comparer = null)
        where T : notnull
    {
        var eq = comparer ?? EqualityComparer<T>.Default;
        IEnumerable<T> next;
        if ((modifiers & InputModifier.Shift) != 0)
        {
            next = selection.Ids.Concat(ids);
        }
        else if ((modifiers & InputModifier.Control) != 0)
        {
            var drop = new HashSet<T>(ids, eq);
            next = selection.Ids.Where(id => !drop.Contains(id));
        }
        else
        {
            next = ids;
        }

        var nextList = next.ToArray();
        var nextSet = new HashSet<T>(nextList, eq);
        T? active = default;
        if (selection.Active is not null && nextSet.Contains(selection.Active))
        {
            active = selection.Active;
        }
        else
        {
            foreach (var id in ids)
            {
                if (nextSet.Contains(id))
                {
                    active = id;
                    break;
                }
            }
        }
        return Of(nextList, active, eq);
    }

    /// <summary>Returns every id in <paramref name="all"/> not present in <paramref name="selection"/>.</summary>
    public static Selection<T> Inverted<T>(Selection<T> selection, IEnumerable<T> all, IEqualityComparer<T>? comparer = null)
        where T : notnull
    {
        var eq = comparer ?? EqualityComparer<T>.Default;
        var current = new HashSet<T>(selection.Ids, eq);
        return Of(all.Where(id => !current.Contains(id)), comparer: eq);
    }
}

/// <summary>Selection id conversion between Scene Ids and ephemeral <c>#&lt;entity&gt;</c> refs.</summary>
public static partial class SelectionIds
{
    private static readonly FrozenSet<string> RefFields =
        new[] { "entity", "entities", "camera", "parent", "before" }.ToFrozenSet(StringComparer.Ordinal);

    [GeneratedRegex(@"^#\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex EntityNumberRegex();

    public static string ForEntity(ulong entity, string? sceneId) =>
        sceneId ?? string.Create(CultureInfo.InvariantCulture, $"#{entity}");

    public static bool TryParseEntityNumber(string id, out ulong entity)
    {
        if (id is not null && EntityNumberRegex().IsMatch(id) &&
            ulong.TryParse(id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out entity))
        {
            return true;
        }
        entity = 0;
        return false;
    }

    /// <summary>Converts Entity selection ids to lossless protocol references, preserving Scene Id strings.</summary>
    public static JsonNode? WithEntityRefs(JsonNode? node)
    {
        if (node is not JsonObject obj) return node?.DeepClone();
        var copy = new JsonObject();
        foreach (var (key, value) in obj)
        {
            if (RefFields.Contains(key))
                copy[key] = ConvertRef(value);
            else if (key == "ops" && value is JsonArray opsArr)
            {
                var mapped = new JsonArray();
                foreach (var item in opsArr) mapped.Add(WithEntityRefs(item));
                copy[key] = mapped;
            }
            else
            {
                copy[key] = value?.DeepClone();
            }
        }
        return copy;
    }

    private static JsonNode? ConvertRef(JsonNode? value)
    {
        if (value is JsonArray arr)
        {
            var mapped = new JsonArray();
            foreach (var item in arr) mapped.Add(ConvertRef(item));
            return mapped;
        }
        if (JsonNodeHelpers.TryGetString(value, out var s))
            return TryParseEntityNumber(s, out var raw) ? ValueCodec.EncodeEntityId(new Entity(raw)) : value!.DeepClone();
        if (ValueCodec.TryDecodeEntityId(value, out var entity))
            return ValueCodec.EncodeEntityId(entity);
        return value?.DeepClone();
    }
}

/// <summary>Mutable store holding the Editor's Scene Id selection.</summary>
public interface ISelectionStore
{
    Selection<string> Current { get; }
    void Set(Selection<string> next);
}

/// <summary>Ordered Scene Id selection model with <see cref="ActiveEntity"/> and <c>selection.*</c> commands.</summary>
public sealed class SelectionModel : ISelectionStore
{
    private Selection<string> _current = SelectionOps.Empty;

    public Selection<string> Current => _current;
    public IReadOnlyList<string> Ids => _current.Ids;
    public string? ActiveEntity => _current.Active;

    public event Action? Changed;

    public void Set(Selection<string> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        _current = next;
        Changed?.Invoke();
    }

    public void Set(IEnumerable<string> ids, string? active = null) =>
        Set(SelectionOps.Of(ids, active, StringComparer.Ordinal));

    public void Add(IEnumerable<string> ids) =>
        Set(SelectionOps.WithAdded(_current, ids, StringComparer.Ordinal));

    public void Remove(IEnumerable<string> ids) =>
        Set(SelectionOps.WithRemoved(_current, ids, StringComparer.Ordinal));

    public void Clear() => Set(SelectionOps.Empty);

    /// <summary>Drops despawned entity ids if any are currently selected.</summary>
    public void Prune(IEnumerable<string> gone)
    {
        var dropped = gone as IReadOnlyList<string> ?? gone.ToArray();
        if (dropped.Any(id => _current.Contains(id, StringComparer.Ordinal)))
            Set(SelectionOps.WithRemoved(_current, dropped, StringComparer.Ordinal));
    }

    /// <summary>Registers the six <c>selection.*</c> Editor commands.</summary>
    public void RegisterCommands(
        EditorCommandRegistry registry,
        Func<Task<IReadOnlyList<string>>> allSelectable,
        Func<IReadOnlyList<string>?>? shown = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(allSelectable);

        var entitiesProp = JsonSchemaValidator.ArraySchema(JsonSchemaValidator.StringSchema());

        async Task<IReadOnlyList<string>> AllAsync() => shown?.Invoke() ?? await allSelectable();

        registry.Register(new EditorCommand(
            Id: "selection.set",
            Title: static m => m.Get(I18nKeys.CommandsSelectionSet),
            Run: static (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                var ids = ReadStringArray(obj["entities"]);
                var active = JsonNodeHelpers.TryGetString(obj["active"], out var a) ? a : null;
                ctx.Selection.Set(SelectionOps.Of(ids, active, StringComparer.Ordinal));
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject>
                {
                    ["entities"] = entitiesProp,
                    ["active"] = JsonSchemaValidator.StringSchema(),
                },
                required: ["entities"]),
        });

        registry.Register(new EditorCommand(
            Id: "selection.add",
            Title: static m => m.Get(I18nKeys.CommandsSelectionAdd),
            Run: static (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                ctx.Selection.Set(SelectionOps.WithAdded(ctx.Selection.Current, ReadStringArray(obj["entities"]), StringComparer.Ordinal));
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject> { ["entities"] = entitiesProp },
                required: ["entities"]),
        });

        registry.Register(new EditorCommand(
            Id: "selection.remove",
            Title: static m => m.Get(I18nKeys.CommandsSelectionRemove),
            Run: static (ctx, args) =>
            {
                var obj = (JsonObject)args!;
                ctx.Selection.Set(SelectionOps.WithRemoved(ctx.Selection.Current, ReadStringArray(obj["entities"]), StringComparer.Ordinal));
                return Task.FromResult<JsonNode?>(null);
            })
        {
            Palette = false,
            ParamsSchema = JsonSchemaValidator.ObjectSchema(
                new Dictionary<string, JsonObject> { ["entities"] = entitiesProp },
                required: ["entities"]),
        });

        registry.Register(new EditorCommand(
            Id: "selection.none",
            Title: static m => m.Get(I18nKeys.CommandsSelectionNone),
            Run: static (ctx, _) =>
            {
                ctx.Selection.Set(SelectionOps.Empty);
                return Task.FromResult<JsonNode?>(null);
            }));

        registry.Register(new EditorCommand(
            Id: "selection.all",
            Title: static m => m.Get(I18nKeys.CommandsSelectionAll),
            Run: async (ctx, _) =>
            {
                ctx.Selection.Set(SelectionOps.Of(await AllAsync(), comparer: StringComparer.Ordinal));
                return null;
            }));

        registry.Register(new EditorCommand(
            Id: "selection.invert",
            Title: static m => m.Get(I18nKeys.CommandsSelectionInvert),
            Run: async (ctx, _) =>
            {
                ctx.Selection.Set(SelectionOps.Inverted(ctx.Selection.Current, await AllAsync(), StringComparer.Ordinal));
                return null;
            }));
    }

    private static List<string> ReadStringArray(JsonNode? node)
    {
        var result = new List<string>();
        if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (JsonNodeHelpers.TryGetString(item, out var s)) result.Add(s);
            }
        }
        return result;
    }
}

/// <summary>Pointer and keyboard list selection helper supporting Shift range runs and drag-safe presses.</summary>
public sealed class ListSelection<T> where T : notnull
{
    private readonly Func<IReadOnlyList<T>> _rows;
    private readonly Func<Selection<T>> _get;
    private readonly Action<Selection<T>> _set;
    private readonly IEqualityComparer<T> _comparer;
    private T? _pending;

    public T? Anchor { get; private set; }

    public ListSelection(
        Func<IReadOnlyList<T>> rows,
        Func<Selection<T>> get,
        Action<Selection<T>> set,
        IEqualityComparer<T>? comparer = null)
    {
        _rows = rows ?? throw new ArgumentNullException(nameof(rows));
        _get = get ?? throw new ArgumentNullException(nameof(get));
        _set = set ?? throw new ArgumentNullException(nameof(set));
        _comparer = comparer ?? EqualityComparer<T>.Default;
    }

    public void Press(T? id, InputModifier modifiers)
    {
        _pending = default;
        if (id is null)
        {
            if ((modifiers & (InputModifier.Shift | InputModifier.Control)) == 0)
                _set(Selection<T>.Empty);
            return;
        }
        if ((modifiers & InputModifier.Shift) != 0)
        {
            Extend(id, (modifiers & InputModifier.Control) != 0);
            return;
        }
        if ((modifiers & InputModifier.Control) != 0)
        {
            Anchor = id;
            _set(SelectionOps.WithToggled(_get(), id, _comparer));
            return;
        }
        // Wait for release when pressing an already selected row so multi-row drags keep the selection.
        if (_get().Contains(id, _comparer)) _pending = id;
        else SelectOnly(id);
    }

    public void Release(T id, bool dragged)
    {
        if (_pending is not null && _comparer.Equals(_pending, id) && !dragged)
            SelectOnly(id);
        _pending = default;
    }

    /// <summary>Handles arrow/Home/End/PageUp/PageDown/Space keys; returns the next focus index or null.</summary>
    public int? Key(string key, InputModifier modifiers, int focus, int page)
    {
        var shown = _rows();
        var last = shown.Count - 1;
        int? rawTarget = key switch
        {
            "ArrowUp" => focus - 1,
            "ArrowDown" => focus + 1,
            "Home" => 0,
            "End" => last,
            "PageUp" => focus - page,
            "PageDown" => focus + page,
            _ => null,
        };
        if (rawTarget is { } to)
        {
            if (last < 0) return null;
            var at = Math.Clamp(to, 0, last);
            var targetId = shown[at];
            if ((modifiers & InputModifier.Shift) != 0) Extend(targetId, (modifiers & InputModifier.Control) != 0);
            else if ((modifiers & InputModifier.Control) == 0) SelectOnly(targetId);
            return at;
        }

        if (key != " " || focus < 0 || focus >= shown.Count || (modifiers & InputModifier.Shift) != 0)
            return null;
        var current = shown[focus];
        if ((modifiers & InputModifier.Control) != 0)
        {
            Anchor = current;
            _set(SelectionOps.WithToggled(_get(), current, _comparer));
        }
        else
        {
            SelectOnly(current);
        }
        return focus;
    }

    private void SelectOnly(T id)
    {
        Anchor = id;
        _set(SelectionOps.Of([id], comparer: _comparer));
    }

    private void Extend(T id, bool add)
    {
        Anchor ??= id;
        var span = RunTo(id);
        _set(add ? SelectionOps.WithAdded(_get(), span, _comparer) : SelectionOps.Of(span, comparer: _comparer));
    }

    private List<T> RunTo(T id)
    {
        var shown = _rows();
        var from = -1;
        var to = -1;
        for (var i = 0; i < shown.Count; i++)
        {
            if (from < 0 && Anchor is not null && _comparer.Equals(shown[i], Anchor)) from = i;
            if (to < 0 && _comparer.Equals(shown[i], id)) to = i;
        }
        if (from < 0 || to < 0) return [id];
        var step = from <= to ? 1 : -1;
        var outList = new List<T>(Math.Abs(to - from) + 1);
        for (var i = from; i != to + step; i += step) outList.Add(shown[i]);
        return outList;
    }
}
