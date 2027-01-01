namespace Icicle.Core;

/// <summary>A Step that is to be made.</summary>
/// <param name="Dt">How long it is, in seconds.</param>
/// <param name="Draw">Whether it is drawn. One that is not leaves the picture as it was, and the World comes out the same.</param>
public readonly record struct StepPlan(double Dt, bool Draw = true)
{
    internal Take Take { get; init; }

    /// <summary>What all players do in it, as it is certain; null for a guess, and where there is one player.</summary>
    internal HostInputEvent? Sealed { get; init; }

    /// <summary>What the player did in it the first time, which the interface had left alone and does not see now; null for what he has done since the last Step.</summary>
    internal IReadOnlyList<HostInputEvent>? Events { get; init; }

    /// <summary>The Assets that came in it the first time: these come, in this order, and no other; null for all that are there.</summary>
    internal IReadOnlyList<uint>? Assets { get; init; }
}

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
    /// <summary>With <see cref="Again"/>: the first try did not come to its end, so what only this machine has and did not run then runs now.</summary>
    Rest = 4,
    /// <summary>
    /// Once more from the beginning, after all went back, also what this machine alone has: every System runs again. What they say was said the
    /// first time. What they ask of the Host they ask again: a save ends with the same content, and a Host starts again for the first who asks.
    /// </summary>
    Whole = 8,
}
