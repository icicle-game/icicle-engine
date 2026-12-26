using System.Globalization;
using System.Text.Json.Nodes;

namespace Icicle.Core;

public sealed partial record ActionMapConfig
{
    public JsonObject ToJson()
    {
        var actions = new JsonObject();
        if (Actions is not null)
            foreach (var (name, bindings) in Actions)
                actions[name] = new JsonArray(bindings.Select(BindingJson).ToArray());
        var axes = new JsonObject();
        if (Axes2d is not null)
            foreach (var (name, binding) in Axes2d)
                axes[name] = new JsonObject { ["x"] = binding.X, ["y"] = binding.Y, ["normalize"] = binding.Normalize };
        return new JsonObject { ["actions"] = actions, ["axes2d"] = axes };
    }

    public static ActionMapConfig Parse(JsonNode? node)
    {
        var config = new JsonFields(node as JsonObject ?? throw IcicleError.InvalidParams("", "must be an object"));
        var actions = config.Object("actions");
        var axes = config.Object("axes2d");
        var map = new InputActionsStore();
        foreach (var name in actions.Names) map.Bind(name, ParseBindings(actions.Objects(name)));
        foreach (var name in axes.Names) map.BindAxis2d(name, ParseAxis2d(axes.Object(name), map));
        return map.Export();
    }

    /// <summary>A 2D axis of two actions that <paramref name="map"/> has.</summary>
    internal static Axis2dBinding ParseAxis2d(JsonFields axis, InputActionsStore map)
    {
        string Action(string side) => axis.String(side) is var action && map.Names.Contains(action) ? action : throw axis.Invalid(side, $"names no action: \"{action}\"");
        return new Axis2dBinding(Action("x"), Action("y"), axis.BoolOrNull("normalize") ?? true);
    }

    private static JsonObject BindingJson(InputBinding binding)
    {
        JsonObject json = binding switch
        {
            TouchBinding => new() { ["kind"] = "touch" },
            KeyBinding k => new() { ["kind"] = "key", ["code"] = k.Code },
            MouseButtonBinding m => new() { ["kind"] = "mouseButton", ["button"] = m.Button },
            GamepadButtonBinding b => new() { ["kind"] = "gamepadButton", ["button"] = (int)b.Button, ["gamepadId"] = b.GamepadId },
            GamepadAxisBinding a => new() { ["kind"] = "gamepadAxis", ["axis"] = (int)a.Axis, ["gamepadId"] = a.GamepadId,
                ["deadzone"] = a.Deadzone, ["invert"] = a.Invert },
            _ => throw new ArgumentException("Unsupported binding.", nameof(binding)),
        };
        json["scale"] = binding.Scale;
        return json;
    }

    internal static IReadOnlyList<InputBinding> ParseBindings(JsonFields[] bindings) => [.. bindings.Select(ParseBinding)];

    private static InputBinding ParseBinding(JsonFields binding)
    {
        int Integer(string name, int min, int max) =>
            binding.Integer(name) is var value && value >= min && value <= max ? value : throw binding.Invalid(name, $"must be {min} to {max}");
        var scale = binding.NumberOrNull("scale") ?? 1;
        int? gamepad = binding.Has("gamepadId") ? Integer("gamepadId", 0, int.MaxValue) : null;
        var kind = binding.String("kind");
        return kind switch
        {
            "touch" => new TouchBinding(scale),
            "key" => new KeyBinding(binding.String("code") is var code && !string.IsNullOrWhiteSpace(code) ? code : throw binding.Invalid("code", "must name a key"), scale),
            "mouseButton" => new MouseButtonBinding(Integer("button", 0, int.MaxValue), scale),
            "gamepadButton" => new GamepadButtonBinding((GamepadButton)Integer("button", 1, 32767), gamepad, scale),
            "gamepadAxis" => new GamepadAxisBinding(
                (GamepadAxis)Integer("axis", 0, (int)GamepadAxis.RightTrigger),
                gamepad,
                (binding.NumberOrNull("deadzone") ?? InputStateStore.DefaultDeadzone) is var deadzone and >= 0 and <= InputStateStore.MaxDeadzone
                    ? deadzone : throw binding.Invalid("deadzone", $"must be 0 to {InputStateStore.MaxDeadzone.ToString(CultureInfo.InvariantCulture)}"),
                scale,
                binding.BoolOrNull("invert") ?? false),
            _ => throw binding.Invalid("kind", $"must be touch, key, mouseButton, gamepadButton or gamepadAxis, not \"{kind}\""),
        };
    }
}
