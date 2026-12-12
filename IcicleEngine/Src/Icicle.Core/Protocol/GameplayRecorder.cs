using System.Text.Json.Nodes;

namespace Icicle.Core.Protocol;

public readonly record struct RecordedAsset(int Frame, uint Handle, string Outcome);

/// <summary>Session metadata and checksums, indexed by completed Step starting at zero.</summary>
public sealed record RunRecording(uint Seed, string Scene, string Build, string Content,
    IReadOnlyList<double> Deltas, IReadOnlyList<string> Hashes, int Omitted, IReadOnlyList<RecordedAsset>? Assets = null)
{
    internal JsonObject Encode()
    {
        var times = new JsonArray();
        foreach (var dt in Deltas) times.Add((JsonNode)dt);
        var doc = new JsonObject
        {
            ["seed"] = (long)Seed, ["scene"] = Scene, ["build"] = Build, ["content"] = Content,
            ["deltas"] = times, ["hashes"] = JsonUtil.StringArray(Hashes), ["omitted"] = (long)Omitted,
        };
        if (Assets is not null)
        {
            var items = new JsonArray();
            foreach (var entry in Assets)
                items.Add((JsonNode)new JsonObject
                {
                    ["frame"] = (long)entry.Frame, ["handle"] = (long)entry.Handle, ["outcome"] = entry.Outcome,
                });
            doc["assets"] = items;
        }
        return doc;
    }

    internal static RunRecording Decode(JsonObject doc)
    {
        static IcicleError Bad() => new(IcicleErrorCodes.InvalidScript, "Invalid gameplay recording.", path: "recording");
        if (!JsonSchemaValidator.TryGetInt64(doc["seed"], out var seed) || seed is < 0 or > uint.MaxValue ||
            !JsonSchemaValidator.TryGetInt64(doc["omitted"], out var omitted) || omitted is < 0 or > int.MaxValue ||
            !JsonSchemaValidator.TryGetString(doc["scene"], out var scene) ||
            !JsonSchemaValidator.TryGetString(doc["build"], out var build) ||
            !JsonSchemaValidator.TryGetString(doc["content"], out var content) ||
            doc["deltas"] is not JsonArray times || doc["hashes"] is not JsonArray sums || times.Count != sums.Count)
            throw Bad();
        var deltas = new double[times.Count];
        var hashes = new string[times.Count];
        for (int i = 0; i < times.Count; i++)
        {
            if (!JsonSchemaValidator.TryGetDouble(times[i], out var dt) || dt < 0 || !double.IsFinite(dt) ||
                !JsonSchemaValidator.TryGetString(sums[i], out var hash) || hash.Length != 16 || !hash.All(char.IsAsciiHexDigit))
                throw Bad();
            deltas[i] = dt;
            hashes[i] = hash;
        }
        List<RecordedAsset>? assets = null;
        if (doc.ContainsKey("assets"))
        {
            if (doc["assets"] is not JsonArray entries) throw Bad();
            assets = [];
            foreach (var entry in entries)
            {
                if (entry is not JsonObject item ||
                    !JsonSchemaValidator.TryGetInt64(item["frame"], out var frame) || frame < 0 || frame >= times.Count ||
                    !JsonSchemaValidator.TryGetInt64(item["handle"], out var handle) || handle is <= 0 or > uint.MaxValue ||
                    !JsonSchemaValidator.TryGetString(item["outcome"], out var outcome) ||
                    outcome is not ("loaded" or "released" or "reloaded" or "failed")) throw Bad();
                assets.Add(new((int)frame, (uint)handle, outcome));
            }
        }
        return new((uint)seed, scene, build, content, deltas, hashes, (int)omitted, assets);
    }
}

/// <summary>Opt-in recording from the first Step. Text, IME, clipboard data and file drops never enter the script.</summary>
public sealed class GameplayRecorder
{
    private readonly App _app;
    private readonly bool _hasInput;
    private readonly List<RunScriptStep> _steps = [];
    private readonly List<double> _deltas = [];
    private readonly List<string> _hashes = [];
    private readonly RunRecording _info;
    private readonly List<RecordedAsset> _assets = [];
    private readonly HashSet<(string Window, string Code)> _privateKeys = [];
    private long _assetCursor;
    private int _omitted;

    public GameplayRecorder(App app, uint seed, string scene = "", string build = "", string content = "")
    {
        if (app.Mode != AppMode.Play || app.World.GetResourceWords(CoreResources.Time)[2] != 0)
            throw new InvalidOperationException("Recording must start before the first Play Step.");
        _app = app;
        _hasInput = app.Registry.GetEntry(ResourceDefinition.Kind, HostInputPlugin.InputFrame.Id) is not null;
        _info = new(seed, scene, build, content, [], [], 0);
        _assetCursor = app.Assets.Changes.End;
        app.OnStep(Record);
    }

    public RunScript Snapshot() => new(RunScript.CurrentFormat, _steps.ToArray(),
        _info with { Deltas = _deltas.ToArray(), Hashes = _hashes.ToArray(), Omitted = _omitted, Assets = _assets.ToArray() });

    private void Record()
    {
        var world = _app.World;
        if (_hasInput && world.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame) is { } frame)
        {
            var events = new JsonArray();
            for (int index = 0; index < frame.Events.Count; index++)
            {
                var input = frame.Events[index];
                if (input is KeyInputEvent key)
                {
                    var id = (key.Window, key.Code);
                    // A key typed into a field can be released after the field has lost focus.
                    if (key.Phase == KeyPhase.Down && !key.Repeat)
                    {
                        if (frame.IsConsumed(index)) _privateKeys.Add(id);
                        else _privateKeys.Remove(id);
                    }
                    if (key.Phase == KeyPhase.Up ? _privateKeys.Remove(id) : frame.IsConsumed(index) || _privateKeys.Contains(id))
                    {
                        _omitted++;
                        continue;
                    }
                }
                if (Encode(input) is { } value)
                {
                    value["window"] = input.Window;
                    events.Add((JsonNode)value);
                }
                else _omitted++;
            }
            if (events.Count > 0)
                _steps.Add(new RunScriptStep(_deltas.Count, "input.send", new JsonObject { ["events"] = events }));
        }
        var feed = _app.Assets.Changes;
        if (feed.End != _assetCursor)
        {
            if (feed.Start > _assetCursor) _omitted++;
            var changes = feed.ReadSince(_assetCursor);
            _assetCursor = changes.Cursor;
            foreach (var change in changes.Records)
                if (change.Event == "renamed") _omitted++;
                else _assets.Add(new(_deltas.Count, change.Handle, change.Event));
        }
        _deltas.Add(_app.Clock.UnscaledDelta);
        _hashes.Add(WorldHasher.Compute(world, _app.Assets.ResolveCanonicalForHash).Hash);
    }

    private static JsonObject? Encode(HostInputEvent input)
    {
        switch (input)
        {
            case KeyInputEvent key:
                return new()
                {
                    ["kind"] = "key", ["phase"] = key.Phase == KeyPhase.Up ? "up" : "down",
                    ["code"] = key.Code, ["repeat"] = key.Repeat, ["modifiers"] = (long)key.Modifiers,
                };
            case PointerInputEvent p:
                var pointer = new JsonObject
                {
                    ["kind"] = "pointer", ["phase"] = p.Phase.ToString().ToLowerInvariant(), ["pointerId"] = (long)p.PointerId,
                    ["x"] = p.X, ["y"] = p.Y, ["button"] = (long)p.Button, ["buttons"] = (long)p.Buttons,
                    ["modifiers"] = (long)p.Modifiers,
                };
                if (p.Dx.HasValue) pointer["dx"] = p.Dx.Value;
                if (p.Dy.HasValue) pointer["dy"] = p.Dy.Value;
                return pointer;
            case WheelInputEvent w:
                return new() { ["kind"] = "wheel", ["x"] = w.X, ["y"] = w.Y, ["dx"] = w.Dx, ["dy"] = w.Dy, ["modifiers"] = (long)w.Modifiers };
            case TouchInputEvent t:
                return new() { ["kind"] = "touch", ["phase"] = t.Phase.ToString().ToLowerInvariant(), ["touchId"] = (long)t.TouchId, ["x"] = t.X, ["y"] = t.Y };
            case GamepadInputEvent pad:
                var axes = new JsonArray();
                foreach (float axis in pad.Axes) axes.Add((JsonNode)(double)axis);
                return new() { ["kind"] = "gamepad", ["gamepadId"] = (long)pad.GamepadId, ["connected"] = pad.Connected, ["buttons"] = (long)pad.Buttons, ["axes"] = axes };
            case FocusInputEvent f:
                return new() { ["kind"] = "focus", ["focused"] = f.Focused, ["background"] = f.Background };
            default:
                return null;
        }
    }
}
