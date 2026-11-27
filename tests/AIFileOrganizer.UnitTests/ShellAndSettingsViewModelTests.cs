using AIFileOrganizer.ViewModels;

namespace AIFileOrganizer.UnitTests;

public sealed class ShellAndSettingsViewModelTests
{
    [Fact]
    public void ShellViewModel_NavigateTo_UpdatesSelectedDestination()
    {
        var shell = new ShellViewModel();

        Assert.Equal(NavigationDestination.ScanSetup, shell.SelectedDestination);

        shell.NavigateTo(NavigationDestination.Settings);
        Assert.Equal(NavigationDestination.Settings, shell.SelectedDestination);

        shell.NavigateTo(NavigationDestination.Review);
        Assert.Equal(NavigationDestination.Review, shell.SelectedDestination);
    }

    [Fact]
    public void SettingsViewModel_ReflectsReconciledPlatformBaseline()
    {
        var settings = new SettingsViewModel();

        Assert.Contains(".NET 10", settings.RuntimeTarget);
        Assert.Contains("2.7.0", settings.UiStack);
        Assert.Contains("Unpackaged", settings.DeploymentMode);
        Assert.Contains("No Overwrite", settings.PrivacyDefaultPolicy);
        Assert.Equal(3, settings.UpcomingSections.Count);
    }

    [Fact]
    public void StagePlaceholderCatalog_DefinesAllPlannedStages()
    {
        Assert.Equal("Organize & Prompt", StagePlaceholderCatalog.Organize.PageTitle);
        Assert.Equal("Review & Apply", StagePlaceholderCatalog.Review.PageTitle);
        Assert.Equal("History & Undo", StagePlaceholderCatalog.History.PageTitle);
        Assert.NotEmpty(StagePlaceholderCatalog.Review.PlannedCapabilities);
    }
}
