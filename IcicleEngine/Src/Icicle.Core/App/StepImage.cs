namespace Icicle.Core;

/// <summary>
/// An Object Resource that is no state of the game, but that the next Step goes by, such as the keys held: a <see cref="StepImage"/>
/// has a copy of it.
/// </summary>
public interface IGoesBack
{
    /// <summary>
    /// A copy of what it holds between two Steps, which nothing changes any more. When it is an <see cref="IDisposable"/>, it is
    /// disposed with its <see cref="StepImage"/>, so that its memory can serve the next one.
    /// </summary>
    object Capture();

    /// <summary>Makes it as it was when it gave <paramref name="image"/>, which can be used again.</summary>
    void GoBack(object image);

    /// <summary>
    /// Whether it is another at each player, such as the keys held: it stays as it is when a game for several goes back because one of
    /// them did something else than was thought.
    /// </summary>
    internal bool IsLocal => false;
}

/// <summary>
/// All that the next Step of an <see cref="App"/> goes by: the World, the Messages, what each System has seen of both, and every
/// Object Resource that <see cref="IGoesBack"/>. What the game keeps elsewhere does not go back, which a <see cref="SyncTest"/>
/// finds; neither does the input that waits for the next Step.
/// Dispose it once nothing goes back to it any more: until then, or until the App ends, physics keeps memory outside .NET for it.
/// </summary>
public sealed class StepImage : IDisposable
{
    private (IGoesBack Resource, object Was)[]? _objects;

    internal StepImage(WorldImage world, MessageStore.LogImage[] messages, ScheduleRuns.Image systems, (IGoesBack Resource, object Was)[] objects, bool ranStartup) =>
        (World, Messages, Systems, _objects, RanStartup) = (world, messages, systems, objects, ranStartup);

    internal WorldImage World { get; }
    internal MessageStore.LogImage[] Messages { get; }
    internal ScheduleRuns.Image Systems { get; }
    internal (IGoesBack Resource, object Was)[] Objects => _objects ?? throw new ObjectDisposedException(nameof(StepImage));
    internal bool RanStartup { get; }

    /// <summary>Call it between two Steps. Other images stay as they are.</summary>
    public void Dispose()
    {
        foreach (var (_, was) in _objects ?? []) (was as IDisposable)?.Dispose();
        _objects = null;
    }
}
