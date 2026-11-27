using System.Threading.Channels;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.Scanning;

/// <summary>
/// Internal candidate produced by bounded directory enumeration.
/// </summary>
public sealed record EnumeratedFileCandidate(
    string CanonicalPath,
    string RelativePath,
    string FileName,
    string Extension,
    long SizeBytes,
    DateTimeOffset CreatedUtc,
    DateTimeOffset ModifiedUtc,
    FileAttributes Attributes);

/// <summary>
/// Optional deep-inspection hook invoked ONLY when ScanMode == Deep (implemented in Phase 3B/3C).
/// Ephemeral extracted text is discarded immediately after inspection and never returned for SQLite persistence.
/// </summary>
public interface IDeepInspectionAdapter
{
    Task<DeepInspectionOutcome> InspectAsync(
        EnumeratedFileCandidate candidate,
        ScanConfiguration configuration,
        CancellationToken cancellationToken);
}

public sealed record DeepInspectionOutcome(
    DeepScanFamily? DetectedFamily,
    ExtractionStatus Status,
    string? SafeMetadataJson,
    string? StatusReason);

/// <summary>
/// Bounded, cancellable, exclusion-aware read-only file scanner.
/// Never opens file content streams in Surface mode, never follows reparse points,
/// and streams metadata batches to SQLite to keep memory bounded on large trees.
/// </summary>
public sealed class BoundedFileScanner : IFileScannerService
{
    private const int CandidateChannelCapacity = 2048;
    private const int PersistenceBatchSize = 200;
    private const int ProgressIntervalItems = 100;
    private static readonly TimeSpan ProgressIntervalTime = TimeSpan.FromMilliseconds(100);

    private readonly IScanSessionStore _sessionStore;
    private readonly IDeepInspectionAdapter? _deepInspector;

    public BoundedFileScanner(
        IScanSessionStore sessionStore,
        IDeepInspectionAdapter? deepInspector = null)
    {
        _sessionStore = sessionStore ?? throw new ArgumentNullException(nameof(sessionStore));
        _deepInspector = deepInspector;
    }

    public async Task<ScanRunResult> RunScanAsync(
        ScanConfiguration configuration,
        IProgress<ScanProgressSnapshot>? progress = null,
        IScanPauseController? pauseController = null,
        int? maxConcurrency = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if (string.IsNullOrWhiteSpace(configuration.TargetPath))
        {
            throw new ArgumentException("Scan configuration must specify a TargetPath.", nameof(configuration));
        }

        var rootPath = Path.GetFullPath(configuration.TargetPath);
        if (!Directory.Exists(rootPath))
        {
            throw new DirectoryNotFoundException($"Target directory does not exist: '{rootPath}'.");
        }

        var rootInfo = new DirectoryInfo(rootPath);
        if ((rootInfo.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("Target root itself is a reparse point; scanning reparse points is disabled.");
        }

        var sessionId = Guid.NewGuid();
        var startedUtc = DateTimeOffset.UtcNow;
        var workerCount = Math.Clamp(maxConcurrency ?? Math.Max(1, Environment.ProcessorCount / 2), 1, 8);
        var pauseGate = pauseController as ScanPauseController;

        var initialSession = new ScanSessionRecord(
            SessionId: sessionId,
            RootPath: rootPath,
            Mode: configuration.Mode,
            Exclusions: configuration.ActiveExclusions,
            EnabledFamilies: configuration.EnabledFamilies,
            Status: ScanSessionStatus.Running,
            Stage: ScanStage.Initializing,
            DiscoveredCount: 0,
            ProcessedCount: 0,
            SkippedCount: 0,
            ErrorCount: 0,
            StartedUtc: startedUtc,
            CompletedUtc: null,
            ErrorMessage: null);

        await _sessionStore.CreateSessionAsync(initialSession, cancellationToken).ConfigureAwait(false);

        var matcher = new ExclusionMatcher(configuration.ActiveExclusions);
        var candidates = Channel.CreateBounded<EnumeratedFileCandidate>(new BoundedChannelOptions(CandidateChannelCapacity)
        {
            SingleWriter = true,
            SingleReader = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        var persistenceChannel = Channel.CreateBounded<ScannedFileRecord>(new BoundedChannelOptions(CandidateChannelCapacity)
        {
            SingleWriter = false,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        long discovered = 0;
        long processed = 0;
        long skipped = 0;
        long errors = 0;
        int enumerationDone = 0;
        string? latestRelativePath = null;
        long lastProgressTick = Environment.TickCount64;
        long lastProgressCount = 0;
        var progressSync = new object();

        void EmitProgress(ScanStage stage, ScanSessionStatus status, bool force)
        {
            var currentCount = Volatile.Read(ref processed) + Volatile.Read(ref skipped) + Volatile.Read(ref errors);
            var now = Environment.TickCount64;

            if (!force)
            {
                lock (progressSync)
                {
                    if ((now - lastProgressTick) < ProgressIntervalTime.TotalMilliseconds
                        && (currentCount - lastProgressCount) < ProgressIntervalItems)
                    {
                        return;
                    }

                    lastProgressTick = now;
                    lastProgressCount = currentCount;
                }
            }

            progress?.Report(new ScanProgressSnapshot(
                SessionId: sessionId,
                Stage: stage,
                Status: status,
                IsTotalKnown: Volatile.Read(ref enumerationDone) == 1,
                DiscoveredCount: Volatile.Read(ref discovered),
                ProcessedCount: Volatile.Read(ref processed),
                SkippedCount: Volatile.Read(ref skipped),
                ErrorCount: Volatile.Read(ref errors),
                CurrentRelativePath: Volatile.Read(ref latestRelativePath)));
        }

        async Task WaitPauseAndCancelAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (pauseGate is not null && pauseGate.IsPaused)
            {
                EmitProgress(
                    Volatile.Read(ref enumerationDone) == 1 ? ScanStage.Inspecting : ScanStage.Enumerating,
                    ScanSessionStatus.Paused,
                    force: true);
                await pauseGate.WaitIfPausedAsync(ct).ConfigureAwait(false);
                EmitProgress(
                    Volatile.Read(ref enumerationDone) == 1 ? ScanStage.Inspecting : ScanStage.Enumerating,
                    ScanSessionStatus.Running,
                    force: true);
            }
        }

        EmitProgress(ScanStage.Enumerating, ScanSessionStatus.Running, force: true);
        await _sessionStore.UpdateSessionProgressAsync(
            sessionId, ScanSessionStatus.Running, ScanStage.Enumerating, 0, 0, 0, 0,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var persistenceTask = Task.Run(async () =>
        {
            var batch = new List<ScannedFileRecord>(PersistenceBatchSize);
            try
            {
                await foreach (var record in persistenceChannel.Reader.ReadAllAsync(CancellationToken.None).ConfigureAwait(false))
                {
                    batch.Add(record);
                    if (batch.Count >= PersistenceBatchSize)
                    {
                        await _sessionStore.UpsertItemsBatchAsync(sessionId, batch, CancellationToken.None).ConfigureAwait(false);
                        batch.Clear();
                    }
                }

                if (batch.Count > 0)
                {
                    await _sessionStore.UpsertItemsBatchAsync(sessionId, batch, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch
            {
                if (batch.Count > 0)
                {
                    await _sessionStore.UpsertItemsBatchAsync(sessionId, batch, CancellationToken.None).ConfigureAwait(false);
                }
                throw;
            }
        }, CancellationToken.None);

        var producerTask = Task.Run(async () =>
        {
            var dirStack = new Stack<string>();
            dirStack.Push(rootPath);

            try
            {
                while (dirStack.Count > 0)
                {
                    await WaitPauseAndCancelAsync(cancellationToken).ConfigureAwait(false);
                    var currentDir = dirStack.Pop();

                    IEnumerable<FileSystemInfo> entries;
                    try
                    {
                        var dirInfo = new DirectoryInfo(currentDir);
                        entries = dirInfo.EnumerateFileSystemInfos("*", new EnumerationOptions
                        {
                            IgnoreInaccessible = false,
                            RecurseSubdirectories = false,
                            AttributesToSkip = 0
                        });
                    }
                    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                    {
                        Interlocked.Increment(ref errors);
                        EmitProgress(ScanStage.Enumerating, ScanSessionStatus.Running, force: false);
                        continue;
                    }

                    using var enumerator = entries.GetEnumerator();
                    while (true)
                    {
                        await WaitPauseAndCancelAsync(cancellationToken).ConfigureAwait(false);

                        FileSystemInfo entry;
                        try
                        {
                            if (!enumerator.MoveNext())
                            {
                                break;
                            }

                            entry = enumerator.Current;
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                        {
                            Interlocked.Increment(ref errors);
                            EmitProgress(ScanStage.Enumerating, ScanSessionStatus.Running, force: false);
                            continue;
                        }

                        var entryFullPath = entry.FullName;
                        var relativePath = Path.GetRelativePath(rootPath, entryFullPath);
                        var isDir = (entry.Attributes & FileAttributes.Directory) != 0;

                        if (matcher.ShouldExclude(entryFullPath, relativePath, entry.Name, entry.Attributes, isDir, out _))
                        {
                            Interlocked.Increment(ref skipped);
                            EmitProgress(ScanStage.Enumerating, ScanSessionStatus.Running, force: false);
                            continue;
                        }

                        if (isDir)
                        {
                            dirStack.Push(entryFullPath);
                            continue;
                        }

                        if (entry is not FileInfo fileInfo)
                        {
                            continue;
                        }

                        long sizeBytes;
                        DateTimeOffset createdUtc;
                        DateTimeOffset modifiedUtc;
                        try
                        {
                            sizeBytes = fileInfo.Length;
                            createdUtc = new DateTimeOffset(fileInfo.CreationTimeUtc, TimeSpan.Zero);
                            modifiedUtc = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero);
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                        {
                            Interlocked.Increment(ref errors);
                            EmitProgress(ScanStage.Enumerating, ScanSessionStatus.Running, force: false);
                            continue;
                        }

                        Interlocked.Increment(ref discovered);
                        Volatile.Write(ref latestRelativePath, relativePath);

                        var candidate = new EnumeratedFileCandidate(
                            CanonicalPath: entryFullPath,
                            RelativePath: relativePath,
                            FileName: fileInfo.Name,
                            Extension: fileInfo.Extension,
                            SizeBytes: sizeBytes,
                            CreatedUtc: createdUtc,
                            ModifiedUtc: modifiedUtc,
                            Attributes: fileInfo.Attributes);

                        await candidates.Writer.WriteAsync(candidate, cancellationToken).ConfigureAwait(false);
                        EmitProgress(ScanStage.Enumerating, ScanSessionStatus.Running, force: false);
                    }
                }

                Interlocked.Exchange(ref enumerationDone, 1);
                EmitProgress(ScanStage.Inspecting, ScanSessionStatus.Running, force: true);
                candidates.Writer.TryComplete();
            }
            catch (OperationCanceledException)
            {
                candidates.Writer.TryComplete();
                throw;
            }
            catch (Exception ex)
            {
                candidates.Writer.TryComplete(ex);
                throw;
            }
        }, CancellationToken.None);

        var workerTasks = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
        {
            await foreach (var candidate in candidates.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await WaitPauseAndCancelAsync(cancellationToken).ConfigureAwait(false);

                DeepScanFamily? family = null;
                var extractionStatus = ExtractionStatus.NotRequested;
                string? safeMetaJson = null;
                string? statusReason = null;

                if (configuration.Mode == ScanMode.Deep && _deepInspector is not null)
                {
                    try
                    {
                        var outcome = await _deepInspector
                            .InspectAsync(candidate, configuration, cancellationToken)
                            .ConfigureAwait(false);
                        family = outcome.DetectedFamily;
                        extractionStatus = outcome.Status;
                        safeMetaJson = outcome.SafeMetadataJson;
                        statusReason = outcome.StatusReason;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        extractionStatus = ExtractionStatus.Error;
                        statusReason = $"Unexpected extraction error: {ex.GetType().Name}";
                        Interlocked.Increment(ref errors);
                    }
                }

                var record = new ScannedFileRecord(
                    ItemId: Guid.NewGuid(),
                    SessionId: sessionId,
                    RelativePath: candidate.RelativePath,
                    CanonicalPath: candidate.CanonicalPath,
                    FileName: candidate.FileName,
                    Extension: candidate.Extension,
                    SizeBytes: candidate.SizeBytes,
                    CreatedUtc: candidate.CreatedUtc,
                    ModifiedUtc: candidate.ModifiedUtc,
                    Attributes: candidate.Attributes,
                    IsReparsePoint: (candidate.Attributes & FileAttributes.ReparsePoint) != 0,
                    DetectedFamily: family,
                    ExtractionStatus: extractionStatus,
                    SafeMetadataJson: safeMetaJson,
                    StatusReason: statusReason);

                await persistenceChannel.Writer.WriteAsync(record, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref processed);
                Volatile.Write(ref latestRelativePath, candidate.RelativePath);

                var stage = Volatile.Read(ref enumerationDone) == 1 ? ScanStage.Inspecting : ScanStage.Enumerating;
                EmitProgress(stage, ScanSessionStatus.Running, force: false);
            }
        }, CancellationToken.None)).ToArray();

        bool wasCancelled = false;
        string? errorMessage = null;
        ScanSessionStatus finalStatus = ScanSessionStatus.Completed;
        ScanStage finalStage = ScanStage.Completed;

        try
        {
            await Task.WhenAll(workerTasks.Prepend(producerTask)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
            finalStatus = ScanSessionStatus.Cancelled;
            finalStage = ScanStage.Cancelled;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            finalStatus = ScanSessionStatus.Failed;
            finalStage = ScanStage.Failed;
        }
        finally
        {
            persistenceChannel.Writer.TryComplete();
            await persistenceTask.ConfigureAwait(false);
        }

        var completedUtc = DateTimeOffset.UtcNow;
        var finalDiscovered = Volatile.Read(ref discovered);
        var finalProcessed = Volatile.Read(ref processed);
        var finalSkipped = Volatile.Read(ref skipped);
        var finalErrors = Volatile.Read(ref errors);

        await _sessionStore.UpdateSessionProgressAsync(
            sessionId,
            finalStatus,
            finalStage,
            finalDiscovered,
            finalProcessed,
            finalSkipped,
            finalErrors,
            completedUtc,
            errorMessage,
            CancellationToken.None).ConfigureAwait(false);

        EmitProgress(finalStage, finalStatus, force: true);

        var savedSession = await _sessionStore.GetSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false)
            ?? initialSession with
            {
                Status = finalStatus,
                Stage = finalStage,
                DiscoveredCount = finalDiscovered,
                ProcessedCount = finalProcessed,
                SkippedCount = finalSkipped,
                ErrorCount = finalErrors,
                CompletedUtc = completedUtc,
                ErrorMessage = errorMessage
            };

        return new ScanRunResult(savedSession, wasCancelled, errorMessage);
    }
}
