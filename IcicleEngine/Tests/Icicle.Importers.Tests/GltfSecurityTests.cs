using System.Text;
using Icicle.Core;
using Icicle.Render.Materials;

namespace Icicle.Importers.Tests;

public sealed class GltfSecurityTests
{
    private static byte[] MakeGltfWithBufferUri(string uri) =>
        Encoding.UTF8.GetBytes($$"""
            {
              "asset": { "version": "2.0" },
              "buffers": [{ "uri": "{{uri}}", "byteLength": 4 }]
            }
            """);

    private static byte[] MakeGltfWithImageUri(string uri) =>
        Encoding.UTF8.GetBytes($$"""
            {
              "asset": { "version": "2.0" },
              "images": [{ "uri": "{{uri}}" }]
            }
            """);

    [Theory]
    [InlineData("../secret.bin")]
    [InlineData("sub/../../secret.bin")]
    [InlineData("%2e%2e/secret.bin")]
    [InlineData("sub/%2E%2E/secret.bin")]
    [InlineData("/etc/passwd")]
    [InlineData("%2fetc/passwd")]
    [InlineData(@"sub\\secret.bin")]
    [InlineData("sub%5csecret.bin")]
    [InlineData("bad%00.bin")]
    [InlineData("http://evil.example/a.bin")]
    [InlineData("file:///etc/passwd")]
    [InlineData("C:/secret.bin")]
    [InlineData("a%3ab.bin")]
    public async Task GltfDocumentRejectsUnsafeExternalBufferAndImageUris(string uri)
    {
        var called = false;
        Task<byte[]> Loader(string _)
        {
            called = true;
            return Task.FromResult(new byte[4]);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GltfDocument.ParseAsync(MakeGltfWithBufferUri(uri), "models/a.gltf", Loader));
        Assert.False(called, $"External loader must not be called for buffer uri '{uri}'.");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GltfDocument.ParseAsync(MakeGltfWithImageUri(uri), "models/a.gltf", Loader));
        Assert.False(called, $"External loader must not be called for image uri '{uri}'.");
    }

    [Fact]
    public async Task GltfDocumentAllowsDataUrisAndSafeRelativeExternalUris()
    {
        var dataUri = "data:application/octet-stream;base64," + Convert.ToBase64String(new byte[] { 1, 2, 3, 4 });
        var docData = await GltfDocument.ParseAsync(MakeGltfWithBufferUri(dataUri), "models/a.gltf", _ => throw new InvalidOperationException("unexpected external load"));
        Assert.Equal(4, docData.Buffers[0].ByteLength);

        string? requestedPath = null;
        var docRel = await GltfDocument.ParseAsync(
            MakeGltfWithBufferUri("sub/data.bin"),
            "models/a.gltf",
            p =>
            {
                requestedPath = p;
                return Task.FromResult(new byte[] { 5, 6, 7, 8 });
            });
        Assert.Equal("models/sub/data.bin", requestedPath);
        Assert.Equal(4, docRel.Buffers[0].ByteLength);
    }

    [Fact]
    public async Task GltfImporterRejectsDeepNodeChainExceedingMaxDepth()
    {
        const int nodeCount = 300;
        var sb = new StringBuilder();
        sb.Append("""{"asset":{"version":"2.0"},"scene":0,"scenes":[{"nodes":[0]}],"nodes":[""");
        for (int i = 0; i < nodeCount; i++)
        {
            if (i > 0) sb.Append(',');
            if (i + 1 < nodeCount)
                sb.Append($$"""{"name":"n{{i}}","children":[{{i + 1}}]}""");
            else
                sb.Append($$"""{"name":"n{{i}}"}""");
        }
        sb.Append("]}");

        var files = new Dictionary<string, byte[]> { ["deep.gltf"] = Encoding.UTF8.GetBytes(sb.ToString()) };
        var source = new MemoryAssetSource("test", files);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ImportPipeline.ImportAssetAsync(
                GltfImporter.Definition,
                "deep.gltf",
                p => source.ReadAsync(p),
                MaterialMappers.All));
    }
}
