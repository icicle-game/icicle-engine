using System.Buffers.Binary;
using Icicle.Core;

namespace Icicle.Audio;

/// <summary>Deterministic metadata parsed from an audio container header.</summary>
public readonly record struct AudioClipHeader(
    AudioFormat Format,
    int SampleRate,
    int Channels,
    double Duration,
    int ByteLength);

/// <summary>Detailed RIFF WAVE header and PCM data layout metadata.</summary>
public readonly record struct WavInfo(
    ushort AudioFormatTag,
    int SampleRate,
    int Channels,
    int ByteRate,
    ushort BlockAlign,
    ushort BitsPerSample,
    int DataOffset,
    int DataSize,
    long FrameCount,
    double Duration,
    int ByteLength)
{
    public AudioClipHeader ToHeader() =>
        new(AudioFormat.Wav, SampleRate, Channels, Duration, ByteLength);
}

/// <summary>Wire-name helpers for <see cref="AudioFormat"/> and <see cref="AudioBackendState"/>.</summary>
public static class AudioWireNames
{
    public static string ToWireName(this AudioFormat format) => format switch
    {
        AudioFormat.Wav => "wav",
        AudioFormat.Ogg => "ogg",
        AudioFormat.Mp3 => "mp3",
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null),
    };

    public static string ToWireName(this AudioBackendState state) => state switch
    {
        AudioBackendState.Headless => "headless",
        AudioBackendState.Suspended => "suspended",
        AudioBackendState.Running => "running",
        AudioBackendState.Closed => "closed",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };
}

/// <summary>Pure-C# deterministic header validator and parser for WAV, OGG (Vorbis/Opus), and MP3.</summary>
public static class AudioParser
{
    private static ReadOnlySpan<int> Mpeg1L3Bitrates => [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 0];
    private static ReadOnlySpan<int> Mpeg2L3Bitrates => [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, 0];
    private static ReadOnlySpan<int> Mpeg1Rates => [44_100, 48_000, 32_000, 0];
    private static ReadOnlySpan<int> Mpeg2Rates => [22_050, 24_000, 16_000, 0];
    private static ReadOnlySpan<int> Mpeg25Rates => [11_025, 12_000, 8_000, 0];

    /// <summary>Detects format by magic bytes (WAV, OGG Vorbis/Opus, MP3) and parses deterministic metadata.</summary>
    public static AudioClipHeader ParseHeader(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 12 &&
            bytes.Slice(0, 4).SequenceEqual("RIFF"u8) &&
            bytes.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            return ParseWav(bytes).ToHeader();
        }
        if (bytes.Length >= 4 && bytes.Slice(0, 4).SequenceEqual("OggS"u8))
        {
            return ParseOgg(bytes);
        }
        return ParseMp3(bytes);
    }

    /// <summary>Parses a RIFF WAVE container to extract PCM format parameters, data range, and exact duration.</summary>
    public static WavInfo ParseWav(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 44 ||
            !bytes.Slice(0, 4).SequenceEqual("RIFF"u8) ||
            !bytes.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new FormatException("Invalid WAV header.");
        }

        ushort audioFormatTag = 0;
        var channels = 0;
        uint sampleRateRaw = 0;
        uint byteRateRaw = 0;
        ushort blockAlign = 0;
        ushort bitsPerSample = 0;
        var dataOffset = 0;
        var dataSize = -1;
        long offset = 12;

        while (offset + 8 <= bytes.Length)
        {
            var off = (int)offset;
            var id = bytes.Slice(off, 4);
            var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(off + 4, 4));
            var body = offset + 8;

            if (id.SequenceEqual("fmt "u8) && size >= 16 && body + 16 <= bytes.Length)
            {
                var b = (int)body;
                audioFormatTag = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(b, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(b + 2, 2));
                sampleRateRaw = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(b + 4, 4));
                byteRateRaw = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(b + 8, 4));
                blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(b + 12, 2));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(b + 14, 2));
            }
            else if (id.SequenceEqual("data"u8))
            {
                dataOffset = (int)body;
                dataSize = (int)Math.Min((long)size, Math.Max(0L, bytes.Length - body));
                break;
            }

            offset = body + size + (size & 1u);
        }

        if (channels <= 0 || sampleRateRaw == 0 || sampleRateRaw > int.MaxValue || dataSize < 0)
            throw new FormatException("WAV file is missing fmt or data chunk.");

        var denom = blockAlign > 0 ? (double)sampleRateRaw * blockAlign : byteRateRaw;
        var duration = denom > 0.0 ? dataSize / denom : 0.0;
        var frameCount = blockAlign > 0 ? dataSize / blockAlign : 0L;
        var byteRate = byteRateRaw > int.MaxValue ? int.MaxValue : (int)byteRateRaw;

        return new WavInfo(
            audioFormatTag,
            (int)sampleRateRaw,
            channels,
            byteRate,
            blockAlign,
            bitsPerSample,
            dataOffset,
            dataSize,
            frameCount,
            duration,
            bytes.Length);
    }

    private static AudioClipHeader ParseOgg(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 36 || !bytes.Slice(0, 4).SequenceEqual("OggS"u8))
            throw new FormatException("Invalid OGG header.");

        var segCount = bytes[26];
        var payload = 27 + segCount;
        if (payload + 16 > bytes.Length)
            throw new FormatException("Truncated OGG identification header.");

        int channels;
        uint sampleRateRaw;
        var preSkip = 0;

        if (payload + 19 <= bytes.Length && bytes.Slice(payload, 8).SequenceEqual("OpusHead"u8))
        {
            channels = bytes[payload + 9];
            preSkip = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(payload + 10, 2));
            sampleRateRaw = 48_000u;
        }
        else if (bytes[payload] == 1 && bytes.Slice(payload + 1, 6).SequenceEqual("vorbis"u8))
        {
            channels = bytes[payload + 11];
            sampleRateRaw = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(payload + 12, 4));
        }
        else
        {
            throw new FormatException("Unsupported OGG stream: expected Vorbis or Opus.");
        }

        if (channels <= 0 || sampleRateRaw == 0 || sampleRateRaw > int.MaxValue)
            throw new FormatException("Invalid OGG audio parameters.");

        // Walk backwards from EOF for the last OggS page with a valid non-negative granule position.
        long granule = 0;
        for (var i = bytes.Length - 14; i >= 0; i--)
        {
            if (bytes[i] == 0x4f &&
                bytes[i + 1] == 0x67 &&
                bytes[i + 2] == 0x67 &&
                bytes[i + 3] == 0x53 &&
                bytes[i + 4] == 0)
            {
                var lo = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(i + 6, 4));
                var hi = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(i + 10, 4));
                if (hi >= 0)
                {
                    granule = ((long)hi << 32) | lo;
                    break;
                }
            }
        }

        var sampleRate = (int)sampleRateRaw;
        var duration = Math.Max(0.0, granule - (double)preSkip) / sampleRate;
        return new AudioClipHeader(AudioFormat.Ogg, sampleRate, channels, duration, bytes.Length);
    }

    private static AudioClipHeader ParseMp3(ReadOnlySpan<byte> bytes)
    {
        var offset = 0;
        if (bytes.Length >= 10 && bytes.Slice(0, 3).SequenceEqual("ID3"u8))
        {
            var tagSize =
                ((bytes[6] & 0x7f) << 21) |
                ((bytes[7] & 0x7f) << 14) |
                ((bytes[8] & 0x7f) << 7) |
                (bytes[9] & 0x7f);
            offset = 10 + tagSize;
        }

        var limit = Math.Min(bytes.Length - 4, offset + 4096);
        var headerOffset = -1;
        var version = 0;
        var bitrateKbps = 0;
        var sampleRate = 0;
        var channels = 0;

        for (var i = offset; i <= limit; i++)
        {
            var b0 = bytes[i];
            var b1 = bytes[i + 1];
            var b2 = bytes[i + 2];
            var b3 = bytes[i + 3];
            if (b0 != 0xff || (b1 & 0xe0) != 0xe0) continue;

            var verBits = (b1 >> 3) & 0x03;
            var layerBits = (b1 >> 1) & 0x03;
            var brIdx = (b2 >> 4) & 0x0f;
            var srIdx = (b2 >> 2) & 0x03;
            if (verBits == 1 || layerBits != 1 || brIdx == 0 || brIdx == 15 || srIdx == 3) continue;

            version = verBits;
            bitrateKbps = verBits == 3 ? Mpeg1L3Bitrates[brIdx] : Mpeg2L3Bitrates[brIdx];
            sampleRate = verBits switch
            {
                3 => Mpeg1Rates[srIdx],
                2 => Mpeg2Rates[srIdx],
                _ => Mpeg25Rates[srIdx],
            };
            channels = ((b3 >> 6) & 0x03) == 3 ? 1 : 2;
            headerOffset = i;
            break;
        }

        if (headerOffset < 0 || bitrateKbps <= 0 || sampleRate <= 0)
            throw new FormatException("Invalid MP3 frame header.");

        var samplesPerFrame = version == 3 ? 1152 : 576;
        var sideInfo = version == 3 ? (channels == 1 ? 17 : 32) : (channels == 1 ? 9 : 17);
        var xingAt = headerOffset + 4 + sideInfo;

        double duration;
        if (xingAt + 12 <= bytes.Length &&
            (bytes.Slice(xingAt, 4).SequenceEqual("Xing"u8) || bytes.Slice(xingAt, 4).SequenceEqual("Info"u8)) &&
            (BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(xingAt + 4, 4)) & 1u) != 0u)
        {
            var frames = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(xingAt + 8, 4));
            duration = (double)frames * samplesPerFrame / sampleRate;
        }
        else
        {
            var audioEnd = bytes.Length;
            if (audioEnd - headerOffset > 128 && bytes.Slice(audioEnd - 128, 3).SequenceEqual("TAG"u8))
                audioEnd -= 128;
            var audioBytes = Math.Max(0, audioEnd - headerOffset);
            duration = (audioBytes * 8.0) / (bitrateKbps * 1000.0);
        }

        return new AudioClipHeader(AudioFormat.Mp3, sampleRate, channels, duration, bytes.Length);
    }
}
