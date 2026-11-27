using System.IO.Compression;
using System.Text;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.Scanning.Parsing;

/// <summary>
/// Bounded ZIP archive central-directory manifest inspector.
/// Never decompresses entries and never extracts files to disk.
/// </summary>
public sealed class ZipManifestParser : IFileContentParser
{
    public string ParserId => "v1.zip-manifest";
    public DeepScanFamily Family => DeepScanFamily.ZipManifests;
    public int Priority => 100;
    public TimeSpan Timeout => TimeSpan.FromSeconds(3);

    public IReadOnlySet<string> HintExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".zip"
    };

    public bool CanParse(ReadOnlySpan<byte> headerBytes, string extension)
    {
        if (!HintExtensions.Contains(extension))
        {
            return false;
        }

        return headerBytes.StartsWith("PK\x03\x04"u8) || headerBytes.StartsWith("PK\x05\x06"u8);
    }

    public Task<ParserExtractionResult> ExtractAsync(
        ParserInput input,
        ExtractionLimits limits,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (input.File.SizeBytes > limits.MaxZipFileBytes)
        {
            return Task.FromResult(new ParserExtractionResult(
                Family,
                ExtractionStatus.Partial,
                null,
                new Dictionary<string, string> { ["oversized"] = "true" },
                $"ZIP archive exceeds {limits.MaxZipFileBytes / (1024 * 1024)} MB inspection limit; metadata only."));
        }

        try
        {
            using var bounded = new BoundedCancellationStream(
                new NonDisposingStream(input.ContentStream),
                limits.MaxZipFileBytes,
                cancellationToken);

            // ZipArchiveMode.Read parses only the central directory; no entry streams are opened or decompressed.
            using var zip = new ZipArchive(bounded, ZipArchiveMode.Read, leaveOpen: true);

            int totalEntries = zip.Entries.Count;
            int listed = 0;
            int maxObservedDepth = 0;
            long totalUncompressed = 0;
            bool hasEncrypted = false;
            bool hasTraversal = false;
            bool depthExceeded = false;

            var sb = new StringBuilder();
            foreach (var entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                totalUncompressed += Math.Max(0, entry.Length);

                if (entry.IsEncrypted)
                {
                    hasEncrypted = true;
                }

                var normalized = entry.FullName.Replace('\\', '/').Trim('/');
                if (normalized.Contains("..", StringComparison.Ordinal))
                {
                    hasTraversal = true;
                }

                var depth = string.IsNullOrEmpty(normalized)
                    ? 0
                    : normalized.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;

                if (depth > maxObservedDepth)
                {
                    maxObservedDepth = depth;
                }

                if (depth > limits.MaxZipPathDepth)
                {
                    depthExceeded = true;
                    continue;
                }

                if (listed < limits.MaxZipEntries)
                {
                    listed++;
                    var cleanName = TextSanitizer.SanitizeAndTruncate(entry.FullName, 200);
                    if (!string.IsNullOrEmpty(cleanName))
                    {
                        sb.Append(cleanName)
                          .Append(" (")
                          .Append(entry.Length)
                          .AppendLine(" B)");
                    }
                }
            }

            var truncated = totalEntries > limits.MaxZipEntries || depthExceeded || sb.Length > limits.MaxExtractedChars;
            var metadata = new Dictionary<string, string>
            {
                ["entryCount"] = totalEntries.ToString(),
                ["listedEntries"] = listed.ToString(),
                ["totalUncompressedBytes"] = totalUncompressed.ToString(),
                ["maxDepth"] = maxObservedDepth.ToString(),
                ["hasEncryptedEntries"] = hasEncrypted ? "true" : "false",
                ["hasPathTraversal"] = hasTraversal ? "true" : "false",
                ["truncated"] = truncated ? "true" : "false"
            };

            var sanitized = TextSanitizer.SanitizeAndTruncate(sb.ToString(), limits.MaxExtractedChars);
            var status = hasEncrypted && listed == 0
                ? ExtractionStatus.Encrypted
                : truncated ? ExtractionStatus.Partial : ExtractionStatus.Success;

            string? reason = truncated
                ? $"Bounded ZIP manifest read ({listed}/{totalEntries} entries; never extracted)."
                : "ZIP central-directory manifest read (never extracted).";

            return Task.FromResult(new ParserExtractionResult(
                Family,
                status,
                string.IsNullOrEmpty(sanitized) ? null : sanitized,
                metadata,
                reason));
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
                $"Corrupt or unreadable ZIP central directory ({ex.GetType().Name})."));
        }
    }
}

/// <summary>
/// Builds the default Phase 3 v1 parser registry matching FILE_SUPPORT_MATRIX.md.
/// </summary>
public static class DefaultParserRegistryFactory
{
    public static IReadOnlyList<IFileContentParser> CreateDefaultParsers() =>
    [
        new OoxmlDocumentParser(),
        new PdfDocumentParser(),
        new RasterImageMetadataParser(),
        new MediaMetadataParser(),
        new ZipManifestParser(),
        new PlainTextParser()
    ];

    public static ParserRegistry CreateDefaultRegistry(
        IFileStreamFactory? streamFactory = null,
        ExtractionLimits? limits = null,
        IEphemeralExtractionConsumer? ephemeralConsumer = null)
    {
        return new ParserRegistry(CreateDefaultParsers(), streamFactory, limits, ephemeralConsumer);
    }
}
