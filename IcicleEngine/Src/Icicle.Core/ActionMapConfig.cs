using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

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
        if (node?["actions"] is not JsonObject actions || node["axes2d"] is not JsonObject axes)
            throw IcicleError.InvalidParams("input", "requires actions and axes2d objects");
        var map = new InputActionsStore();
        foreach (var (name, bindings) in actions) map.Bind(name, ParseBindings(bindings));
        foreach (var (name, axis) in axes)
        {
            if (axis is not JsonObject pair || !JsonSchemaValidator.TryGetString(pair["x"], out var x)
                || !JsonSchemaValidator.TryGetString(pair["y"], out var y) || !actions.ContainsKey(x) || !actions.ContainsKey(y))
                throw IcicleError.InvalidParams("axes2d", $"invalid axis pair '{name}'");
            map.BindAxis2d(name, new Axis2dBinding(x, y, pair["normalize"]?.GetValue<bool>() ?? true));
        }
        return map.Export();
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

    internal static IReadOnlyList<InputBinding> ParseBindings(JsonNode? node)
    {
        if (node is not JsonArray array) throw IcicleError.InvalidParams("bindings", "must be an array");
        var result = new List<InputBinding>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonObject b || !JsonSchemaValidator.TryGetString(b["kind"], out var kind))
                throw IcicleError.InvalidParams("bindings", "each binding requires a kind");
            double Number(string key, double fallback) => !b.ContainsKey(key) ? fallback :
                JsonSchemaValidator.TryGetDouble(b[key], out var value) && double.IsFinite(value) ? value :
                throw IcicleError.InvalidParams("bindings", $"invalid {key}");
            int Integer(string key) => b[key] is JsonValue v && v.TryGetValue<int>(out var value) && value >= 0
                ? value : throw IcicleError.InvalidParams("bindings", $"invalid {key}");
            var scale = Number("scale", 1);
            int? id = b["gamepadId"] is null ? null : Integer("gamepadId");
            result.Add(kind switch
            {
                "touch" => new TouchBinding(scale),
                "key" when JsonSchemaValidator.TryGetString(b["code"], out var code) && !string.IsNullOrWhiteSpace(code) =>
                    new KeyBinding(code, scale),
                "mouseButton" => new MouseButtonBinding(Integer("button"), scale),
                "gamepadButton" when Integer("button") is > 0 and <= 32767 =>
                    new GamepadButtonBinding((GamepadButton)Integer("button"), id, scale),
                "gamepadAxis" when Integer("axis") <= (int)GamepadAxis.RightTrigger &&
                    Number("deadzone", InputStateStore.DefaultDeadzone) is >= 0 and <= InputStateStore.MaxDeadzone =>
                    new GamepadAxisBinding((GamepadAxis)Integer("axis"), id, Number("deadzone", InputStateStore.DefaultDeadzone),
                        scale, b["invert"]?.GetValue<bool>() ?? false),
                _ => throw IcicleError.InvalidParams("bindings", $"unknown or invalid binding '{kind}'"),
            });
        }
        return result;
    }
}
