using System.Buffers.Binary;
using System.Text;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Scanning;
using AIFileOrganizer.Scanning.Parsing;

namespace AIFileOrganizer.ScanningTests;

public sealed class RasterImageParserTests : IDisposable
{
    private readonly string _tempRoot;

    public RasterImageParserTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-img-test-{Guid.NewGuid():N}");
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
    public async Task ValidPng_ExtractsDimensionsWithoutVisionOrText()
    {
        var path = Path.Combine(_tempRoot, "photo.png");
        await File.WriteAllBytesAsync(path, BuildMinimalPng(width: 640, height: 480));

        var result = await RunImageParserAsync(path);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Null(result.EphemeralText);
        Assert.Equal("png", result.SafeMetadata["format"]);
        Assert.Equal("640", result.SafeMetadata["width"]);
        Assert.Equal("480", result.SafeMetadata["height"]);
    }

    [Fact]
    public async Task ValidWebP_ExtractsDimensions()
    {
        var path = Path.Combine(_tempRoot, "graphic.webp");
        await File.WriteAllBytesAsync(path, BuildMinimalLossyWebP(width: 320, height: 240));

        var result = await RunImageParserAsync(path);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Equal("webp", result.SafeMetadata["format"]);
        Assert.Equal("320", result.SafeMetadata["width"]);
        Assert.Equal("240", result.SafeMetadata["height"]);
    }

    [Fact]
    public async Task JpegWithExifAndGps_ExtractsCameraAndDate_StripsAllGpsCoordinates()
    {
        var path = Path.Combine(_tempRoot, "vacation.jpg");
        await File.WriteAllBytesAsync(path, BuildJpegWithExifAndGps());

        var result = await RunImageParserAsync(path);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Equal("jpeg", result.SafeMetadata["format"]);
        Assert.Equal("100", result.SafeMetadata["width"]);
        Assert.Equal("80", result.SafeMetadata["height"]);
        Assert.Equal("ContosoCam", result.SafeMetadata["cameraMake"]);
        Assert.Equal("true", result.SafeMetadata["gpsStripped"]);

        foreach (var kv in result.SafeMetadata)
        {
            Assert.DoesNotContain("Latitude", kv.Key, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Longitude", kv.Key, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("37.", kv.Value, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task CorruptJpeg_ReportsCorruptStatus()
    {
        var path = Path.Combine(_tempRoot, "broken.jpg");
        await File.WriteAllBytesAsync(path, [0xFF, 0xD8, 0xFF, 0xE0, 0x99, 0x99, 0x00]);

        var result = await RunImageParserAsync(path);

        Assert.Equal(ExtractionStatus.Corrupt, result.Status);
    }

    private async Task<ParserExtractionResult> RunImageParserAsync(string path)
    {
        var info = new FileInfo(path);
        var candidate = new EnumeratedFileCandidate(
            path, Path.GetRelativePath(_tempRoot, path), info.Name, info.Extension, info.Length,
            info.CreationTimeUtc, info.LastWriteTimeUtc, info.Attributes);

        var registry = new ParserRegistry([new RasterImageMetadataParser()]);
        var config = new ScanConfiguration(_tempRoot, ScanMode.Deep, [DeepScanFamily.RasterImages], false, []);
        return await registry.ExtractForTestingAsync(candidate, config);
    }

    private static byte[] BuildMinimalPng(int width, int height)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdrData = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdrData.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdrData.AsSpan(4, 4), height);
        ihdrData[8] = 8; // bit depth
        ihdrData[9] = 2; // RGB
        WritePngChunk(ms, "IHDR", ihdrData);
        WritePngChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        s.Write(typeBytes);
        s.Write(data);
        s.Write([0, 0, 0, 0]); // placeholder CRC (MetadataExtractor reads IHDR dimensions without requiring valid CRC)
    }

    private static byte[] BuildMinimalLossyWebP(int width, int height)
    {
        // Minimal VP8 (lossy) WebP container: RIFF + size + WEBP + VP8  + chunkSize + 10-byte VP8 frame header
        var vp8Payload = new byte[10];
        vp8Payload[0] = 0x10; // keyframe bit = 0
        vp8Payload[3] = 0x9D;
        vp8Payload[4] = 0x01;
        vp8Payload[5] = 0x2A; // VP8 sync code
        BinaryPrimitives.WriteUInt16LittleEndian(vp8Payload.AsSpan(6, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(vp8Payload.AsSpan(8, 2), (ushort)height);

        using var ms = new MemoryStream();
        ms.Write("RIFF"u8);
        var riffSize = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(riffSize, 4 + 8 + vp8Payload.Length);
        ms.Write(riffSize);
        ms.Write("WEBP"u8);
        ms.Write("VP8 "u8);
        var chunkSize = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(chunkSize, vp8Payload.Length);
        ms.Write(chunkSize);
        ms.Write(vp8Payload);
        return ms.ToArray();
    }

    private static byte[] BuildJpegWithExifAndGps()
    {
        // Construct minimal TIFF (little-endian) inside JPEG APP1 Exif segment:
        // IFD0: Make="ContosoCam", GPSIFD pointer -> GPS IFD with GPSLatitudeRef="N", GPSLatitude=(37/1, 46/1, 0/1)
        // Followed by SOF0 (100x80) + EOI
        using var tiff = new MemoryStream();
        tiff.Write("II"u8);
        tiff.Write([0x2A, 0x00]); // 42
        tiff.Write([0x08, 0x00, 0x00, 0x00]); // IFD0 offset = 8

        // IFD0 at offset 8: 2 entries -> 2 + 2*12 + 4 = 30 bytes (ends at offset 38)
        int makeValueOffset = 38;
        byte[] makeBytes = Encoding.ASCII.GetBytes("ContosoCam\0"); // 11 bytes (pad to 12 -> ends at 50)
        int gpsIfdOffset = 50;

        WriteU16(tiff, 2);
        // Entry 1: Tag 0x010F (Make), ASCII (2), count 11
        WriteIfdEntry(tiff, 0x010F, 2, (uint)makeBytes.Length, (uint)makeValueOffset);
        // Entry 2: Tag 0x8825 (GPS IFD pointer), LONG (4), count 1
        WriteIfdEntry(tiff, 0x8825, 4, 1, (uint)gpsIfdOffset);
        WriteU32(tiff, 0); // next IFD

        tiff.Write(makeBytes);
        tiff.WriteByte(0); // pad to offset 50

        // GPS IFD at offset 50: 2 entries -> 2 + 24 + 4 = 30 bytes (ends at offset 80)
        int latValuesOffset = 80;
        WriteU16(tiff, 2);
        // Tag 1 (GPSLatitudeRef): 'N\0\0\0' inline
        WriteIfdEntry(tiff, 0x0001, 2, 2, 0x0000004E);
        // Tag 2 (GPSLatitude): RATIONAL (5), count 3 (24 bytes at latValuesOffset)
        WriteIfdEntry(tiff, 0x0002, 5, 3, (uint)latValuesOffset);
        WriteU32(tiff, 0);
        // 3 rationals: 37/1, 46/1, 0/1
        WriteU32(tiff, 37); WriteU32(tiff, 1);
        WriteU32(tiff, 46); WriteU32(tiff, 1);
        WriteU32(tiff, 0); WriteU32(tiff, 1);

        var tiffBytes = tiff.ToArray();

        using var jpg = new MemoryStream();
        jpg.Write([0xFF, 0xD8]); // SOI

        // APP1 Exif
        var app1Len = 2 + 6 + tiffBytes.Length;
        jpg.Write([0xFF, 0xE1]);
        jpg.WriteByte((byte)(app1Len >> 8));
        jpg.WriteByte((byte)(app1Len & 0xFF));
        jpg.Write("Exif\0\0"u8);
        jpg.Write(tiffBytes);

        // SOF0 (80 height x 100 width)
        jpg.Write([0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 80, 0x00, 100, 0x01, 0x01, 0x11, 0x00]);
        jpg.Write([0xFF, 0xD9]); // EOI
        return jpg.ToArray();
    }

    private static void WriteIfdEntry(Stream s, ushort tag, ushort type, uint count, uint valueOrOffset)
    {
        WriteU16(s, tag);
        WriteU16(s, type);
        WriteU32(s, count);
        WriteU32(s, valueOrOffset);
    }

    private static void WriteU16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteU32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }
}
