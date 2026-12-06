using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;

namespace Icicle.Audio.Tests;

public static class AudioTestFixtures
{
    /// <summary>Builds a valid minimal PCM WAV buffer of <paramref name="frames"/> samples.</summary>
    public static byte[] MakeWav(
        int sampleRate,
        int channels,
        int frames,
        ushort audioFormat = 1,
        ushort bitsPerSample = 16,
        bool zeroBlockAlign = false,
        byte[]? leadingJunk = null)
    {
        var bytesPerSample = bitsPerSample / 8;
        var blockAlign = (ushort)(channels * bytesPerSample);
        var byteRate = sampleRate * blockAlign;
        var dataSize = frames * blockAlign;
        var junkChunkLen = leadingJunk is null ? 0 : 8 + leadingJunk.Length + (leadingJunk.Length & 1);
        var buf = new byte[12 + junkChunkLen + 24 + 8 + dataSize];
        var span = buf.AsSpan();

        Encoding.ASCII.GetBytes("RIFF", span.Slice(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(4, 4), (uint)(buf.Length - 8));
        Encoding.ASCII.GetBytes("WAVE", span.Slice(8, 4));

        var at = 12;
        if (leadingJunk is not null)
        {
            Encoding.ASCII.GetBytes("JUNK", span.Slice(at, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(at + 4, 4), (uint)leadingJunk.Length);
            leadingJunk.CopyTo(span.Slice(at + 8));
            at += junkChunkLen;
        }

        Encoding.ASCII.GetBytes("fmt ", span.Slice(at, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(at + 4, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at + 8, 2), audioFormat);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at + 10, 2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(at + 12, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(at + 16, 4), (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at + 20, 2), zeroBlockAlign ? (ushort)0 : blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(at + 22, 2), bitsPerSample);
        at += 24;

        Encoding.ASCII.GetBytes("data", span.Slice(at, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(at + 4, 4), (uint)dataSize);
        return buf;
    }

    /// <summary>Builds a minimal Ogg Opus identification page.</summary>
    public static byte[] MakeOggOpus(int channels)
    {
        var page = new byte[27 + 1 + 19];
        Encoding.ASCII.GetBytes("OggS", page.AsSpan(0, 4));
        page[5] = 2;
        page[26] = 1;
        page[27] = 19;
        Encoding.ASCII.GetBytes("OpusHead", page.AsSpan(28, 8));
        page[28 + 8] = 1;
        page[28 + 9] = (byte)channels;
        return page;
    }

    /// <summary>Builds a minimal Ogg Vorbis container with a final page granule position and an optional trailing -1 granule page.</summary>
    public static byte[] MakeOggVorbis(int channels, int sampleRate, long totalGranule, bool appendContinuedPage = false)
    {
        var page1 = new byte[27 + 1 + 30];
        Encoding.ASCII.GetBytes("OggS", page1.AsSpan(0, 4));
        page1[4] = 0;
        page1[5] = 2;
        page1[26] = 1;
        page1[27] = 30;
        page1[28] = 1;
        Encoding.ASCII.GetBytes("vorbis", page1.AsSpan(29, 6));
        page1[28 + 11] = (byte)channels;
        BinaryPrimitives.WriteUInt32LittleEndian(page1.AsSpan(28 + 12, 4), (uint)sampleRate);

        var page2 = new byte[27 + 1 + 4];
        Encoding.ASCII.GetBytes("OggS", page2.AsSpan(0, 4));
        page2[4] = 0;
        page2[5] = 4;
        BinaryPrimitives.WriteInt64LittleEndian(page2.AsSpan(6, 8), totalGranule);
        page2[26] = 1;
        page2[27] = 4;

        if (!appendContinuedPage)
            return [.. page1, .. page2];

        var page3 = new byte[27 + 1 + 4];
        Encoding.ASCII.GetBytes("OggS", page3.AsSpan(0, 4));
        page3[4] = 0;
        page3[5] = 1;
        BinaryPrimitives.WriteInt64LittleEndian(page3.AsSpan(6, 8), -1L);
        page3[26] = 1;
        page3[27] = 4;
        return [.. page1, .. page2, .. page3];
    }

    /// <summary>Builds a minimal CBR MPEG-1 Layer III (128 kbps, 44.1 kHz stereo) stream.</summary>
    public static byte[] MakeMp3Cbr(int audioBytes, int id3v2PayloadSize = 0, bool appendId3v1 = false)
    {
        var prefix = id3v2PayloadSize > 0 ? 10 + id3v2PayloadSize : 0;
        var suffix = appendId3v1 ? 128 : 0;
        var buf = new byte[prefix + audioBytes + suffix];
        if (id3v2PayloadSize > 0)
        {
            Encoding.ASCII.GetBytes("ID3", buf.AsSpan(0, 3));
            buf[3] = 3;
            buf[6] = (byte)((id3v2PayloadSize >> 21) & 0x7f);
            buf[7] = (byte)((id3v2PayloadSize >> 14) & 0x7f);
            buf[8] = (byte)((id3v2PayloadSize >> 7) & 0x7f);
            buf[9] = (byte)(id3v2PayloadSize & 0x7f);
        }
        // Sync 0xFFE + MPEG1 (3) + Layer3 (1) + no CRC (1) => 0xFF 0xFB
        // Bitrate idx 9 (128 kbps) + SR idx 0 (44100 Hz) => 0x90
        // Stereo (0) => 0x00
        buf[prefix] = 0xff;
        buf[prefix + 1] = 0xfb;
        buf[prefix + 2] = 0x90;
        buf[prefix + 3] = 0x00;

        if (appendId3v1)
        {
            Encoding.ASCII.GetBytes("TAG", buf.AsSpan(prefix + audioBytes, 3));
        }
        return buf;
    }

    /// <summary>Builds a minimal VBR MPEG-1 Layer III stream carrying a Xing or Info frame-count header.</summary>
    public static byte[] MakeMp3Vbr(uint frames, string tag = "Xing", bool mono = false)
    {
        var buf = new byte[128];
        buf[0] = 0xff;
        buf[1] = 0xfb;
        buf[2] = 0x90; // 128 kbps, 44100 Hz
        buf[3] = mono ? (byte)0xc0 : (byte)0x00;
        var sideInfo = mono ? 17 : 32;
        var xingAt = 4 + sideInfo;
        Encoding.ASCII.GetBytes(tag, buf.AsSpan(xingAt, 4));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(xingAt + 4, 4), 1u); // frames flag
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(xingAt + 8, 4), frames);
        return buf;
    }
}

public sealed class AudioParserAndAssetsTests
{
    [Fact]
    public void ParseHeaderParsesWavOggVorbisAndMp3CbrDeterministically()
    {
        var wav = AudioParser.ParseHeader(AudioTestFixtures.MakeWav(48_000, 2, 24_000));
        Assert.Equal(AudioFormat.Wav, wav.Format);
        Assert.Equal(48_000, wav.SampleRate);
        Assert.Equal(2, wav.Channels);
        Assert.Equal(0.5, wav.Duration, 6);
        Assert.Equal(44 + 24_000 * 4, wav.ByteLength);

        var ogg = AudioParser.ParseHeader(AudioTestFixtures.MakeOggVorbis(2, 48_000, 48_000));
        Assert.Equal(AudioFormat.Ogg, ogg.Format);
        Assert.Equal(48_000, ogg.SampleRate);
        Assert.Equal(2, ogg.Channels);
        Assert.Equal(1.0, ogg.Duration, 6);

        var mp3 = AudioParser.ParseHeader(AudioTestFixtures.MakeMp3Cbr(16_000));
        Assert.Equal(AudioFormat.Mp3, mp3.Format);
        Assert.Equal(44_100, mp3.SampleRate);
        Assert.Equal(2, mp3.Channels);
        Assert.Equal(1.0, mp3.Duration, 6);
    }

    [Fact]
    public void ParseWavHandlesOddSizedChunksByteRateFallbackTruncatedDataAndPcmFields()
    {
        var withJunk = AudioTestFixtures.MakeWav(
            sampleRate: 44_100,
            channels: 1,
            frames: 4_410,
            audioFormat: 1,
            bitsPerSample: 24,
            leadingJunk: [1, 2, 3]); // odd size -> padded to 4 bytes
        var info = AudioParser.ParseWav(withJunk);
        Assert.Equal(1, info.AudioFormatTag);
        Assert.Equal(44_100, info.SampleRate);
        Assert.Equal(1, info.Channels);
        Assert.Equal(24, info.BitsPerSample);
        Assert.Equal(3, info.BlockAlign);
        Assert.Equal(4_410 * 3, info.DataSize);
        Assert.Equal(4_410, info.FrameCount);
        Assert.Equal(0.1, info.Duration, 6);

        // blockAlign == 0 falls back to byteRate.
        var fallback = AudioTestFixtures.MakeWav(16_000, 2, 8_000, zeroBlockAlign: true);
        Assert.Equal(0.5, AudioParser.ParseHeader(fallback).Duration, 6);

        // Truncated data chunk clamps dataSize to available bytes.
        var full = AudioTestFixtures.MakeWav(8_000, 1, 800);
        var truncated = full[..(44 + 400)]; // half of 800 * 2 bytes = 0.025 s
        Assert.Equal(0.025, AudioParser.ParseHeader(truncated).Duration, 6);
    }

    [Fact]
    public void ParseHeaderHandlesOggVorbisNegativeGranulePagesAndLargeGranule()
    {
        var vorbis = AudioParser.ParseHeader(AudioTestFixtures.MakeOggVorbis(2, 44_100, 88_200));
        Assert.Equal(AudioFormat.Ogg, vorbis.Format);
        Assert.Equal(44_100, vorbis.SampleRate);
        Assert.Equal(2, vorbis.Channels);
        Assert.Equal(2.0, vorbis.Duration, 6);

        // Trailing page with granule == -1 must be skipped in favor of earlier valid page.
        var withNeg = AudioParser.ParseHeader(AudioTestFixtures.MakeOggVorbis(1, 48_000, 24_000, appendContinuedPage: true));
        Assert.Equal(0.5, withNeg.Duration, 6);

        // Large 64-bit granule exceeding 2^32.
        const long bigGranule = (1L << 33) + 48_000L;
        var big = AudioParser.ParseHeader(AudioTestFixtures.MakeOggVorbis(2, 48_000, bigGranule));
        Assert.Equal(bigGranule / 48_000.0, big.Duration, 4);
    }

    [Fact]
    public void ParseHeaderRejectsOggOpusAndNamesTheSupportedFormats()
    {
        var error = Assert.Throws<FormatException>(() => AudioParser.ParseHeader(AudioTestFixtures.MakeOggOpus(2)));
        Assert.Contains("Opus", error.Message, StringComparison.Ordinal);
        Assert.Contains("Vorbis", error.Message, StringComparison.Ordinal);
        Assert.Contains("WAV", error.Message, StringComparison.Ordinal);
        Assert.Contains("MP3", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseHeaderHandlesMp3Id3TagsVbrXingInfoAndMpeg2()
    {
        // ID3v2 prefix + ID3v1 suffix stripped for CBR duration.
        var cbr = AudioParser.ParseHeader(AudioTestFixtures.MakeMp3Cbr(16_000, id3v2PayloadSize: 200, appendId3v1: true));
        Assert.Equal(AudioFormat.Mp3, cbr.Format);
        Assert.Equal(1.0, cbr.Duration, 6);

        // Xing VBR stereo.
        var xing = AudioParser.ParseHeader(AudioTestFixtures.MakeMp3Vbr(100, "Xing", mono: false));
        Assert.Equal(2, xing.Channels);
        Assert.Equal(100.0 * 1152.0 / 44_100.0, xing.Duration, 6);

        // Info VBR mono.
        var info = AudioParser.ParseHeader(AudioTestFixtures.MakeMp3Vbr(50, "Info", mono: true));
        Assert.Equal(1, info.Channels);
        Assert.Equal(50.0 * 1152.0 / 44_100.0, info.Duration, 6);

        // MPEG-2 Layer III (verBits = 2 -> 0xF3, 64 kbps idx 8, 24000 Hz idx 1 -> 0x84, mono 0xC0).
        var mpeg2 = new byte[8_000];
        mpeg2[0] = 0xff;
        mpeg2[1] = 0xf3;
        mpeg2[2] = 0x84;
        mpeg2[3] = 0xc0;
        var h2 = AudioParser.ParseHeader(mpeg2);
        Assert.Equal(24_000, h2.SampleRate);
        Assert.Equal(1, h2.Channels);
        Assert.Equal(1.0, h2.Duration, 6);
    }

    [Fact]
    public void ParseHeaderRejectsMalformedAudioBytes()
    {
        Assert.Throws<FormatException>(() => AudioParser.ParseHeader([1, 2, 3, 4]));
        Assert.Throws<FormatException>(() => AudioParser.ParseHeader(Encoding.ASCII.GetBytes("RIFF0000WAVEbad")));
        Assert.Throws<FormatException>(() => AudioParser.ParseHeader(Encoding.ASCII.GetBytes("OggSshort")));

        // OGG page with unknown codec header.
        var badOgg = new byte[64];
        Encoding.ASCII.GetBytes("OggS", badOgg.AsSpan(0, 4));
        badOgg[26] = 1;
        badOgg[27] = 16;
        Encoding.ASCII.GetBytes("FLACnotSupported", badOgg.AsSpan(28, 16));
        Assert.Throws<FormatException>(() => AudioParser.ParseHeader(badOgg));

        // WAV missing data chunk.
        var noData = new byte[44];
        Encoding.ASCII.GetBytes("RIFF", noData.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(noData.AsSpan(4, 4), 36u);
        Encoding.ASCII.GetBytes("WAVE", noData.AsSpan(8, 4));
        Encoding.ASCII.GetBytes("fmt ", noData.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(noData.AsSpan(16, 4), 16u);
        BinaryPrimitives.WriteUInt16LittleEndian(noData.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(noData.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(noData.AsSpan(24, 4), 48_000u);
        Assert.Throws<FormatException>(() => AudioParser.ParseHeader(noData));
    }

    [Fact]
    public async Task AudioAssetKindAndImporterValidateDescribeAndPassThroughBytes()
    {
        Assert.Equal("icicle.audio", AudioAssets.AssetKind.Id);
        Assert.Equal(new AssetLook("Audio", "audio", "audio"), AudioAssets.AssetKind.Look);
        Assert.Equal("icicle.audio", AudioAssets.Importer.Id);
        // 2: Ogg Opus is rejected at import, so cached Opus imports from version 1 must re-run.
        Assert.Equal(2, AudioAssets.Importer.Version);
        Assert.Equal([".wav", ".ogg", ".mp3"], AudioAssets.Importer.Extensions);
        Assert.Equal(["icicle.audio"], AudioAssets.Importer.Produces);

        var wav = AudioTestFixtures.MakeWav(48_000, 2, 24_000);
        var clip = AudioAssets.ParseClip(wav);
        Assert.Same(wav, clip.Bytes);
        var desc = AudioAssets.AssetKind.Describe!(clip) as JsonObject;
        Assert.NotNull(desc);
        Assert.Equal("wav", desc["format"]!.GetValue<string>());
        Assert.Equal(48_000, desc["sampleRate"]!.GetValue<int>());
        Assert.Equal(2, desc["channels"]!.GetValue<int>());
        Assert.Equal(0.5, desc["duration"]!.GetValue<double>(), 6);
        Assert.Equal(wav.Length, desc["byteLength"]!.GetValue<int>());

        // Full AssetStore import & load round-trip, including invalid audio failure.
        var mem = new MemoryAssetSource("test.mem", new Dictionary<string, byte[]>
        {
            ["ok.wav"] = wav,
            ["bad.wav"] = [1, 2, 3, 4],
        });
        await using var app = App.Create(new AppOptions(Plugins:
        [
            AudioPlugin.Instance,
            new PluginDefinition("test.assets", register: [mem]),
        ]));
        await app.StartAsync();

        var okHandle = app.Assets.Load("icicle.audio:ok.wav");
        var badHandle = app.Assets.Load("icicle.audio:bad.wav");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var loaded = app.Assets.GetData<AudioClip>(okHandle);
        Assert.NotNull(loaded);
        Assert.Equal(wav, loaded.Bytes);
        Assert.Equal(AssetState.Failed, app.Assets.GetInfo(badHandle)!.State);
    }
}
