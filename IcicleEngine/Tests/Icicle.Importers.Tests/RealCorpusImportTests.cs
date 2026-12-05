using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Textures;

namespace Icicle.Importers.Tests;

public sealed class RealCorpusImportTests
{
    private static readonly ShadingModelDefinition[] AllShadingModels =
    [
        BuiltInShadingModels.Pbr,
        BuiltInShadingModels.Unlit,
        BuiltInShadingModels.Toon,
    ];

    public static TheoryData<string> ExampleGlbFiles()
    {
        string root = TestHelpers.FindRepoRoot();
        string examplesDir = Path.Combine(root, "Examples");
        var data = new TheoryData<string>();
        foreach (string file in Directory.EnumerateFiles(examplesDir, "*.glb", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.Ordinal))
        {
            data.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
        }
        return data;
    }

    public static TheoryData<string> ExtraRepoGlbFiles()
    {
        string root = TestHelpers.FindRepoRoot();
        var data = new TheoryData<string>();
        foreach (string rel in new[] { "Templates/Template3D/Assets/Models/cube.glb", "Tests/Icicle.Importers.Tests/Fixtures/mikktspace-reference.glb" })
        {
            if (File.Exists(Path.Combine(root, rel)))
                data.Add(rel);
        }
        return data;
    }

    public static TheoryData<string> ExamplePngFiles()
    {
        string root = TestHelpers.FindRepoRoot();
        string examplesDir = Path.Combine(root, "Examples");
        var data = new TheoryData<string>();
        foreach (string file in Directory.EnumerateFiles(examplesDir, "*.png", SearchOption.AllDirectories)
            .OrderBy(static p => p, StringComparer.Ordinal))
        {
            data.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
        }
        return data;
    }

    private static Task<byte[]> ReadRepoFileAsync(string relativePath)
    {
        string full = Path.Combine(TestHelpers.FindRepoRoot(), relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
            return Task.FromException<byte[]>(new NotFoundError($"No file \"{relativePath}\"."));
        return File.ReadAllBytesAsync(full);
    }

    private static async Task AssertGlbImportsCleanlyAsync(string relativePath)
    {
        await using var app = App.Create(new AppOptions(Plugins: [ImportersPlugin.Instance, AnimationPlugin.Instance, VrmPlugin.Instance]));

        ImportResult result = await ImportPipeline.ImportAssetAsync(
            GltfImporter.Definition,
            relativePath,
            ReadRepoFileAsync,
            MaterialMappers.All);

        Assert.NotEmpty(result.Key);
        Assert.True(result.Assets.TryGetValue("scene", out byte[]? sceneBytes), $"{relativePath}: missing #scene");
        JsonObject scene = SceneCodec.ParseRaw(Encoding.UTF8.GetString(sceneBytes));
        Assert.Equal("icicle.scene@1", scene["format"]!.GetValue<string>());
        Assert.NotEmpty(scene["entities"]!.AsArray());

        int meshCount = 0;
        int materialCount = 0;
        foreach (var (name, bytes) in result.Assets)
        {
            if (name.StartsWith("mesh/", StringComparison.Ordinal))
            {
                meshCount++;
                BakedMesh decoded = BakedMeshCodec.Decode(bytes);
                Assert.True(decoded.Positions.Length >= 9, $"{relativePath}#{name}: expected vertices");
                Assert.Equal(0, decoded.Positions.Length % 3);
                Assert.True(decoded.Clusters.Length >= 4, $"{relativePath}#{name}: expected clusters");
                Assert.Equal(6, decoded.Bounds.Length);
                Assert.All(decoded.Bounds, f => Assert.True(float.IsFinite(f), $"{relativePath}#{name}: non-finite bound"));
                Assert.NotEmpty(decoded.BakedSections);

                int totalVerts = decoded.Positions.Length / 3;
                foreach (uint v in decoded.ClusterVertices)
                    Assert.True(v < (uint)totalVerts, $"{relativePath}#{name}: cluster vertex {v} >= {totalVerts}");

                // Binary codec round-trip stability.
                byte[] reencoded = BakedMeshCodec.Encode(decoded);
                Assert.Equal(bytes, reencoded);

                if (decoded.Streaming is not null)
                {
                    Assert.True(decoded.Streaming.Pages.Count > 1);
                    Assert.NotNull(result.Chunks);
                    for (int p = 1; p < decoded.Streaming.Pages.Count; p++)
                    {
                        var meta = decoded.Streaming.Pages[p];
                        Assert.True(result.Chunks.TryGetValue(meta.ChunkId, out byte[]? chunkBytes), $"{relativePath}: missing chunk {meta.ChunkId}");
                        BakedMeshPage page = BakedMeshCodec.DecodePage(chunkBytes);
                        Assert.Equal(meta.VertexCount * 3, page.Positions.Length);
                        Assert.Equal(meta.ClusterCount * 4, page.ClusterOffsets.Length);
                    }
                }
            }
            else if (name.StartsWith("material/", StringComparison.Ordinal))
            {
                materialCount++;
                JsonNode? node = JsonNode.Parse(Encoding.UTF8.GetString(bytes));
                MaterialData mat = MaterialCodec.Read(node, AllShadingModels);
                Assert.Contains(mat.ShadingModel, new[] { "icicle.pbr", "icicle.unlit", "icicle.toon" });
            }
            else if (name.StartsWith("animation/", StringComparison.Ordinal))
            {
                AnimationClip clip = AnimationCodec.DecodeBinary(bytes, app.Registry, $"{relativePath}#{name}");
                Assert.NotEmpty(clip.Channels);
                Assert.True(float.IsFinite(clip.Duration) && clip.Duration >= 0f);
            }
            else if (name.StartsWith("texture/", StringComparison.Ordinal))
            {
                BakedTexture tex = BakedTextureCodec.Decode(bytes);
                Assert.True(tex.Width > 0 && tex.Height > 0);
                Assert.NotEmpty(tex.Levels);
            }
        }

        Assert.True(meshCount > 0, $"{relativePath}: expected at least one mesh");
        Assert.True(materialCount > 0, $"{relativePath}: expected at least one material");
    }

    [Theory]
    [MemberData(nameof(ExampleGlbFiles))]
    public Task ImportsEveryExampleGlbFile(string relativePath) => AssertGlbImportsCleanlyAsync(relativePath);

    [Theory]
    [MemberData(nameof(ExtraRepoGlbFiles))]
    public Task ImportsTemplateAndReferenceGlbFiles(string relativePath) => AssertGlbImportsCleanlyAsync(relativePath);

    [Fact]
    public void ExampleGlbCorpusCoversExpectedSeventeenModels()
    {
        Assert.Equal(17, ExampleGlbFiles().Count);
    }

    [Theory]
    [MemberData(nameof(ExamplePngFiles))]
    public async Task ImportsEveryExamplePngFile(string relativePath)
    {
        ImportResult result = await ImportPipeline.ImportAssetAsync(
            ImageImporter.Definition,
            relativePath,
            ReadRepoFileAsync);

        Assert.NotEmpty(result.Key);
        Assert.True(result.Assets.TryGetValue("", out byte[]? texBytes));
        BakedTexture tex = BakedTextureCodec.Decode(texBytes);
        Assert.True(tex.Width > 0 && tex.Height > 0);
        Assert.True(tex.SourceSize.Width > 0 && tex.SourceSize.Height > 0);
        Assert.NotEmpty(tex.Levels);
        Assert.Equal(texBytes, BakedTextureCodec.Encode(tex));
    }
}
