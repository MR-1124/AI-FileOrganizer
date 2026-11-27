namespace AIFileOrganizer.Core.Models;

/// <summary>
/// Identifies a supported file family eligible for deep-scan extraction in Phase 3+.
/// </summary>
public enum DeepScanFamily
{
    PlainAndStructuredText = 0,
    PdfDocuments = 1,
    OfficeOpenXml = 2,
    RasterImages = 3,
    AudioAndVideoMetadata = 4,
    ZipManifests = 5
}

/// <summary>
/// User-configurable option representing an eligible file family for deep-scan mode.
/// </summary>
public sealed record DeepScanFamilyOption(
    DeepScanFamily Family,
    string DisplayName,
    string ExtensionsSummary,
    string ScopeNote,
    bool IsEnabledByDefault);
