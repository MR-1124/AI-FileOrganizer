using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Persistence contract for scan session metadata and file inventory rows.
/// Implementations must store metadata only (no extracted text bodies or file contents).
/// </summary>
public interface IScanSessionStore
{
    Task EnsureInitializedAsync(CancellationToken cancellationToken = default);

    Task CreateSessionAsync(ScanSessionRecord session, CancellationToken cancellationToken = default);

    Task UpsertItemsBatchAsync(
        Guid sessionId,
        IReadOnlyList<ScannedFileRecord> items,
        CancellationToken cancellationToken = default);

    Task UpdateSessionProgressAsync(
        Guid sessionId,
        ScanSessionStatus status,
        ScanStage stage,
        long discoveredCount,
        long processedCount,
        long skippedCount,
        long errorCount,
        DateTimeOffset? completedUtc = null,
        string? errorMessage = null,
        CancellationToken cancellationToken = default);

    Task<ScanSessionRecord?> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ScanSessionRecord>> ListSessionsAsync(int limit = 50, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ScannedFileRecord>> GetSessionItemsPageAsync(
        Guid sessionId,
        int offset,
        int limit,
        CancellationToken cancellationToken = default);

    Task<long> CountSessionItemsAsync(Guid sessionId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Abstracts read-only file stream opening so Surface mode can be strictly verified to open zero file streams.
/// </summary>
public interface IFileStreamFactory
{
    Stream OpenRead(string canonicalPath, int bufferSize = 4096);
}

/// <summary>
/// Controls cooperative in-session pause/resume during an active scan.
/// </summary>
public interface IScanPauseController
{
    bool IsPaused { get; }
    void Pause();
    void Resume();
}

/// <summary>
/// Executes read-only surface or deep scans over a configured root folder or drive.
/// </summary>
public interface IFileScannerService
{
    Task<ScanRunResult> RunScanAsync(
        ScanConfiguration configuration,
        IProgress<ScanProgressSnapshot>? progress = null,
        IScanPauseController? pauseController = null,
        int? maxConcurrency = null,
        CancellationToken cancellationToken = default);
}
