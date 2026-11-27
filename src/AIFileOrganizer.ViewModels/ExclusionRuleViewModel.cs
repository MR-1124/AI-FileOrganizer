using AIFileOrganizer.Core.Models;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AIFileOrganizer.ViewModels;

/// <summary>
/// Editable UI representation of an exclusion rule.
/// </summary>
public sealed partial class ExclusionRuleViewModel : ObservableObject
{
    public ExclusionRuleViewModel(ExclusionRule model)
    {
        Id = model.Id;
        Pattern = model.Pattern;
        Kind = model.Kind;
        Description = model.Description;
        IsDefault = model.IsDefault;
        IsEnabled = model.IsEnabled;
    }

    public Guid Id { get; }

    public string Pattern { get; }

    public ExclusionKind Kind { get; }

    public string Description { get; }

    public bool IsDefault { get; }

    public bool CanRemove => !IsDefault;

    public string KindBadge => Kind switch
    {
        ExclusionKind.SystemDirectory => "System",
        ExclusionKind.FileAttribute => "Attribute",
        ExclusionKind.ReparsePoint => "Symlink",
        ExclusionKind.WorkspaceNoise => "Preset",
        _ => "Custom"
    };

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    public ExclusionRule ToModel() =>
        new(Id, Pattern, Kind, Description, IsDefault, IsEnabled);
}
