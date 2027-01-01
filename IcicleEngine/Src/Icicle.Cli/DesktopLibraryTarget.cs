using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using Icicle.Core;
using Icicle.Editor;
using Icicle.Host.Native;

namespace Icicle.Cli;

/// <summary>Target-specific library names and static checks. Never load a target binary in the publishing process.</summary>
internal readonly record struct DesktopLibraryTarget
{
    public string Rid { get; }
    public string Platform { get; }

    public DesktopLibraryTarget(string rid)
    {
        Rid = rid;
        Platform = rid switch
        {
            "win-x64" or "win-x86" or "win-arm64" => "win",
            "linux-x64" or "linux-arm64" or "linux-arm" => "linux",
            "osx-arm64" or "osx-x64" => "osx",
            _ => throw CliFlagParser.UsageError($"Unsupported desktop RID '{rid}'."),
        };
    }

    public void ValidateProfile(PublishProfile profile)
    {
        if (profile == PublishProfile.Aot && Platform != Publish.PlatformSlug())
            throw CliFlagParser.UsageError($"Native AOT cannot publish from {Publish.ResolveCurrentRid()} to {Rid}. Build on {Platform} or use --profile split with target libraries.");
    }

    public string Name(string library) => Platform switch
    {
        "win" => $"{library}.dll",
        "osx" => $"lib{library}.dylib",
        _ => $"lib{library}.so",
    };

    public void Check(string file)
    {
        try
        {
            using var stream = File.OpenRead(file);
            if (Platform == "win")
            {
                using var reader = new PEReader(stream);
                var headers = reader.PEHeaders;
                var machine = Rid switch { "win-x64" => Machine.Amd64, "win-arm64" => Machine.Arm64, _ => Machine.I386 };
                if (headers.IsDll && headers.CorHeader is null && headers.CoffHeader.Machine == machine &&
                    headers.PEHeader?.Magic == (machine == Machine.I386 ? PEMagic.PE32 : PEMagic.PE32Plus) &&
                    headers.SectionHeaders.Length > 0 &&
                    headers.SectionHeaders.All(section => (long)section.PointerToRawData + section.SizeOfRawData <= stream.Length))
                    return;
            }
            else
            {
                Span<byte> header = stackalloc byte[64];
                stream.ReadExactly(header);
                if (Platform == "linux" && MatchesElf(stream, header)) return;
                if (Platform == "osx" &&
                    BinaryPrimitives.ReadUInt32LittleEndian(header) == 0xfeedfacf &&
                    BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) == (Rid == "osx-x64" ? 0x01000007u : 0x0100000cu) &&
                    BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) == 6) return;
            }
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            throw new IcicleError(IcicleErrorCodes.BadState, $"Cannot verify native library '{file}' for {Rid}: {ex.Message}", innerException: ex);
        }
        throw new IcicleError(IcicleErrorCodes.BadState, $"Native library '{file}' does not match target {Rid} (host {Publish.ResolveCurrentRid()}).");
    }

    private bool MatchesElf(Stream stream, ReadOnlySpan<byte> header)
    {
        var wide = Rid != "linux-arm";
        var machine = Rid switch { "linux-x64" => 62, "linux-arm64" => 183, _ => 40 };
        if (!header[..4].SequenceEqual("\u007fELF"u8) || header[4] != (wide ? 2 : 1) ||
            header[5] != 1 || header[6] != 1 || BinaryPrimitives.ReadUInt16LittleEndian(header[16..]) != 3 ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) != machine) return false;

        var offset = wide ? BinaryPrimitives.ReadInt64LittleEndian(header[32..]) : BinaryPrimitives.ReadUInt32LittleEndian(header[28..]);
        var size = BinaryPrimitives.ReadUInt16LittleEndian(header[(wide ? 54 : 42)..]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(header[(wide ? 56 : 44)..]);
        if (size != (wide ? 56 : 32) || offset < 0 || offset > stream.Length - size * count) return false;
        stream.Position = offset;
        Span<byte> program = stackalloc byte[56];
        var dynamic = false;
        for (var i = 0; i < count; i++)
        {
            stream.ReadExactly(program[..size]);
            var type = BinaryPrimitives.ReadUInt32LittleEndian(program);
            if (type == 3) return false; // PT_INTERP identifies a position-independent executable.
            if (type == 2) dynamic = true;
            var start = wide ? BinaryPrimitives.ReadInt64LittleEndian(program[8..]) : BinaryPrimitives.ReadUInt32LittleEndian(program[4..]);
            var length = wide ? BinaryPrimitives.ReadInt64LittleEndian(program[32..]) : BinaryPrimitives.ReadUInt32LittleEndian(program[16..]);
            if (start < 0 || length < 0 || start > stream.Length - length) return false;
        }
        return dynamic;
    }
}
