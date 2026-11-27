using AIFileOrganizer.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace AIFileOrganizer.App.Views;

/// <summary>
/// Explicit modal confirmation gate bound to an immutable <see cref="ApplyConfirmationViewModel"/> snapshot.
/// </summary>
public sealed partial class ApplyConfirmationDialog : ContentDialog
{
    public ApplyConfirmationDialog(ApplyConfirmationViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
    }

    public ApplyConfirmationViewModel ViewModel { get; }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        ViewModel.ConfirmApplyCommand.Execute(null);
    }

    private void OnCloseButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        ViewModel.CancelApplyCommand.Execute(null);
    }
}
