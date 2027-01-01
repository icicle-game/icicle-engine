using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Editor.Fields;
using Icicle.Editor.I18n;
using Icicle.Editor.Selection;

namespace Icicle.Editor.Inspector;

/// <summary>
/// What a field holds, in three forms: as a World or a file keeps it, as it is shown and edited, and as the line of text that is copied, pasted and typed.
/// Each form is made of the one before it and read back into it without a loss.
/// </summary>
public abstract record FieldShape
{
    /// <summary>What to keep where nobody has given a value yet; null when nothing can stand for that.</summary>
    public virtual JsonNode? Zero => null;

    /// <summary>What is shown and edited of a value that is kept. One that this shape cannot read is shown as it is, so that its author finds it.</summary>
    public JsonNode? Shown(JsonNode? kept) => ShownOf(kept, shortest: true) ?? kept?.DeepClone();

    /// <summary>
    /// <see cref="Shown"/> for a box that shows one of many values: cheap to make for each. A number can have decimals at its end that a 32-bit float
    /// made and no box shows, so no text is made of it.
    /// </summary>
    public JsonNode? Seen(JsonNode? kept) => ShownOf(kept, shortest: false) ?? kept?.DeepClone();

    /// <summary>What to keep of a value that is shown.</summary>
    public virtual JsonNode? Kept(JsonNode? shown) => shown?.DeepClone();

    /// <summary>A value that is shown as a line of text.</summary>
    public virtual string Text(JsonNode? shown) => shown is JsonArray several ? string.Join(", ", several.Select(One)) : One(shown);

    /// <summary>The value to show that a line of text says. Throws a <see cref="FormatException"/> with what the field takes when it says none.</summary>
    public abstract JsonNode? Parse(string text);

    /// <summary>What is shown of a value where that is not what is kept; null for one that this shape cannot read.</summary>
    /// <param name="shortest">Whether its numbers get as few decimals as still give what is kept, which takes some trying.</param>
    private protected virtual JsonNode? ShownOf(JsonNode? kept, bool shortest) => null;

    private static string One(JsonNode? value) =>
        value is null ? string.Empty
        : JsonNodeHelpers.TryGetString(value, out var word) ? word
        : JsonNodeHelpers.TryGetBool(value, out var on) ? on ? "true" : "false"
        : JsonNodeHelpers.TryGetInt64(value, out var whole) ? whole.ToString(CultureInfo.InvariantCulture)
        : JsonUtil.ToCompactJson(value);

    /// <summary>The numbers with as few decimals as still give what is kept, or with all when it takes them.</summary>
    private protected static double[] Shortest(double[] numbers, Func<double[], bool> areKept)
    {
        for (var digits = 0; digits < 10; digits++)
        {
            // Without a minus before a zero.
            double[] rounded = [.. numbers.Select(number => Math.Round(number, digits) + 0.0)];
            if (areKept(rounded)) return rounded;
        }
        return numbers;
    }

    /// <summary>A number that is as near to a round one as a 32-bit float can tell is that one.</summary>
    /// <param name="error">How far off the number may be.</param>
    private protected static double Settled(double number, double error = 1e-5) =>
        Math.Round(number, (int)-Math.Log10(5.0 * error)) is var round && Math.Abs(number - round) < error ? round + 0.0 : number;

    private protected static JsonArray ParseNumbers(string text, int count)
    {
        var parts = text.Split(',');
        var numbers = new double[count];
        for (var i = 0; i < count; i++)
        {
            if (parts.Length != count || !double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]) || !double.IsFinite(numbers[i]))
                throw new FormatException($"it takes {count} numbers separated by commas");
        }
        return JsonNodeHelpers.ArrayOf(numbers);
    }

    private protected static JsonNode? ParseWord(string text) => text.Trim() is { Length: > 0 } word ? JsonValue.Create(word) : null;
}

/// <param name="Radians">Whether it is kept in radians, while the Spec and all that is shown and typed are in degrees.</param>
public sealed record NumberFieldShape(NumberSpec Spec, bool Radians = false) : FieldShape
{
    /// <summary>The shape of a number; one that is kept in radians is shown in degrees, as every angle of the Editor is.</summary>
    internal static NumberFieldShape Of(NumberSpec spec)
    {
        static double? In(double? radians) => radians is { } value ? DegreesOf(value) : null;
        return spec.Unit is "rad" or "rad/s"
            ? new(spec with { Unit = spec.Unit.Replace("rad", "°", StringComparison.Ordinal), Min = In(spec.Min), Max = In(spec.Max), SoftMin = In(spec.SoftMin), SoftMax = In(spec.SoftMax), Step = null }, Radians: true)
            : new(spec);
    }

    public override JsonNode? Zero => JsonValue.Create(0);

    private protected override JsonNode? ShownOf(JsonNode? kept, bool shortest) =>
        Radians && JsonNodeHelpers.TryGetDouble(kept, out var radians) ? JsonValue.Create(shortest ? DegreesOf(radians) : Settled(radians * (180.0 / Math.PI))) : null;

    public override JsonNode? Kept(JsonNode? shown) =>
        Radians && JsonNodeHelpers.TryGetDouble(shown, out var degrees) ? JsonValue.Create(RadiansOf(degrees))
        : Spec.Integer && JsonNodeHelpers.TryGetInt64(shown, out var whole) ? JsonValue.Create(whole) : base.Kept(shown);

    public override JsonNode? Parse(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? JsonValue.Create(number) : throw new FormatException("it takes a number");

    private static double DegreesOf(double radians) =>
        Shortest([radians * (180.0 / Math.PI)], degrees => (float)ExactlyRadiansOf(degrees[0]) == (float)radians)[0];

    /// <summary>The box of a field rounds: what is at a bound is that bound, and not a little more.</summary>
    private double RadiansOf(double degrees)
    {
        bool IsAt(double? bound) => bound is { } value && Math.Abs(degrees - value) < 1e-4;
        return ExactlyRadiansOf(IsAt(Spec.Min) ? Spec.Min!.Value : IsAt(Spec.Max) ? Spec.Max!.Value : degrees);
    }

    private static double ExactlyRadiansOf(double degrees) => ValueCodec.ShortestF32((float)(degrees * (Math.PI / 180.0)));
}

/// <param name="Each">What each of its numbers is.</param>
public sealed record VectorFieldShape(int Size, NumberFieldShape Each) : FieldShape
{
    public override JsonNode? Zero => JsonNodeHelpers.ArrayOf(new double[Size]);
    private protected override JsonNode? ShownOf(JsonNode? kept, bool shortest) => kept is JsonArray numbers ? new JsonArray([.. numbers.Select(number => shortest ? Each.Shown(number) : Each.Seen(number))]) : null;
    public override JsonNode? Kept(JsonNode? shown) => shown is JsonArray numbers ? new JsonArray([.. numbers.Select(Each.Kept)]) : null;
    public override JsonNode? Parse(string text) => ParseNumbers(text, Size);
}

/// <summary>
/// A unit quaternion <c>[x, y, z, w]</c>, shown as XYZ Euler angles in degrees. At a pole, where the first and the last of them turn about the same
/// axis, the last is 0 unless others were typed. A rotation that no angles make exactly comes back from them with other last digits.
/// </summary>
public sealed record RotationFieldShape : FieldShape
{
    private const double RadToDeg = 180.0 / Math.PI;
    internal const int MostRemembered = 512;

    // The angles that were typed, by the rotation they made, the oldest first: near the poles a rotation has others too, and those would jump into the field.
    private static readonly Lock Gate = new();
    private static readonly OrderedDictionary<(float, float, float, float), double[]> Typed = new(MostRemembered);

    public override JsonNode? Zero => JsonNodeHelpers.ArrayOf([0.0, 0.0, 0.0, 1.0]);

    private protected override JsonNode? ShownOf(JsonNode? kept, bool shortest)
    {
        if ((kept is null ? [0.0, 0.0, 0.0, 1.0] : JsonNodeHelpers.Doubles(kept, 4)) is not { } q) return null;
        lock (Gate)
        {
            // What is still looked at is not forgotten before the others.
            if (Typed.Remove(KeyOf(q), out var typed))
            {
                Typed.Add(KeyOf(q), typed);
                return JsonNodeHelpers.ArrayOf(shortest ? typed : typed.Select(static angle => Settled(angle)));
            }
        }
        var euler = EulerOf(q);
        if (shortest) return JsonNodeHelpers.ArrayOf(Shortest(euler, angles => IsSame(QuaternionOf(angles), q)));
        // The steeper the second angle is, the more of the other two is lost in the error of a float.
        var error = 1e-5 / Math.Max(Math.Cos(euler[1] / RadToDeg), 1e-3);
        return JsonNodeHelpers.ArrayOf([Settled(euler[0], error), Settled(euler[1]), Settled(euler[2], error)]);
    }

    public override JsonNode? Kept(JsonNode? shown)
    {
        var euler = JsonNodeHelpers.Doubles(shown, 3) ?? [0.0, 0.0, 0.0];
        var q = QuaternionOf(euler);
        lock (Gate)
        {
            Typed.Remove(KeyOf(q));
            if (Typed.Count == MostRemembered) Typed.RemoveAt(0);
            Typed.Add(KeyOf(q), euler);
        }
        return JsonNodeHelpers.ArrayOf(q);
    }

    public override JsonNode? Parse(string text) => ParseNumbers(text, 3);

    private static (float, float, float, float) KeyOf(double[] q) => ((float)q[0], (float)q[1], (float)q[2], (float)q[3]);

    // All of it with the other sign is the same rotation.
    private static bool IsSame(double[] a, double[] b) => KeyOf(a) == KeyOf(b) || KeyOf([.. a.Select(static part => -part)]) == KeyOf(b);

    private static double[] EulerOf(double[] q)
    {
        var (x, y, z, w) = (q[0], q[1], q[2], q[3]);
        // Half the sum and half the difference of the first and the last angle: near a pole each angle by itself is lost in the error of a float, but these are not.
        var (sum, difference) = (Math.Atan2(x + z, w - y), Math.Atan2(x - z, w + y));
        var (ofSum, ofDifference) = (double.Hypot(x + z, w - y), double.Hypot(x - z, w + y));
        // At a pole there is only one of the two, and neither in what is no rotation at all.
        if (ofSum < 1e-6 && ofDifference < 1e-6) return [0.0, 0.0, 0.0];
        if (ofSum < 1e-6) sum = difference;
        if (ofDifference < 1e-6) difference = sum;
        return [Turn(sum + difference), 2.0 * Math.Atan2(ofDifference, ofSum) * RadToDeg - 90.0, Turn(sum - difference)];

        // Without a minus before a zero.
        static double Turn(double radians) => Math.IEEERemainder(radians * RadToDeg, 360.0) + 0.0;
    }

    private static double[] QuaternionOf(double[] euler)
    {
        var (sx, cx) = Math.SinCos(euler[0] / RadToDeg * 0.5);
        var (sy, cy) = Math.SinCos(euler[1] / RadToDeg * 0.5);
        var (sz, cz) = Math.SinCos(euler[2] / RadToDeg * 0.5);
        return
        [
            sx * cy * cz - cx * sy * sz,
            cx * sy * cz + sx * cy * sz,
            cx * cy * sz - sx * sy * cz,
            cx * cy * cz + sx * sy * sz,
        ];
    }
}

/// <summary>A color, shown in sRGB with an alpha.</summary>
/// <param name="Linear">Whether it is kept in linear light.</param>
public sealed record ColorFieldShape(bool Alpha, bool Linear) : FieldShape
{
    public override JsonNode? Zero => JsonNodeHelpers.ArrayOf(new double[Alpha ? 4 : 3]);

    private protected override JsonNode? ShownOf(JsonNode? kept, bool shortest)
    {
        if ((kept is null ? [0.0, 0.0, 0.0, 1.0] : JsonNodeHelpers.Doubles(kept, Alpha ? 4 : 3)) is not { } c) return null;
        return JsonNodeHelpers.ArrayOf([.. c.Take(3).Select(Light), Alpha ? c[3] : 1.0]);

        double Light(double v) => !Linear ? v : shortest ? Shortest([ToSrgb(v)], light => (float)ToLinear(light[0]) == (float)v)[0] : ToSrgb(v);
    }

    public override JsonNode? Kept(JsonNode? shown)
    {
        var c = JsonNodeHelpers.Doubles(shown, 4) ?? [0.0, 0.0, 0.0, 1.0];
        return JsonNodeHelpers.ArrayOf([.. c.Take(3).Select(v => Linear ? ToLinear(v) : v), .. Alpha ? [c[3]] : (double[])[]]);
    }

    public override JsonNode? Parse(string text)
    {
        if (text.Split(',').Length != 3) return ParseNumbers(text, 4);
        var opaque = ParseNumbers(text, 3);
        opaque.Add((JsonNode)1.0);
        return opaque;
    }

    private static double ToSrgb(double c) => c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1.0 / 2.4) - 0.055;
    private static double ToLinear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
}

public sealed record EnumFieldShape(ImmutableArray<string> Options) : FieldShape
{
    public override JsonNode? Zero => Options is [var first, ..] ? JsonValue.Create(first) : null;
    public override JsonNode? Parse(string text) =>
        Options.Contains(text.Trim(), StringComparer.Ordinal) ? ParseWord(text) : throw new FormatException($"it takes one of {string.Join(", ", Options)}");
}

/// <summary>A number of which each named bit is a switch.</summary>
public sealed record FlagsFieldShape(ImmutableArray<(string Name, long Bit)> Flags) : FieldShape
{
    public override JsonNode? Zero => JsonValue.Create(0);
    public override JsonNode? Parse(string text) => uint.TryParse(text.AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var sum)
        ? JsonValue.Create((long)sum)
        : throw new FormatException($"it takes the sum of what is on: {string.Join(", ", Flags.Select(static flag => $"{flag.Bit} for {flag.Name}"))}");
}

/// <param name="Number">Whether it is kept as the number 0 or 1.</param>
public sealed record BoolFieldShape(bool Number = false) : FieldShape
{
    public override JsonNode? Zero => Kept(JsonValue.Create(false));
    private protected override JsonNode? ShownOf(JsonNode? kept, bool shortest) => Number && JsonNodeHelpers.TryGetDouble(kept, out var flag) ? JsonValue.Create(flag != 0.0) : null;
    public override JsonNode? Kept(JsonNode? shown) => !Number ? base.Kept(shown) : JsonNodeHelpers.TryGetBool(shown, out var on) ? JsonValue.Create(on ? 1 : 0) : null;
    public override JsonNode? Parse(string text) => text.Trim() switch
    {
        "true" or "1" => JsonValue.Create(true),
        "false" or "0" => JsonValue.Create(false),
        _ => throw new FormatException("it takes true or false"),
    };
}

public sealed record StringFieldShape : FieldShape
{
    public override JsonNode? Zero => JsonValue.Create(string.Empty);
    public override JsonNode? Parse(string text) => JsonValue.Create(text);
}

/// <summary>A reference to an Asset. What is typed is taken as it is: only the App knows whether it names one.</summary>
/// <param name="Required">Whether there has to be one.</param>
public sealed record AssetFieldShape(string AssetKind, bool Required = false) : FieldShape
{
    public override JsonNode? Zero => JsonValue.Create(string.Empty);
    public override JsonNode? Parse(string text) => ParseWord(text);
}

/// <summary>An Entity, which goes by the name that the Hierarchy has for it.</summary>
/// <param name="Known">Who is there; without it an Entity goes by its number.</param>
public sealed record EntityFieldShape(Func<EntityIndex?>? Known = null) : FieldShape
{
    public override string Text(JsonNode? shown) =>
        !ValueCodec.TryDecodeEntityId(shown, out var entity) ? JsonNodeHelpers.TryGetString(shown, out var word) ? word : string.Empty
        : entity.IsNone ? string.Empty : Known?.Invoke()?.IdOf(entity.Raw) ?? SelectionIds.ForEntity(entity.Raw, null);

    public override JsonNode? Parse(string text)
    {
        var name = text.Trim();
        if (name.Length == 0) return null;
        return (Known?.Invoke() is { } index ? index.EntityOf(name) : SelectionIds.TryParseEntityNumber(name, out var number) ? number : null) is { } entity
            ? ValueCodec.EncodeEntityId(new Entity(entity))
            : throw new FormatException("no Entity has this name");
    }
}

/// <summary>The name of an Entity in a Cutscene.</summary>
/// <param name="Component">What it has to have.</param>
/// <param name="Nobody">What it says without a name.</param>
internal sealed record NameFieldShape(string? Component, Func<MessageCatalog, string>? Nobody = null) : FieldShape
{
    public override JsonNode? Parse(string text) => ParseWord(text);
}

/// <summary>A list of names, shown with commas between them.</summary>
internal sealed record NamesFieldShape : FieldShape
{
    public override JsonNode? Zero => new JsonArray();
    private protected override JsonNode? ShownOf(JsonNode? kept, bool shortest) => kept is null or JsonArray ? JsonValue.Create(string.Join(", ", JsonNodeHelpers.Strings(kept))) : null;
    public override JsonNode? Kept(JsonNode? shown) =>
        JsonNodeHelpers.TryGetString(shown, out var names) ? JsonUtil.StringArray(names.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) : null;
    public override JsonNode? Parse(string text) => JsonValue.Create(text);
}

/// <summary>Several fields, each with a row of its own. Its text is that of a <see cref="JsonFieldShape"/>.</summary>
public sealed record GroupFieldShape(ImmutableArray<SchemaField> Fields) : FieldShape
{
    // A list is a group whose fields are called by their place.
    public override JsonNode? Zero => Fields is [{ Key: "0" }, ..]
        ? new JsonArray([.. Fields.Select(static f => f.Start)])
        : new JsonObject(Fields.Select(static f => KeyValuePair.Create(f.Key, f.Start)));
    public override string Text(JsonNode? shown) => JsonFieldShape.Write(shown);
    public override JsonNode? Parse(string text) => JsonFieldShape.Read(text);
}

/// <summary>Anything else. A word is typed as it is, and the rest as JSON.</summary>
public sealed record JsonFieldShape : FieldShape
{
    public override string Text(JsonNode? shown) => Write(shown);
    public override JsonNode? Parse(string text) => Read(text);

    // A word that reads as something else needs its quotes.
    internal static string Write(JsonNode? value) =>
        value is null ? string.Empty : JsonNodeHelpers.TryGetString(value, out var word) && JsonNode.DeepEquals(Read(word), value) ? word : JsonUtil.ToCompactJson(value);

    internal static JsonNode? Read(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return ParseWord(text); }
    }
}
