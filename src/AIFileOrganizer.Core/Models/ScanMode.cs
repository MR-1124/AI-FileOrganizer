namespace AIFileOrganizer.Core.Models;

/// <summary>
/// Defines the inspection depth of a scan configuration.
/// </summary>
public enum ScanMode
{
    /// <summary>
    /// Inspects paths, names, extensions, sizes, timestamps, and folder structure without reading file contents.
    /// </summary>
    Surface = 0,

    /// <summary>
    /// Inspects metadata plus bounded content extraction for eligible file families (available in Phase 3+).
    /// </summary>
    Deep = 1
}
