using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core.Protocol;

namespace Icicle.Core;

/// <summary>Parsed <c>patch.json</c> describing an incremental asset and pure-IL assembly patch (<c>icicle.patch@1</c>).</summary>
public sealed partial record PatchManifest(
    string Format,
    string PatchVersion,
    string ManifestFile,
    string ManifestSha256,
    string? MinEngineVersion = null,
    string? MaxEngineVersion = null,
    string? CreatedUtc = null)
{
    public const string CurrentFormat = "icicle.patch@1";
    public const string FileName = "patch.json";
    public const string SignatureFileName = "patch.json.sig";

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._+-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex VersionTokenRegex();

    public static bool IsSafeVersion(string? version) =>
        !string.IsNullOrEmpty(version) &&
        !version.Contains("..", StringComparison.Ordinal) &&
        VersionTokenRegex().IsMatch(version);

    public static PatchManifest Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var root = JsonNode.Parse(text) as JsonObject
            ?? throw new FormatException("The Patch Manifest is not \"icicle.patch@1\".");
        if (!JsonSchemaValidator.TryGetString(root["format"], out var format) ||
            format != CurrentFormat ||
            !JsonSchemaValidator.TryGetString(root["patchVersion"], out var patchVersion) ||
            !IsSafeVersion(patchVersion) ||
            !JsonSchemaValidator.TryGetString(root["manifestFile"], out var manifestFile) ||
            !AssetPath.TryNormalize(manifestFile, out var normManifest) ||
            normManifest.Contains('/', StringComparison.Ordinal) ||
            normManifest.Contains('#', StringComparison.Ordinal) ||
            !JsonSchemaValidator.TryGetString(root["manifestSha256"], out var manifestSha) ||
            !AssetManifest.IsValidSha256Hex(manifestSha))
        {
            throw new FormatException("The Patch Manifest is not \"icicle.patch@1\".");
        }

        string? minVer = null;
        (int Major, int Minor, int Patch)? minParsed = null;
        if (root["minEngineVersion"] is { } minNode)
        {
            if (!JsonSchemaValidator.TryGetString(minNode, out var mn) || !TryParseCoreSemVer(mn, out var mp))
                throw new FormatException($"Invalid minEngineVersion in {FileName}.");
            minVer = mn;
            minParsed = mp;
        }

        string? maxVer = null;
        if (root["maxEngineVersion"] is { } maxNode)
        {
            if (!JsonSchemaValidator.TryGetString(maxNode, out var mx) || !TryParseCoreSemVer(mx, out var mxp))
                throw new FormatException($"Invalid maxEngineVersion in {FileName}.");
            if (minParsed is { } mnVal && mnVal.CompareTo(mxp) > 0)
                throw new FormatException($"minEngineVersion \"{minVer}\" must not be greater than maxEngineVersion \"{mx}\".");
            maxVer = mx;
        }

        string? createdUtc = null;
        if (JsonSchemaValidator.TryGetString(root["createdUtc"], out var cu) && cu.Length > 0)
            createdUtc = cu;

        return new PatchManifest(format, patchVersion, normManifest, manifestSha.ToLowerInvariant(), minVer, maxVer, createdUtc);
    }

    public bool IsEngineCompatible(string engineVersion)
    {
        if (!TryParseCoreSemVer(engineVersion, out var current))
            return false;
        if (MinEngineVersion is not null && (!TryParseCoreSemVer(MinEngineVersion, out var min) || current.CompareTo(min) < 0))
            return false;
        if (MaxEngineVersion is not null && (!TryParseCoreSemVer(MaxEngineVersion, out var max) || current.CompareTo(max) > 0))
            return false;
        return true;
    }

    public static bool TryParseCoreSemVer(string? text, out (int Major, int Minor, int Patch) version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var span = text.AsSpan().Trim();
        if (span.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            span = span[1..];
        var cut = span.IndexOfAny('-', '+');
        if (cut >= 0) span = span[..cut];
        var p1 = span.IndexOf('.');
        if (p1 <= 0) return false;
        var rest = span[(p1 + 1)..];
        var p2 = rest.IndexOf('.');
        ReadOnlySpan<char> majorSpan = span[..p1];
        ReadOnlySpan<char> minorSpan = p2 < 0 ? rest : rest[..p2];
        ReadOnlySpan<char> patchSpan = p2 < 0 ? "0".AsSpan() : rest[(p2 + 1)..];
        if (!int.TryParse(majorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(minorSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(patchSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }
        version = (major, minor, patch);
        return true;
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["format"] = Format,
            ["patchVersion"] = PatchVersion,
            ["manifestFile"] = ManifestFile,
            ["manifestSha256"] = ManifestSha256.ToLowerInvariant(),
        };
        if (MinEngineVersion is not null) obj["minEngineVersion"] = MinEngineVersion;
        if (MaxEngineVersion is not null) obj["maxEngineVersion"] = MaxEngineVersion;
        if (CreatedUtc is not null) obj["createdUtc"] = CreatedUtc;
        return obj;
    }

    public string ToJsonString() => JsonUtil.ToCompactJson(ToJson());
}

/// <summary>Zero-dependency ECDSA NIST P-256 (SHA-256, IEEE P1363) signing and fail-closed verification for patch manifests.</summary>
public static class PatchSignature
{
    private const int SignatureBytes = 64;
    private static readonly Oid P256Oid = ECCurve.NamedCurves.nistP256.Oid;

    public static (string PrivateKeyPem, string PublicKeyPem) GenerateKeyPairPem()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportPkcs8PrivateKeyPem(), key.ExportSubjectPublicKeyInfoPem());
    }

    public static string Sign(ReadOnlySpan<byte> payload, string privateKeyPem)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(privateKeyPem);
        using var key = ECDsa.Create();
        key.ImportFromPem(privateKeyPem);
        EnsureP256(key);
        var sig = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Convert.ToBase64String(sig);
    }

    public static bool Verify(ReadOnlySpan<byte> payload, string signatureBase64, string publicKeyPem)
    {
        if (string.IsNullOrWhiteSpace(signatureBase64) || !IsPublicKeyPemBlock(publicKeyPem))
            return false;
        try
        {
            var sig = Convert.FromBase64String(signatureBase64.Trim());
            if (sig.Length != SignatureBytes)
                return false;
            using var key = ECDsa.Create();
            key.ImportFromPem(publicKeyPem);
            if (!IsP256(key))
                return false;
            return key.VerifyData(payload, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (FormatException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static bool IsValidPublicKeyPem(string? publicKeyPem)
    {
        if (!IsPublicKeyPemBlock(publicKeyPem))
            return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(publicKeyPem);
            return IsP256(key);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsPublicKeyPemBlock(string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem))
            return false;
        var span = pem.AsSpan().Trim();
        if (!PemEncoding.TryFind(span, out var fields))
            return false;
        if (!span[fields.Label].SequenceEqual("PUBLIC KEY"))
            return false;
        var trailing = span[fields.Location.End..].Trim();
        var leading = span[..fields.Location.Start].Trim();
        return leading.IsEmpty && trailing.IsEmpty;
    }

    private static void EnsureP256(ECDsa key)
    {
        if (!IsP256(key))
            throw new CryptographicException("Patch signing keys must use the NIST P-256 curve.");
    }

    private static bool IsP256(ECDsa key)
    {
        if (key.KeySize != 256) return false;
        var p = key.ExportParameters(includePrivateParameters: false);
        return p.Curve.CurveType == ECCurve.ECCurveType.Named &&
               string.Equals(p.Curve.Oid?.Value, P256Oid.Value, StringComparison.Ordinal);
    }
}
