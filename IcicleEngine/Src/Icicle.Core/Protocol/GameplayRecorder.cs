using System.Text.Json.Nodes;

namespace Icicle.Core.Protocol;

public readonly record struct RecordedAsset(int Frame, uint Handle, string Outcome);

/// <summary>Session metadata and checksums, indexed by completed Step starting at zero. A checksum is empty for a Step that has none.</summary>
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

/// <summary>
/// Opt-in recording from the first Step. Text, IME, clipboard data and file drops never enter the script, but for a
/// whole one, which must not leave the process.
/// </summary>
public sealed class GameplayRecorder
{
    private readonly App _app;
    private readonly bool _hasInput;
    private readonly bool _whole;
    private readonly int _hashEvery;
    private readonly List<RunScriptStep> _calls = [];
    private readonly List<(int Frame, List<HostInputEvent> Events)> _inputs = [];
    private readonly List<double> _deltas = [];
    private readonly List<string> _hashes = [];
    private readonly RunRecording _info;
    private readonly List<RecordedAsset> _assets = [];
    private readonly HashSet<(string Window, string Code)> _privateKeys = [];
    private long _assetCursor;
    private int _omitted;

    /// <param name="hashEvery">Every how many Steps one World Hash is taken.</param>
    public GameplayRecorder(App app, uint seed, string scene = "", string build = "", string content = "", bool whole = false, int hashEvery = 1)
    {
        if (app.Mode != AppMode.Play || app.World.GetResource(CoreResources.Time).Frame != 0)
            throw new InvalidOperationException("Recording must start before the first Play Step.");
        (_app, _whole, _hashEvery) = (app, whole, hashEvery);
        _hasInput = app.Registry.GetEntry(ResourceDefinition.Kind, HostInputPlugin.InputFrame.Id) is not null;
        _info = new(seed, scene, build, content, [], [], 0);
        _assetCursor = app.Assets.Changes.End;
        app.OnStep(Record);
    }

    /// <summary>What was recorded, of the first <paramref name="steps"/> Steps alone when given.</summary>
    public RunScript Snapshot(int steps = int.MaxValue) => new(RunScript.CurrentFormat,
        [
            .. _calls.Where(call => call.Frame < steps),
            .. _inputs.Where(input => input.Frame < steps).Select(static input =>
                new RunScriptStep(input.Frame, "input.send", new JsonObject { ["events"] = new JsonArray([.. input.Events.Select(HostInputCodec.Encode)]) })),
        ],
        _info with
        {
            Deltas = [.. _deltas.Take(steps)], Hashes = [.. _hashes.Take(steps)], Omitted = _omitted, Assets = [.. _assets.Where(asset => asset.Frame < steps)],
        });

    /// <summary>Records a call between two Steps, which a replay repeats before the later one.</summary>
    internal void Call(string method, JsonObject parameters) => _calls.Add(new(_deltas.Count, method, (JsonObject)parameters.DeepClone()));

    private void Record()
    {
        var world = _app.World;
        if (_hasInput && world.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame) is { } frame)
        {
            var events = new List<HostInputEvent>();
            for (int index = 0; index < frame.Events.Count; index++)
            {
                var input = frame.Events[index];
                if (_whole)
                {
                    // What the Dev Console or a tool took never came to the game.
                    if (!frame.IsTaken(index)) events.Add(input);
                    continue;
                }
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
                if (input is TextInputEvent or ImeInputEvent or DropInputEvent || frame.IsTaken(index)) _omitted++;
                else events.Add(input);
            }
            if (events.Count > 0) _inputs.Add((_deltas.Count, events));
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
        _hashes.Add(_deltas.Count % _hashEvery == 0 ? WorldHasher.Compute(world, _app.Assets.ResolveCanonicalForHash).Hash : "");
    }
}
