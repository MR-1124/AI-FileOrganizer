using System.Security.Cryptography;
using AIFileOrganizer.Core.Models;
using Microsoft.Extensions.Logging;

namespace AIFileOrganizer.AI;

/// <summary>
/// User-controlled configuration for optional Phase 4 local AI file analysis.
/// </summary>
public sealed record LocalAnalysisSettings(
    bool IsEnabled,
    string ModelId,
    bool AllowVision);

/// <summary>
/// Ephemeral payload container for a single item analysis.
/// Disposing clears owned image byte buffers immediately so raw content is never retained.
/// </summary>
public sealed class EphemeralAnalysisInput : IDisposable
{
    private byte[]? _ownedImageBytes;
    private bool _disposed;

    public EphemeralAnalysisInput(
        Guid correlationId,
        string leafFileName,
        string extension,
        long sizeBytes,
        DateTimeOffset modifiedUtc,
        DeepScanFamily? detectedFamily,
        IReadOnlyDictionary<string, string> safeMetadata,
        string? ephemeralTextExcerpt,
        byte[]? ownedImageBytes,
        string? imageMimeType)
    {
        CorrelationId = correlationId;
        LeafFileName = leafFileName;
        Extension = extension;
        SizeBytes = sizeBytes;
        ModifiedUtc = modifiedUtc;
        DetectedFamily = detectedFamily;
        SafeMetadata = safeMetadata;
        EphemeralTextExcerpt = ephemeralTextExcerpt;
        _ownedImageBytes = ownedImageBytes;
        ImageMimeType = imageMimeType;
    }

    public Guid CorrelationId { get; }
    public string LeafFileName { get; }
    public string Extension { get; }
    public long SizeBytes { get; }
    public DateTimeOffset ModifiedUtc { get; }
    public DeepScanFamily? DetectedFamily { get; }
    public IReadOnlyDictionary<string, string> SafeMetadata { get; }
    public string? EphemeralTextExcerpt { get; private set; }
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
        EphemeralTextExcerpt = null;
        if (_ownedImageBytes is not null)
        {
            CryptographicOperations.ZeroMemory(_ownedImageBytes);
            _ownedImageBytes = null;
        }
    }
}

/// <summary>
/// Executes bounded, opt-in per-item local AI semantic analysis without retaining extracted text or image bytes.
/// Never persists raw extracted content, never logs extracted content, and never produces file operations.
/// </summary>
public sealed class LocalFileAnalysisService
{
    private readonly IAIProvider _provider;
    private readonly ILogger<LocalFileAnalysisService>? _logger;

    public LocalFileAnalysisService(
        IAIProvider provider,
        ILogger<LocalFileAnalysisService>? logger = null)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _logger = logger;
    }

    public async Task<AIAnalysisResponse> AnalyzeSingleAsync(
        EphemeralAnalysisInput input,
        LocalAnalysisSettings settings,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            if (!settings.IsEnabled)
            {
                return new AIAnalysisResponse(
                    false,
                    AIProviderErrorKind.UnsupportedCapability,
                    null,
                    "Local AI analysis is disabled by user setting.");
            }

            bool allowVisionForItem = settings.AllowVision && !input.ImageBytes.IsEmpty;
            var request = new FileAnalysisRequest(
                CorrelationId: input.CorrelationId,
                ModelId: settings.ModelId,
                LeafFileName: input.LeafFileName,
                Extension: input.Extension,
                SizeBytes: input.SizeBytes,
                ModifiedUtc: input.ModifiedUtc,
                DetectedFamily: input.DetectedFamily,
                SafeMetadata: input.SafeMetadata,
                EphemeralTextExcerpt: input.EphemeralTextExcerpt,
                EphemeralImageBytes: allowVisionForItem ? input.ImageBytes : ReadOnlyMemory<byte>.Empty,
                ImageMimeType: allowVisionForItem ? input.ImageMimeType : null,
                AllowVision: allowVisionForItem);

            var response = await _provider.AnalyzeFileAsync(request, cancellationToken).ConfigureAwait(false);
            _logger?.LogInformation(
                "Analyzed item {CorrelationId}: Success={Success} ErrorKind={ErrorKind}",
                input.CorrelationId,
                response.IsSuccess,
                response.ErrorKind);

            return response;
        }
        finally
        {
            // Guaranteed cleanup on success, error, timeout, or cancellation.
            input.Dispose();
        }
    }
}
