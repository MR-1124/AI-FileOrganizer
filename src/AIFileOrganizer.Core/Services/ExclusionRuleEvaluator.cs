using System.Text.RegularExpressions;
using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Shared deterministic evaluator for active <see cref="ExclusionRule"/> instances across scanning,
/// proposal destination validation, and pre-apply execution checks.
/// </summary>
public sealed class ExclusionRuleEvaluator
{
    private readonly bool _skipHidden;
    private readonly bool _skipSystem;
    private readonly bool _skipReparsePoints;
    private readonly List<Regex> _segmentRegexes = [];
    private readonly List<Regex> _pathGlobRegexes = [];
    private readonly List<string> _absolutePrefixes = [];

    public ExclusionRuleEvaluator(IEnumerable<ExclusionRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        foreach (var rule in rules.Where(r => r.IsEnabled))
        {
            var pattern = rule.Pattern.Trim();
            if (string.IsNullOrEmpty(pattern))
            {
                continue;
            }

            if (rule.Kind == ExclusionKind.FileAttribute)
            {
                if (pattern.Contains("Hidden", StringComparison.OrdinalIgnoreCase))
                {
                    _skipHidden = true;
                }
                else if (pattern.Contains("System", StringComparison.OrdinalIgnoreCase))
                {
                    _skipSystem = true;
                }
                continue;
            }

            if (rule.Kind == ExclusionKind.ReparsePoint)
            {
                _skipReparsePoints = true;
                continue;
            }

            if (Path.IsPathRooted(pattern))
            {
                try
                {
                    var full = Path.GetFullPath(pattern)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    _absolutePrefixes.Add(full);
                    continue;
                }
                catch (ArgumentException)
                {
                    // Fall through to glob compiler if rooted string contains wildcard chars like * or ?
                }
            }

            var normalized = pattern.Replace('\\', '/').Trim('/');
            if (normalized.Contains('/'))
            {
                _pathGlobRegexes.Add(CompileGlobRegex(normalized, fullPathMatch: true));
            }
            else
            {
                _segmentRegexes.Add(CompileGlobRegex(normalized, fullPathMatch: false));
            }
        }
    }

    public bool AlwaysSkipReparsePoints => true;

    public bool ShouldExclude(
        string canonicalPath,
        string relativePath,
        string name,
        FileAttributes attributes,
        bool isDirectory,
        out string reason)
    {
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            reason = _skipReparsePoints
                ? "Skipped reparse point / symbolic link"
                : "Skipped reparse point (safety invariant)";
            return true;
        }

        if (_skipHidden && (attributes & FileAttributes.Hidden) != 0)
        {
            reason = "Excluded by Hidden attribute rule";
            return true;
        }

        if (_skipSystem && (attributes & FileAttributes.System) != 0)
        {
            reason = "Excluded by System attribute rule";
            return true;
        }

        var trimmedCanon = canonicalPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var prefix in _absolutePrefixes)
        {
            if (string.Equals(trimmedCanon, prefix, StringComparison.OrdinalIgnoreCase)
                || trimmedCanon.StartsWith(prefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Excluded by path prefix '{prefix}'";
                return true;
            }
        }

        var normalizedRel = relativePath.Replace('\\', '/').Trim('/');
        if (!string.IsNullOrEmpty(normalizedRel))
        {
            foreach (var glob in _pathGlobRegexes)
            {
                if (glob.IsMatch(normalizedRel) || (isDirectory && glob.IsMatch(normalizedRel + "/")))
                {
                    reason = "Excluded by path glob pattern";
                    return true;
                }
            }

            var segments = normalizedRel.Split('/', StringSplitOptions.RemoveEmptyEntries);
            foreach (var segment in segments)
            {
                foreach (var segRegex in _segmentRegexes)
                {
                    if (segRegex.IsMatch(segment))
                    {
                        reason = $"Excluded by rule matching '{segment}'";
                        return true;
                    }
                }
            }
        }

        if (!string.IsNullOrEmpty(name))
        {
            foreach (var segRegex in _segmentRegexes)
            {
                if (segRegex.IsMatch(name))
                {
                    reason = $"Excluded by rule matching '{name}'";
                    return true;
                }
            }
        }

        reason = string.Empty;
        return false;
    }

    public Func<string, string, bool> CreateDestinationPredicate() =>
        (canonicalPath, relativePath) =>
            ShouldExclude(
                canonicalPath,
                relativePath,
                Path.GetFileName(canonicalPath),
                FileAttributes.Normal,
                isDirectory: false,
                out _);

    private static Regex CompileGlobRegex(string pattern, bool fullPathMatch)
    {
        var regexPattern = "^" + Regex.Escape(pattern)
            .Replace("\\*\\*/", "(.+/)?")
            .Replace("\\*\\*", ".*")
            .Replace("\\*", fullPathMatch ? "[^/]*" : ".*")
            .Replace("\\?", fullPathMatch ? "[^/]" : ".") + "$";

        return new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    }
}
