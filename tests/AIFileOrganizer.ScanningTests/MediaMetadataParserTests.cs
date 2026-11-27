using System.Buffers.Binary;
using System.Text;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Scanning;
using AIFileOrganizer.Scanning.Parsing;

namespace AIFileOrganizer.ScanningTests;

public sealed class MediaMetadataParserTests : IDisposable
{
    private readonly string _tempRoot;

    public MediaMetadataParserTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-media-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ValidWav_ExtractsSampleRateChannelsAndDuration()
    {
        var path = Path.Combine(_tempRoot, "tone.wav");
        await File.WriteAllBytesAsync(path, BuildWav(sampleRate: 44100, channels: 2, bitsPerSample: 16, dataBytes: 176400));

        var result = await RunMediaParserAsync(path);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Equal("wav", result.SafeMetadata["format"]);
        Assert.Equal("44100", result.SafeMetadata["sampleRateHz"]);
        Assert.Equal("2", result.SafeMetadata["channels"]);
        Assert.Equal("1000", result.SafeMetadata["durationMs"]);
        Assert.Null(result.EphemeralText);
    }

    [Fact]
    public async Task ValidMp3WithId3v2_ExtractsTitleAndArtist()
    {
        var path = Path.Combine(_tempRoot, "track.mp3");
        await File.WriteAllBytesAsync(path, BuildMp3WithId3v2("Field Notes", "Ada"));

        var result = await RunMediaParserAsync(path);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Equal("mp3", result.SafeMetadata["format"]);
        Assert.Equal("Field Notes", result.SafeMetadata["title"]);
        Assert.Equal("Ada", result.SafeMetadata["artist"]);
    }

    [Fact]
    public async Task ValidFlac_ExtractsStreamInfoAndVorbisTags()
    {
        var path = Path.Combine(_tempRoot, "lossless.flac");
        await File.WriteAllBytesAsync(path, BuildFlac(sampleRate: 48000, channels: 2, totalSamples: 96000, title: "Acoustic"));

        var result = await RunMediaParserAsync(path);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Equal("flac", result.SafeMetadata["format"]);
        Assert.Equal("2000", result.SafeMetadata["durationMs"]);
        Assert.Equal("Acoustic", result.SafeMetadata["title"]);
    }

    [Fact]
    public async Task ValidMp4WithMoovHeader_ExtractsDuration()
    {
        var path = Path.Combine(_tempRoot, "clip.mp4");
        await File.WriteAllBytesAsync(path, BuildMp4(timescale: 1000, duration: 4500));

        var result = await RunMediaParserAsync(path);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Equal("mp4", result.SafeMetadata["format"]);
        Assert.Equal("4500", result.SafeMetadata["durationMs"]);
    }

    [Fact]
    public async Task CorruptWavHeader_ReportsCorruptStatus()
    {
        var path = Path.Combine(_tempRoot, "broken.wav");
        await File.WriteAllBytesAsync(path, [.. "RIFF"u8, 0x10, 0, 0, 0, .. "WAVE"u8, .. "JUNK"u8, 0, 0, 0, 0]);

        var result = await RunMediaParserAsync(path);

        Assert.Equal(ExtractionStatus.Corrupt, result.Status);
    }

    private async Task<ParserExtractionResult> RunMediaParserAsync(string path)
    {
        var info = new FileInfo(path);
        var candidate = new EnumeratedFileCandidate(
            path, Path.GetRelativePath(_tempRoot, path), info.Name, info.Extension, info.Length,
            info.CreationTimeUtc, info.LastWriteTimeUtc, info.Attributes);

        var registry = new ParserRegistry([new MediaMetadataParser()]);
        var config = new ScanConfiguration(_tempRoot, ScanMode.Deep, [DeepScanFamily.AudioAndVideoMetadata], false, []);
        return await registry.ExtractForTestingAsync(candidate, config);
    }

    private static byte[] BuildWav(int sampleRate, short channels, short bitsPerSample, int dataBytes)
    {
        int byteRate = sampleRate * channels * (bitsPerSample / 8);
        short blockAlign = (short)(channels * (bitsPerSample / 8));
        using var ms = new MemoryStream();
        ms.Write("RIFF"u8);
        WriteU32LE(ms, (uint)(36 + dataBytes));
        ms.Write("WAVE"u8);
        ms.Write("fmt "u8);
        WriteU32LE(ms, 16);
        WriteU16LE(ms, 1); // PCM
        WriteU16LE(ms, (ushort)channels);
        WriteU32LE(ms, (uint)sampleRate);
        WriteU32LE(ms, (uint)byteRate);
        WriteU16LE(ms, (ushort)blockAlign);
        WriteU16LE(ms, (ushort)bitsPerSample);
        ms.Write("data"u8);
        WriteU32LE(ms, (uint)dataBytes);
        ms.Write(new byte[Math.Min(dataBytes, 64)]); // small fixture payload; header declares dataBytes
        return ms.ToArray();
    }

    private static byte[] BuildMp3WithId3v2(string title, string artist)
    {
        using var frames = new MemoryStream();
        WriteId3Frame(frames, "TIT2", title);
        WriteId3Frame(frames, "TPE1", artist);
        var frameBytes = frames.ToArray();

        using var ms = new MemoryStream();
        ms.Write("ID3"u8);
        ms.Write([3, 0, 0]); // ID3v2.3
        ms.Write(EncodeSyncSafe(frameBytes.Length));
        ms.Write(frameBytes);
        ms.Write([0xFF, 0xFB, 0x90, 0x00]); // MP3 sync bytes
        return ms.ToArray();
    }

    private static void WriteId3Frame(Stream s, string id, string text)
    {
        var payload = Encoding.UTF8.GetBytes(text);
        s.Write(Encoding.ASCII.GetBytes(id));
        WriteU32BE(s, (uint)(1 + payload.Length));
        s.Write([0, 0]);
        s.WriteByte(3); // UTF-8
        s.Write(payload);
    }

    private static byte[] EncodeSyncSafe(int val) =>
    [
        (byte)((val >> 21) & 0x7F),
        (byte)((val >> 14) & 0x7F),
        (byte)((val >> 7) & 0x7F),
        (byte)(val & 0x7F)
    ];

    private static byte[] BuildFlac(int sampleRate, int channels, long totalSamples, string title)
    {
        using var ms = new MemoryStream();
        ms.Write("fLaC"u8);

        // STREAMINFO (type 0, length 34, not last)
        ms.Write([0x00, 0x00, 0x00, 34]);
        var si = new byte[34];
        si[10] = (byte)((sampleRate >> 12) & 0xFF);
        si[11] = (byte)((sampleRate >> 4) & 0xFF);
        si[12] = (byte)(((sampleRate & 0x0F) << 4) | (((channels - 1) & 0x07) << 1));
        si[13] = (byte)((totalSamples >> 32) & 0x0F);
        si[14] = (byte)((totalSamples >> 24) & 0xFF);
        si[15] = (byte)((totalSamples >> 16) & 0xFF);
        si[16] = (byte)((totalSamples >> 8) & 0xFF);
        si[17] = (byte)(totalSamples & 0xFF);
        ms.Write(si);

        // VORBIS_COMMENT (type 4, last = 0x84)
        using var vc = new MemoryStream();
        var vendor = "test"u8.ToArray();
        WriteU32LE(vc, (uint)vendor.Length);
        vc.Write(vendor);
        WriteU32LE(vc, 1);
        var tag = Encoding.UTF8.GetBytes($"TITLE={title}");
        WriteU32LE(vc, (uint)tag.Length);
        vc.Write(tag);
        var vcBytes = vc.ToArray();

        ms.WriteByte(0x84);
        ms.WriteByte((byte)((vcBytes.Length >> 16) & 0xFF));
        ms.WriteByte((byte)((vcBytes.Length >> 8) & 0xFF));
        ms.WriteByte((byte)(vcBytes.Length & 0xFF));
        ms.Write(vcBytes);
        return ms.ToArray();
    }

    private static byte[] BuildMp4(uint timescale, uint duration)
    {
        using var ms = new MemoryStream();
        // ftyp box (20 bytes)
        WriteU32BE(ms, 20);
        ms.Write("ftyp"u8);
        ms.Write("isom"u8);
        WriteU32BE(ms, 0x200);
        ms.Write("isom"u8);

        // mvhd box (28 bytes: 8 header + 20 body)
        // moov box (8 header + 28 mvhd = 36 bytes)
        WriteU32BE(ms, 36);
        ms.Write("moov"u8);
        WriteU32BE(ms, 28);
        ms.Write("mvhd"u8);
        ms.Write(new byte[12]); // version=0, flags, ctime, mtime
        WriteU32BE(ms, timescale);
        WriteU32BE(ms, duration);
        return ms.ToArray();
    }

    private static void WriteU16LE(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteU32LE(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteU32BE(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }
}
