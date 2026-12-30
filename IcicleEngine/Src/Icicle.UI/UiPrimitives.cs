namespace Icicle.UI;

/// <summary>sRGB RGBA color with straight-alpha components in <c>[0, 1]</c>.</summary>
public readonly record struct UiColor(double R, double G, double B, double A)
{
    public static readonly UiColor Transparent = new(0.0, 0.0, 0.0, 0.0);
    public static readonly UiColor Black = new(0.0, 0.0, 0.0, 1.0);
    /// <summary>White, opaque.</summary>
    public static readonly UiColor White = new(1.0, 1.0, 1.0, 1.0);
}

/// <summary>Font family token; <see cref="Sans"/> maps to the text engine's <c>ui</c> family.</summary>
public enum UiFontFamily
{
    Sans,
    Mono,
}

/// <summary>Font weight token representing wght 400, 500, and 600.</summary>
public enum UiFontWeight
{
    Normal,
    Semibold,
    Bold,
}

/// <summary>Drop or inset box-shadow layer.</summary>
public readonly record struct UiShadow(
    double X,
    double Y,
    double Blur,
    double Spread,
    UiColor Color,
    bool Inset = false);

/// <summary>Per-node keyed state slots retained across frames until absent for two sweeps.</summary>
public sealed class UiStateStore
{
    private readonly Dictionary<string, Dictionary<string, object?>> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _missing = new(StringComparer.Ordinal);

    internal bool HasEntries => _values.Count != 0;

    public T? Get<T>(string id, string slot)
    {
        if (_values.TryGetValue(id, out var slots) && slots.TryGetValue(slot, out var raw) && raw is T typed)
        {
            return typed;
        }
        return default;
    }

    public bool TryGet<T>(string id, string slot, out T value)
    {
        if (_values.TryGetValue(id, out var slots) && slots.TryGetValue(slot, out var raw) && raw is T typed)
        {
            value = typed;
            return true;
        }
        value = default!;
        return false;
    }

    public void Set<T>(string id, string slot, T value)
    {
        if (!_values.TryGetValue(id, out var slots))
        {
            slots = new Dictionary<string, object?>(StringComparer.Ordinal);
            _values[id] = slots;
        }
        slots[slot] = value;
    }

    public void Delete(string id, string slot)
    {
        if (_values.TryGetValue(id, out var slots))
        {
            slots.Remove(slot);
        }
    }

    public void Sweep(IReadOnlySet<string> present)
    {
        ArgumentNullException.ThrowIfNull(present);
        List<string>? toRemove = null;
        foreach (var id in _values.Keys)
        {
            if (present.Contains(id))
            {
                _missing.Remove(id);
                continue;
            }
            var count = _missing.GetValueOrDefault(id) + 1;
            if (count >= 2)
            {
                toRemove ??= [];
                toRemove.Add(id);
            }
            else
            {
                _missing[id] = count;
            }
        }
        if (toRemove is null)
        {
            return;
        }
        foreach (var id in toRemove)
        {
            _values.Remove(id);
            _missing.Remove(id);
        }
    }
}
