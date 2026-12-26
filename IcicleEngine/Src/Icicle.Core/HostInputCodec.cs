using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>
/// The one JSON form of a <see cref="HostInputEvent"/>, which <c>input.send</c>, <c>editor.input</c> and Run Scripts read
/// and a recording writes. A field that is left out takes its default. An unknown kind, phase or modifier, a value of the
/// wrong type, and a missing field that has no default are refused.
/// </summary>
public static class HostInputCodec
{
    /// <param name="path">Names <paramref name="value"/> in an error.</param>
    public static HostInputEvent Decode(JsonObject value, string path)
    {
        ArgumentNullException.ThrowIfNull(value);
        var ev = new Fields(value, path);
        var window = ev.Text("window", "main");
        var kind = ev.Text("kind");
        return kind switch
        {
            "pointer" => DecodePointer(ev, window),
            "wheel" => new WheelInputEvent(
                window, ev.Number("x"), ev.Number("y"), ev.Number("dx", 0), ev.Number("dy", 0), ev.Modifiers()),
            "key" => DecodeKey(ev, window),
            "text" => new TextInputEvent(window, ev.Text("text")),
            "ime" => new ImeInputEvent(window, ev.Phase<ImePhase>(), ev.Text("text"), ev.Has("cursor") ? ev.Integer("cursor", 0) : null),
            "drop" => new DropInputEvent(window, ev.Number("x"), ev.Number("y"), ev.List<string>("paths", JsonSchemaValidator.TryGetString)),
            "focus" => new FocusInputEvent(window, ev.Flag("focused"), ev.Flag("background", false)),
            "gamepad" => new GamepadInputEvent(
                window,
                ev.Integer("gamepadId", 0),
                ev.Flag("connected", true),
                (GamepadButton)ev.Integer("buttons", 0),
                GamepadTracker.NormalizeAxes(ev.Has("axes") ? Array.ConvertAll(ev.List<double>("axes", JsonSchemaValidator.TryGetDouble), static axis => (float)axis) : null)),
            "touch" => new TouchInputEvent(window, ev.Phase<TouchPhase>(), ev.Integer("touchId", 0), ev.Number("x"), ev.Number("y")),
            _ => throw ev.Invalid("kind", $"must be pointer, wheel, key, text, ime, drop, focus, gamepad or touch, not \"{kind}\""),
        };
    }

    public static JsonObject Encode(HostInputEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var fields = value switch
        {
            PointerInputEvent p => new JsonObject
            {
                ["kind"] = "pointer", ["phase"] = NameOf(p.Phase), ["pointerId"] = (long)p.PointerId, ["x"] = p.X, ["y"] = p.Y,
                ["button"] = (long)p.Button, ["buttons"] = (long)p.Buttons, ["modifiers"] = (long)p.Modifiers,
            },
            WheelInputEvent w => new JsonObject
            {
                ["kind"] = "wheel", ["x"] = w.X, ["y"] = w.Y, ["dx"] = w.Dx, ["dy"] = w.Dy, ["modifiers"] = (long)w.Modifiers,
            },
            KeyInputEvent k => new JsonObject
            {
                ["kind"] = "key", ["phase"] = NameOf(k.Phase), ["code"] = k.Code, ["key"] = k.Key, ["repeat"] = k.Repeat, ["modifiers"] = (long)k.Modifiers,
            },
            TextInputEvent t => new JsonObject { ["kind"] = "text", ["text"] = t.Text },
            ImeInputEvent i => new JsonObject { ["kind"] = "ime", ["phase"] = NameOf(i.Phase), ["text"] = i.Text },
            DropInputEvent d => new JsonObject { ["kind"] = "drop", ["x"] = d.X, ["y"] = d.Y, ["paths"] = JsonUtil.StringArray(d.Paths) },
            FocusInputEvent f => new JsonObject { ["kind"] = "focus", ["focused"] = f.Focused, ["background"] = f.Background },
            GamepadInputEvent g => new JsonObject
            {
                ["kind"] = "gamepad", ["gamepadId"] = (long)g.GamepadId, ["connected"] = g.Connected, ["buttons"] = (long)g.Buttons,
                ["axes"] = new JsonArray([.. g.Axes.Select(static axis => (JsonNode?)JsonValue.Create((double)axis))]),
            },
            TouchInputEvent t => new JsonObject { ["kind"] = "touch", ["phase"] = NameOf(t.Phase), ["touchId"] = (long)t.TouchId, ["x"] = t.X, ["y"] = t.Y },
            _ => throw new ArgumentException($"{value.GetType().Name} has no JSON form.", nameof(value)),
        };
        if (value is PointerInputEvent { Dx: { } dx }) fields["dx"] = dx;
        if (value is PointerInputEvent { Dy: { } dy }) fields["dy"] = dy;
        if (value is ImeInputEvent { Cursor: { } cursor }) fields["cursor"] = (long)cursor;
        fields["window"] = value.Window;
        return fields;
    }

    private static PointerInputEvent DecodePointer(Fields ev, string window)
    {
        var phase = ev.Phase<PointerPhase>();
        var button = ev.Integer("button", phase == PointerPhase.Move ? -1 : 0);
        // The DOM numbers the buttons 0 left, 1 middle, 2 right, but gives the held ones as left 1, right 2, middle 4.
        var pressed = button switch { 1 => 4, 2 => 2, 3 => 8, 4 => 16, _ => 1 };
        return new PointerInputEvent(
            window,
            phase,
            ev.Integer("pointerId", 0),
            ev.Number("x"),
            ev.Number("y"),
            button,
            ev.Integer("buttons", phase == PointerPhase.Down ? pressed : 0),
            ev.Modifiers(),
            ev.Has("dx") ? ev.Number("dx") : null,
            ev.Has("dy") ? ev.Number("dy") : null);
    }

    private static KeyInputEvent DecodeKey(Fields ev, string window)
    {
        if (!ev.Has("key") && !ev.Has("code"))
            throw ev.Invalid("code", "is required when the event has no key");
        var key = ev.Text("key", string.Empty);
        return new KeyInputEvent(
            window,
            DecodeKeyPhase(ev),
            // A key of one character is what the key types, and does not say which key that is.
            ev.Text("code", key.Length > 1 ? key : string.Empty),
            key,
            ev.Flag("repeat", false),
            ev.Modifiers());
    }

    /// <summary>A key names its phase, or says <c>down</c> true or false.</summary>
    private static KeyPhase DecodeKeyPhase(Fields ev)
    {
        var phase = ev.Has("phase") ? ev.Phase<KeyPhase>() : KeyPhase.Down;
        if (!ev.Has("down"))
            return phase;
        var said = ev.Flag("down") ? KeyPhase.Down : KeyPhase.Up;
        if (ev.Has("phase") && said != phase)
            throw ev.Invalid("down", "conflicts with the key phase");
        return said;
    }

    private delegate bool TryRead<T>(JsonNode? node, out T value);

    private static string NameOf<T>(T phase) where T : struct, Enum => phase.ToString().ToLowerInvariant();

    /// <summary>The fields of one event; a field that is null counts as left out.</summary>
    private sealed class Fields(JsonObject value, string path)
    {
        public bool Has(string name) => value[name] is not null;

        public IcicleError Invalid(string name, string why) => IcicleError.InvalidParams($"{path}.{name}", why);

        public string Text(string name, string? fallback = null) =>
            !Has(name) && fallback is not null ? fallback
            : JsonSchemaValidator.TryGetString(value[name], out var text) ? text
            : throw Invalid(name, Has(name) ? "must be a string" : "is required");

        public double Number(string name, double? fallback = null) =>
            !Has(name) && fallback is { } left ? left
            : JsonSchemaValidator.TryGetDouble(value[name], out var number) ? number
            : throw Invalid(name, Has(name) ? "must be a number" : "is required");

        public int Integer(string name, int fallback) =>
            !Has(name) ? fallback
            : JsonSchemaValidator.TryGetInt64(value[name], out var number) && number is >= int.MinValue and <= int.MaxValue ? (int)number
            : throw Invalid(name, "must be a 32-bit integer");

        public bool Flag(string name, bool? fallback = null) =>
            !Has(name) && fallback is { } left ? left
            : JsonSchemaValidator.TryGetBool(value[name], out var flag) ? flag
            : throw Invalid(name, Has(name) ? "must be true or false" : "is required");

        public T[] List<T>(string name, TryRead<T> tryRead)
        {
            if (value[name] is not JsonArray items)
                throw Invalid(name, Has(name) ? "must be an array" : "is required");
            var list = new T[items.Count];
            for (var i = 0; i < list.Length; i++)
                list[i] = tryRead(items[i], out var item) ? item : throw Invalid($"{name}[{i}]", typeof(T) == typeof(string) ? "must be a string" : "must be a number");
            return list;
        }

        public T Phase<T>() where T : struct, Enum
        {
            var name = Text("phase");
            foreach (var phase in Enum.GetValues<T>())
            {
                if (NameOf(phase) == name) return phase;
            }
            throw Invalid("phase", $"must be {string.Join(", ", Enum.GetValues<T>().Select(NameOf))}, not \"{name}\"");
        }

        /// <summary>The <see cref="InputModifier"/> bits, or a list of names.</summary>
        public InputModifier Modifiers()
        {
            const InputModifier all = InputModifier.Shift | InputModifier.Control | InputModifier.Alt | InputModifier.Meta;
            if (value["modifiers"] is not JsonArray)
            {
                var bits = (InputModifier)Integer("modifiers", 0);
                return (bits & ~all) == 0 ? bits : throw Invalid("modifiers", $"must be 0 to {(int)all}, or a list of names");
            }
            var held = InputModifier.None;
            foreach (var name in List<string>("modifiers", JsonSchemaValidator.TryGetString))
            {
                held |= name.ToLowerInvariant() switch
                {
                    "shift" => InputModifier.Shift,
                    "ctrl" or "control" => InputModifier.Control,
                    "alt" => InputModifier.Alt,
                    "meta" or "cmd" or "super" => InputModifier.Meta,
                    _ => throw Invalid("modifiers", $"must name shift, ctrl, alt or meta, not \"{name}\""),
                };
            }
            return held;
        }
    }
}
