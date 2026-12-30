namespace Icicle.Importers.Tests;

internal static class BakedDigests
{
    /// <summary>
    /// Checks digests of output the glTF importer bakes into project caches against rows of
    /// (<see cref="GltfImporter.Version"/>, digests), oldest first. Changed output needs a new row under a bumped
    /// importer version, since the cache key only changes with that version and existing projects keep stale meshes.
    /// </summary>
    public static void Match(IReadOnlyList<(int ImporterVersion, string[] Digests)> history, params string[] actual)
    {
        for (int i = 1; i < history.Count; i++)
            Assert.True(history[i].ImporterVersion > history[i - 1].ImporterVersion, $"Digest rows must have increasing importer versions, but {history[i].ImporterVersion} follows {history[i - 1].ImporterVersion}.");
        var (version, expected) = history[^1];
        Assert.True(version <= GltfImporter.Version, $"The newest digest row is for glTF importer version {version}, but GltfImporter.Version is {GltfImporter.Version}.");
        Assert.True(expected.SequenceEqual(actual),
            $"Baked glTF output changed to [{string.Join(", ", actual)}] from the version {version} row [{string.Join(", ", expected)}]. " +
            "Existing projects keep their cached bakes until the importer version changes: bump GltfImporter.Version and add a row for it.");
    }
}
