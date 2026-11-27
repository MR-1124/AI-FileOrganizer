using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Scanning;
using AIFileOrganizer.Scanning.Parsing;

namespace AIFileOrganizer.ScanningTests;

public sealed class PlainTextParserTests : IDisposable
{
    private readonly string _tempRoot;

    public PlainTextParserTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-txt-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("notes.txt", "Quarterly tax summary\n2026-04-15", "txt")]
    [InlineData("readme.md", "# Project Plan\nPhase 3", "md")]
    [InlineData("data.csv", "id,name\n1,Alice", "csv")]
    [InlineData("config.json", "{\"env\":\"local\"}", "json")]
    [InlineData("manifest.xml", "<root><item>A</item></root>", "xml")]
    public async Task PlainTextFormats_ExtractBoundedTextAndMetadata(string fileName, string content, string expectedSubFormat)
    {
        var path = Path.Combine(_tempRoot, fileName);
        await File.WriteAllTextAsync(path, content);

        var result = await RunParserAsync(path);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.Contains(content.Split('\n')[0], result.EphemeralText);
        Assert.Equal(expectedSubFormat, result.SafeMetadata["subFormat"]);
        Assert.Equal("false", result.SafeMetadata["truncated"]);
    }

    [Fact]
    public async Task HtmlFile_StripsScriptsStylesAndTags()
    {
        var path = Path.Combine(_tempRoot, "page.html");
        await File.WriteAllTextAsync(
            path,
            "<html><head><style>body{color:red}</style><script>alert('xss')</script></head><body><h1>Invoice 2026</h1><p>Paid</p></body></html>");

        var result = await RunParserAsync(path);

        Assert.Equal(ExtractionStatus.Success, result.Status);
        Assert.DoesNotContain("alert", result.EphemeralText);
        Assert.DoesNotContain("color:red", result.EphemeralText);
        Assert.Contains("Invoice 2026", result.EphemeralText);
        Assert.Contains("Paid", result.EphemeralText);
    }

    [Fact]
    public async Task BinaryDisguisedAsTxt_IsRejectedAsExtensionMismatch()
    {
        var path = Path.Combine(_tempRoot, "disguised.txt");
        await File.WriteAllBytesAsync(path, [0x4D, 0x5A, 0x00, 0x02, 0x00, 0xFF, 0xFE]);

        var result = await RunParserAsync(path);

        Assert.Equal(ExtractionStatus.Unsupported, result.Status);
        Assert.Null(result.EphemeralText);
        Assert.Contains("mismatch", result.StatusReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OversizedTextFile_CapsReadAndReturnsPartialStatus()
    {
        var path = Path.Combine(_tempRoot, "huge.log");
        await File.WriteAllTextAsync(path, new string('A', 90_000));

        var result = await RunParserAsync(path);

        Assert.Equal(ExtractionStatus.Partial, result.Status);
        Assert.Equal("true", result.SafeMetadata["truncated"]);
        Assert.NotNull(result.EphemeralText);
        Assert.True(result.EphemeralText.Length <= 8000);
    }

    private async Task<ParserExtractionResult> RunParserAsync(string path)
    {
        var info = new FileInfo(path);
        var candidate = new EnumeratedFileCandidate(
            path, Path.GetRelativePath(_tempRoot, path), info.Name, info.Extension, info.Length,
            info.CreationTimeUtc, info.LastWriteTimeUtc, info.Attributes);

        var registry = new ParserRegistry([new PlainTextParser()]);
        var config = new ScanConfiguration(_tempRoot, ScanMode.Deep, [DeepScanFamily.PlainAndStructuredText], false, []);
        return await registry.ExtractForTestingAsync(candidate, config);
    }
}
