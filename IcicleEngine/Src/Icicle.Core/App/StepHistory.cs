using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>Something that changed the game after <paramref name="Step"/> and that no run from its start would do again.</summary>
/// <param name="Kind"><c>edit</c> for a Component of an Entity, <c>console</c> for a line of the Dev Console, <c>reload</c> for an Asset, <c>save</c> for what the game stored, or <c>call</c> for another protocol method.</param>
/// <param name="What">The name of it.</param>
/// <param name="Of">The Entity whose Component it is, null for the other kinds.</param>
public sealed record MissedChange(uint Step, string Kind, string What, string? Of = null);

/// <summary>
/// The World after each of the last Steps of a Play App, to look at them again: see <see cref="App.KeepHistory"/>. A Step has the
/// number that <c>icicle.Time</c> has after it. The oldest go once all take more than <see cref="Limit"/>.
/// </summary>
public sealed class StepHistory
{
    public const long DefaultLimit = 256L << 20;
    private const int HashEvery = 60;

    private readonly App _app;
    private readonly Dictionary<uint, WorldImage> _images = [];
    private readonly WorldImage.Arrays _spare = new();
    // Null for an App that had run before: nobody knows how it came to where it was.
    private readonly GameplayRecorder? _recorder;
    private long _assetsSeen;

    internal StepHistory(App app, long limit)
    {
        (_app, Limit) = (app, limit);
        _assetsSeen = app.Assets.Changes.End;
        if (app.World.GetResource(CoreResources.Time).Frame == 0)
            _recorder = new(app, app.Seed, whole: true, hashEvery: HashEvery);
    }

    /// <summary>The most bytes to keep.</summary>
    public long Limit { get; }

    /// <summary>The bytes that the Steps kept take.</summary>
    public long Bytes { get; private set; }

    /// <summary>The oldest Step kept, 0 for none.</summary>
    public uint First { get; private set; }

    /// <summary>The newest Step kept, 0 for none.</summary>
    public uint Last { get; private set; }

    /// <summary>The Step that the World shows now, null in the present.</summary>
    public uint? Shown { get; private set; }

    /// <summary>The first change that a run from the start would miss, null while there is none.</summary>
    public MissedChange? Missing { get; private set; }

    /// <summary>The last Step that the game can continue from, 0 for none.</summary>
    public uint ContinuesTo => _recorder is null ? 0 : Math.Min(Missing?.Step ?? Last, (uint)_recorder.Count);

    /// <summary>How far a run up to the Step shown has come that is to take the place of this App, null while there is none.</summary>
    public uint? Continuing => _ran < 0 ? null : (uint)_ran;

    private CancellationTokenSource? _continuation;
    // Written by the thread that runs, read by the App's own.
    private volatile int _ran = -1;

    /// <summary>
    /// Shows <paramref name="step"/> as it was, with the same Entities, or the present again, bit for bit, with null. Only what
    /// draws runs meanwhile, and the next Step first returns to the present. Ends a run that was to continue from the Step shown.
    /// </summary>
    public void Show(uint? step) => _app.BetweenSteps(() =>
    {
        StopContinuing();
        if (step is { } past)
        {
            if (!_images.TryGetValue(past, out var image))
                throw IcicleError.InvalidParams("step", Last == 0 ? "is not kept: no Step has been yet" : $"is not kept: the Steps {First} to {Last} are");
            _app.World.Show(image);
        }
        else if (Shown is null)
        {
            return;
        }
        else
        {
            _app.World.Return();
        }
        Shown = step;
        _app.DrawAnew();
    });

    /// <summary>Throws while a past Step is shown, for what would write into it.</summary>
    internal void RequirePresent()
    {
        if (Shown is { } step)
            throw new IcicleError(IcicleErrorCodes.BadState, $"Step {step} of the past is shown: return to the present to change something.", hint: "play.show_step with step null returns.");
    }

    /// <summary>
    /// Has <paramref name="build"/> make an App that has come to the Step shown by playing it all again, and returns what that
    /// returns. The function it gets runs the new App, which must be as this one was before its first Step, up to there.
    /// Showing another Step, letting this App go on or disposing it ends the run. So does the first Step that comes out
    /// different: the World Hash is compared every 60th Step and at the last.
    /// </summary>
    public async Task<T> ContinueAsync<T>(Func<Func<App, Task>, CancellationToken, Task<T>> build, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(build);
        RunScript script = null!;
        CancellationToken ended = default;
        _app.BetweenSteps(() =>
        {
            script = BeginContinuing();
            _continuation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            ended = _continuation.Token;
        });
        var last = script.Recording!.Deltas.Count;
        try
        {
            return await build(app => PlayAgainAsync(app, script, last, ended), ended).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IcicleError(IcicleErrorCodes.Conflict, $"The game no longer shows Step {last}, so it does not continue from there.");
        }
        finally
        {
            _app.TryBetweenSteps(EndContinuing);
        }
    }

    private async Task PlayAgainAsync(App app, RunScript script, int last, CancellationToken cancellationToken)
    {
        app.KeepHistory();
        var runner = new ScriptRunner(app, script, new RunScriptOptions(DrawEvery: HashEvery));
        while (runner.Frame < last)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                _ran = await runner.StepFrameAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (IcicleError differs) when (differs.Code == IcicleErrorCodes.InvalidScript)
            {
                throw new IcicleError(IcicleErrorCodes.BadState,
                    $"Played again, the game was not the same at Step {Math.Max(runner.Frame, _ran + 1)}, so it cannot continue from Step {last}.",
                    hint: "Something in it goes by what is not recorded, such as the clock of the computer, a file or the network.", innerException: differs);
            }
        }
    }

    private RunScript BeginContinuing()
    {
        if (Shown is not { } step)
            throw new IcicleError(IcicleErrorCodes.BadState, "No past Step is shown, so there is none to continue from.", hint: "Show one with play.show_step.");
        if (Continuing is not null)
            throw new IcicleError(IcicleErrorCodes.BadState, $"A run up to Step {step} is under way already.");
        if (step > ContinuesTo)
        {
            throw new IcicleError(IcicleErrorCodes.BadState, Missing is { } missing
                ? $"{missing.Kind switch
                {
                    "edit" => $"{missing.What} of {missing.Of} was changed",
                    "console" => $"\"{missing.What}\" was run in the Dev Console",
                    "reload" => $"{missing.What} was loaded again",
                    "save" => $"The game saved \"{missing.What}\"",
                    _ => $"{missing.What} was called",
                }} at Step {missing.Step}, which a run from the start does not do again: continuing is possible up to there."
                : "The App did not keep its Steps from the first one on, so no run can come to this one.");
        }
        var script = _recorder!.Snapshot((int)step);
        string[] hashes = [.. script.Recording!.Hashes];
        hashes[^1] = WorldHasher.Compute(_app.World, _app.Assets.ResolveCanonicalForHash).Hash;
        _ran = 0;
        return script with { Recording = script.Recording with { Hashes = hashes } };
    }

    // What waits for it ends on another thread, not in this turn.
    internal void StopContinuing() => _ = _continuation?.CancelAsync();

    private void EndContinuing()
    {
        _ran = -1;
        _continuation?.Dispose();
        _continuation = null;
    }

    /// <summary>Notes that a run from the start would not do <paramref name="what"/> again. <paramref name="kind"/> is one of <see cref="MissedChange.Kind"/>.</summary>
    public void Missed(string kind, string what)
    {
        var step = _app.World.GetResource(CoreResources.Time).Frame;
        // The game saves in the middle of a Step, and the one before is the last without it.
        Missing ??= new(kind == "save" && step > 0 ? step - 1 : step, kind, what);
    }

    private void MissReloads(uint step)
    {
        var feed = _app.Assets.Changes;
        if (feed.End == _assetsSeen) return;
        var changes = feed.ReadSince(_assetsSeen);
        _assetsSeen = changes.Cursor;
        // It came in this Step, so the one before is the last that a run from the start comes to. What the game made, it makes again.
        if (changes.Records.FirstOrDefault(static change => change is { Event: "reloaded", FromCode: false }) is { } reloaded) Missing ??= new(step - 1, "reload", reloaded.Ref);
    }

    /// <summary>Takes note of a protocol call that was answered.</summary>
    internal void Called(InspectionMethodDefinition method, JsonObject parameters)
    {
        if (method.Effect == InspectionEffect.Write)
        {
            if (Edited(parameters["ops"] is JsonArray { Count: > 0 } ops && ops[0] is JsonObject first ? first : parameters) is var (component, name)) Missing ??= new(_app.World.GetResource(CoreResources.Time).Frame, "edit", component, name);
            else Missed("call", method.Id);
        }
        // The interface of the game is laid out and hit in the size of its Window.
        else if (method.Id is "render.set_window_size" or "render.set_enabled")
        {
            _recorder?.Call(method.Id, parameters);
        }
    }

    // The Component and the Entity of a change of one Entity's Components.
    private (string Component, string Entity)? Edited(JsonObject change)
    {
        if (change["components"] is not JsonObject { Count: > 0 } components || change["entity"] is not { } entity) return null;
        var name = entity.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? entity.GetValue<string>()
            : ValueCodec.TryDecodeEntityId(entity, out var id) && _app.World.Alive(id) && _app.World.GetObject<string>(id, CoreComponents.SceneId) is { Length: > 0 } sceneId
                ? sceneId
                : $"Entity {entity.ToJsonString()}";
        var component = components.First().Key;
        return (component[(component.LastIndexOf('.') + 1)..], name);
    }

    internal void Record()
    {
        var step = _app.World.GetResource(CoreResources.Time).Frame;
        // A Scene that sets the clock begins another history.
        if (step != Last + 1) Clear();
        MissReloads(step);
        var image = _app.World.Capture(_images.GetValueOrDefault(Last), _spare);
        _images[step] = image;
        Bytes += image.OwnBytes;
        Last = step;
        if (First == 0) First = step;
        while (Bytes > Limit && First < Last)
        {
            _images.Remove(First, out var oldest);
            var next = _images[++First];
            // What the two share is the next one's alone now.
            Bytes += next.Bytes - next.OwnBytes - oldest!.Bytes;
            _spare.Add(oldest, next);
        }
    }

    /// <summary>Drops the Steps that the game went back over.</summary>
    internal void Forget()
    {
        for (var now = _app.World.GetResource(CoreResources.Time).Frame; Last > now && Last > First; Last--)
        {
            _images.Remove(Last, out var newest);
            Bytes -= newest!.OwnBytes;
            _spare.Add(newest, _images[Last - 1]);
        }
    }

    internal void Clear()
    {
        _images.Clear();
        _spare.Clear();
        (First, Last, Bytes) = (0, 0, 0);
    }
}
