using System.Diagnostics.CodeAnalysis;

namespace Icicle.Types;

/// <summary>
/// Distinguishes an omitted value (<see cref="None"/>) from a supplied value (<see cref="Some"/>),
/// including <c>Some(null)</c> when <typeparamref name="T"/> is a nullable type under <c>#nullable enable</c>.
/// Use C# nullable annotations (<c>T?</c>) for values that can be <see langword="null"/>, and
/// combine as <c>Optional&lt;T?&gt;</c> when a field may be omitted or explicitly <see langword="null"/>.
/// </summary>
public readonly record struct Optional<T>
{
    private readonly T _value;

    private Optional(T value)
    {
        _value = value;
        HasValue = true;
    }

    public bool HasValue { get; }

    public bool IsNone => !HasValue;

    public T Value => HasValue
        ? _value
        : throw new InvalidOperationException("Optional value is None.");

    public static Optional<T> None => default;

    public static Optional<T> Some(T value) => new(value);

    public static implicit operator Optional<T>(T value) => new(value);

    public bool TryGetValue([MaybeNullWhen(false)] out T value)
    {
        if (HasValue)
        {
            value = _value;
            return true;
        }
        value = default;
        return false;
    }

    public T GetValueOrDefault(T fallback = default!) => HasValue ? _value : fallback;

    public Optional<TResult> Map<TResult>(Func<T, TResult> selector)
    {
        ArgumentNullException.ThrowIfNull(selector);
        return HasValue ? Optional<TResult>.Some(selector(_value)) : Optional<TResult>.None;
    }

    public bool Equals(Optional<T> other) =>
        HasValue == other.HasValue &&
        (!HasValue || EqualityComparer<T>.Default.Equals(_value, other._value));

    public override int GetHashCode() =>
        HasValue ? HashCode.Combine(true, _value) : 0;

    public override string ToString() =>
        HasValue ? $"Some({_value?.ToString() ?? "null"})" : "None";
}

/// <summary>Static factories for <see cref="Optional{T}"/>.</summary>
public static class Optional
{
    public static Optional<T> Some<T>(T value) => Optional<T>.Some(value);

    public static Optional<T> None<T>() => Optional<T>.None;
}

/// <summary>
/// Explicit wrapper representing a value that may be <see langword="null"/> in generic contexts
/// where unconstrained <c>T?</c> behaves differently for reference and value types.
/// In ordinary APIs under <c>#nullable enable</c>, prefer native C# <c>T?</c> directly
/// (and <c>Optional&lt;T?&gt;</c> when a value can be both omitted and <see langword="null"/>).
/// </summary>
public readonly record struct NullableValue<T>
{
    private readonly T _value;

    private NullableValue(T value)
    {
        _value = value;
        HasValue = value is not null;
    }

    public bool HasValue { get; }

    public bool IsNull => !HasValue;

    public T Value => HasValue
        ? _value
        : throw new InvalidOperationException("NullableValue is null.");

    public static NullableValue<T> Null => default;

    public static NullableValue<T> From(T? value) => value is null ? default : new(value);

    public static implicit operator NullableValue<T>(T? value) => From(value);

    public bool TryGetValue([MaybeNullWhen(false)] out T value)
    {
        if (HasValue)
        {
            value = _value;
            return true;
        }
        value = default;
        return false;
    }

    public T GetValueOrDefault(T fallback = default!) => HasValue ? _value : fallback;

    public override string ToString() => HasValue ? _value?.ToString() ?? "null" : "null";
}
