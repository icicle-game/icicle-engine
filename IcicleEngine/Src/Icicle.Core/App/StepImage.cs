namespace Icicle.Core;

/// <summary>
/// An Object Resource that is no state of the game, but that the next Step goes by, such as the keys held: a <see cref="StepImage"/>
/// has a copy of it.
/// </summary>
public interface IGoesBack
{
    /// <summary>A copy of what it holds between two Steps, which nothing changes any more.</summary>
    object Capture();

    /// <summary>Makes it as it was when it gave <paramref name="image"/>, which can be used again.</summary>
    void GoBack(object image);
}

/// <summary>
/// All that the next Step of an <see cref="App"/> goes by: the World, the Messages, what each System has seen of both, and every
/// Object Resource that <see cref="IGoesBack"/>. What the game keeps elsewhere does not go back, which a <see cref="SyncTest"/>
/// finds; neither does the input that waits for the next Step.
/// </summary>
public sealed class StepImage
{
    internal StepImage(WorldImage world, MessageStore.LogImage[] messages, ScheduleRuns.Image systems, (IGoesBack Resource, object Was)[] objects, bool ranStartup) =>
        (World, Messages, Systems, Objects, RanStartup) = (world, messages, systems, objects, ranStartup);

    internal WorldImage World { get; }
    internal MessageStore.LogImage[] Messages { get; }
    internal ScheduleRuns.Image Systems { get; }
    internal (IGoesBack Resource, object Was)[] Objects { get; }
    internal bool RanStartup { get; }
}
