using System.Text;
using AIFileOrganizer.Core.Models;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Exceptions;

namespace AIFileOrganizer.Scanning.Parsing;

/// <summary>
/// Bounded PDF text and metadata extractor using PdfPig (Apache-2.0).
/// Detects %PDF- header magic bytes, flags scanned/encrypted/corrupt PDFs,
/// and caps file size, page count, and extracted character length.
/// </summary>
public sealed class PdfDocumentParser : IFileContentParser
{
    public string ParserId => "v1.pdf";
    public DeepScanFamily Family => DeepScanFamily.PdfDocuments;
    public int Priority => 150;
    public TimeSpan Timeout => TimeSpan.FromSeconds(5);

    public IReadOnlySet<string> HintExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf"
    };

    public Task<ParserExtractionResult> ExtractAsync(
        ParserInput input,
        ExtractionLimits limits,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (input.File.SizeBytes > limits.MaxPdfFileBytes)
        {
            return Task.FromResult(new ParserExtractionResult(
                Family,
                ExtractionStatus.Partial,
                null,
                new Dictionary<string, string> { ["oversized"] = "true" },
                $"PDF exceeds {limits.MaxPdfFileBytes / (1024 * 1024)} MB inspection limit; metadata only."));
        }

        try
        {
            using var bounded = new BoundedCancellationStream(
                new NonDisposingStream(input.ContentStream),
                limits.MaxPdfFileBytes,
                cancellationToken);

            using var document = PdfDocument.Open(bounded);
            var metadata = new Dictionary<string, string>
            {
                ["pageCount"] = document.NumberOfPages.ToString()
            };

            AddSafeMeta(metadata, "title", document.Information?.Title);
            AddSafeMeta(metadata, "author", document.Information?.Author);
            AddSafeMeta(metadata, "subject", document.Information?.Subject);
            AddSafeMeta(metadata, "creationDate", document.Information?.CreationDate);

            var sb = new StringBuilder();
            int pagesToRead = Math.Min(document.NumberOfPages, limits.MaxPdfPages);
            int pagesInspected = 0;

            for (int pageNumber = 1; pageNumber <= pagesToRead; pageNumber++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = document.GetPage(pageNumber);
                var pageText = page.Text;
                pagesInspected++;

                if (!string.IsNullOrWhiteSpace(pageText))
                {
                    if (sb.Length > 0)
                    {
                        sb.AppendLine();
                    }

                    sb.Append(pageText);
                    if (sb.Length >= limits.MaxExtractedChars)
                    {
                        break;
                    }
                }
            }

            metadata["pagesInspected"] = pagesInspected.ToString();

            var sanitized = TextSanitizer.SanitizeAndTruncate(sb.ToString(), limits.MaxExtractedChars);
            if (string.IsNullOrWhiteSpace(sanitized))
            {
                metadata["scannedOrImageOnly"] = "true";
                return Task.FromResult(new ParserExtractionResult(
                    Family,
                    ExtractionStatus.Partial,
                    null,
                    metadata,
                    "Scanned PDF — no text layer extracted."));
            }

            var truncated = document.NumberOfPages > limits.MaxPdfPages || sb.Length > limits.MaxExtractedChars;
            metadata["truncated"] = truncated ? "true" : "false";

            return Task.FromResult(new ParserExtractionResult(
                Family,
                truncated ? ExtractionStatus.Partial : ExtractionStatus.Success,
                sanitized,
                metadata,
                truncated
                    ? $"Bounded PDF text extracted (max {limits.MaxPdfPages} pages / {limits.MaxExtractedChars} chars)."
                    : null));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (PdfDocumentEncryptedException)
        {
            return Task.FromResult(new ParserExtractionResult(
                Family,
                ExtractionStatus.Encrypted,
                null,
                new Dictionary<string, string> { ["encrypted"] = "true" },
                "Encrypted or password-protected PDF."));
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ParserExtractionResult(
                Family,
                ExtractionStatus.Corrupt,
                null,
                new Dictionary<string, string>(),
                $"Corrupt or unreadable PDF ({ex.GetType().Name})."));
        }
    }

    public bool CanParse(ReadOnlySpan<byte> headerBytes, string extension)
    {
        return headerBytes.StartsWith("%PDF-"u8);
    }

    private static void AddSafeMeta(IDictionary<string, string> dict, string key, string? rawValue)
    {
        var cleaned = TextSanitizer.SanitizeAndTruncate(rawValue, 256);
        if (!string.IsNullOrEmpty(cleaned))
        {
            dict[key] = cleaned;
        }
    }
}
