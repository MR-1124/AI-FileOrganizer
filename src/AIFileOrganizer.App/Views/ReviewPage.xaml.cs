using AIFileOrganizer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace AIFileOrganizer.App.Views;

/// <summary>
/// Split-pane Review &amp; Apply workbench hosting proposal filtering, live destination edit validation,
/// non-destructive conflict resolution, and the explicit immutable confirmation gate.
/// </summary>
public sealed partial class ReviewPage : Page
{
    public ReviewPage()
    {
        ViewModel = App.Current.Services.GetRequiredService<ReviewViewModel>();
        InitializeComponent();

        ViewModel.ApplyConfirmationPrompter = async confirmVm =>
        {
            if (XamlRoot is null)
            {
                return false;
            }

            var dialog = new ApplyConfirmationDialog(confirmVm)
            {
                XamlRoot = XamlRoot
            };
            await dialog.ShowAsync();
            return confirmVm.IsConfirmed;
        };
    }

    public ReviewViewModel ViewModel { get; }

    private void OnPageKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F
            && (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0)
        {
            e.Handled = true;
            SearchFilterBox.Focus(FocusState.Keyboard);
        }
    }

    private void OnProposalsListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space
            && ViewModel.SelectedRow is { } row
            && row.CanSelect
            && e.OriginalSource is not CheckBox and not TextBox)
        {
            e.Handled = true;
            row.IsSelected = !row.IsSelected;
        }
    }
}
