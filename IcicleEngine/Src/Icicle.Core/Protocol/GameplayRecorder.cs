using System.Text.Json.Nodes;

namespace Icicle.Core.Protocol;

public readonly record struct RecordedAsset(int Frame, uint Handle, string Outcome);

/// <summary>Where a published Game ran.</summary>
/// <param name="System">The operating system and its version.</param>
/// <param name="Processor">The kind of processor, and which of its instructions change what .NET computes.</param>
public sealed record RecordedMachine(string System, string Processor, string Graphics, string Executor, int Threads);

/// <summary>What ended a recording.</summary>
/// <param name="Code">What the player was shown.</param>
/// <param name="Step">The Step that failed, counted from 1; 0 when the Game did not start.</param>
/// <param name="Exception">The type alone: its message can hold anything.</param>
/// <param name="Stack">The methods it went through, innermost first.</param>
public sealed record RecordedFailure(string Code, int Step, string Exception, IReadOnlyList<string> Stack);

/// <summary>Session metadata and checksums, indexed by completed Step starting at zero. A checksum is empty for a Step that has none.</summary>
public sealed record RunRecording(uint Seed, string Scene, string Build, string Content,
    IReadOnlyList<double> Deltas, IReadOnlyList<string> Hashes, int Omitted, IReadOnlyList<RecordedAsset>? Assets = null)
{
    /// <summary>What the game was started with beside the seed.</summary>
    public ReadOnlyMemory<byte> Data { get; init; }

    public StartData Start => new(Seed, Data);

    /// <summary>Where it ran, null unless it is of a published Game.</summary>
    public RecordedMachine? Machine { get; init; }
    public RecordedFailure? Failure { get; init; }

    /// <param name="continues">Leaves out what the text it is appended to has said already.</param>
    internal JsonObject Encode(bool continues)
    {
        var doc = new JsonObject();
        if (!continues)
        {
            doc = new JsonObject { ["seed"] = (long)Seed, ["scene"] = Scene, ["build"] = Build, ["content"] = Content };
            if (!Data.IsEmpty) doc["data"] = Convert.ToBase64String(Data.Span);
            if (Machine is { } on)
                doc["machine"] = new JsonObject { ["system"] = on.System, ["processor"] = on.Processor, ["graphics"] = on.Graphics, ["executor"] = on.Executor, ["threads"] = on.Threads };
        }
        if (Deltas.Count > 0)
        {
            var part = new JsonObject { ["deltas"] = new JsonArray([.. Deltas.Select(static dt => (JsonNode)dt)]) };
            if (Hashes.Any(static hash => hash.Length > 0)) part["hashes"] = JsonUtil.StringArray(Hashes);
            if (Omitted > 0) part["omitted"] = (long)Omitted;
            if (Assets is { Count: > 0 })
            {
                part["assets"] = new JsonArray([.. Assets.Select(static entry => (JsonNode)new JsonObject
                {
                    ["frame"] = (long)entry.Frame, ["handle"] = (long)entry.Handle, ["outcome"] = entry.Outcome,
                })]);
            }
            doc["parts"] = new JsonArray((JsonNode)part);
        }
        if (Failure is { } failure)
            doc["failure"] = new JsonObject { ["code"] = failure.Code, ["step"] = failure.Step, ["exception"] = failure.Exception, ["stack"] = JsonUtil.StringArray(failure.Stack) };
        return doc;
    }

    internal static RunRecording Decode(JsonObject doc)
    {
        var fields = new JsonFields(doc, error: static (path, why) => new IcicleError(IcicleErrorCodes.InvalidScript, $"Invalid gameplay recording: \"{path}\" {why}.", path: $"recording.{path}"));
        var deltas = new List<double>();
        var hashes = new List<string>();
        var assets = new List<RecordedAsset>();
        var omitted = 0;
        foreach (var part in fields.ObjectsOrNull("parts") ?? [])
        {
            var first = deltas.Count;
            foreach (var dt in part.Numbers("deltas")) deltas.Add(double.IsFinite(dt) && dt >= 0 ? dt : throw part.Invalid("deltas", "must be seconds"));
            var sums = part.StringsOrNull("hashes") ?? [.. Enumerable.Repeat("", deltas.Count - first)];
            if (sums.Length != deltas.Count - first || !sums.All(static hash => hash.Length is 0 or 16 && hash.All(char.IsAsciiHexDigit)))
                throw part.Invalid("hashes", "must be one World Hash for each Step, or empty");
            hashes.AddRange(sums);
            omitted += part.IntegerOrNull("omitted") is { } count ? count >= 0 ? count : throw part.Invalid("omitted", "must not be negative") : 0;
            foreach (var entry in part.ObjectsOrNull("assets") ?? [])
            {
                var asset = new RecordedAsset(entry.Integer("frame"), entry.Long("handle") is > 0 and <= uint.MaxValue and var handle ? (uint)handle : throw entry.Invalid("handle", "must be a handle"), entry.String("outcome"));
                if (asset.Frame < first || asset.Frame >= deltas.Count) throw entry.Invalid("frame", "must be a Step of its part");
                if (asset.Outcome is not ("loaded" or "released" or "reloaded" or "failed")) throw entry.Invalid("outcome", "is unknown");
                assets.Add(asset);
            }
        }
        var data = new byte[StartData.MaxBytes];
        if (!Convert.TryFromBase64String(fields.StringOrNull("data") ?? "", data, out var length)) throw fields.Invalid("data", $"must be up to {StartData.MaxBytes} bytes in Base64");
        return new(fields.Long("seed") is >= 0 and <= uint.MaxValue and var seed ? (uint)seed : throw fields.Invalid("seed", "must be an unsigned 32-bit integer"),
            fields.String("scene"), fields.String("build"), fields.String("content"), deltas, hashes, omitted, assets)
        {
            Data = data.AsMemory(0, length),
            Machine = fields.ObjectOrNull("machine") is { } on
                ? new(on.String("system"), on.String("processor"), on.String("graphics"), on.String("executor"), on.Integer("threads")) : null,
            Failure = fields.ObjectOrNull("failure") is { } failure
                ? new(failure.String("code"), failure.Integer("step"), failure.String("exception"), failure.Strings("stack")) : null,
        };
    }
}

/// <summary>
/// Opt-in recording from the first Step to the one that fails, which it holds. Text, IME, clipboard data and file drops never
/// enter the script, but for a whole one, which must not leave the process. Of a game that goes back over its Steps it holds those
/// that are certain, as they were made last.
/// </summary>
public sealed class GameplayRecorder
{
    private readonly App _app;
    private readonly bool _hasInput;
    private readonly bool _whole;
    private readonly int _hashEvery;
    private readonly Func<(int Width, int Height, float Scale)>? _windowSize;
    private (int Width, int Height, float Scale) _size;
    private readonly RunRecording _info;
    private Steps _steps = new(0);
    private readonly HashSet<(string Window, string Code)> _privateKeys = [];
    private long _assetCursor;
    private long _step;
    private uint _fills;
    // How many Steps are certain, in a game that goes back over them.
    private int _settled = int.MaxValue;

    /// <param name="hashEvery">Every how many Steps one World Hash is taken.</param>
    /// <param name="windowSize">The size of the main Window in pixels and its scale: the interface of the game is laid out and hit in it.</param>
    public GameplayRecorder(App app, uint seed, string scene = "", string build = "", string content = "", bool whole = false, int hashEvery = 1,
        Func<(int Width, int Height, float Scale)>? windowSize = null)
    {
        if (app.Mode != AppMode.Play || app.World.GetResource(CoreResources.Time).Frame != 0)
            throw new InvalidOperationException("Recording must start before the first Play Step.");
        (_app, _whole, _hashEvery, _windowSize) = (app, whole, hashEvery, windowSize);
        _hasInput = app.Registry.GetEntry(ResourceDefinition.Kind, HostInputPlugin.InputFrame.Id) is not null;
        _info = new(seed, scene, build, content, [], [], 0) { Data = app.Start.Data };
        _assetCursor = app.Assets.Changes.End;
        _step = Stepped;
        if (app.Retakes is { } retakes)
        {
            _settled = 0;
            retakes.Settled += input =>
            {
                if (input is not null) _steps.Inputs.Add((_settled, [input]));
                _settled++;
            };
            retakes.MadeAgain += () =>
            {
                var step = (int)app.World.GetResource(CoreResources.Time).Frame - 1;
                if (Failure is not null) return;
                _steps.Hashes[step - _steps.First] = Hash(step);
                RecordAssets(step);
            };
        }
        app.OnStep(() =>
        {
            // The App also calls after it has drawn again without a Step.
            if (Failure is null && Stepped != _step) Record();
        });
        // What the Editor continues from is a World after a Step.
        if (!whole)
        {
            app.OnStepFailed(failure =>
            {
                if (Failure is not null) return;
                Failure = failure;
                if (_settled > _steps.Done)
                {
                    Record();
                    return;
                }
                // It is recorded from the first time it was made, and those after it never were.
                _steps.SplitAt(_settled);
                _steps.Hashes[^1] = "";
                RecordAssets(_settled - 1);
            });
        }
    }

    /// <summary>What ended the last Step recorded, null while none has failed. Nothing is recorded after it.</summary>
    public Exception? Failure { get; private set; }

    /// <summary>How many Steps were recorded, the one that failed among them.</summary>
    public int Count => Math.Min(_steps.Done, _settled);

    private long Stepped => _app.World.GetObjectResource<StepNumber>(CoreResources.StepNumber)!.Value;

    /// <summary>Consecutive Steps, the first of them after <paramref name="first"/> others.</summary>
    private sealed class Steps(int first)
    {
        public int First => first;
        public readonly List<RunScriptStep> Calls = [];
        public readonly List<(int Frame, List<HostInputEvent> Events)> Inputs = [];
        public readonly List<double> Deltas = [];
        public readonly List<string> Hashes = [];
        public readonly List<RecordedAsset> Assets = [];
        public int Omitted;

        /// <summary>How many Steps there were before the one that comes next.</summary>
        public int Done => first + Deltas.Count;

        /// <summary>Takes away the Steps after the first <paramref name="steps"/> of the game.</summary>
        public Steps SplitAt(int steps)
        {
            var rest = new Steps(steps);
            Move(Calls, rest.Calls, call => call.Frame >= steps);
            Move(Inputs, rest.Inputs, input => input.Frame >= steps);
            Move(Assets, rest.Assets, asset => asset.Frame >= steps);
            var kept = steps - first;
            rest.Deltas.AddRange(Deltas[kept..]);
            rest.Hashes.AddRange(Hashes[kept..]);
            Deltas.RemoveRange(kept, Deltas.Count - kept);
            Hashes.RemoveRange(kept, Hashes.Count - kept);
            return rest;
        }

        private static void Move<T>(List<T> from, List<T> to, Predicate<T> isMoved)
        {
            to.AddRange(from.FindAll(isMoved));
            from.RemoveAll(isMoved);
        }

        public RunScript ToScript(RunRecording info, int steps) => new(RunScript.CurrentFormat,
            [
                .. Calls.Where(call => call.Frame < steps),
                .. Inputs.Where(input => input.Frame < steps).Select(static input =>
                    new RunScriptStep(input.Frame, "input.send", new JsonObject { ["events"] = new JsonArray([.. input.Events.Select(HostInputCodec.Encode)]) })),
            ],
            info with
            {
                Deltas = [.. Deltas.Take(steps)], Hashes = [.. Hashes.Take(steps)], Omitted = Omitted, Assets = [.. Assets.Where(asset => asset.Frame < steps)],
            });
    }

    /// <summary>What was recorded, of the first <paramref name="steps"/> Steps alone when given. Not for a recording that is taken away in pieces.</summary>
    public RunScript Snapshot(int steps = int.MaxValue) => _steps.ToScript(_info, Math.Min(steps, _settled));

    /// <summary>Takes away what was recorded since the last call. What it returns writes that down, on any thread.</summary>
    public Func<RunScript> Take()
    {
        var taken = _steps;
        _steps = taken.SplitAt(Count);
        return () => taken.ToScript(_info, int.MaxValue);
    }

    /// <summary>Records a call between two Steps, which a replay repeats before the later one.</summary>
    internal void Call(string method, JsonObject parameters) => _steps.Calls.Add(new(_steps.Done, method, (JsonObject)parameters.DeepClone()));

    private void Record()
    {
        var world = _app.World;
        _step = Stepped;
        // A minimized Window has no size, and keeps what was laid out in it.
        if (_windowSize?.Invoke() is { Width: > 0, Height: > 0 } size && size != _size)
        {
            _size = size;
            Call(RecordingPlayer.Resize, new JsonObject { ["width"] = size.Width, ["height"] = size.Height, ["scaleFactor"] = ValueCodec.ShortestF32(size.Scale) });
        }
        // A Step can fail before it has taken its input, and then there still is that of the last one.
        if (_hasInput && world.GetObjectResource<InputFrameStore>(HostInputPlugin.InputFrame) is { } frame && frame.Fills != _fills)
        {
            _fills = frame.Fills;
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
                    // The Dev Console is typed into like a field, and takes the press alone.
                    var typed = frame.IsTyped(index) || frame.IsTaken(index);
                    // A key typed into a field can be released after the field has lost focus.
                    if (key.Phase == KeyPhase.Down && !key.Repeat)
                    {
                        if (typed) _privateKeys.Add(id);
                        else _privateKeys.Remove(id);
                    }
                    if (key.Phase == KeyPhase.Up ? _privateKeys.Remove(id) : typed || _privateKeys.Contains(id))
                    {
                        _steps.Omitted++;
                        continue;
                    }
                }
                if (input is TextInputEvent or ImeInputEvent or DropInputEvent || frame.IsTaken(index)) _steps.Omitted++;
                // A name like Enter stays, for the UI goes by it. Anything else is what the key types.
                else events.Add(input is KeyInputEvent { Key: var name } pressed && !(name.Length > 1 && name.All(char.IsAsciiLetterOrDigit)) ? pressed with { Key = "" } : input);
            }
            if (events.Count > 0) _steps.Inputs.Add((_steps.Done, events));
        }
        RecordAssets(_steps.Done);
        _steps.Deltas.Add(_app.Clock.UnscaledDelta);
        // A Step that failed left the World half-way.
        _steps.Hashes.Add(Failure is null ? Hash(_steps.Done - 1) : "");
    }

    private string Hash(int step) => (step + 1) % _hashEvery == 0 ? WorldHasher.Compute(_app.World).Hash : "";

    private void RecordAssets(int step)
    {
        var feed = _app.Assets.Changes;
        if (feed.End == _assetCursor) return;
        if (feed.Start > _assetCursor) _steps.Omitted++;
        var changes = feed.ReadSince(_assetCursor);
        _assetCursor = changes.Cursor;
        foreach (var change in changes.Records)
            if (change.Event == "renamed") _steps.Omitted++;
            else _steps.Assets.Add(new(step, change.Handle, change.Event));
    }
}

/// <summary>Repeats the Steps of a recording in an App: how long each was, which Assets came in it, and that the World is the same after it.</summary>
/// <param name="goOn">Notes the first Step that comes out different, instead of throwing there.</param>
internal sealed class RecordedSteps(App app, RunRecording recording, bool goOn)
{
    private readonly Dictionary<int, RecordedAsset[]>? _assets = recording.Assets?.GroupBy(static asset => asset.Frame).ToDictionary(static g => g.Key, static g => g.ToArray());

    /// <summary>The last Step in which each Asset came.</summary>
    private readonly Dictionary<uint, int>? _last = recording.Assets?.GroupBy(static asset => asset.Handle).ToDictionary(static g => g.Key, static g => g.Max(static asset => asset.Frame));

    public int Count => recording.Deltas.Count;

    /// <summary>The first Step, counted from 1, after which the World or its Assets were not those recorded; null while there is none.</summary>
    public int? Differs { get; private set; }

    /// <summary>The Assets that were there for the last Step and did not come, and of which the recording does not say that they come later.</summary>
    public IReadOnlyList<string> LeftOut { get; private set; } = [];

    /// <summary>Runs the Step after the first <paramref name="done"/>.</summary>
    public void Step(int done, bool draw)
    {
        // Where a changed Game goes another way, the handles of the recording are those of other Assets.
        var due = _assets is null || (Differs is not null && recording.Machine is null) ? null : _assets.GetValueOrDefault(done) ?? [];
        var changes = app.Assets.Changes;
        long cursor = changes.End;
        var handles = due?.Select(static asset => asset.Handle).ToArray();
        LeftOut = handles is null ? [] : app.Assets.LeftOutBy(handle => _last!.TryGetValue(handle, out var step) && step >= done);
        app.Step(new StepPlan(recording.Deltas[done], draw) { Assets = handles });
        if (due is not null && (due.Length != 0 || changes.End != cursor)
            && !changes.ReadSince(cursor).Records.Select(change => new RecordedAsset(done, change.Handle, change.Event)).SequenceEqual(due))
        {
            if (!goOn) throw new IcicleError(IcicleErrorCodes.InvalidScript, $"Asset results diverged at Step {done + 1}.", path: "recording.assets");
            Differs ??= done + 1;
        }
        if (Differs is not null || recording.Hashes[done] is not { Length: > 0 } expected) return;
        var actual = WorldHasher.Compute(app.World).Hash;
        if (actual == expected) return;
        if (!goOn)
            throw new IcicleError(IcicleErrorCodes.InvalidScript, $"Recording diverged at Step {done + 1}. Expected {expected}, got {actual}.", path: $"recording.hashes[{done}]");
        Differs = done + 1;
    }
}

/// <summary>Plays a recording again in an App that was started like the one recorded, also in one without Inspection.</summary>
public sealed class RecordingPlayer
{
    internal const string Resize = "render.set_window_size";

    private readonly App _app;
    private readonly RecordedSteps _steps;
    private readonly Action<int, int, float>? _resize;
    private readonly ILookup<int, RunScriptStep> _calls;

    /// <param name="resize">Gives the main Window the size and scale that it had.</param>
    public RecordingPlayer(App app, RunScript script, Action<int, int, float>? resize = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(script);
        if (script.Recording is not { } recording)
            throw new IcicleError(IcicleErrorCodes.InvalidScript, "The Run Script is not a recording.", path: "recording");
        RefuseOtherCalls(script);
        (_app, _resize) = (app, resize);
        _steps = new(app, recording, goOn: true);
        _calls = script.Steps.ToLookup(static step => step.Frame);
    }

    /// <summary>Throws when the script does more than a player can: press keys and give the Window a size.</summary>
    public static void RefuseOtherCalls(RunScript script)
    {
        if (script.Steps.FirstOrDefault(static step => step.Call is not ("input.send" or Resize)) is { } other)
            throw new IcicleError(IcicleErrorCodes.InvalidScript, $"The recording calls {other.Call}, which no player does.", path: "steps");
    }

    /// <summary>How many Steps there are.</summary>
    public int Count => _steps.Count;

    /// <summary>How many Steps have been.</summary>
    public int Done { get; private set; }

    /// <inheritdoc cref="RecordedSteps.Differs"/>
    public int? Differs => _steps.Differs;

    /// <summary>Runs the next Step once the Assets that have come are ready. What the Game throws in it comes out of here.</summary>
    /// <param name="run">Runs it on the thread that the App belongs to; the calling one without.</param>
    public async Task StepAsync(Func<Action, Task>? run = null, CancellationToken cancellationToken = default)
    {
        await _app.Assets.SettledAsync(cancellationToken).ConfigureAwait(false);
        if (run is null) Step();
        else await run(Step).ConfigureAwait(false);
    }

    private void Step()
    {
        foreach (var call in _calls[Done])
        {
            var fields = new JsonFields(call.Params ?? []);
            if (call.Call == Resize) _resize?.Invoke(fields.Integer("width"), fields.Integer("height"), fields.Float("scaleFactor"));
            else _app.World.Resource<InputFrameStore>().Queue(fields.Objects("events").Select(HostInputCodec.Decode));
        }
        _steps.Step(Done, draw: true);
        Done++;
    }
}
