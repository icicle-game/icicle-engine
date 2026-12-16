using System.Security.Cryptography;
using System.Text;
using Icicle.Core;

namespace Icicle.Cli;

public static partial class Publish
{
    // Exporting source is intentionally independent of the Android SDK, Xcode and application signing.
    private static async Task<PublishProjectResult> ExportMobileAsync(PublishProjectOptions options, PublishStageContext stage,
        PreparedProjectBuild build, CancellationToken ct)
    {
        bool android = options.Target == PublishTarget.Android;
        string platform = android ? "Android" : "Ios";
        string project = stage.Name + ".csproj";
        var bundle = await stage.BakeIntoAsync(stage.StagingDir, ct, buildTimestamp: options.BuildTimestamp).ConfigureAwait(false);
        string Destination(string name) => Path.Combine(stage.StagingDir, name);
        File.Copy(Path.Combine(stage.ProjectDir, ProjectManifestCodec.FileName), Destination(ProjectManifestCodec.FileName));
        foreach (var file in build.Sources)
        {
            ct.ThrowIfCancellationRequested();
            string to = Destination(Path.Combine("Game", Path.GetRelativePath(build.CodeDir, file)));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
        foreach (var file in Directory.EnumerateFiles(Path.Combine(build.RepoRoot, "Mobile", platform)))
            File.Copy(file, Destination(Path.GetFileName(file)));
        Directory.CreateDirectory(Destination("LICENSES"));
        foreach (var license in FindLicenseFiles(build.RepoRoot, build.Features.Physics))
            File.Copy(license.SourcePath, Destination(Path.Combine("LICENSES", license.FileName)));
        var identity = stage.Opened.Manifest.StorageId ?? stage.Name;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..20];
        var nativeDir = options.NativeBuildDir ?? Path.Combine(build.RepoRoot, "Native", "Build");
        var csproj = MobileProject(build, android, stage.Name, "game.icicle.app" + hash, nativeDir);
        await File.WriteAllTextAsync(Destination(project), csproj, Utf8NoBom, ct).ConfigureAwait(false);
        var entry = DiscoverGameEntryExpression(build.Sources, build.EntryFull);
        string pack = $"content/base-{bundle.BuildTimestamp}.icpak";
        var digest = android ? await Host.Native.MobileContent.DigestAsync(stage.StagingDir, pack, ct).ConfigureAwait(false) : null;
        await File.WriteAllTextAsync(Destination("MobileBoot.cs"), GenerateMobileBoot(entry, build.Features, pack, digest), Utf8NoBom, ct).ConfigureAwait(false);
        return new(options.Target, stage.OutputDir, Path.Combine(stage.OutputDir, project), bundle.Assets, "project", bundle.BuildTimestamp);
    }

    /// <summary>Generates the mobile entry: the exported Pack, Android's install Digest, and one call that starts the Game with its feature Plugins.</summary>
    public static string GenerateMobileBoot(string gameExpr, PublishFeatures features, string pack, string? digest)
    {
        var fontReg = features.Fonts && !features.Ui ? "        BuiltInFonts.Register();\n" : string.Empty;
        var digestConst = digest is null ? string.Empty : $"    internal const string Digest = \"{digest}\";\n";
        var audio = features.Audio ? "true" : "false";
        return $$"""
            {{BuildFeatureUsings(features)}}using Icicle.Core;
            using Icicle.Host.Native;
            using Icicle.Render.Extract;

            namespace Icicle.Published;

            internal static class MobileBoot
            {
                internal const string Pack = "{{pack}}";
            {{digestConst}}
                internal static Task StartAsync(MobileGame game, string root, string storage, CancellationToken ct)
                {
            {{fontReg}}        return game.StartAsync(root, storage, {{gameExpr}},
                    [
            {{BuildExtraPluginLines(features, "            ")}}        ], audio: {{audio}}, ct);
                }
            }
            """;
    }

    private static string MobileProject(PreparedProjectBuild build, bool android, string title, string id, string nativeDir)
    {
        string platform = android ? "android" : "ios";
        var sb = BeginCsproj("Microsoft.NET.Sdk", "Exe", "net11.0-" + platform);
        // Android generates Resource.designer.cs in the root namespace; a project-named namespace collides with a global game type of that name.
        sb.AppendLine("    <RootNamespace>Icicle.Published</RootNamespace>");
        sb.AppendLine($"    <ApplicationTitle>{EscapeXml(title)}</ApplicationTitle>");
        sb.AppendLine($"    <ApplicationId>{id}</ApplicationId>");
        sb.AppendLine("    <ApplicationDisplayVersion>1.0</ApplicationDisplayVersion>");
        sb.AppendLine("    <ApplicationVersion>1</ApplicationVersion>");
        sb.AppendLine($"    <SupportedOSPlatformVersion>{(android ? "28.0" : "16.0")}</SupportedOSPlatformVersion>");
        sb.AppendLine($"    <IcicleNativeRoot Condition=\"'$(IcicleNativeRoot)' == ''\">{EscapeXml(nativeDir)}</IcicleNativeRoot>");
        if (android)
        {
            sb.AppendLine("    <RuntimeIdentifiers Condition=\"'$(RuntimeIdentifier)' == ''\">android-arm64;android-x64</RuntimeIdentifiers>");
            sb.AppendLine("    <AndroidPackageFormats>apk</AndroidPackageFormats>");
            sb.AppendLine("    <EmbedAssembliesIntoApk>true</EmbedAssembliesIntoApk>");
        }
        sb.AppendLine("  </PropertyGroup>");
        sb.AppendLine("  <ItemGroup>");
        AppendEngineReferences(sb, build.RepoRoot, ["Icicle.Core", "Icicle.Host.Native", "Icicle.Render", "Icicle.Gpu"], build.Features);
        AppendUserProjectReferences(sb, build.UserProjectRefs);
        sb.AppendLine("    <ProjectReference Update=\"@(ProjectReference)\" AdditionalProperties=\"IcicleExcludeRoslyn=true\" />");
        string asset = android ? "AndroidAsset" : "BundleResource";
        sb.AppendLine($"    <{asset} Include=\"project.icicle;content/*.icpak;LICENSES/*\" LogicalName=\"%(Identity)\" />");
        var libs = new List<string> { "wgpu_native", "icicle_text" };
        if (build.Features.Physics) libs.Add("icicle_jolt");
        if (build.Features.Audio) libs.Add("icicle_mobile_audio");
        foreach (string lib in libs)
        {
            if (android)
            {
                foreach (var (abi, rid) in new[] { ("arm64-v8a", "android-arm64"), ("x86_64", "android-x64") })
                    sb.AppendLine($"    <AndroidNativeLibrary Include=\"$(IcicleNativeRoot)/{rid}/lib{lib}.so\" Abi=\"{abi}\" Condition=\"'$(RuntimeIdentifier)' == '' Or '$(RuntimeIdentifier)' == '{rid}'\" />");
            }
            else sb.AppendLine($"    <NativeReference Include=\"$(IcicleNativeRoot)/$(RuntimeIdentifier)/lib{lib}.a\" Kind=\"Static\" ForceLoad=\"true\" IsCxx=\"true\" Frameworks=\"Metal QuartzCore UIKit Foundation CoreGraphics AVFoundation AudioToolbox CoreAudio\" />");
        }
        string items = android ? "AndroidNativeLibrary" : "NativeReference";
        sb.AppendLine("  </ItemGroup>");
        sb.AppendLine("  <Target Name=\"CheckIcicleMobileLibraries\" BeforeTargets=\"PrepareForBuild\">");
        sb.AppendLine($"    <Error Condition=\"!Exists('%({items}.FullPath)')\" Text=\"Missing %({items}.FullPath). Run BuildMobileNative.sh for this RID or set IcicleNativeRoot.\" />");
        sb.AppendLine("  </Target>");
        sb.AppendLine("</Project>");
        return sb.ToString();
    }
}
