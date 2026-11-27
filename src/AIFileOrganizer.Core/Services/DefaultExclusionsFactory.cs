using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Provides the standard baseline exclusion presets and deep-scan file family options.
/// </summary>
public static class DefaultConfigurationCatalog
{
    public static IReadOnlyList<ExclusionRule> CreateDefaultExclusions() =>
    [
        new(Guid.Parse("11111111-1111-1111-1111-111111111101"), "$Recycle.Bin", ExclusionKind.SystemDirectory, "Windows Recycle Bin folder", true, true),
        new(Guid.Parse("11111111-1111-1111-1111-111111111102"), "System Volume Information", ExclusionKind.SystemDirectory, "Windows volume restore & indexing metadata", true, true),
        new(Guid.Parse("11111111-1111-1111-1111-111111111103"), "Windows", ExclusionKind.SystemDirectory, "Windows operating system directory", true, true),
        new(Guid.Parse("11111111-1111-1111-1111-111111111104"), "Program Files*", ExclusionKind.SystemDirectory, "Installed program binaries", true, true),
        new(Guid.Parse("11111111-1111-1111-1111-111111111105"), "AppData", ExclusionKind.SystemDirectory, "Per-user application data directory", true, true),
        new(Guid.Parse("11111111-1111-1111-1111-111111111106"), "[Attribute: Hidden]", ExclusionKind.FileAttribute, "Skip files and folders marked Hidden", true, true),
        new(Guid.Parse("11111111-1111-1111-1111-111111111107"), "[Attribute: System]", ExclusionKind.FileAttribute, "Skip files and folders marked System", true, true),
        new(Guid.Parse("11111111-1111-1111-1111-111111111108"), "[Attribute: ReparsePoint]", ExclusionKind.ReparsePoint, "Do not traverse symbolic links or directory junctions", true, true),
        new(Guid.Parse("11111111-1111-1111-1111-111111111109"), ".git", ExclusionKind.WorkspaceNoise, "Git repository internals", true, true),
        new(Guid.Parse("11111111-1111-1111-1111-111111111110"), "node_modules", ExclusionKind.WorkspaceNoise, "Node.js dependency caches", true, true)
    ];

    public static IReadOnlyList<DeepScanFamilyOption> CreateDeepScanFamilies() =>
    [
        new(DeepScanFamily.PlainAndStructuredText, "Plain & Structured Text", ".txt, .md, .csv, .json, .xml, .html", "Bounded text & metadata (Phase 3)", true),
        new(DeepScanFamily.PdfDocuments, "PDF Documents", ".pdf", "Bounded text & doc metadata; flags scanned/protected PDFs (Phase 3)", true),
        new(DeepScanFamily.OfficeOpenXml, "Office Open XML", ".docx, .xlsx, .pptx", "Bounded text & properties (Phase 3)", true),
        new(DeepScanFamily.RasterImages, "Raster Images", ".jpg, .png, .webp", "Dimensions & safe EXIF subset; Vision AI opt-in (Phase 3/4)", true),
        new(DeepScanFamily.AudioAndVideoMetadata, "Audio & Video Metadata", ".mp3, .wav, .mp4, .mkv, .mov", "Container tags only; no transcription/frames in v1 (Phase 3)", false),
        new(DeepScanFamily.ZipManifests, "ZIP Archives (Manifest Only)", ".zip", "Reads entry manifest only; never extracts files (Phase 3)", false)
    ];
}
