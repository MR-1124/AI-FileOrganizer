using AIFileOrganizer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace AIFileOrganizer.App.Views;

/// <summary>
/// History &amp; Safe Undo view backed by the SQLite operation journal.
/// </summary>
public sealed partial class HistoryPage : Page
{
    public HistoryPage()
    {
        ViewModel = App.Current.Services.GetRequiredService<HistoryViewModel>();
        InitializeComponent();
    }

    public HistoryViewModel ViewModel { get; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (ViewModel.RefreshCommand.CanExecute(null))
        {
            ViewModel.RefreshCommand.Execute(null);
        }
    }

    private void OnUndoItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: JournalItemViewModel item }
            && ViewModel.UndoEntryCommand.CanExecute(item))
        {
            ViewModel.UndoEntryCommand.Execute(item);
        }
    }
}
