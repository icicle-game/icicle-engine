using System.Runtime.InteropServices;

namespace Icicle.Core;

/// <summary>How a Step is made while the game may go back over it.</summary>
[Flags]
internal enum Take
{
    /// <summary>For the first time and for good.</summary>
    Final = 0,
    /// <summary>With an input that is not certain, so the game may go back over it. What fails in it ends the guess and not the game.</summary>
    Guess = 1,
    /// <summary>Once more, after going back: what this machine alone does in a Step has been done.</summary>
    Again = 2,
}

/// <summary>
/// Has an App make Steps before it is certain what happens in them, go back, and make them again. A Step that is made again differs in
/// nothing but the World: Systems that only this machine has do not run a second time, and what the others say is said once. What turns
/// out not to have happened is not taken back.
/// </summary>
internal sealed class Retakes
{
    /// <summary>For so many Steps something counts as the same, though it now comes a little earlier or later.</summary>
    private const int Near = 12;

    // The guess that the System on this thread is part of.
    [ThreadStatic]
    private static Retakes? _guessing;

    /// <summary>Whether the System on this thread is one that only this machine has; null for what is no System of a game that goes over its Steps.</summary>
    [field: ThreadStatic]
    public static bool? IsOfThisMachine { get; private set; }

    private readonly App _app;
    private readonly ScheduleRuns _runs;
    // Over how many Steps the game may go back.
    private readonly int _most;
    private readonly HashSet<ResourceDefinition> _localResources;
    private readonly WorldImage.Arrays _spare;
    private readonly Dictionary<MessageDefinition, bool[]> _fractions = new(ReferenceEqualityComparer.Instance);

    // What was said in Steps that the game may go back over; and what of it has not come again since the game did.
    private readonly List<(uint Step, Said What)> _said = [];
    private readonly List<(uint Step, Said What)> _open = [];
    // What a guess has asked for that goes out of the game for good, and waits until its Step is certain.
    private readonly List<(uint Step, Action Act)> _later = [];
    // The World that what draws saw last, while the game is on its way back there.
    private WorldImage? _seen;
    private readonly Glide _glide;
    private uint _step;
    // The Step whose first try did not come to its end.
    private uint? _missed;
    private Take _take;
    private volatile bool _hasFailed;

    /// <summary>Something that a Step told the outside, such as a line of the log.</summary>
    internal readonly record struct Said(string Who, string What, ulong Words = 0);

    /// <param name="images">How many images there are at once.</param>
    public Retakes(App app, ScheduleRuns runs, int images)
    {
        (_app, _runs, _most, _spare, _glide) = (app, runs, images, new(images + 2), new(app.World));
        _localResources = [.. app.Registry.GetEntries(ResourceDefinition.Kind).Select(static entry => entry.Value).Where(static resource => resource is { IsObject: false, IsLocal: true })];
        runs.Join(this);
        app.Assets.OwnEvents = new((message, words) => runs.Send(message, words), CoreMessages.AssetEvent);
    }

    public bool IsGuess => _take.HasFlag(Take.Guess);
    public bool IsAgain => _take.HasFlag(Take.Again);

    /// <summary>Whether the first try of this Step did not come to its end, so that what only this machine has and did not run then runs now.</summary>
    public bool IsRest => IsAgain && _step == _missed;

    /// <summary>How the next Step is made that <see cref="App.Step(double)"/> is asked for, and the input that makes it certain; null when the App has all of it.</summary>
    public (Take Take, HostInputEvent? Input) Next { get; set; }

    /// <summary>Called after a Step in the place of one that had come to its end. Of any other, <see cref="App.OnStep"/> tells.</summary>
    public event Action? MadeAgain;

    /// <summary>Called with the input of the oldest Step that was not certain yet: as it was made, it is for good. For one that is certain from the beginning, before it is made.</summary>
    public event Action<HostInputEvent?>? Settled;

    /// <summary>Says that the oldest guess was right.</summary>
    /// <param name="step">The number that the Time had in it.</param>
    public void Settle(uint step, HostInputEvent? input)
    {
        Settled?.Invoke(input);
        for (var i = 0; i < _later.Count;)
        {
            if (_later[i].Step > step) i++;
            else
            {
                var act = _later[i].Act;
                _later.RemoveAt(i);
                act();
            }
        }
    }

    /// <summary>Whether the guess that is under way, or the last one, came to nothing.</summary>
    public bool HasFailed => _hasFailed;

    /// <summary>
    /// Ends a guess at something that cannot be taken back, such as a new Asset: the Step is made once its input is certain. Does nothing
    /// in any other Step, and nothing for a System that only this machine has.
    /// </summary>
    public static void RefuseGuess()
    {
        if (_guessing is not { } guess) return;
        guess._hasFailed = true;
        throw new InvalidOperationException("This cannot be taken back, so it waits until it is certain.");
    }

    /// <summary>Does what cannot be taken back and can wait, such as to save: at once, or for a guess when its Step is certain.</summary>
    public static void WhenCertain(Action act)
    {
        if (_guessing is not { } guess)
        {
            act();
            return;
        }
        lock (guess._later) guess._later.Add((guess._step, act));
    }

    /// <inheritdoc cref="WhenCertain(Action)"/>
    /// <returns>Ends with what <paramref name="act"/> returns, and never when it turned out not to happen.</returns>
    public static Task<T> WhenCertain<T>(Func<Task<T>> act)
    {
        if (_guessing is null) return act();
        var done = new TaskCompletionSource<Task<T>>(TaskCreationOptions.RunContinuationsAsynchronously);
        WhenCertain(() => done.SetResult(act()));
        return done.Task.Unwrap();
    }

    /// <inheritdoc cref="WhenCertain{T}(Func{Task{T}})"/>
    public static Task WhenCertain(Func<Task> act) => WhenCertain(async () =>
    {
        await act().ConfigureAwait(false);
        return true;
    });

    /// <summary>All that the next Step goes by and the other machines have too. The memory of images that are given back serves again.</summary>
    public StepImage Capture(StepImage? previous) => _app.Capture(previous, _spare, ofAll: true);

    /// <summary>Gives back an image that nothing goes back to any more.</summary>
    /// <param name="beside">The only one there still is that was taken right before or after it: they share memory.</param>
    public void Drop(StepImage image, StepImage? beside)
    {
        image.Dispose();
        _spare.Add(image.World, beside?.World);
    }

    /// <summary>Goes back. The Steps from there to where the game was are to be made again.</summary>
    /// <param name="isLate">False right after a guess that failed: there is no picture of it, and only who ran before it failed has seen it.</param>
    public void GoBack(StepImage image, bool isLate = true)
    {
        var world = _app.World;
        var half = !isLate && _seen is null ? world.Capture(null, _spare) : null;
        if (isLate && _seen is null)
        {
            _seen = world.Capture(null, _spare);
            _glide.Note();
        }
        var kept = _localResources.Select(resource => (resource, world.GetResourceWords(resource).ToArray())).ToArray();
        _app.GoBack(image, soon: true);
        _hasFailed = false;
        foreach (var (resource, words) in kept) words.CopyTo(world.GetResourceWords(resource));
        if (half is not null) Tell(half, isOfAll: false);
        var step = world.GetResource(CoreResources.Time).Frame;
        _later.RemoveAll(act => act.Step >= step);
        for (var i = _said.Count - 1; i >= 0; i--)
        {
            if (_said[i].Step < step) continue;
            _open.Add(_said[i]);
            _said.RemoveAt(i);
        }
    }

    /// <summary>Makes a Step. False when it was a guess that came to nothing: the World is half-way then, and has to go back.</summary>
    public bool Step(double dt, bool draw, Take take, HostInputEvent? input = null)
    {
        (_take, _hasFailed) = (take, false);
        _step = _app.World.GetResource(CoreResources.Time).Frame;
        Forget(_said, Math.Max(Near, _most));
        Forget(_open, Near);
        if (!IsGuess) Settled?.Invoke(input);
        if (!IsAgain || IsRest) Look();
        // An Asset that has come waits for a Step that is certain, since it does not go back.
        _app.Assets.Admits = (!IsGuess, !IsAgain || IsRest);
        try
        {
            if (!_app.Step(dt, draw, this))
            {
                if (!IsAgain) _missed = _step;
                return false;
            }
            if (IsRest) _missed = null;
            else if (IsAgain) MadeAgain?.Invoke();
            return true;
        }
        finally
        {
            _app.Assets.Admits = (true, true);
            _take = Take.Final;
        }
    }

    /// <summary>Has what draws and hears look at all that differs from what it saw before the game went back.</summary>
    private void Look()
    {
        if (_seen is not { } seen) return;
        _seen = null;
        Tell(seen, isOfAll: true);
        _glide.Compare();
    }

    /// <param name="isOfAll">Whether all that is of this machine alone has seen it, and not only what ran in the last Step.</param>
    private void Tell(WorldImage seen, bool isOfAll)
    {
        var now = _app.World.NoteDifferences(seen, _spare, (component, isAdded, entity) => _runs.Tell(component, isAdded, entity, isOfAll));
        _runs.Look(_app.World.Comparisons, isOfAll);
        _spare.Add(seen, now);
        _spare.Add(now, null);
    }

    /// <summary>To be called before the World is drawn: what the others move is not where the last picture would have it, and glides there.</summary>
    public void BeginPicture(double dt)
    {
        if (IsAgain && !IsRest) return;
        Look();
        _glide.Lay((float)dt);
    }

    /// <summary>To be called when the World is drawn.</summary>
    public void EndPicture() => _glide.TakeOff();

    private void Forget(List<(uint Step, Said What)> said, int after)
    {
        for (var i = said.Count - 1; i >= 0; i--) if (said[i].Step + after < _step) said.RemoveAt(i);
    }

    /// <summary>Runs a System that only this machine has.</summary>
    public static void RunLocal(SystemDefinition system, SystemContext context, IReadOnlyList<QuerySlice>? slices)
    {
        IsOfThisMachine = true;
        try { system.RunBody(context, slices); }
        finally { IsOfThisMachine = null; }
    }

    /// <summary>Does for a System what it has asked for, on any thread.</summary>
    public static T On<T>(bool isOfThisMachine, Func<T> act)
    {
        var before = IsOfThisMachine;
        IsOfThisMachine = isOfThisMachine;
        try { return act(); }
        finally { IsOfThisMachine = before; }
    }

    /// <summary>Runs a System that all machines have.</summary>
    public void Try(SystemDefinition system, SystemContext context, IReadOnlyList<QuerySlice>? slices)
    {
        if (IsGuess)
        {
            if (_hasFailed) return;
            _guessing = this;
        }
        IsOfThisMachine = false;
        try { system.RunBody(context, slices); }
        // When it is no guess any more, it fails again and is reported.
        catch (Exception) when (IsGuess) { _hasFailed = true; }
        finally { (_guessing, IsOfThisMachine) = (null, null); }
    }

    /// <summary>Does what Systems have asked for with <see cref="Commands"/>.</summary>
    public void Try(Commands commands)
    {
        if (IsGuess && _hasFailed) return;
        IsOfThisMachine = false;
        try { commands.Replay(_app.World); }
        catch (Exception) when (IsGuess) { _hasFailed = true; }
        finally { IsOfThisMachine = null; }
    }

    /// <summary>Whether this is new; if it was said before the game went back, it is not.</summary>
    public bool IsNew(in Said what)
    {
        var at = -1;
        for (var i = 0; at < 0 && i < _open.Count; i++) if (_open[i].What == what) at = i;
        if (at >= 0) _open.RemoveAt(at);
        if (IsGuess) _said.Add((_step, what));
        return at < 0;
    }

    /// <summary>Takes from a reader of a local System what it has read before the game went back. What is left it reads now or, if it is left out, when it runs next.</summary>
    public void Sift(string system, MessageReader reader)
    {
        var message = reader.Message;
        if (!IsAgain && _open.Count == 0) return;
        for (var (at, to) = reader.Window; at < to; at++)
        {
            var words = _app.World.Messages.WordsAt(message, at);
            if (IsNew(KeyOf(system, message, words))) reader.AddLate(words);
        }
        reader.SkipWindow();
    }

    /// <summary>Remembers what a local System has read in a guess.</summary>
    public void Remember(string system, MessageReader reader)
    {
        if (!IsGuess || reader.Message.Tracks is not null) return;
        for (var (at, to) = reader.Window; at < to; at++) _said.Add((_step, KeyOf(system, reader.Message, _app.World.Messages.WordsAt(reader.Message, at))));
    }

    /// <summary>Two Messages that differ in a fraction alone, such as the place where it happened, tell the same.</summary>
    private Said KeyOf(string system, MessageDefinition message, ReadOnlySpan<uint> words)
    {
        ref var fractions = ref CollectionsMarshal.GetValueRefOrAddDefault(_fractions, message, out _);
        fractions ??= message.Schema.Fractions();
        var hash = 14695981039346656037UL;
        for (var i = 0; i < fractions.Length; i++) if (!fractions[i]) hash = (hash ^ words[i]) * 1099511628211UL;
        return new(system, message.Id, hash);
    }
}
