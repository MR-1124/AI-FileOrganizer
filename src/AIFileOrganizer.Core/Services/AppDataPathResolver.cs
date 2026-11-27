namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Resolves the local per-user application data directory for SQLite databases and DPAPI vaults.
/// Supports explicit <c>AFO_DATA_DIR</c> isolation for automated clean-profile verification without altering user data.
/// </summary>
public static class AppDataPathResolver
{
    public const string DataDirectoryOverrideEnvVar = "AFO_DATA_DIR";

    public static string GetDefaultDataDirectory()
    {
        var overrideDir = Environment.GetEnvironmentVariable(DataDirectoryOverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            return Path.GetFullPath(overrideDir.Trim());
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AIFileOrganizer");
    }
}
