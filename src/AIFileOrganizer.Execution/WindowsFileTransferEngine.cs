using System.Security.Cryptography;
using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Execution;

/// <summary>
/// Result of a low-level same-volume or cross-volume non-overwriting file transfer.
/// </summary>
public sealed record FileTransferOutcome(
    bool Succeeded,
    string? ContentSha256,
    SourceDriftFingerprint? DestinationSnapshot,
    string? ErrorMessage);

/// <summary>
/// Optional fault-injection hooks for deterministic boundary and crash-recovery tests.
/// Unused in production execution.
/// </summary>
public sealed class ExecutionFaultHooks
{
    public Action<ApprovedExecutionItem>? BeforeIntentPersist { get; init; }
    public Action<OperationJournalEntry>? AfterIntentPersistBeforeTransfer { get; init; }
    public Action<string>? DuringCrossVolumeCopyAfterFirstWrite { get; init; }
    public Action<string>? AfterCrossVolumeVerifyBeforePromote { get; init; }
    public Action<string>? AfterCrossVolumePromoteBeforeSourceDelete { get; init; }
    public Action<OperationJournalEntry>? AfterTransferBeforeOutcomePersist { get; init; }
    public Action<OperationJournalEntry>? BeforeUndoTransfer { get; init; }
}

/// <summary>
/// Abstraction isolating low-level filesystem mutation so Phase 6/7 execution and cross-volume recovery
/// can be verified deterministically without risking live user volumes.
/// </summary>
public interface IFileTransferEngine
{
    bool AreSameVolume(string sourcePath, string destinationPath);

    bool HasSufficientDestinationSpace(string destinationPath, long requiredBytes, out string? errorReason);

    FileTransferOutcome ExecuteNonOverwritingTransfer(
        string sourcePath,
        string destinationPath,
        bool isCrossVolume,
        CancellationToken cancellationToken);
}

/// <summary>
/// Production non-overwriting Windows filesystem transfer engine used exclusively by <see cref="FileExecutionService"/> and <see cref="UndoService"/>.
/// Never overwrites an existing target and never deletes a source until cross-volume size + SHA-256 verification and promotion succeed.
/// </summary>
public sealed class WindowsFileTransferEngine : IFileTransferEngine
{
    private const int CopyBufferBytes = 81_920;
    private readonly ExecutionFaultHooks? _faultHooks;

    public WindowsFileTransferEngine(ExecutionFaultHooks? faultHooks = null)
    {
        _faultHooks = faultHooks;
    }

    public bool AreSameVolume(string sourcePath, string destinationPath) =>
        Core.Services.ProposalPathPolicyValidator.AreSameVolume(sourcePath, destinationPath);

    public bool HasSufficientDestinationSpace(string destinationPath, long requiredBytes, out string? errorReason)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(destinationPath));
            if (string.IsNullOrWhiteSpace(root) || root.StartsWith(@"\\", StringComparison.Ordinal))
            {
                errorReason = null;
                return true;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                errorReason = $"Destination volume '{root}' is not ready.";
                return false;
            }

            if (drive.AvailableFreeSpace < requiredBytes + 4096)
            {
                errorReason = $"Insufficient free space on '{root}' (need {requiredBytes + 4096} bytes, available {drive.AvailableFreeSpace} bytes).";
                return false;
            }

            errorReason = null;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            errorReason = $"Unable to verify destination volume readiness: {ex.Message}";
            return false;
        }
    }

    public FileTransferOutcome ExecuteNonOverwritingTransfer(
        string sourcePath,
        string destinationPath,
        bool isCrossVolume,
        CancellationToken cancellationToken)
    {
        if (File.Exists(destinationPath) || Directory.Exists(destinationPath))
        {
            return new FileTransferOutcome(false, null, null,
                $"Overwrite refused unconditionally: destination '{destinationPath}' already exists.");
        }

        var destDir = Path.GetDirectoryName(destinationPath);
        if (string.IsNullOrWhiteSpace(destDir))
        {
            return new FileTransferOutcome(false, null, null, "Destination directory is invalid.");
        }

        try
        {
            Directory.CreateDirectory(destDir);

            if (!isCrossVolume)
            {
                File.Move(sourcePath, destinationPath, overwrite: false);
                var snap = CaptureLiveSnapshot(destinationPath);
                return new FileTransferOutcome(true, null, snap, null);
            }

            return ExecuteVerifiedCrossVolumeMove(sourcePath, destinationPath, destDir, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return new FileTransferOutcome(false, null, null, ex.Message);
        }
    }

    public static SourceDriftFingerprint? CaptureLiveSnapshot(string filePath)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
        {
            return null;
        }

        return new SourceDriftFingerprint(
            info.Length,
            new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
            new DateTimeOffset(info.CreationTimeUtc, TimeSpan.Zero),
            info.Attributes,
            (info.Attributes & FileAttributes.ReparsePoint) != 0);
    }

    public static string ComputeFileSha256(string filePath, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferBytes);
        using var sha = SHA256.Create();
        var buffer = new byte[CopyBufferBytes];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sha.TransformBlock(buffer, 0, read, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }

    private FileTransferOutcome ExecuteVerifiedCrossVolumeMove(
        string sourcePath,
        string destinationPath,
        string destDir,
        CancellationToken cancellationToken)
    {
        var sourceInfo = new FileInfo(sourcePath);
        if (!sourceInfo.Exists)
        {
            return new FileTransferOutcome(false, null, null, "Source file no longer exists.");
        }

        if (!HasSufficientDestinationSpace(destinationPath, sourceInfo.Length, out var spaceErr))
        {
            return new FileTransferOutcome(false, null, null, spaceErr ?? "Insufficient space on destination volume.");
        }

        var tempStagePath = Path.Combine(destDir, $".afo-stage-{Guid.NewGuid():N}.part");
        string sourceHashHex;

        try
        {
            // 1. Stream copy source -> temp staging file while hashing source bytes.
            using (var srcStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferBytes))
            using (var dstStream = new FileStream(tempStagePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, CopyBufferBytes))
            using (var srcHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[CopyBufferBytes];
                var invokedCopyHook = false;
                int read;
                while ((read = srcStream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    srcHasher.AppendData(buffer, 0, read);
                    dstStream.Write(buffer, 0, read);

                    if (!invokedCopyHook && _faultHooks?.DuringCrossVolumeCopyAfterFirstWrite is not null)
                    {
                        invokedCopyHook = true;
                        dstStream.Flush(flushToDisk: true);
                        _faultHooks.DuringCrossVolumeCopyAfterFirstWrite(tempStagePath);
                    }
                }

                dstStream.Flush(flushToDisk: true);
                sourceHashHex = Convert.ToHexString(srcHasher.GetHashAndReset());
            }

            // 2. Re-read staged file on destination volume to verify byte length AND SHA-256 independently.
            var stagedInfo = new FileInfo(tempStagePath);
            if (!stagedInfo.Exists || stagedInfo.Length != sourceInfo.Length)
            {
                TryDeleteTempStagingFile(tempStagePath);
                return new FileTransferOutcome(false, null, null,
                    "Cross-volume verification failed: staged byte count did not match source.");
            }

            var stagedHashHex = ComputeFileSha256(tempStagePath, cancellationToken);
            if (!string.Equals(sourceHashHex, stagedHashHex, StringComparison.Ordinal))
            {
                TryDeleteTempStagingFile(tempStagePath);
                return new FileTransferOutcome(false, null, null,
                    "Cross-volume verification failed: destination SHA-256 digest mismatch.");
            }

            _faultHooks?.AfterCrossVolumeVerifyBeforePromote?.Invoke(tempStagePath);

            // 3. Re-check non-overwrite invariant right before promoting staging file.
            if (File.Exists(destinationPath) || Directory.Exists(destinationPath))
            {
                TryDeleteTempStagingFile(tempStagePath);
                return new FileTransferOutcome(false, null, null,
                    $"Overwrite refused right before cross-volume finalize: '{destinationPath}' already exists.");
            }

            File.Move(tempStagePath, destinationPath, overwrite: false);
        }
        catch (OperationCanceledException)
        {
            TryDeleteTempStagingFile(tempStagePath);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            TryDeleteTempStagingFile(tempStagePath);
            return new FileTransferOutcome(false, null, null, $"Cross-volume copy/finalize failed (source preserved): {ex.Message}");
        }

        // 4. Verify promoted destination exists before removing original source.
        if (!File.Exists(destinationPath))
        {
            return new FileTransferOutcome(false, null, null,
                "Cross-volume promote could not be verified; source file preserved.");
        }

        _faultHooks?.AfterCrossVolumePromoteBeforeSourceDelete?.Invoke(destinationPath);

        try
        {
            File.Delete(sourcePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new FileTransferOutcome(
                Succeeded: false,
                ContentSha256: sourceHashHex,
                DestinationSnapshot: CaptureLiveSnapshot(destinationPath),
                ErrorMessage: $"File copied and SHA-256 verified at destination, but source could not be removed ({ex.Message}). Source remains safely intact.");
        }

        return new FileTransferOutcome(
            Succeeded: true,
            ContentSha256: sourceHashHex,
            DestinationSnapshot: CaptureLiveSnapshot(destinationPath),
            ErrorMessage: null);
    }

    private static void TryDeleteTempStagingFile(string tempPath)
    {
        try
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Best-effort cleanup of our own incomplete .part staging file only.
        }
    }
}
