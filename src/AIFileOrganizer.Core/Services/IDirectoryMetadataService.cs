using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Provides read-only drive enumeration and single-directory metadata validation.
/// Phase 2 constraint: never reads file contents, never recurses, and never mutates the filesystem.
/// </summary>
public interface IDirectoryMetadataService
{
    IReadOnlyList<DriveOption> GetAvailableDrives();

    Task<TargetValidationResult> ValidateDirectoryAsync(
        string? rawPath,
        CancellationToken cancellationToken = default);
}
