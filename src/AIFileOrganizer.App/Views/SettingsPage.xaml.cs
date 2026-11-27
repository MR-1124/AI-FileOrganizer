using AIFileOrganizer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace AIFileOrganizer.App.Views;

/// <summary>
/// Settings, Local AI, Cloud AI opt-in, and DPAPI credential management page.
/// </summary>
public sealed partial class SettingsPage : Page
{
    public SettingsPage()
    {
        ViewModel = App.Current.Services.GetRequiredService<SettingsViewModel>();
        InitializeComponent();
    }

    public SettingsViewModel ViewModel { get; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        // Reads local DPAPI vault existence only; performs zero network calls.
        if (ViewModel.RefreshCloudCredentialStatusCommand.CanExecute(null))
        {
            ViewModel.RefreshCloudCredentialStatusCommand.Execute(null);
        }
    }
}
