using Icicle.Core;

public static class Game
{
    /// <summary>The Game: draws the Scene. Its own Components and Systems go into <c>register</c>.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "game",
        register: []);
}
