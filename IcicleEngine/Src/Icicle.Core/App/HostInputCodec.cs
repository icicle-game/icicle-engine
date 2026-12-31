using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Icicle.Core;

/// <summary>
/// The one JSON form of a <see cref="HostInputEvent"/>, which <c>input.send</c>, <c>editor.input</c> and Run Scripts read
/// and a recording writes. A field that is left out takes its default. An unknown field, kind, phase or modifier, a value of
/// the wrong type, and a missing field that has no default are refused.
/// </summary>
public static class HostInputCodec
{
    public static HostInputEvent Decode(JsonFields ev)
    {
        ArgumentNullException.ThrowIfNull(ev);
        var window = ev.StringOrNull("window") ?? "main";
        var kind = ev.String("kind");
        string[] known = ["kind", "window", .. FieldsOf(ev, kind)];
        if (ev.Names.FirstOrDefault(name => !known.Contains(name)) is { } unknown)
            throw ev.Invalid(unknown, $"is not a field of a {kind} event, which has {string.Join(", ", known)}");
        return kind switch
        {
            "pointer" => DecodePointer(ev, window),
            "wheel" => new WheelInputEvent(
                window, ev.Number("x"), ev.Number("y"), ev.NumberOrNull("dx") ?? 0, ev.NumberOrNull("dy") ?? 0, Modifiers(ev)),
            "key" => DecodeKey(ev, window),
            "text" => new TextInputEvent(window, ev.String("text")),
            "ime" => new ImeInputEvent(window, Phase<ImePhase>(ev), ev.String("text"), ev.IntegerOrNull("cursor")),
            "drop" => new DropInputEvent(window, ev.Number("x"), ev.Number("y"), ev.Strings("paths")),
            "focus" => new FocusInputEvent(window, ev.Bool("focused"), ev.BoolOrNull("background") ?? false),
            "gamepad" => new GamepadInputEvent(
                window,
                ev.IntegerOrNull("gamepadId") ?? 0,
                ev.BoolOrNull("connected") ?? true,
                (GamepadButton)(ev.IntegerOrNull("buttons") ?? 0),
                GamepadTracker.NormalizeAxes(ev.NumbersOrNull("axes") is { } axes ? Array.ConvertAll(axes, static axis => (float)axis) : null)),
            "touch" => new TouchInputEvent(window, Phase<TouchPhase>(ev), ev.IntegerOrNull("touchId") ?? 0, ev.Number("x"), ev.Number("y")),
            "players" => DecodePlayers(ev),
            _ => throw new UnreachableException(),
        };
    }

    private static string[] FieldsOf(JsonFields ev, string kind) => kind switch
    {
        "pointer" => ["phase", "pointerId", "x", "y", "button", "buttons", "modifiers", "dx", "dy"],
        "wheel" => ["x", "y", "dx", "dy", "modifiers"],
        "key" => ["phase", "down", "code", "key", "repeat", "modifiers"],
        "text" => ["text"],
        "ime" => ["phase", "text", "cursor"],
        "drop" => ["x", "y", "paths"],
        "focus" => ["focused", "background"],
        "gamepad" => ["gamepadId", "connected", "buttons", "axes"],
        "touch" => ["phase", "touchId", "x", "y"],
        "players" => ["player", "data"],
        _ => throw ev.Invalid("kind", $"must be pointer, wheel, key, text, ime, drop, focus, gamepad, touch or players, not \"{kind}\""),
    };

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
                ["kind"] = "key", ["phase"] = NameOf(k.Phase), ["code"] = k.Code, ["repeat"] = k.Repeat, ["modifiers"] = (long)k.Modifiers,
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
            PlayersInputEvent p => new JsonObject { ["kind"] = "players", ["player"] = (long)p.Player, ["data"] = Convert.ToBase64String(p.Data.Span) },
            _ => throw new ArgumentException($"{value.GetType().Name} has no JSON form.", nameof(value)),
        };
        if (value is PointerInputEvent { Dx: { } dx }) fields["dx"] = dx;
        if (value is PointerInputEvent { Dy: { } dy }) fields["dy"] = dy;
        if (value is KeyInputEvent { Key: { Length: > 0 } key }) fields["key"] = key;
        if (value is ImeInputEvent { Cursor: { } cursor }) fields["cursor"] = (long)cursor;
        fields["window"] = value.Window;
        return fields;
    }

    private static PlayersInputEvent DecodePlayers(JsonFields ev)
    {
        try { return new PlayersInputEvent((uint)ev.Integer("player"), Convert.FromBase64String(ev.String("data"))); }
        catch (FormatException) { throw ev.Invalid("data", "must be Base64"); }
    }

    private static PointerInputEvent DecodePointer(JsonFields ev, string window)
    {
        var phase = Phase<PointerPhase>(ev);
        var button = ev.IntegerOrNull("button") ?? (phase == PointerPhase.Move ? -1 : 0);
        // The DOM numbers the buttons 0 left, 1 middle, 2 right, but gives the held ones as left 1, right 2, middle 4.
        var pressed = button switch { 1 => 4, 2 => 2, 3 => 8, 4 => 16, _ => 1 };
        return new PointerInputEvent(
            window,
            phase,
            ev.IntegerOrNull("pointerId") ?? 0,
            ev.Number("x"),
            ev.Number("y"),
            button,
            ev.IntegerOrNull("buttons") ?? (phase == PointerPhase.Down ? pressed : 0),
            Modifiers(ev),
            ev.NumberOrNull("dx"),
            ev.NumberOrNull("dy"));
    }

    private static KeyInputEvent DecodeKey(JsonFields ev, string window)
    {
        if (!ev.Has("key") && !ev.Has("code"))
            throw ev.Invalid("code", "is required when the event has no key");
        // The space bar types the same everywhere.
        var key = ev.StringOrNull("key") ?? (ev.StringOrNull("code") == "Space" ? " " : string.Empty);
        return new KeyInputEvent(
            window,
            DecodeKeyPhase(ev),
            // A key of one character is what the key types, and does not say which key that is.
            ev.StringOrNull("code") ?? (key.Length > 1 ? key : string.Empty),
            key,
            ev.BoolOrNull("repeat") ?? false,
            Modifiers(ev));
    }

    /// <summary>A key names its phase, or says <c>down</c> true or false.</summary>
    private static KeyPhase DecodeKeyPhase(JsonFields ev)
    {
        var phase = ev.Has("phase") ? Phase<KeyPhase>(ev) : KeyPhase.Down;
        if (!ev.Has("down"))
            return phase;
        var said = ev.Bool("down") ? KeyPhase.Down : KeyPhase.Up;
        if (ev.Has("phase") && said != phase)
            throw ev.Invalid("down", "conflicts with the key phase");
        return said;
    }

    private static string NameOf<T>(T phase) where T : struct, Enum => phase.ToString().ToLowerInvariant();

    private static T Phase<T>(JsonFields ev) where T : struct, Enum
    {
        var name = ev.String("phase");
        foreach (var phase in Enum.GetValues<T>())
        {
            if (NameOf(phase) == name) return phase;
        }
        throw ev.Invalid("phase", $"must be {string.Join(", ", Enum.GetValues<T>().Select(NameOf))}, not \"{name}\"");
    }

    /// <summary>The <see cref="InputModifier"/> bits, or a list of names.</summary>
    private static InputModifier Modifiers(JsonFields ev)
    {
        const InputModifier all = InputModifier.Shift | InputModifier.Control | InputModifier.Alt | InputModifier.Meta;
        if (ev.Json("modifiers") is not JsonArray)
        {
            var bits = (InputModifier)(ev.IntegerOrNull("modifiers") ?? 0);
            return (bits & ~all) == 0 ? bits : throw ev.Invalid("modifiers", $"must be 0 to {(int)all}, or a list of names");
        }
        var held = InputModifier.None;
        foreach (var name in ev.Strings("modifiers"))
        {
            held |= name.ToLowerInvariant() switch
            {
                "shift" => InputModifier.Shift,
                "ctrl" or "control" => InputModifier.Control,
                "alt" => InputModifier.Alt,
                "meta" or "cmd" or "super" => InputModifier.Meta,
                _ => throw ev.Invalid("modifiers", $"must name shift, ctrl, alt or meta, not \"{name}\""),
            };
        }
        return held;
    }
}
