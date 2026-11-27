using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Scanning;
using AIFileOrganizer.Scanning.Parsing;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace AIFileOrganizer.ScanningTests;

public sealed class PdfDocumentParserTests : IDisposable
{
    private readonly string _tempRoot;

    public PdfDocumentParserTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-pdf-test-{Guid.NewGuid():N}");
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
    public async Task ValidPdf_ExtractsBoundedTextAndDocumentMetadata()
    {
        var pdfPath = Path.Combine(_tempRoot, "invoice.pdf");
        CreateTextPdf(pdfPath, pageCount: 2, title: "2026 Invoice", textPerPage: "Invoice Total $120.00");

        var result = await RunPdfParserAsync(pdfPath);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Equal("2", result.SafeMetadata["pageCount"]);
        Assert.Equal("2026 Invoice", result.SafeMetadata["title"]);
        Assert.Contains("Invoice Total", result.EphemeralText);
    }

    [Fact]
    public async Task MultiPagePdf_RespectsMaxPageCap_AndMarksPartial()
    {
        var pdfPath = Path.Combine(_tempRoot, "long.pdf");
        CreateTextPdf(pdfPath, pageCount: 12, title: "Long Book", textPerPage: "Page sample content");

        var result = await RunPdfParserAsync(pdfPath);

        Assert.Equal(ExtractionStatus.Partial, result.Status);
        Assert.Equal("12", result.SafeMetadata["pageCount"]);
        Assert.Equal("10", result.SafeMetadata["pagesInspected"]);
        Assert.Equal("true", result.SafeMetadata["truncated"]);
    }

    [Fact]
    public async Task ScannedNoTextPdf_ReportsScannedNoTextLayer()
    {
        var pdfPath = Path.Combine(_tempRoot, "scanned.pdf");
        var builder = new PdfDocumentBuilder();
        builder.AddPage(PageSize.A4);
        await File.WriteAllBytesAsync(pdfPath, builder.Build());

        var result = await RunPdfParserAsync(pdfPath);

        Assert.Equal(ExtractionStatus.Partial, result.Status);
        Assert.Null(result.EphemeralText);
        Assert.Equal("true", result.SafeMetadata["scannedOrImageOnly"]);
        Assert.Contains("Scanned PDF", result.StatusReason);
    }

    [Fact]
    public async Task CorruptPdfHeader_ReportsCorrupt()
    {
        var pdfPath = Path.Combine(_tempRoot, "corrupt.pdf");
        await File.WriteAllTextAsync(pdfPath, "%PDF-1.7\nnot-valid-xref-or-trailer");

        var result = await RunPdfParserAsync(pdfPath);

        Assert.Equal(ExtractionStatus.Corrupt, result.Status);
    }

    [Fact]
    public async Task EncryptedPdf_ReportsEncryptedStatus()
    {
        var pdfPath = Path.Combine(_tempRoot, "locked.pdf");
        // Minimal valid PDF structure with a Standard /Encrypt dictionary so PdfPig detects encryption
        var encryptedPdf =
            "%PDF-1.4\n" +
            "1 0 obj << /Type /Catalog /Pages 2 0 R >> endobj\n" +
            "2 0 obj << /Type /Pages /Kids [] /Count 0 >> endobj\n" +
            "3 0 obj << /Filter /Standard /V 2 /R 3 /Length 128 /O (01234567890123456789012345678901) /U (01234567890123456789012345678901) /P -4 >> endobj\n" +
            "xref\n0 4\n" +
            "0000000000 65535 f \n" +
            "0000000009 00000 n \n" +
            "0000000058 00000 n \n" +
            "0000000115 00000 n \n" +
            "trailer << /Size 4 /Root 1 0 R /Encrypt 3 0 R >>\n" +
            "startxref\n285\n%%EOF\n";
        await File.WriteAllTextAsync(pdfPath, encryptedPdf);

        var result = await RunPdfParserAsync(pdfPath);

        Assert.Equal(ExtractionStatus.Encrypted, result.Status);
        Assert.Equal("true", result.SafeMetadata["encrypted"]);
    }

    [Fact]
    public async Task OversizedPdfMetadataCheck_SkipsFullReadAndReturnsPartial()
    {
        var pdfPath = Path.Combine(_tempRoot, "big.pdf");
        CreateTextPdf(pdfPath, pageCount: 1, title: "Big", textPerPage: "Hello");

        var info = new FileInfo(pdfPath);
        var candidate = new EnumeratedFileCandidate(
            pdfPath, "big.pdf", info.Name, info.Extension, SizeBytes: 60L * 1024 * 1024,
            info.CreationTimeUtc, info.LastWriteTimeUtc, info.Attributes);

        var registry = new ParserRegistry([new PdfDocumentParser()]);
        var config = new ScanConfiguration(_tempRoot, ScanMode.Deep, [DeepScanFamily.PdfDocuments], false, []);
        var result = await registry.ExtractForTestingAsync(candidate, config);

        Assert.Equal(ExtractionStatus.Partial, result.Status);
        Assert.Equal("true", result.SafeMetadata["oversized"]);
    }

    private async Task<ParserExtractionResult> RunPdfParserAsync(string path)
    {
        var info = new FileInfo(path);
        var candidate = new EnumeratedFileCandidate(
            path, Path.GetRelativePath(_tempRoot, path), info.Name, info.Extension, info.Length,
            info.CreationTimeUtc, info.LastWriteTimeUtc, info.Attributes);

        var registry = new ParserRegistry([new PdfDocumentParser()]);
        var config = new ScanConfiguration(_tempRoot, ScanMode.Deep, [DeepScanFamily.PdfDocuments], false, []);
        return await registry.ExtractForTestingAsync(candidate, config);
    }

    private static void CreateTextPdf(string path, int pageCount, string title, string textPerPage)
    {
        var builder = new PdfDocumentBuilder();
        builder.DocumentInformation.Title = title;
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);

        for (int i = 0; i < pageCount; i++)
        {
            var page = builder.AddPage(PageSize.A4);
            page.AddText($"{textPerPage} #{i + 1}", 12, new PdfPoint(50, 700), font);
        }

        File.WriteAllBytes(path, builder.Build());
    }
}
