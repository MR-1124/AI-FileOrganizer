using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.Scanning;

/// <summary>
/// Evaluates active exclusion rules (attributes, system folders, workspace noise, paths, and globs)
/// before directory recursion, header reads, parser dispatch, or SQLite persistence.
/// Delegates to shared <see cref="ExclusionRuleEvaluator"/> in Core.
/// </summary>
public sealed class ExclusionMatcher
{
    private readonly ExclusionRuleEvaluator _inner;

    public ExclusionMatcher(IEnumerable<ExclusionRule> rules)
    {
        _inner = new ExclusionRuleEvaluator(rules);
    }

    public bool AlwaysSkipReparsePoints => _inner.AlwaysSkipReparsePoints;

    public bool ShouldExclude(
        string canonicalPath,
        string relativePath,
        string name,
        FileAttributes attributes,
        bool isDirectory,
        out string reason) =>
        _inner.ShouldExclude(canonicalPath, relativePath, name, attributes, isDirectory, out reason);
}
