using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Scanning.Parsing;

/// <summary>
/// Bounded parser for plain and structured text formats (.txt, .md, .csv, .json, .xml, .html, .htm, .log).
/// Rejects disguised binaries via header byte heuristics.
/// </summary>
public sealed partial class PlainTextParser : IFileContentParser
{
    public string ParserId => "v1.text";
    public DeepScanFamily Family => DeepScanFamily.PlainAndStructuredText;
    public int Priority => 50;
    public TimeSpan Timeout => TimeSpan.FromSeconds(2);

    public IReadOnlySet<string> HintExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".json", ".xml", ".html", ".htm", ".log"
    };

    public bool CanParse(ReadOnlySpan<byte> headerBytes, string extension)
    {
        if (!HintExtensions.Contains(extension) || headerBytes.IsEmpty)
        {
            return false;
        }

        // Reject common binary headers even when disguised with a text extension.
        if (LooksLikeKnownBinary(headerBytes))
        {
            return false;
        }

        // UTF-16 BOMs are valid text even though they contain NUL bytes.
        if (HasUtf16Bom(headerBytes))
        {
            return true;
        }

        int suspiciousControls = 0;
        for (int i = 0; i < headerBytes.Length; i++)
        {
            byte b = headerBytes[i];
            if (b == 0x00)
            {
                return false;
            }

            if (b < 0x20 && b is not (byte)'\t' and not (byte)'\n' and not (byte)'\r')
            {
                suspiciousControls++;
            }
        }

        return suspiciousControls * 20 <= headerBytes.Length; // < 5% unexpected control bytes
    }

    public async Task<ParserExtractionResult> ExtractAsync(
        ParserInput input,
        ExtractionLimits limits,
        CancellationToken cancellationToken)
    {
        await using var bounded = new BoundedCancellationStream(
            new NonDisposingStream(input.ContentStream),
            limits.MaxTextReadBytes,
            cancellationToken);

        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        int totalRead = 0;

        while (totalRead < limits.MaxTextReadBytes)
        {
            var toRead = Math.Min(buffer.Length, limits.MaxTextReadBytes - totalRead);
            var read = await bounded.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            ms.Write(buffer, 0, read);
            totalRead += read;
        }

        var bytes = ms.ToArray();
        var (encodingName, text) = DecodeText(bytes);

        var isHtml = input.File.Extension.Equals(".html", StringComparison.OrdinalIgnoreCase)
            || input.File.Extension.Equals(".htm", StringComparison.OrdinalIgnoreCase);

        if (isHtml)
        {
            text = StripHtml(text);
        }

        var sanitized = TextSanitizer.SanitizeAndTruncate(text, limits.MaxExtractedChars);
        var lineCount = string.IsNullOrEmpty(sanitized)
            ? 0
            : sanitized.Count(c => c == '\n') + 1;

        var truncatedByBytes = input.File.SizeBytes > limits.MaxTextReadBytes;
        var truncatedByChars = text.Length > limits.MaxExtractedChars;
        var truncated = truncatedByBytes || truncatedByChars;

        var meta = new Dictionary<string, string>
        {
            ["encoding"] = encodingName,
            ["lineCount"] = lineCount.ToString(),
            ["truncated"] = truncated ? "true" : "false",
            ["subFormat"] = isHtml ? "html" : input.File.Extension.TrimStart('.').ToLowerInvariant()
        };

        return new ParserExtractionResult(
            Family: Family,
            Status: truncated ? ExtractionStatus.Partial : ExtractionStatus.Success,
            EphemeralText: sanitized,
            SafeMetadata: meta,
            StatusReason: truncated
                ? $"Bounded text extracted ({limits.MaxTextReadBytes / 1024} KB / {limits.MaxExtractedChars} char cap)."
                : null);
    }

    private static bool HasUtf16Bom(ReadOnlySpan<byte> bytes)
    {
        return (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            || (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF);
    }

    private static bool LooksLikeKnownBinary(ReadOnlySpan<byte> b)
    {
        return (b.Length >= 2 && b[0] == 'M' && b[1] == 'Z')
            || b.StartsWith("%PDF-"u8)
            || b.StartsWith("PK\x03\x04"u8)
            || b.StartsWith("\x89PNG"u8)
            || (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF)
            || b.StartsWith("\x7FELF"u8)
            || b.StartsWith("SQLite format 3"u8);
    }

    private static (string EncodingName, string Text) DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return ("utf-8-bom", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return ("utf-16le", Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2));
        }
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return ("utf-16be", Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2));
        }

        return ("utf-8", Encoding.UTF8.GetString(bytes));
    }

    private static string StripHtml(string html)
    {
        var withoutScripts = ScriptStyleRegex().Replace(html, " ");
        var withoutTags = HtmlTagRegex().Replace(withoutScripts, " ");
        var decoded = WebUtility.HtmlDecode(withoutTags);
        return WhitespaceCollapseRegex().Replace(decoded, " ").Trim();
    }

    [GeneratedRegex("<(script|style)\\b[^>]*>.*?</\\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex("<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex("\\s{2,}")]
    private static partial Regex WhitespaceCollapseRegex();
}

/// <summary>
/// Prevents parser-level `using` blocks from prematurely disposing the outer stream owned by ParserRegistry.
/// </summary>
internal sealed class NonDisposingStream(Stream inner) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
