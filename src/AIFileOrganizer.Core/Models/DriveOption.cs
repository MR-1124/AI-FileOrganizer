namespace AIFileOrganizer.Core.Models;

/// <summary>
/// Represents a ready local or removable drive discovered from Windows drive metadata.
/// </summary>
public sealed record DriveOption(
    string RootPath,
    string VolumeLabel,
    string DriveFormat,
    string DriveTypeName,
    long TotalSizeBytes,
    long AvailableFreeSpaceBytes)
{
    public string DisplayLabel
    {
        get
        {
            var label = string.IsNullOrWhiteSpace(VolumeLabel) ? "Local Drive" : VolumeLabel;
            var freeGb = AvailableFreeSpaceBytes / (1024d * 1024d * 1024d);
            var totalGb = TotalSizeBytes / (1024d * 1024d * 1024d);
            return $"{RootPath} ({label} · {DriveFormat} · {freeGb:0.0} / {totalGb:0.0} GB free)";
        }
    }
}
