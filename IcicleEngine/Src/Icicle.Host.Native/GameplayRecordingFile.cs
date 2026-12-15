using System.Security.Cryptography;
using System.Text;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.IO;

namespace Icicle.Host.Native;

/// <summary>Records gameplay against the same launch inputs without storing machine-local paths.</summary>
public static class GameplayRecordingFile
{
    public static GameplayRecorder Begin(App app, AppLaunchInputs launch)
    {
        var source = Identify(launch.GamePath, launch.AssetsDir, launch.Baked == true);
        var scene = launch.ScenePath ?? source.Scene;
        if (Path.IsPathRooted(scene))
            scene = Path.GetRelativePath(source.Root, scene).Replace('\\', '/');
        if (Path.IsPathRooted(scene) || scene.StartsWith("../", StringComparison.Ordinal))
            throw new IcicleError(IcicleErrorCodes.InvalidInput, "Recording requires a Scene within the Project.");
        return new GameplayRecorder(app, launch.Seed, scene, source.Build, source.Content);
    }

    public static Task WriteAsync(GameplayRecorder recorder, string path) =>
        AtomicFile.WriteWholeAsync(path, Encoding.UTF8.GetBytes(RunScriptCodec.Emit(recorder.Snapshot())));

    internal static RunOptions Apply(RunOptions options, RunRecording recording)
    {
        var launch = options.Launch;
        var current = Identify(launch.GamePath, launch.AssetsDir, launch.Baked == true);
        if (recording.Build.Length != 0 && recording.Build != current.Build)
            throw new IcicleError(IcicleErrorCodes.InvalidScript, "Recording build differs from this game.", path: "recording.build");
        if (recording.Content.Length != 0 && recording.Content != current.Content)
            throw new IcicleError(IcicleErrorCodes.InvalidScript, "Recording assets have changed.", path: "recording.content");
        var scene = recording.Scene;
        if (scene == current.Scene || scene.Length == 0) scene = "";
        else scene = AssetPath.Normalize(scene);
        return options with
        {
            Launch = launch with { Seed = recording.Seed, ScenePath = scene.Length == 0 ? launch.ScenePath : scene },
            Frames = options.Frames ?? recording.Deltas.Count,
        };
    }

    private static (string Root, string Scene, string Build, string Content) Identify(string? game, string? assets, bool baked)
    {
        var path = Path.GetFullPath(game ?? ".");
        bool file = File.Exists(path);
        var root = file ? Path.GetDirectoryName(path)! : path;
        var manifestPath = Path.Combine(root, "project.icicle");
        var manifest = !file && File.Exists(manifestPath)
            ? ProjectManifestCodec.FromToml(File.ReadAllText(manifestPath)) : null;
        var sourceFiles = file ? [path] : manifest is null ? Array.Empty<string>() :
            FilesUnder(Path.Combine(root, manifest.Code)).Append(manifestPath);
        string? contentRoot = assets is not null ? Path.GetFullPath(assets) :
            manifest is null ? null : Path.Combine(root, baked ? "content" : manifest.Assets);
        var build = Digest(root, sourceFiles, typeof(App).Module.ModuleVersionId.ToString("N"));
        var content = contentRoot is null ? "" : Digest(contentRoot, FilesUnder(contentRoot), "");
        return (root, manifest?.StartScene ?? "", build, content);
    }

    private static IEnumerable<string> FilesUnder(string path)
    {
        if (!Directory.Exists(path)) return [];
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false };
        return Directory.EnumerateFiles(path, "*", options)
            .Where(f => !f.EndsWith(".run", StringComparison.OrdinalIgnoreCase) && !AtomicFile.IsWriteTemp(f));
    }

    private static string Digest(string root, IEnumerable<string> files, string prefix)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(prefix));
        foreach (var file in files.Order(StringComparer.Ordinal))
        {
            using var input = File.OpenRead(file);
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file).Replace('\\', '/') + "\0"));
            hash.AppendData(SHA256.HashData(input));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
