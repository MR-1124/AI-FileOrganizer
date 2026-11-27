using AIFileOrganizer.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace AIFileOrganizer.App.Views;

/// <summary>
/// Displays planned future-phase workflow screens while keeping Phase 2 read-only and minimal.
/// </summary>
public sealed partial class StagePlaceholderPage : Page
{
    public StagePlaceholderPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        var info = e.Parameter as StagePlaceholderInfo ?? StagePlaceholderCatalog.Organize;
        TitleText.Text = info.PageTitle;
        PhaseText.Text = info.PhaseLabel;
        SummaryText.Text = info.Summary;
        CapabilitiesList.ItemsSource = info.PlannedCapabilities;
        SafetyBanner.Message = info.SafetyReminder;
    }
}
