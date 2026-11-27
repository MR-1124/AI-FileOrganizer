using CommunityToolkit.Mvvm.ComponentModel;

namespace AIFileOrganizer.ViewModels;

/// <summary>
/// Coordinates top-level shell navigation and persistent safety posture indicators.
/// </summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly SettingsViewModel? _settingsViewModel;

    public ShellViewModel(SettingsViewModel? settingsViewModel = null)
    {
        _settingsViewModel = settingsViewModel;
        if (_settingsViewModel is not null)
        {
            _settingsViewModel.PropertyChanged += (_, _) => OnPropertyChanged(nameof(PrivacyPostureLabel));
        }
    }

    [ObservableProperty]
    public partial NavigationDestination SelectedDestination { get; set; } = NavigationDestination.ScanSetup;

    public string AppTitle => "AI File Organizer";

    public string PrivacyPostureLabel => _settingsViewModel is null || _settingsViewModel.IsLocalOnlyMode
        ? "Local-Only Default · Non-Destructive (No Overwrite)"
        : "Opt-In Cloud Enabled · Pre-Send Disclosure Active";

    public string PhaseBadgeLabel => "v0.9.0-rc.4 · Release Candidate";

    public void NavigateTo(NavigationDestination destination)
    {
        SelectedDestination = destination;
    }
}
