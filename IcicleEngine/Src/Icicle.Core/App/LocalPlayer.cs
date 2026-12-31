namespace Icicle.Core;

/// <summary>
/// Which player of the game sits at this machine. It is no part of the World, which is the same for all players: only what is
/// drawn, heard or shown here goes by it.
/// </summary>
public sealed class LocalPlayer : IResource<LocalPlayer>, IGoesBack
{
    public static ResourceDefinition<LocalPlayer> Definition { get; } = ResourceDefinition.DefineObject<LocalPlayer>("icicle.LocalPlayer", state: false);

    /// <summary>The number of the player, 1 when the game is played alone.</summary>
    public uint Number { get; internal set; } = 1;

    /// <summary>Whether what is for <paramref name="player"/> is seen and heard at this machine; 0 is for all.</summary>
    public bool Sees(uint player) => player == 0 || player == Number;

    bool IGoesBack.IsLocal => true;

    object IGoesBack.Capture() => Number;

    void IGoesBack.GoBack(object image) => Number = (uint)image;
}
