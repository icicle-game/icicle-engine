using System.Text;
using Icicle.IO;

namespace Icicle.Hosts.Tests;

public sealed class AssetIdScannerSecurityTests
{
    [Fact]
    public async Task ReadHeadCapsHeaderScanAtOneMiBWhenNoNewlinePresent()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"icicle-scan-cap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var overLimit = "# " + new string('a', 1024 * 1024 + 8192) + "\nid = \"aaaa1aaaaa\"\n";
            await File.WriteAllTextAsync(Path.Combine(dir, "huge.scene"), overLimit, Encoding.UTF8);

            var withinLimit = "# " + new string('b', 8192) + "\nid = \"bbbb1aaaaa\"\n";
            await File.WriteAllTextAsync(Path.Combine(dir, "ok.scene"), withinLimit, Encoding.UTF8);

            var found = new AssetIdScanner(dir).Scan([".scene"]);
            Assert.Equal([("ok.scene", "bbbb1aaaaa")], found);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
