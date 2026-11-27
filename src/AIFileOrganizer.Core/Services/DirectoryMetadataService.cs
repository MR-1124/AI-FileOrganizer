using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Safe, read-only directory metadata validator and drive enumerator.
/// </summary>
public sealed class DirectoryMetadataService : IDirectoryMetadataService
{
    public IReadOnlyList<DriveOption> GetAvailableDrives()
    {
        var drives = new List<DriveOption>();

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable or DriveType.Network))
            {
                continue;
            }

            try
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                drives.Add(new DriveOption(
                    RootPath: drive.Name,
                    VolumeLabel: drive.VolumeLabel,
                    DriveFormat: drive.DriveFormat,
                    DriveTypeName: drive.DriveType.ToString(),
                    TotalSizeBytes: drive.TotalSize,
                    AvailableFreeSpaceBytes: drive.AvailableFreeSpace));
            }
            catch (IOException)
            {
                // Skip transient unready drives without crashing setup.
            }
            catch (UnauthorizedAccessException)
            {
                // Skip restricted drives cleanly.
            }
        }

        return drives;
    }

    public Task<TargetValidationResult> ValidateDirectoryAsync(
        string? rawPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return Task.FromResult(new TargetValidationResult(
                TargetValidationStatus.Empty,
                CanonicalPath: null,
                DriveFormat: null,
                IsDriveRoot: false,
                IsReparsePoint: false,
                Message: "No folder or drive selected. Browse for a folder or select a drive to continue."));
        }

        string canonicalPath;
        try
        {
            var trimmed = rawPath.Trim().Trim('"');
            if (HasInvalidWindowsPathCharacters(trimmed))
            {
                return Task.FromResult(new TargetValidationResult(
                    TargetValidationStatus.InvalidFormat,
                    CanonicalPath: null,
                    DriveFormat: null,
                    IsDriveRoot: false,
                    IsReparsePoint: false,
                    Message: "The path contains invalid Windows filename characters (such as < > | * ? \")."));
            }

            canonicalPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Task.FromResult(new TargetValidationResult(
                TargetValidationStatus.InvalidFormat,
                CanonicalPath: null,
                DriveFormat: null,
                IsDriveRoot: false,
                IsReparsePoint: false,
                Message: $"The path format is not valid: {ex.Message}"));
        }

        return Task.Run(() => InspectDirectoryMetadata(canonicalPath, cancellationToken), cancellationToken);
    }

    private static bool HasInvalidWindowsPathCharacters(string path)
    {
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return true;
        }

        // Check characters beyond any drive/UNC root against invalid filename characters (excluding directory separators).
        var root = Path.GetPathRoot(path);
        var remainder = string.IsNullOrEmpty(root) ? path : path[root.Length..];
        var invalidSegmentChars = Path.GetInvalidFileNameChars()
            .Where(c => c != Path.DirectorySeparatorChar && c != Path.AltDirectorySeparatorChar)
            .ToArray();

        return remainder.IndexOfAny(invalidSegmentChars) >= 0;
    }

    private static TargetValidationResult InspectDirectoryMetadata(
        string canonicalPath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var dirInfo = new DirectoryInfo(canonicalPath);
        if (!dirInfo.Exists)
        {
            return new TargetValidationResult(
                TargetValidationStatus.NotFound,
                CanonicalPath: canonicalPath,
                DriveFormat: null,
                IsDriveRoot: false,
                IsReparsePoint: false,
                Message: "The selected directory does not exist or is currently unavailable.");
        }

        var isReparsePoint = (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0;
        var rootPath = Path.GetPathRoot(canonicalPath);
        var isDriveRoot = !string.IsNullOrEmpty(rootPath)
            && string.Equals(
                canonicalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);

        string? driveFormat = null;
        try
        {
            if (!string.IsNullOrEmpty(rootPath))
            {
                var drive = new DriveInfo(rootPath);
                if (drive.IsReady)
                {
                    driveFormat = drive.DriveFormat;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // Drive metadata is informational; do not fail directory validation if drive query is unavailable.
        }

        // Minimal read-only probe: verify OS permits listing the root directory without reading any file contents or recursing.
        try
        {
            using var enumerator = dirInfo.EnumerateFileSystemInfos("*", new EnumerationOptions
            {
                IgnoreInaccessible = false,
                RecurseSubdirectories = false,
                AttributesToSkip = 0
            }).GetEnumerator();

            _ = enumerator.MoveNext();
        }
        catch (UnauthorizedAccessException)
        {
            return new TargetValidationResult(
                TargetValidationStatus.AccessDenied,
                CanonicalPath: canonicalPath,
                DriveFormat: driveFormat,
                IsDriveRoot: isDriveRoot,
                IsReparsePoint: isReparsePoint,
                Message: "Access to this folder is denied under your current Windows user permissions.");
        }
        catch (IOException ex)
        {
            return new TargetValidationResult(
                TargetValidationStatus.InvalidFormat,
                CanonicalPath: canonicalPath,
                DriveFormat: driveFormat,
                IsDriveRoot: isDriveRoot,
                IsReparsePoint: isReparsePoint,
                Message: $"Directory metadata could not be read: {ex.Message}");
        }

        var scopeLabel = isDriveRoot ? "Drive root" : "Folder";
        var formatSuffix = string.IsNullOrEmpty(driveFormat) ? string.Empty : $" ({driveFormat})";
        var reparseNote = isReparsePoint
            ? " Note: target root itself is a reparse point/junction."
            : string.Empty;

        return new TargetValidationResult(
            TargetValidationStatus.Valid,
            CanonicalPath: canonicalPath,
            DriveFormat: driveFormat,
            IsDriveRoot: isDriveRoot,
            IsReparsePoint: isReparsePoint,
            Message: $"{scopeLabel} verified for read-only metadata access{formatSuffix}.{reparseNote}");
    }
}
