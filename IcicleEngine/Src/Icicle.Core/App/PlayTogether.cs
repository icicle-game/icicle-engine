namespace Icicle.Core;

/// <summary>One game for several Apps of this process, each as if it ran at another place.</summary>
/// <param name="Players">How many.</param>
/// <param name="Start">What each App begins with.</param>
/// <param name="Delay">Milliseconds from an App to the relay between them, and as many back.</param>
/// <param name="Jitter">Up to how many milliseconds longer it takes now and then.</param>
/// <param name="Loss">How many of a hundred packets are lost and sent again.</param>
/// <param name="InTurns">Whether the Apps make one Step each by turns, so that none plays a Step before all have told what they do in it.</param>
public sealed record PlayTogether(int Players, StartData Start, double Delay = 0, double Jitter = 0, double Loss = 0, bool InTurns = false);

/// <summary>A Plugin that can put several Apps of one process into one game; the Editor and <c>icicle run</c> ask it to.</summary>
public interface IPlaysTogether
{
    /// <summary>
    /// What to start each App with, one after the other: the first is player 1. The game begins once all have started, its time goes
    /// on only while they are driven, and the first difference between their Worlds stops them all.
    /// </summary>
    IReadOnlyList<StartData> Together(PlayTogether game);
}
