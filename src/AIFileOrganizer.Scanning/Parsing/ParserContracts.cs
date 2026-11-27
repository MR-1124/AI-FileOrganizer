using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Scanning.Parsing;

/// <summary>
/// Configurable safety bounds enforced across content sniffing and v1 parsers.
/// </summary>
public sealed record ExtractionLimits
{
    public int MaxHeaderSniffBytes { get; init; } = 4096;
    public int MaxTextReadBytes { get; init; } = 64 * 1024;
    public int MaxExtractedChars { get; init; } = 8000;
    public long MaxPdfFileBytes { get; init; } = 50L * 1024 * 1024;
    public int MaxPdfPages { get; init; } = 10;
    public long MaxOfficeFileBytes { get; init; } = 50L * 1024 * 1024;
    public int MaxOfficeSheetsOrSlides { get; init; } = 15;
    public long MaxOoxmlPartBytes { get; init; } = 5L * 1024 * 1024;
    public double MaxOoxmlCompressionRatio { get; init; } = 100.0;
    public long MaxImageFileBytes { get; init; } = 50L * 1024 * 1024;
    public int MaxMediaHeaderSliceBytes { get; init; } = 2 * 1024 * 1024;
    public long MaxZipFileBytes { get; init; } = 500L * 1024 * 1024;
    public int MaxZipEntries { get; init; } = 200;
    public int MaxZipPathDepth { get; init; } = 16;
    public TimeSpan DefaultParserTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>
/// Bounded input passed to a matched parser.
/// </summary>
public sealed record ParserInput(
    EnumeratedFileCandidate File,
    Stream ContentStream,
    ReadOnlyMemory<byte> SniffedHeader);

/// <summary>
/// Ephemeral extraction output. <see cref="EphemeralText"/> is held in memory only and never persisted to SQLite.
/// </summary>
public sealed record ParserExtractionResult(
    DeepScanFamily? Family,
    ExtractionStatus Status,
    string? EphemeralText,
    IReadOnlyDictionary<string, string> SafeMetadata,
    string? StatusReason);

/// <summary>
/// Contract for extensible content sniffers and bounded format extractors.
/// </summary>
public interface IFileContentParser
{
    string ParserId { get; }
    DeepScanFamily Family { get; }
    int Priority { get; }
    IReadOnlySet<string> HintExtensions { get; }
    TimeSpan Timeout { get; }

    bool CanParse(ReadOnlySpan<byte> headerBytes, string extension);

    Task<ParserExtractionResult> ExtractAsync(
        ParserInput input,
        ExtractionLimits limits,
        CancellationToken cancellationToken);
}

/// <summary>
/// Ephemeral per-item handoff passed to an optional in-memory consumer (e.g., Phase 4 local AI).
/// Disposing zeroes any owned image bytes and clears references to extracted text immediately.
/// </summary>
public sealed class EphemeralExtractionHandoff : IDisposable
{
    private byte[]? _ownedImageBytes;
    private bool _disposed;

    public EphemeralExtractionHandoff(
        EnumeratedFileCandidate candidate,
        ParserExtractionResult extraction,
        byte[]? ownedImageBytes = null,
        string? imageMimeType = null)
    {
        Candidate = candidate;
        Extraction = extraction;
        _ownedImageBytes = ownedImageBytes;
        ImageMimeType = imageMimeType;
    }

    public EnumeratedFileCandidate Candidate { get; }
    public ParserExtractionResult Extraction { get; private set; }
    public ReadOnlyMemory<byte> ImageBytes => _ownedImageBytes ?? ReadOnlyMemory<byte>.Empty;
    public string? ImageMimeType { get; }
    public bool IsCleared => _disposed;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Extraction = Extraction with { EphemeralText = null };
        if (_ownedImageBytes is not null)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(_ownedImageBytes);
            _ownedImageBytes = null;
        }
    }
}

/// <summary>
/// Narrow per-item callback invoked while extracted content is still in memory.
/// Implementations may return bounded, non-raw semantic metadata tags (never raw text or image bytes).
/// </summary>
public interface IEphemeralExtractionConsumer
{
    Task<IReadOnlyDictionary<string, string>?> ConsumeAsync(
        EphemeralExtractionHandoff handoff,
        ScanConfiguration configuration,
        CancellationToken cancellationToken);
}
