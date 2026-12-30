using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Render.Gi;

/// <summary>The <c>.lighting</c> file beside a Scene, in which all bakes of that Scene keep their light together.</summary>
internal static class SceneLightingFile
{
    /// <summary>The param <c>scene</c> of the methods that bake.</summary>
    public static JsonObject BakedSceneParam => SceneParam(
        "With it the baked light is kept in the .lighting file beside it, which the Scene refers to once it is saved; without it the light is gone with the App.");

    /// <summary>The param <c>scene</c> of the methods that clear.</summary>
    public static JsonObject ClearedSceneParam => SceneParam("With it the light is also taken out of the .lighting file beside it.");

    private static JsonObject SceneParam(string effect) =>
        new() { ["type"] = "string", ["description"] = $"The Asset Path of the Scene's file. {effect}" };

    /// <summary>The path of the file for the Scene that a call names, or null when it names none.</summary>
    public static string? PathFor(JsonFields p)
    {
        if (!p.Has("scene")) return null;
        var scene = p.Parsed("scene", AssetPath.Normalize);
        return AssetId.EndsIn(scene, AssetSuffixes.Scene)
            ? scene[..^AssetSuffixes.Scene.Length] + AssetSuffixes.Lighting
            : throw p.Invalid("scene", $"must end in {AssetSuffixes.Scene}");
    }

    /// <summary>
    /// Writes <paramref name="parts"/> to the file, with those of its parts that <paramref name="keep"/> names, and nothing
    /// else of what was in it. It makes no file to hold nothing.
    /// </summary>
    public static async Task<BakedLighting> WriteAsync(AssetStore assets, string path, IEnumerable<object> parts, Func<uint, object, bool> keep, CancellationToken ct)
    {
        byte[]? file = null;
        BakedLighting? before = null;
        try
        {
            file = await assets.ReadFileAsync(path, ct).ConfigureAwait(false);
            before = BakedLighting.Decode(file);
        }
        catch (NotFoundError)
        {
        }
        catch (InvalidDataException)
        {
            // Nothing in a damaged file can be kept, and this replaces it.
        }
        var lighting = new BakedLighting([.. parts, .. before?.Parts.Where(part => keep(part.Key, part.Value)).Select(static part => part.Value) ?? []]);
        // A new file gets its Asset Id at once, so the Scene that is saved next refers to it by that. It stays when nothing is
        // left in it, for a Scene saved before or an undo that names it.
        if (file is not null || lighting.Parts.Count > 0)
            await assets.WriteFileAsync(path, lighting.Encode(), create: file is null, ct).ConfigureAwait(false);
        return lighting;
    }

    /// <summary>Gives the App the light just written to <paramref name="path"/> from the next Step on, without reading the file again.</summary>
    public static AssetHandle Written(AssetStore assets, string path, BakedLighting lighting) => assets.Create(RefOf(path), lighting);

    /// <summary>Keeps light in this App only. A Scene that refers to it cannot be saved.</summary>
    public static AssetHandle InMemory(AssetStore assets, IEnumerable<object> parts) => assets.Create(RefOf("#baked"), new BakedLighting(parts));

    private static string RefOf(string path) => $"{RenderAssets.BakedLighting.Id}:{path}";
}

/// <summary>
/// Says once that baked light is not shown because its file holds that of another bake. What a bake or its undo writes takes
/// some frames to arrive, so it first waits whether that changes.
/// </summary>
internal sealed class StaleBakeWarning(string what)
{
    private const int Patience = 30;
    private int _frames;

    public void Check(bool stale, SystemLogger log)
    {
        _frames = stale ? Math.Min(_frames + 1, Patience + 1) : 0;
        if (_frames == Patience)
            log.Warn($"Baked {what} are not shown: the lighting file of the Scene holds those of another bake. Bake them again and save the Scene.");
    }
}
