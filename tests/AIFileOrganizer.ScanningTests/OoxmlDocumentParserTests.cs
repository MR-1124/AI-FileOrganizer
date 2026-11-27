using System.IO.Compression;
using System.Text;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Scanning;
using AIFileOrganizer.Scanning.Parsing;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace AIFileOrganizer.ScanningTests;

public sealed class OoxmlDocumentParserTests : IDisposable
{
    private readonly string _tempRoot;

    public OoxmlDocumentParserTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-ooxml-test-{Guid.NewGuid():N}");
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
    public async Task ValidDocx_ExtractsParagraphsAndCoreMetadata()
    {
        var path = Path.Combine(_tempRoot, "contract.docx");
        using (var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document))
        {
            doc.PackageProperties.Title = "Service Agreement";
            doc.PackageProperties.Creator = "Legal Team";
            var main = doc.AddMainDocumentPart();
            main.Document = new W.Document(new W.Body(
                new W.Paragraph(new W.Run(new W.Text("Effective Date: 2026-01-01"))),
                new W.Paragraph(new W.Run(new W.Text("Confidential terms.")))));
        }

        var result = await RunOoxmlAsync(path);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Equal("docx", result.SafeMetadata["subFormat"]);
        Assert.Equal("Service Agreement", result.SafeMetadata["title"]);
        Assert.Contains("Effective Date: 2026-01-01", result.EphemeralText);
    }

    [Fact]
    public async Task XlsxWithMoreThan15Sheets_CapsSheetsAndReturnsPartial()
    {
        var path = Path.Combine(_tempRoot, "budget.xlsx");
        using (var doc = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook))
        {
            var wbPart = doc.AddWorkbookPart();
            wbPart.Workbook = new S.Workbook();
            var sheets = wbPart.Workbook.AppendChild(new S.Sheets());

            for (uint i = 1; i <= 18; i++)
            {
                var wsPart = wbPart.AddNewPart<WorksheetPart>();
                wsPart.Worksheet = new S.Worksheet(new S.SheetData(
                    new S.Row(new S.Cell { DataType = S.CellValues.InlineString, InlineString = new S.InlineString(new S.Text($"RowSheet{i}")) })));
                sheets.Append(new S.Sheet
                {
                    Id = wbPart.GetIdOfPart(wsPart),
                    SheetId = i,
                    Name = $"Sheet{i}"
                });
            }
        }

        var result = await RunOoxmlAsync(path);

        Assert.Equal(ExtractionStatus.Partial, result.Status);
        Assert.Equal("18", result.SafeMetadata["sheetCount"]);
        Assert.Equal("15", result.SafeMetadata["sheetsInspected"]);
        Assert.Contains("RowSheet1", result.EphemeralText);
        Assert.DoesNotContain("RowSheet18", result.EphemeralText);
    }

    [Fact]
    public async Task ValidPptx_ExtractsSlideText()
    {
        var path = Path.Combine(_tempRoot, "deck.pptx");
        using (var doc = PresentationDocument.Create(path, PresentationDocumentType.Presentation))
        {
            var presPart = doc.AddPresentationPart();
            presPart.Presentation = new P.Presentation(new P.SlideIdList());
            var slidePart = presPart.AddNewPart<SlidePart>();
            slidePart.Slide = new P.Slide(new P.CommonSlideData(new P.ShapeTree(
                new P.Shape(new P.TextBody(new A.BodyProperties(), new A.Paragraph(new A.Run(new A.Text("Q4 Architecture Review"))))))));
            presPart.Presentation.SlideIdList!.Append(new P.SlideId
            {
                Id = 256U,
                RelationshipId = presPart.GetIdOfPart(slidePart)
            });
        }

        var result = await RunOoxmlAsync(path);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Equal("1", result.SafeMetadata["slideCount"]);
        Assert.Contains("Q4 Architecture Review", result.EphemeralText);
    }

    [Fact]
    public async Task Ole2EncryptedDocx_ReportsEncryptedStatus()
    {
        var path = Path.Combine(_tempRoot, "protected.docx");
        await File.WriteAllBytesAsync(path, [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, 0x00, 0x00]);

        var result = await RunOoxmlAsync(path);

        Assert.Equal(ExtractionStatus.Encrypted, result.Status);
        Assert.Equal("true", result.SafeMetadata["encrypted"]);
    }

    [Fact]
    public async Task ZipBombLikeOoxml_HighCompressionRatioEntry_IsRejectedBeforeDecompression()
    {
        var path = Path.Combine(_tempRoot, "bomb.docx");
        using (var fs = File.Create(path))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var ct = zip.CreateEntry("[Content_Types].xml");
            await using (var w = new StreamWriter(ct.Open()))
            {
                await w.WriteAsync("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"/>");
            }

            // Highly compressible 2 MB repeated-zeros XML entry (~1000:1 ratio) exceeds 100:1 ratio guard
            var bombEntry = zip.CreateEntry("word/document.xml", CompressionLevel.SmallestSize);
            await using var s = bombEntry.Open();
            var payload = Encoding.UTF8.GetBytes(new string('A', 2 * 1024 * 1024));
            await s.WriteAsync(payload);
        }

        var result = await RunOoxmlAsync(path);

        Assert.Equal(ExtractionStatus.Corrupt, result.Status);
        Assert.Contains("compression ratio", result.StatusReason, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<ParserExtractionResult> RunOoxmlAsync(string path)
    {
        var info = new FileInfo(path);
        var candidate = new EnumeratedFileCandidate(
            path, Path.GetRelativePath(_tempRoot, path), info.Name, info.Extension, info.Length,
            info.CreationTimeUtc, info.LastWriteTimeUtc, info.Attributes);

        var registry = new ParserRegistry([new OoxmlDocumentParser()]);
        var config = new ScanConfiguration(_tempRoot, ScanMode.Deep, [DeepScanFamily.OfficeOpenXml], false, []);
        return await registry.ExtractForTestingAsync(candidate, config);
    }
}
