using System.Buffers.Binary;
using System.Text;
using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Scanning.Parsing;

/// <summary>
/// Bounded audio/video container metadata extractor reading at most a 2 MB header slice.
/// Never performs audio transcription or video frame decoding.
/// </summary>
public sealed class MediaMetadataParser : IFileContentParser
{
    public string ParserId => "v1.media-metadata";
    public DeepScanFamily Family => DeepScanFamily.AudioAndVideoMetadata;
    public int Priority => 130;
    public TimeSpan Timeout => TimeSpan.FromSeconds(2);

    public IReadOnlySet<string> HintExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".m4a", ".mp4", ".mkv", ".mov", ".avi"
    };

    public bool CanParse(ReadOnlySpan<byte> headerBytes, string extension)
    {
        return DetectFormat(headerBytes, extension) is not null;
    }

    public async Task<ParserExtractionResult> ExtractAsync(
        ParserInput input,
        ExtractionLimits limits,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var detected = DetectFormat(input.SniffedHeader.Span, input.File.Extension);
        if (detected is null)
        {
            return new ParserExtractionResult(
                Family, ExtractionStatus.Unsupported, null, new Dictionary<string, string>(),
                "Unrecognized audio/video container signature.");
        }

        try
        {
            await using var bounded = new BoundedCancellationStream(
                new NonDisposingStream(input.ContentStream),
                limits.MaxMediaHeaderSliceBytes,
                cancellationToken);

            var sliceLength = (int)Math.Min(input.File.SizeBytes, limits.MaxMediaHeaderSliceBytes);
            var slice = new byte[sliceLength];
            int totalRead = 0;
            while (totalRead < sliceLength)
            {
                var read = await bounded.ReadAsync(slice.AsMemory(totalRead, sliceLength - totalRead), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0) break;
                totalRead += read;
            }

            var span = slice.AsSpan(0, totalRead);
            var meta = new Dictionary<string, string>
            {
                ["format"] = detected,
                ["mediaAnalysis"] = "metadataOnly"
            };

            string? reason = null;
            var status = ExtractionStatus.Success;

            switch (detected)
            {
                case "wav":
                    if (!TryParseWav(span, input.File.SizeBytes, meta))
                    {
                        status = ExtractionStatus.Corrupt;
                        reason = "Corrupt WAV/RIFF header.";
                    }
                    break;
                case "avi":
                    if (!TryParseAvi(span, meta))
                    {
                        status = ExtractionStatus.Corrupt;
                        reason = "Corrupt AVI/RIFF header.";
                    }
                    break;
                case "flac":
                    if (!TryParseFlac(span, meta))
                    {
                        status = ExtractionStatus.Corrupt;
                        reason = "Corrupt FLAC metadata block.";
                    }
                    break;
                case "mp3":
                    TryParseId3v2(span, meta);
                    break;
                case "mp4":
                case "m4a":
                case "mov":
                    TryParseIsoBmff(span, meta);
                    if (input.File.SizeBytes > limits.MaxMediaHeaderSliceBytes && !meta.ContainsKey("durationMs"))
                    {
                        status = ExtractionStatus.Partial;
                        reason = "Media metadata bounded to 2 MB header slice (no transcription/frame analysis).";
                    }
                    break;
                case "mkv":
                    meta["container"] = "ebml";
                    break;
            }

            return new ParserExtractionResult(
                Family,
                status,
                null,
                meta,
                reason ?? "Media metadata only (transcription and frame analysis deferred in v1).");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ParserExtractionResult(
                Family,
                ExtractionStatus.Corrupt,
                null,
                new Dictionary<string, string>(),
                $"Corrupt or unreadable media container ({ex.GetType().Name}).");
        }
    }

    private static string? DetectFormat(ReadOnlySpan<byte> h, string extension)
    {
        if (h.Length >= 12 && h.StartsWith("RIFF"u8))
        {
            var type = h.Slice(8, 4);
            if (type.SequenceEqual("WAVE"u8)) return "wav";
            if (type.SequenceEqual("AVI "u8)) return "avi";
        }

        if (h.Length >= 4 && h.StartsWith("fLaC"u8)) return "flac";
        if (h.Length >= 3 && h.StartsWith("ID3"u8)) return "mp3";
        if (h.Length >= 2 && h[0] == 0xFF && (h[1] & 0xE0) == 0xE0 && extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            return "mp3";
        }

        if (h.Length >= 4 && h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3)
        {
            return "mkv";
        }

        if (h.Length >= 12 && h.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = h.Slice(8, 4);
            if (brand.StartsWith("M4A"u8)) return "m4a";
            if (brand.StartsWith("qt"u8)) return "mov";
            return extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase) ? "m4a"
                : extension.Equals(".mov", StringComparison.OrdinalIgnoreCase) ? "mov"
                : "mp4";
        }

        return null;
    }

    private static bool TryParseWav(ReadOnlySpan<byte> data, long totalFileSize, Dictionary<string, string> meta)
    {
        if (data.Length < 12 || !data.StartsWith("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            return false;
        }

        int pos = 12;
        int byteRate = 0;
        long dataSize = 0;
        bool foundFmt = false;

        while (pos + 8 <= data.Length)
        {
            var chunkId = data.Slice(pos, 4);
            uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
            pos += 8;

            if (chunkId.SequenceEqual("fmt "u8) && pos + 16 <= data.Length && chunkSize >= 16)
            {
                foundFmt = true;
                ushort channels = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 2, 2));
                uint sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 4, 4));
                byteRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(pos + 8, 4));
                ushort bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(pos + 14, 2));

                meta["channels"] = channels.ToString();
                meta["sampleRateHz"] = sampleRate.ToString();
                meta["bitsPerSample"] = bitsPerSample.ToString();
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataSize = chunkSize;
                break;
            }

            long advance = chunkSize + (chunkSize & 1);
            if (advance <= 0 || pos + advance > data.Length)
            {
                break;
            }

            pos += (int)advance;
        }

        if (!foundFmt)
        {
            return false;
        }

        if (byteRate > 0)
        {
            long effectiveDataBytes = dataSize > 0 ? dataSize : Math.Max(0, totalFileSize - 44);
            long durationMs = (effectiveDataBytes * 1000L) / byteRate;
            meta["durationMs"] = durationMs.ToString();
        }

        return true;
    }

    private static bool TryParseAvi(ReadOnlySpan<byte> data, Dictionary<string, string> meta)
    {
        if (data.Length < 12 || !data.StartsWith("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("AVI "u8))
        {
            return false;
        }

        // Scan bounded header for 'avih' main AVI header chunk
        for (int i = 12; i + 48 <= data.Length; i++)
        {
            if (data.Slice(i, 4).SequenceEqual("avih"u8))
            {
                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
                int payload = i + 8;
                if (chunkSize >= 40 && payload + 40 <= data.Length)
                {
                    uint microSecPerFrame = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload, 4));
                    uint totalFrames = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload + 16, 4));
                    uint width = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload + 32, 4));
                    uint height = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(payload + 36, 4));

                    meta["width"] = width.ToString();
                    meta["height"] = height.ToString();
                    if (microSecPerFrame > 0 && totalFrames > 0)
                    {
                        meta["durationMs"] = ((microSecPerFrame * (long)totalFrames) / 1000L).ToString();
                    }
                    return true;
                }
            }
        }

        return true;
    }

    private static bool TryParseFlac(ReadOnlySpan<byte> data, Dictionary<string, string> meta)
    {
        if (data.Length < 8 || !data.StartsWith("fLaC"u8))
        {
            return false;
        }

        int pos = 4;
        bool parsedStreamInfo = false;

        while (pos + 4 <= data.Length)
        {
            byte blockHeader = data[pos];
            bool isLast = (blockHeader & 0x80) != 0;
            int blockType = blockHeader & 0x7F;
            int blockLen = (data[pos + 1] << 16) | (data[pos + 2] << 8) | data[pos + 3];
            pos += 4;

            if (pos + blockLen > data.Length)
            {
                break;
            }

            var block = data.Slice(pos, blockLen);
            if (blockType == 0 && block.Length >= 18)
            {
                parsedStreamInfo = true;
                int sampleRate = (block[10] << 12) | (block[11] << 4) | (block[12] >> 4);
                int channels = ((block[12] >> 1) & 0x07) + 1;
                long totalSamples = ((long)(block[13] & 0x0F) << 32)
                    | ((long)block[14] << 24)
                    | ((long)block[15] << 16)
                    | ((long)block[16] << 8)
                    | block[17];

                meta["sampleRateHz"] = sampleRate.ToString();
                meta["channels"] = channels.ToString();
                if (sampleRate > 0 && totalSamples > 0)
                {
                    meta["durationMs"] = ((totalSamples * 1000L) / sampleRate).ToString();
                }
            }
            else if (blockType == 4) // VORBIS_COMMENT
            {
                ParseVorbisComments(block, meta);
            }

            pos += blockLen;
            if (isLast) break;
        }

        return parsedStreamInfo;
    }

    private static void ParseVorbisComments(ReadOnlySpan<byte> block, Dictionary<string, string> meta)
    {
        if (block.Length < 8) return;
        int vendorLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(block);
        int pos = 4 + Math.Max(0, vendorLen);
        if (pos + 4 > block.Length) return;

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(pos, 4));
        pos += 4;

        for (uint i = 0; i < Math.Min(count, 32); i++)
        {
            if (pos + 4 > block.Length) break;
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(pos, 4));
            pos += 4;
            if (len < 0 || pos + len > block.Length) break;

            var comment = Encoding.UTF8.GetString(block.Slice(pos, len));
            pos += len;

            int eq = comment.IndexOf('=');
            if (eq <= 0) continue;
            var key = comment[..eq].ToUpperInvariant();
            var val = TextSanitizer.SanitizeAndTruncate(comment[(eq + 1)..], 128);
            if (string.IsNullOrEmpty(val)) continue;

            if (key == "TITLE") meta["title"] = val;
            else if (key == "ARTIST") meta["artist"] = val;
            else if (key == "ALBUM") meta["album"] = val;
        }
    }

    private static void TryParseId3v2(ReadOnlySpan<byte> data, Dictionary<string, string> meta)
    {
        if (data.Length < 10 || !data.StartsWith("ID3"u8))
        {
            return;
        }

        byte majorVersion = data[3];
        if (majorVersion is < 2 or > 4) return;

        int tagSize = ((data[6] & 0x7F) << 21)
            | ((data[7] & 0x7F) << 14)
            | ((data[8] & 0x7F) << 7)
            | (data[9] & 0x7F);

        int limit = Math.Min(data.Length, 10 + tagSize);
        int pos = 10;

        while (pos + 10 <= limit && majorVersion >= 3)
        {
            if (data[pos] == 0) break;
            var frameId = Encoding.ASCII.GetString(data.Slice(pos, 4));
            int frameSize = majorVersion == 4
                ? ((data[pos + 4] & 0x7F) << 21) | ((data[pos + 5] & 0x7F) << 14) | ((data[pos + 6] & 0x7F) << 7) | (data[pos + 7] & 0x7F)
                : (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 4, 4));

            pos += 10;
            if (frameSize <= 0 || pos + frameSize > limit) break;

            if (frameId is "TIT2" or "TPE1" or "TALB")
            {
                var payload = data.Slice(pos, frameSize);
                var text = DecodeId3TextFrame(payload);
                if (!string.IsNullOrEmpty(text))
                {
                    var key = frameId switch { "TIT2" => "title", "TPE1" => "artist", _ => "album" };
                    meta[key] = text;
                }
            }

            pos += frameSize;
        }
    }

    private static string DecodeId3TextFrame(ReadOnlySpan<byte> payload)
    {
        if (payload.Length <= 1) return string.Empty;
        byte encodingByte = payload[0];
        var content = payload[1..];
        string raw = encodingByte switch
        {
            0 => Encoding.Latin1.GetString(content),
            1 => Encoding.Unicode.GetString(content),
            2 => Encoding.BigEndianUnicode.GetString(content),
            3 => Encoding.UTF8.GetString(content),
            _ => Encoding.UTF8.GetString(content)
        };
        return TextSanitizer.SanitizeAndTruncate(raw, 128);
    }

    private static void TryParseIsoBmff(ReadOnlySpan<byte> data, Dictionary<string, string> meta)
    {
        // Scan top-level boxes inside the 2 MB slice for 'moov' -> 'mvhd' duration if present near start
        int pos = 0;
        while (pos + 8 <= data.Length)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            if (size < 8 || pos + size > data.Length) break;

            var boxType = data.Slice(pos + 4, 4);
            if (boxType.SequenceEqual("moov"u8))
            {
                var moov = data.Slice(pos + 8, (int)size - 8);
                TryFindMvhd(moov, meta);
                break;
            }

            pos += (int)size;
        }
    }

    private static void TryFindMvhd(ReadOnlySpan<byte> moov, Dictionary<string, string> meta)
    {
        int pos = 0;
        while (pos + 8 <= moov.Length)
        {
            uint size = BinaryPrimitives.ReadUInt32BigEndian(moov.Slice(pos, 4));
            if (size < 8 || pos + size > moov.Length) break;

            if (moov.Slice(pos + 4, 4).SequenceEqual("mvhd"u8) && size >= 28)
            {
                var body = moov.Slice(pos + 8, (int)size - 8);
                byte version = body[0];
                if (version == 0 && body.Length >= 20)
                {
                    uint timescale = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(12, 4));
                    uint duration = BinaryPrimitives.ReadUInt32BigEndian(body.Slice(16, 4));
                    if (timescale > 0)
                    {
                        meta["durationMs"] = ((duration * 1000L) / timescale).ToString();
                    }
                }
                return;
            }

            pos += (int)size;
        }
    }
}
