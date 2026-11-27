using AIFileOrganizer.Core.Models;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Jpeg;
using MetadataExtractor.Formats.Png;
using MetadataExtractor.Formats.WebP;

namespace AIFileOrganizer.Scanning.Parsing;

/// <summary>
/// Bounded raster image metadata extractor for JPG, PNG, and WebP using MetadataExtractor (Apache-2.0).
/// Extracts dimensions, format, and safe EXIF subset only — explicitly strips/ignores GPS metadata.
/// Does not perform AI vision analysis in Phase 3.
/// </summary>
public sealed class RasterImageMetadataParser : IFileContentParser
{
    public string ParserId => "v1.image-metadata";
    public DeepScanFamily Family => DeepScanFamily.RasterImages;
    public int Priority => 140;
    public TimeSpan Timeout => TimeSpan.FromSeconds(5);

    public IReadOnlySet<string> HintExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp"
    };

    public bool CanParse(ReadOnlySpan<byte> headerBytes, string extension)
    {
        return IsJpeg(headerBytes) || IsPng(headerBytes) || IsWebP(headerBytes);
    }

    public Task<ParserExtractionResult> ExtractAsync(
        ParserInput input,
        ExtractionLimits limits,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (input.File.SizeBytes > limits.MaxImageFileBytes)
        {
            return Task.FromResult(new ParserExtractionResult(
                Family,
                ExtractionStatus.Partial,
                null,
                new Dictionary<string, string> { ["oversized"] = "true" },
                $"Image exceeds {limits.MaxImageFileBytes / (1024 * 1024)} MB inspection limit; metadata only."));
        }

        try
        {
            using var bounded = new BoundedCancellationStream(
                new NonDisposingStream(input.ContentStream),
                limits.MaxImageFileBytes,
                cancellationToken);

            var directories = ImageMetadataReader.ReadMetadata(bounded);
            var metadata = new Dictionary<string, string>();
            var header = input.SniffedHeader.Span;

            if (IsJpeg(header))
            {
                metadata["format"] = "jpeg";
                var sof = directories.OfType<JpegDirectory>().FirstOrDefault();
                if (sof is not null)
                {
                    if (sof.ContainsTag(JpegDirectory.TagImageWidth))
                    {
                        metadata["width"] = sof.GetInt32(JpegDirectory.TagImageWidth).ToString();
                    }
                    if (sof.ContainsTag(JpegDirectory.TagImageHeight))
                    {
                        metadata["height"] = sof.GetInt32(JpegDirectory.TagImageHeight).ToString();
                    }
                }
            }
            else if (IsPng(header))
            {
                metadata["format"] = "png";
                var ihdr = directories.OfType<PngDirectory>()
                    .FirstOrDefault(d => d.ContainsTag(PngDirectory.TagImageWidth));
                if (ihdr is not null)
                {
                    metadata["width"] = ihdr.GetInt32(PngDirectory.TagImageWidth).ToString();
                    if (ihdr.ContainsTag(PngDirectory.TagImageHeight))
                    {
                        metadata["height"] = ihdr.GetInt32(PngDirectory.TagImageHeight).ToString();
                    }
                }
            }
            else if (IsWebP(header))
            {
                metadata["format"] = "webp";
                var webp = directories.OfType<WebPDirectory>().FirstOrDefault();
                if (webp is not null)
                {
                    if (webp.ContainsTag(WebPDirectory.TagImageWidth))
                    {
                        metadata["width"] = webp.GetInt32(WebPDirectory.TagImageWidth).ToString();
                    }
                    if (webp.ContainsTag(WebPDirectory.TagImageHeight))
                    {
                        metadata["height"] = webp.GetInt32(WebPDirectory.TagImageHeight).ToString();
                    }
                }
            }

            // Safe EXIF subset only — explicitly ignore GpsDirectory and any location tags.
            var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (ifd0 is not null)
            {
                AddSafe(metadata, "cameraMake", ifd0.GetDescription(ExifDirectoryBase.TagMake));
                AddSafe(metadata, "cameraModel", ifd0.GetDescription(ExifDirectoryBase.TagModel));
            }

            var subIfd = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            if (subIfd is not null)
            {
                AddSafe(metadata, "dateTaken", subIfd.GetDescription(ExifDirectoryBase.TagDateTimeOriginal));
            }

            bool hasGps = directories.OfType<GpsDirectory>().Any();
            if (hasGps)
            {
                metadata["gpsStripped"] = "true";
            }

            if (!metadata.ContainsKey("width") || !metadata.ContainsKey("height"))
            {
                return Task.FromResult(new ParserExtractionResult(
                    Family,
                    ExtractionStatus.Corrupt,
                    null,
                    metadata,
                    "Corrupt image: missing dimension headers."));
            }

            return Task.FromResult(new ParserExtractionResult(
                Family,
                ExtractionStatus.Success,
                null,
                metadata,
                hasGps ? "Image metadata extracted (GPS stripped)." : null));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ParserExtractionResult(
                Family,
                ExtractionStatus.Corrupt,
                null,
                new Dictionary<string, string>(),
                $"Corrupt or unreadable image ({ex.GetType().Name})."));
        }
    }

    private static bool IsJpeg(ReadOnlySpan<byte> h)
        => h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF;

    private static ReadOnlySpan<byte> PngMagic => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static bool IsPng(ReadOnlySpan<byte> h)
        => h.Length >= 8 && h.StartsWith(PngMagic);

    private static bool IsWebP(ReadOnlySpan<byte> h)
        => h.Length >= 12 && h.StartsWith("RIFF"u8) && h.Slice(8, 4).SequenceEqual("WEBP"u8);

    private static void AddSafe(IDictionary<string, string> dict, string key, string? value)
    {
        var cleaned = TextSanitizer.SanitizeAndTruncate(value, 128);
        if (!string.IsNullOrEmpty(cleaned))
        {
            dict[key] = cleaned;
        }
    }
}
