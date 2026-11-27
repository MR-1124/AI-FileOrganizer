using AIFileOrganizer.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AIFileOrganizer.ViewModels;

/// <summary>
/// Editable UI representation of an eligible deep-scan file family.
/// </summary>
public sealed partial class DeepScanFamilyViewModel : ObservableObject
{
    public DeepScanFamilyViewModel(DeepScanFamilyOption option)
    {
        Family = option.Family;
        DisplayName = option.DisplayName;
        ExtensionsSummary = option.ExtensionsSummary;
        ScopeNote = option.ScopeNote;
        IsEnabled = option.IsEnabledByDefault;
    }

    public DeepScanFamily Family { get; }

    public string DisplayName { get; }

    public string ExtensionsSummary { get; }

    public string ScopeNote { get; }

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }
}
