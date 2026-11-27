using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.AI;

/// <summary>
/// Typed failure categories for local and future AI providers.
/// </summary>
public enum AIProviderErrorKind
{
    None = 0,
    Unavailable = 1,
    ModelNotFound = 2,
    UnsupportedCapability = 3,
    Timeout = 4,
    Cancelled = 5,
    InvalidResponse = 6,
    ResourceLimit = 7,
    ServerError = 8,
    AuthenticationFailed = 9,
    RateLimited = 10,
    CloudBlockedByLocalOnly = 11,
    DisclosureRequired = 12
}

/// <summary>
/// Confidence level reported for semantic file analysis.
/// </summary>
public enum AnalysisConfidence
{
    Abstain = 0,
    Low = 1,
    Medium = 2,
    High = 3
}

/// <summary>
/// Describes verified capabilities of an AI provider and selected model.
/// Does not expose filesystem paths or file-operation tools.
/// </summary>
public sealed record ProviderCapabilities(
    string ProviderId,
    string DisplayName,
    string ModelId,
    bool IsLocal,
    bool SupportsText,
    bool SupportsVision,
    bool SupportsStructuredJsonSchema,
    int MaxContextTokens,
    long MaxImageBytes,
    bool SupportsCancellation);

/// <summary>
/// Metadata for a locally installed model discovered from a local runner (e.g., Ollama).
/// </summary>
public sealed record LocalModelInfo(
    string Name,
    long SizeBytes,
    string? Family,
    string? ParameterSize,
    string? QuantizationLevel,
    bool SupportsCompletion,
    bool? SupportsVision);

/// <summary>
/// Health and model-discovery status returned by a provider probe.
/// </summary>
public sealed record ProviderHealthResult(
    bool IsReachable,
    AIProviderErrorKind ErrorKind,
    string StatusMessage,
    IReadOnlyList<LocalModelInfo> AvailableModels);

/// <summary>
/// Minimal, path-free file analysis request passed to an AI provider.
/// Never carries full local directory paths or filesystem mutation permissions.
/// </summary>
public sealed record FileAnalysisRequest(
    Guid CorrelationId,
    string ModelId,
    string LeafFileName,
    string Extension,
    long SizeBytes,
    DateTimeOffset ModifiedUtc,
    DeepScanFamily? DetectedFamily,
    IReadOnlyDictionary<string, string> SafeMetadata,
    string? EphemeralTextExcerpt,
    ReadOnlyMemory<byte> EphemeralImageBytes,
    string? ImageMimeType,
    bool AllowVision);

/// <summary>
/// Semantic file signals only (Phase 4). Contains zero destination paths or file action fields.
/// </summary>
public sealed record FileSemanticSignal(
    string ShortDescription,
    string? DetectedCategory,
    IReadOnlyList<string> TopicLabels,
    AnalysisConfidence Confidence,
    bool IsAbstained,
    string? AbstentionReason);

/// <summary>
/// Typed outcome returned by <see cref="IAIProvider.AnalyzeFileAsync"/>.
/// </summary>
public sealed record AIAnalysisResponse(
    bool IsSuccess,
    AIProviderErrorKind ErrorKind,
    FileSemanticSignal? Signal,
    string? ErrorMessage);

/// <summary>
/// Advisory-only AI provider abstraction for Phase 4 local inference.
/// Implementations must never access the filesystem or execute file operations.
/// </summary>
public interface IAIProvider
{
    string ProviderId { get; }

    Task<ProviderHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LocalModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default);

    Task<ProviderCapabilities> GetCapabilitiesAsync(string modelId, CancellationToken cancellationToken = default);

    Task<AIAnalysisResponse> AnalyzeFileAsync(FileAnalysisRequest request, CancellationToken cancellationToken = default);
}
