using System.IO.Compression;
using System.Text;
using AIFileOrganizer.Core.Models;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace AIFileOrganizer.Scanning.Parsing;

/// <summary>
/// Bounded OOXML extractor for .docx, .xlsx, and .pptx using DocumentFormat.OpenXml (MIT).
/// Enforces ZIP central-directory decompression-ratio and part-size guards before opening XML parts.
/// </summary>
public sealed class OoxmlDocumentParser : IFileContentParser
{
    private const int MaxPackageEntries = 2000;
    private static ReadOnlySpan<byte> Ole2Magic => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public string ParserId => "v1.ooxml";
    public DeepScanFamily Family => DeepScanFamily.OfficeOpenXml;
    public int Priority => 200;
    public TimeSpan Timeout => TimeSpan.FromSeconds(5);

    public IReadOnlySet<string> HintExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".pptx"
    };

    public bool CanParse(ReadOnlySpan<byte> headerBytes, string extension)
    {
        if (!HintExtensions.Contains(extension))
        {
            return false;
        }

        return headerBytes.StartsWith("PK\x03\x04"u8) || headerBytes.StartsWith(Ole2Magic);
    }

    public Task<ParserExtractionResult> ExtractAsync(
        ParserInput input,
        ExtractionLimits limits,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (input.SniffedHeader.Span.StartsWith(Ole2Magic))
        {
            return Task.FromResult(new ParserExtractionResult(
                Family,
                ExtractionStatus.Encrypted,
                null,
                new Dictionary<string, string> { ["encrypted"] = "true" },
                "Encrypted or legacy OLE2-wrapped Office document."));
        }

        if (input.File.SizeBytes > limits.MaxOfficeFileBytes)
        {
            return Task.FromResult(new ParserExtractionResult(
                Family,
                ExtractionStatus.Partial,
                null,
                new Dictionary<string, string> { ["oversized"] = "true" },
                $"OOXML document exceeds {limits.MaxOfficeFileBytes / (1024 * 1024)} MB inspection limit; metadata only."));
        }

        try
        {
            using var bounded = new BoundedCancellationStream(
                new NonDisposingStream(input.ContentStream),
                limits.MaxOfficeFileBytes,
                cancellationToken);

            var safetyCheck = ValidateZipContainer(bounded, limits, cancellationToken);
            if (!safetyCheck.IsValid)
            {
                return Task.FromResult(new ParserExtractionResult(
                    Family,
                    safetyCheck.Status,
                    null,
                    new Dictionary<string, string>(),
                    safetyCheck.Reason));
            }

            bounded.Seek(0, SeekOrigin.Begin);

            var ext = input.File.Extension.ToLowerInvariant();
            return Task.FromResult(ext switch
            {
                ".docx" => ExtractDocx(bounded, limits, cancellationToken),
                ".xlsx" => ExtractXlsx(bounded, limits, cancellationToken),
                ".pptx" => ExtractPptx(bounded, limits, cancellationToken),
                _ => new ParserExtractionResult(Family, ExtractionStatus.Unsupported, null, new Dictionary<string, string>(), "Unsupported OOXML extension.")
            });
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
                $"Corrupt or unreadable OOXML file ({ex.GetType().Name})."));
        }
    }

    private static (bool IsValid, ExtractionStatus Status, string Reason) ValidateZipContainer(
        Stream stream,
        ExtractionLimits limits,
        CancellationToken ct)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);

        bool hasContentTypes = false;
        int entryCount = 0;

        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            entryCount++;

            if (entryCount > MaxPackageEntries)
            {
                return (false, ExtractionStatus.Corrupt, $"OOXML package exceeds {MaxPackageEntries} archive entries.");
            }

            if (entry.FullName.Contains("..", StringComparison.Ordinal))
            {
                return (false, ExtractionStatus.Corrupt, "OOXML archive entry contains invalid path traversal.");
            }

            if (entry.FullName.Equals("[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
            {
                hasContentTypes = true;
            }

            if (entry.Length > limits.MaxOoxmlPartBytes)
            {
                return (false, ExtractionStatus.Corrupt, $"OOXML part '{entry.Name}' exceeds {limits.MaxOoxmlPartBytes / (1024 * 1024)} MB uncompressed limit.");
            }

            if (entry.Length > 4096)
            {
                var ratio = entry.Length / (double)Math.Max(1L, entry.CompressedLength);
                if (ratio > limits.MaxOoxmlCompressionRatio)
                {
                    return (false, ExtractionStatus.Corrupt, $"OOXML part '{entry.Name}' exceeds {limits.MaxOoxmlCompressionRatio:0}:1 compression ratio guard.");
                }
            }
        }

        if (!hasContentTypes)
        {
            return (false, ExtractionStatus.Unsupported, "ZIP archive does not contain OOXML [Content_Types].xml.");
        }

        return (true, ExtractionStatus.Success, string.Empty);
    }

    private ParserExtractionResult ExtractDocx(Stream stream, ExtractionLimits limits, CancellationToken ct)
    {
        using var doc = WordprocessingDocument.Open(stream, isEditable: false);
        var metadata = ExtractCoreProperties(doc, "docx");

        var body = doc.MainDocumentPart?.Document?.Body;
        var sb = new StringBuilder();
        if (body is not null)
        {
            foreach (var para in body.Descendants<W.Paragraph>())
            {
                ct.ThrowIfCancellationRequested();
                var text = para.InnerText;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    if (sb.Length > 0) sb.AppendLine();
                    sb.Append(text);
                    if (sb.Length >= limits.MaxExtractedChars) break;
                }
            }
        }

        return BuildResult(sb, metadata, truncatedByStructure: false, limits);
    }

    private ParserExtractionResult ExtractXlsx(Stream stream, ExtractionLimits limits, CancellationToken ct)
    {
        using var doc = SpreadsheetDocument.Open(stream, isEditable: false);
        var metadata = ExtractCoreProperties(doc, "xlsx");

        var wbPart = doc.WorkbookPart;
        var sheets = wbPart?.Workbook?.Sheets?.Elements<S.Sheet>().ToList() ?? [];
        metadata["sheetCount"] = sheets.Count.ToString();

        var sharedStrings = wbPart?.SharedStringTablePart?.SharedStringTable?
            .Elements<S.SharedStringItem>()
            .Select(s => s.InnerText)
            .ToArray();

        var sb = new StringBuilder();
        int maxSheets = Math.Min(sheets.Count, limits.MaxOfficeSheetsOrSlides);
        int inspected = 0;

        for (int i = 0; i < maxSheets; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sheet = sheets[i];
            inspected++;

            if (!string.IsNullOrWhiteSpace(sheet.Name?.Value))
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append('[').Append(sheet.Name.Value).AppendLine("]");
            }

            if (sheet.Id?.Value is null
                || wbPart?.GetPartById(sheet.Id.Value) is not WorksheetPart wsPart
                || wsPart.Worksheet is null)
            {
                continue;
            }

            foreach (var row in wsPart.Worksheet.Descendants<S.Row>())
            {
                ct.ThrowIfCancellationRequested();
                var rowValues = new List<string>();
                foreach (var cell in row.Elements<S.Cell>())
                {
                    var val = ReadCellValue(cell, sharedStrings);
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        rowValues.Add(val);
                    }
                }

                if (rowValues.Count > 0)
                {
                    sb.AppendLine(string.Join(" | ", rowValues));
                }

                if (sb.Length >= limits.MaxExtractedChars)
                {
                    break;
                }
            }

            if (sb.Length >= limits.MaxExtractedChars)
            {
                break;
            }
        }

        metadata["sheetsInspected"] = inspected.ToString();
        return BuildResult(sb, metadata, truncatedByStructure: sheets.Count > limits.MaxOfficeSheetsOrSlides, limits);
    }

    private ParserExtractionResult ExtractPptx(Stream stream, ExtractionLimits limits, CancellationToken ct)
    {
        using var doc = PresentationDocument.Open(stream, isEditable: false);
        var metadata = ExtractCoreProperties(doc, "pptx");

        var presPart = doc.PresentationPart;
        var slideIds = presPart?.Presentation?.SlideIdList?.Elements<P.SlideId>().ToList() ?? [];
        metadata["slideCount"] = slideIds.Count.ToString();

        var sb = new StringBuilder();
        int maxSlides = Math.Min(slideIds.Count, limits.MaxOfficeSheetsOrSlides);
        int inspected = 0;

        for (int i = 0; i < maxSlides; i++)
        {
            ct.ThrowIfCancellationRequested();
            inspected++;

            var relId = slideIds[i].RelationshipId?.Value;
            if (relId is null
                || presPart?.GetPartById(relId) is not SlidePart slidePart
                || slidePart.Slide is null)
            {
                continue;
            }

            foreach (var text in slidePart.Slide.Descendants<A.Text>())
            {
                ct.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(text.Text))
                {
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(text.Text);
                    if (sb.Length >= limits.MaxExtractedChars) break;
                }
            }

            if (sb.Length >= limits.MaxExtractedChars)
            {
                break;
            }

            sb.AppendLine();
        }

        metadata["slidesInspected"] = inspected.ToString();
        return BuildResult(sb, metadata, truncatedByStructure: slideIds.Count > limits.MaxOfficeSheetsOrSlides, limits);
    }

    private ParserExtractionResult BuildResult(
        StringBuilder sb,
        Dictionary<string, string> metadata,
        bool truncatedByStructure,
        ExtractionLimits limits)
    {
        var sanitized = TextSanitizer.SanitizeAndTruncate(sb.ToString(), limits.MaxExtractedChars);
        var truncated = truncatedByStructure || sb.Length > limits.MaxExtractedChars;
        metadata["truncated"] = truncated ? "true" : "false";

        return new ParserExtractionResult(
            Family,
            truncated ? ExtractionStatus.Partial : ExtractionStatus.Success,
            string.IsNullOrEmpty(sanitized) ? null : sanitized,
            metadata,
            truncated ? "Bounded OOXML text extracted under sheet/slide/char limits." : null);
    }

    private static string? ReadCellValue(S.Cell cell, string[]? sharedStrings)
    {
        if (cell.DataType?.Value == S.CellValues.InlineString)
        {
            return cell.InlineString?.InnerText ?? cell.InnerText;
        }

        var raw = cell.CellValue?.Text;
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        if (cell.DataType?.Value == S.CellValues.SharedString
            && sharedStrings is not null
            && int.TryParse(raw, out int idx)
            && idx >= 0
            && idx < sharedStrings.Length)
        {
            return sharedStrings[idx];
        }

        return raw;
    }

    private static Dictionary<string, string> ExtractCoreProperties(OpenXmlPackage package, string subFormat)
    {
        var meta = new Dictionary<string, string> { ["subFormat"] = subFormat };
        var props = package.PackageProperties;
        AddMeta(meta, "title", props.Title);
        AddMeta(meta, "creator", props.Creator);
        AddMeta(meta, "subject", props.Subject);
        if (props.Created.HasValue)
        {
            meta["created"] = props.Created.Value.ToUniversalTime().ToString("O");
        }
        return meta;
    }

    private static void AddMeta(IDictionary<string, string> dict, string key, string? value)
    {
        var cleaned = TextSanitizer.SanitizeAndTruncate(value, 256);
        if (!string.IsNullOrEmpty(cleaned))
        {
            dict[key] = cleaned;
        }
    }
}
