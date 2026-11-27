using AIFileOrganizer.Core.Services;
using Microsoft.Windows.Storage.Pickers;

namespace AIFileOrganizer.App;

/// <summary>
/// Bridges Windows App SDK's modern FolderPicker (using AppWindow.Id) into IFolderPickerService.
/// </summary>
public sealed class WinUiFolderPickerService : IFolderPickerService
{
    public async Task<FolderPickResult> PickFolderAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var window = App.Current.MainWindow;
        if (window is null)
        {
            return new FolderPickResult(
                IsCancelled: false,
                SelectedPath: null,
                ErrorMessage: "Main application window is not ready for folder selection.");
        }

        var picker = new FolderPicker(window.AppWindow.Id)
        {
            SuggestedStartLocation = PickerLocationId.Desktop
        };

        var result = await picker.PickSingleFolderAsync();
        cancellationToken.ThrowIfCancellationRequested();

        if (result is null || string.IsNullOrWhiteSpace(result.Path))
        {
            return new FolderPickResult(IsCancelled: true, SelectedPath: null);
        }

        return new FolderPickResult(IsCancelled: false, SelectedPath: result.Path);
    }
}
