namespace AIFileOrganizer.Core.Services;

/// <summary>
/// Outcome returned by the native folder picker UI bridge.
/// </summary>
public sealed record FolderPickResult(
    bool IsCancelled,
    string? SelectedPath,
    string? ErrorMessage = null);

/// <summary>
/// Abstracts the native Windows folder picker so ViewModels remain testable without a UI window.
/// </summary>
public interface IFolderPickerService
{
    Task<FolderPickResult> PickFolderAsync(CancellationToken cancellationToken = default);
}
