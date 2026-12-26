namespace Icicle.Tests;

/// <summary>The smallest valid Project. A key that every Project must have is added here and nowhere else.</summary>
internal static class TestProject
{
    public const string StorageId = "0123456789abcdef0123456789abcdef";

    /// <summary>A Project Manifest with only what a Project needs.</summary>
    /// <param name="game">The Game script and <paramref name="startScene"/> the start Scene, each by path or by Asset Id.</param>
    public static string Manifest(
        string game = "Src/Game.cs", string? startScene = null, string assets = "Assets", string code = "Src", string storageId = StorageId) => $"""
        format = "icicle.project@2"
        game = "icicle.script:{game}"
        {(startScene is null ? "" : $"startScene = \"icicle.scene:{startScene}\"")}
        assets = "{assets}"
        code = "{code}"

        [settings]
        storageId = "{storageId}"

        """;

    /// <summary>Writes a Project to <paramref name="dir"/>: its manifest, both folders and its Game script <c>Game.cs</c> (gm00000001).</summary>
    public static string Write(
        string dir, string gameSource, string? startScene = null, string assets = "Assets", string code = "Src", string storageId = StorageId)
    {
        Directory.CreateDirectory(Path.Combine(dir, assets));
        Directory.CreateDirectory(Path.Combine(dir, code));
        File.WriteAllText(Path.Combine(dir, "project.icicle"), Manifest("gm00000001", startScene, assets, code, storageId));
        File.WriteAllText(Path.Combine(dir, code, "Game.cs"), gameSource);
        File.WriteAllText(Path.Combine(dir, code, "Game.cs.uid"), "id = \"gm00000001\"\n");
        return dir;
    }

    /// <summary>Writes a Project whose Game script (gm00000001) and empty start Scene (sc00000001) have Asset Ids.</summary>
    public static string WriteWithIds(string dir, string assets = "Assets", string code = "Src")
    {
        var scenes = Directory.CreateDirectory(Path.Combine(dir, assets, assets == "Assets" ? "Scenes" : "scenes")).FullName;
        Directory.CreateDirectory(Path.Combine(dir, code));
        File.WriteAllText(Path.Combine(dir, "project.icicle"), Manifest("gm00000001", "sc00000001", assets, code));
        File.WriteAllText(Path.Combine(dir, code, "SampleGame.cs"), """
            using Icicle.Core;
            public static class SampleGame
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.sample");
            }
            """);
        File.WriteAllText(Path.Combine(dir, code, "SampleGame.cs.uid"), "id = \"gm00000001\"\n");
        File.WriteAllText(Path.Combine(scenes, "main.scene"), "id = \"sc00000001\"\nformat = \"icicle.scene@1\"\n");
        return dir;
    }
}
