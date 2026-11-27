using System.Text.RegularExpressions;
using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Outcome of deterministic path-policy validation before proposal staging, conflict resolution, and execution.
/// </summary>
public sealed record PathPolicyValidationResult(
    bool IsValid,
    ProposalValidationStatus Status,
    string? NormalizedDestinationPath,
    string? RelativeToDestinationRoot,
    ProposalAction ComputedAction,
    bool IsCrossVolume,
    string Message);

/// <summary>
/// Deterministic Windows/NTFS path-policy validator ensuring destinations remain strictly inside the
/// approved root, pass exclusion rules, contain zero traversal/device-name/syntax hazards, and never alias the source.
/// Performs zero filesystem modifications.
/// </summary>
public static partial class ProposalPathPolicyValidator
{
    public const int DefaultMaxPathLength = 260;
    public const int MaxSegmentLength = 255;

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly char[] ExtraInvalidFileNameChars = ['<', '>', ':', '"', '|', '?', '*'];

    public static PathPolicyValidationResult ValidateProposedPath(
        string sourceCanonicalPath,
        string destinationRootPath,
        string? rawCandidatePath,
        Func<string, string, bool>? isDestinationExcluded = null,
        int maxPathLength = DefaultMaxPathLength)
    {
        if (string.IsNullOrWhiteSpace(sourceCanonicalPath))
        {
            return Reject(ProposalValidationStatus.InvalidPath, "Source path is empty.");
        }

        if (string.IsNullOrWhiteSpace(destinationRootPath))
        {
            return Reject(ProposalValidationStatus.OutOfScope, "Approved destination root is not configured.");
        }

        if (string.IsNullOrWhiteSpace(rawCandidatePath))
        {
            return Reject(ProposalValidationStatus.InvalidPath, "Destination path cannot be empty.");
        }

        if (HasControlOrUnsafeChars(rawCandidatePath))
        {
            return Reject(ProposalValidationStatus.InvalidPath, "Destination path contains control or unsupported characters.");
        }

        if (rawCandidatePath.StartsWith(' ') || rawCandidatePath.EndsWith(' '))
        {
            return Reject(ProposalValidationStatus.InvalidPath, "Destination path has leading or trailing whitespace forbidden on Windows.");
        }

        if (rawCandidatePath.StartsWith(@"\\?\", StringComparison.Ordinal) || rawCandidatePath.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return Reject(ProposalValidationStatus.InvalidPath, "Extended device namespace prefixes are not permitted in proposed paths.");
        }

        string normalizedSource;
        string normalizedRoot;
        try
        {
            normalizedSource = Path.GetFullPath(sourceCanonicalPath.Trim());
            normalizedRoot = NormalizeRootPath(Path.GetFullPath(destinationRootPath.Trim()));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Reject(ProposalValidationStatus.InvalidPath, $"Invalid root or source path: {ex.Message}");
        }

        // Reject explicit traversal tokens even before Path.GetFullPath collapses them so hostile
        // outputs like "Sub/../../Windows/evil.txt" are flagged deterministically.
        var rawSegments = SplitRawSegments(rawCandidatePath);
        foreach (var rawSegment in rawSegments)
        {
            if (rawSegment is "." or "..")
            {
                return Reject(ProposalValidationStatus.InvalidPath, "Path traversal segments ('.' or '..') are forbidden.");
            }
        }

        // Validate raw segments BEFORE Path.GetFullPath (which rewrites "NUL" to \\.\NUL and strips trailing dots/spaces).
        var rawPartsForSyntax = ExtractRawNonRootSegments(rawCandidatePath);
        foreach (var rawPart in rawPartsForSyntax)
        {
            var segStatus = ValidateSegmentSyntax(rawPart, out var rawSegmentError);
            if (segStatus != ProposalValidationStatus.Valid)
            {
                return Reject(segStatus, rawSegmentError);
            }
        }

        // Reject UNC candidate when root is non-UNC, or rooted escape when candidate uses an alternate UNC share.
        var rootIsUnc = IsUncPath(normalizedRoot);
        var candidateIsUnc = IsUncPath(rawCandidatePath);
        if (candidateIsUnc && !rootIsUnc)
        {
            return Reject(ProposalValidationStatus.OutOfScope, "UNC network destination is outside the approved local destination root.");
        }

        if (candidateIsUnc && rootIsUnc)
        {
            var rootShare = ExtractUncSharePrefix(normalizedRoot);
            var candShare = ExtractUncSharePrefix(rawCandidatePath);
            if (!string.Equals(rootShare, candShare, StringComparison.OrdinalIgnoreCase))
            {
                return Reject(ProposalValidationStatus.OutOfScope, "UNC destination targets a different share than the approved root.");
            }
        }

        string resolvedDest;
        try
        {
            resolvedDest = Path.IsPathRooted(rawCandidatePath)
                ? Path.GetFullPath(rawCandidatePath)
                : Path.GetFullPath(Path.Combine(normalizedRoot, rawCandidatePath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Reject(ProposalValidationStatus.InvalidPath, $"Invalid Windows path syntax: {ex.Message}");
        }

        // Containment check under approved DestinationRootPath (directory-boundary safe).
        if (!IsWithinRoot(resolvedDest, normalizedRoot))
        {
            return Reject(ProposalValidationStatus.OutOfScope,
                "Proposed destination escapes the approved destination root.");
        }

        if (resolvedDest.Length > maxPathLength)
        {
            return Reject(ProposalValidationStatus.PathTooLong,
                $"Proposed path length ({resolvedDest.Length}) exceeds limit ({maxPathLength}).");
        }

        // Validate relative segments under destination root for NTFS rules, reserved names, trailing dots/spaces.
        var relative = Path.GetRelativePath(normalizedRoot, resolvedDest);
        if (string.IsNullOrWhiteSpace(relative) || relative == "." || relative.StartsWith("..", StringComparison.Ordinal))
        {
            return Reject(ProposalValidationStatus.OutOfScope,
                "Destination must point to a file path inside the approved destination root.");
        }

        var relativeParts = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        if (relativeParts.Length == 0)
        {
            return Reject(ProposalValidationStatus.InvalidPath, "Destination must include a target file name.");
        }

        foreach (var part in relativeParts)
        {
            var segStatus = ValidateSegmentSyntax(part, out var segmentError);
            if (segStatus != ProposalValidationStatus.Valid)
            {
                return Reject(segStatus, segmentError);
            }
        }

        // Source/destination aliasing check (case-insensitive path equivalence to itself).
        if (string.Equals(normalizedSource, resolvedDest, StringComparison.OrdinalIgnoreCase))
        {
            return Reject(ProposalValidationStatus.AliasedToSource,
                "Destination path aliases the current source path (use NoChange instead).");
        }

        // Exclusion check against destination path.
        if (isDestinationExcluded is not null && isDestinationExcluded(resolvedDest, relative))
        {
            return Reject(ProposalValidationStatus.ExcludedDestination,
                "Destination targets an excluded folder or pattern.");
        }

        var srcDir = Path.GetDirectoryName(normalizedSource) ?? string.Empty;
        var dstDir = Path.GetDirectoryName(resolvedDest) ?? string.Empty;
        var srcName = Path.GetFileName(normalizedSource);
        var dstName = Path.GetFileName(resolvedDest);

        var sameDir = string.Equals(
            NormalizeRootPath(srcDir),
            NormalizeRootPath(dstDir),
            StringComparison.OrdinalIgnoreCase);
        var sameName = string.Equals(srcName, dstName, StringComparison.OrdinalIgnoreCase);

        var action = (sameDir, sameName) switch
        {
            (true, true) => ProposalAction.NoChange,
            (true, false) => ProposalAction.Rename,
            (false, true) => ProposalAction.Move,
            (false, false) => ProposalAction.MoveAndRename
        };

        var isCrossVolume = !AreSameVolume(normalizedSource, resolvedDest);

        return new PathPolicyValidationResult(
            IsValid: true,
            Status: ProposalValidationStatus.Valid,
            NormalizedDestinationPath: resolvedDest,
            RelativeToDestinationRoot: relative.Replace('\\', '/'),
            ComputedAction: action,
            IsCrossVolume: isCrossVolume,
            Message: isCrossVolume
                ? "Valid destination path (cross-volume move: copy-verify-finalize required)."
                : "Valid destination path.");
    }

    public static bool AreSameVolume(string pathA, string pathB)
    {
        var volA = ExtractVolumeKey(Path.GetFullPath(pathA));
        var volB = ExtractVolumeKey(Path.GetFullPath(pathB));
        return string.Equals(volA, volB, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsWithinRoot(string fullCandidatePath, string normalizedRootPath)
    {
        var candidate = fullCandidatePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rootWithSep = NormalizeRootPath(normalizedRootPath);
        var rootNoSep = rootWithSep.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(candidate, rootNoSep, StringComparison.OrdinalIgnoreCase))
        {
            return false; // The root directory itself is not a file inside the root.
        }

        return fullCandidatePath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    public static string NormalizeRootPath(string fullRoot)
    {
        var trimmed = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed + Path.DirectorySeparatorChar;
    }

    private static ProposalValidationStatus ValidateSegmentSyntax(string segment, out string error)
    {
        if (segment.Length > MaxSegmentLength)
        {
            error = $"Path segment '{segment[..24]}...' exceeds {MaxSegmentLength} characters.";
            return ProposalValidationStatus.PathTooLong;
        }

        if (segment.EndsWith('.') || segment.EndsWith(' ') || segment.StartsWith(' '))
        {
            error = $"Path segment '{segment}' has leading/trailing spaces or trailing dot forbidden on Windows.";
            return ProposalValidationStatus.InvalidPath;
        }

        if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
            || segment.IndexOfAny(ExtraInvalidFileNameChars) >= 0)
        {
            error = $"Path segment '{segment}' contains illegal NTFS characters.";
            return ProposalValidationStatus.InvalidPath;
        }

        var stem = Path.GetFileNameWithoutExtension(segment);
        if (ReservedDeviceNames.Contains(segment) || (!string.IsNullOrEmpty(stem) && ReservedDeviceNames.Contains(stem)))
        {
            error = $"Path segment '{segment}' uses a reserved Windows device name.";
            return ProposalValidationStatus.InvalidPath;
        }

        error = string.Empty;
        return ProposalValidationStatus.Valid;
    }

    private static IReadOnlyList<string> SplitRawSegments(string path)
    {
        var rootLen = 0;
        if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
        {
            rootLen = 2;
        }
        else if (IsUncPath(path))
        {
            rootLen = 2;
        }

        return path[rootLen..]
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
    }

    private static IReadOnlyList<string> ExtractRawNonRootSegments(string path)
    {
        var startIdx = 0;
        if (path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':')
        {
            startIdx = path.Length >= 3 && (path[2] == '\\' || path[2] == '/') ? 3 : 2;
        }
        else if (IsUncPath(path))
        {
            // Skip \\server\share\ prefix so valid share host names aren't checked as leaf filenames
            var parts = path.Replace('/', '\\').TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length > 2 ? parts[2..] : [];
        }

        return path[startIdx..]
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool HasControlOrUnsafeChars(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUncPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    private static string ExtractUncSharePrefix(string uncPath)
    {
        var normalized = uncPath.Replace('/', '\\').TrimStart('\\');
        var parts = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $@"\\{parts[0]}\{parts[1]}" : uncPath;
    }

    private static string ExtractVolumeKey(string fullPath)
    {
        if (IsUncPath(fullPath))
        {
            return ExtractUncSharePrefix(fullPath);
        }

        return Path.GetPathRoot(fullPath)?.TrimEnd('\\', '/') ?? fullPath;
    }

    private static PathPolicyValidationResult Reject(ProposalValidationStatus status, string message) =>
        new(false, status, null, null, ProposalAction.NoChange, false, message);
}
