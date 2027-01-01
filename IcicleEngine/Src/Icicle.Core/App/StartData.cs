namespace Icicle.Core;

/// <summary>
/// What an App begins with. The same build with the same of it and the same input makes the same Steps, on each machine; so
/// <see cref="IHost.StartAgainAsync"/> begins a round that several players share, or a level from its start.
/// </summary>
public sealed class StartData : IResource<StartData>
{
    /// <summary>The most bytes of <see cref="Data"/>.</summary>
    public const int MaxBytes = 64 * 1024;

    public static ResourceDefinition<StartData> Definition { get; } = ResourceDefinition.DefineObject<StartData>("icicle.StartData", state: false, local: false);

    /// <param name="seed">Decides the random numbers of the game.</param>
    /// <param name="data">What the game wants to know at its start, such as the level or a save; it alone knows what the bytes mean.</param>
    public StartData(uint seed, ReadOnlyMemory<byte> data = default)
    {
        if (data.Length > MaxBytes) throw new ArgumentException($"The data for the start is {data.Length} bytes long and may have {MaxBytes}.", nameof(data));
        (Seed, Data) = (seed, data);
    }

    /// <summary>Decides the random numbers of the game.</summary>
    public uint Seed { get; }

    /// <summary>What the game gave for its start; empty when it was opened and not started again.</summary>
    public ReadOnlyMemory<byte> Data { get; }

    /// <summary>What a Plugin of the App before hands to the same one of the next. It is part of no recording.</summary>
    internal object? Carried { get; init; }
}
