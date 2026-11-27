using AIFileOrganizer.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace AIFileOrganizer.App.Views;

/// <summary>
/// Mandatory pre-send cloud disclosure dialog presented before any cloud batch executes.
/// </summary>
public sealed partial class CloudDisclosureDialog : ContentDialog
{
    public CloudDisclosureDialog(CloudDisclosureViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    public CloudDisclosureViewModel ViewModel { get; }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        ViewModel.ConfirmCommand.Execute(null);
    }

    private void OnCloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        ViewModel.CancelCommand.Execute(null);
    }
}
