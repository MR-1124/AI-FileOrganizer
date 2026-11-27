using AIFileOrganizer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace AIFileOrganizer.App.Views;

/// <summary>
/// Organize &amp; Prompt workbench view connecting scan inventory, destination root, and pre-send cloud disclosure.
/// </summary>
public sealed partial class OrganizePage : Page
{
    public OrganizePage()
    {
        ViewModel = App.Current.Services.GetRequiredService<OrganizeViewModel>();
        InitializeComponent();

        ViewModel.CloudDisclosurePrompter = async summary =>
        {
            if (XamlRoot is null)
            {
                return null;
            }

            var dialogVm = new CloudDisclosureViewModel(summary);
            var dialog = new CloudDisclosureDialog(dialogVm)
            {
                XamlRoot = XamlRoot
            };

            await dialog.ShowAsync();
            return dialogVm.IssuedConsentToken;
        };
    }

    public OrganizeViewModel ViewModel { get; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.RefreshPosture();
    }

    private void OnTemplateClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: InstructionTemplateOption option }
            && ViewModel.ApplyTemplateCommand.CanExecute(option))
        {
            ViewModel.ApplyTemplateCommand.Execute(option);
        }
    }
}
