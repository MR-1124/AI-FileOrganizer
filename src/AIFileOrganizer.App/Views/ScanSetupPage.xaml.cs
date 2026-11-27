using AIFileOrganizer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace AIFileOrganizer.App.Views;

/// <summary>
/// Phase 2 Scan & Scope configuration view.
/// </summary>
public sealed partial class ScanSetupPage : Page
{
    public ScanSetupPage()
    {
        ViewModel = App.Current.Services.GetRequiredService<ScanSetupViewModel>();
        InitializeComponent();
    }

    public ScanSetupViewModel ViewModel { get; }

    private void OnPathInputKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel.ApplyPathInputCommand.CanExecute(null))
        {
            e.Handled = true;
            ViewModel.ApplyPathInputCommand.Execute(null);
        }
    }

    private void OnNewExclusionKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && ViewModel.AddCustomExclusionCommand.CanExecute(null))
        {
            e.Handled = true;
            ViewModel.AddCustomExclusionCommand.Execute(null);
        }
    }

    private void OnRemoveCustomExclusionClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: ExclusionRuleViewModel rule }
            && ViewModel.RemoveExclusionCommand.CanExecute(rule))
        {
            ViewModel.RemoveExclusionCommand.Execute(rule);
        }
    }
}
