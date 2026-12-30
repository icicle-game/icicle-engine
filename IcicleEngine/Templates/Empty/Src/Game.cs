using Icicle.Core;
using Icicle.Render.Extract;

public static class Game
{
    /// <summary>The Game: draws the Scene. Its own Components and Systems go into <c>register</c>.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "game",
        requires: [RenderPlugin.Plugin, RenderPlugins.Default],
        register: []);
}
