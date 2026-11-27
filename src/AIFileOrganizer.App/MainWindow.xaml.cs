using AIFileOrganizer.App.Views;
using AIFileOrganizer.ViewModels;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace AIFileOrganizer.App;

/// <summary>
/// Main desktop window hosting the Archivist Staging Bench NavigationView shell.
/// </summary>
public sealed partial class MainWindow : Window
{
    private readonly WorkbenchStateService _workbenchState;
    private bool _suppressNavCallback;

    public MainWindow(ShellViewModel viewModel, WorkbenchStateService workbenchState)
    {
        ViewModel = viewModel;
        _workbenchState = workbenchState;
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        if (AppWindow is not null)
        {
            AppWindow.Title = "AI File Organizer";
            AppWindow.Resize(new SizeInt32(1320, 860));
            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.PreferredMinimumWidth = 760;
                presenter.PreferredMinimumHeight = 580;
            }
        }

        _workbenchState.NavigationRequested += (_, destination) =>
        {
            DispatcherQueue.TryEnqueue(() => SelectAndNavigate(destination));
        };

        SelectAndNavigate(NavigationDestination.ScanSetup);
    }

    public ShellViewModel ViewModel { get; }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_suppressNavCallback)
        {
            return;
        }

        if (args.IsSettingsSelected)
        {
            NavigateToDestination(NavigationDestination.Settings);
            return;
        }

        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            if (Enum.TryParse<NavigationDestination>(tag, out var destination))
            {
                NavigateToDestination(destination);
            }
        }
    }

    private void SelectAndNavigate(NavigationDestination destination)
    {
        _suppressNavCallback = true;
        try
        {
            ShellNavigationView.SelectedItem = destination switch
            {
                NavigationDestination.ScanSetup => ScanNavItem,
                NavigationDestination.Organize => OrganizeNavItem,
                NavigationDestination.Review => ReviewNavItem,
                NavigationDestination.History => HistoryNavItem,
                NavigationDestination.Settings => ShellNavigationView.SettingsItem,
                _ => ScanNavItem
            };
        }
        finally
        {
            _suppressNavCallback = false;
        }

        NavigateToDestination(destination);
    }

    private void NavigateToDestination(NavigationDestination destination)
    {
        ViewModel.NavigateTo(destination);

        switch (destination)
        {
            case NavigationDestination.ScanSetup:
                ContentFrame.Navigate(typeof(ScanSetupPage));
                break;
            case NavigationDestination.Organize:
                ContentFrame.Navigate(typeof(OrganizePage));
                break;
            case NavigationDestination.Review:
                ContentFrame.Navigate(typeof(ReviewPage));
                break;
            case NavigationDestination.History:
                ContentFrame.Navigate(typeof(HistoryPage));
                break;
            case NavigationDestination.Settings:
                ContentFrame.Navigate(typeof(SettingsPage));
                break;
        }
    }
}
