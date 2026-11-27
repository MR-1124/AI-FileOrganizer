using AIFileOrganizer.AI;
using AIFileOrganizer.App.Services;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Execution;
using AIFileOrganizer.Persistence;
using AIFileOrganizer.Scanning;
using AIFileOrganizer.Scanning.Parsing;
using AIFileOrganizer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;

namespace AIFileOrganizer.App;

/// <summary>
/// Application entry point configuring DI and launching the WinUI 3 workbench shell.
/// </summary>
public partial class App : Application
{
    private Window? _mainWindow;

    public App()
    {
        InitializeComponent();
        Services = ConfigureServices();
    }

    public new static App Current => (App)Application.Current;

    public IServiceProvider Services { get; }

    public Window? MainWindow => _mainWindow;

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _mainWindow = Services.GetRequiredService<MainWindow>();
        _mainWindow.Activate();
    }

    private static ServiceProvider ConfigureServices()
    {
        var services = new ServiceCollection();

        var appDataDir = AppDataPathResolver.GetDefaultDataDirectory();

        var dbPath = Path.Combine(appDataDir, "organizer.db");
        var vaultPath = Path.Combine(appDataDir, "secrets.dpapi");

        services.AddSingleton<IDirectoryMetadataService, DirectoryMetadataService>();
        services.AddSingleton<IFolderPickerService, WinUiFolderPickerService>();
        services.AddSingleton<IScanSessionStore>(_ => new SqliteScanSessionStore(dbPath));
        services.AddSingleton<IOrganizationStore>(_ => new SqliteOrganizationStore(dbPath));
        services.AddSingleton<ISecretStore>(_ => new DpapiSecretStore(vaultPath));

        services.AddSingleton<IDiskCollisionProbe, ReadOnlyDiskCollisionProbe>();
        services.AddSingleton<IFileTransferEngine, WindowsFileTransferEngine>();
        services.AddSingleton<IFileExecutionService, FileExecutionService>();
        services.AddSingleton<IJournalRecoveryService, JournalRecoveryService>();
        services.AddSingleton<IUndoService, UndoService>();

        services.AddSingleton(new OllamaOptions());
        services.AddSingleton<OllamaLocalProvider>(sp => new OllamaLocalProvider(sp.GetRequiredService<OllamaOptions>()));
        services.AddSingleton<OpenAiProvider>(sp => new OpenAiProvider(sp.GetRequiredService<ISecretStore>()));
        services.AddSingleton<AnthropicProvider>(sp => new AnthropicProvider(sp.GetRequiredService<ISecretStore>()));
        services.AddSingleton<GeminiProvider>(sp => new GeminiProvider(sp.GetRequiredService<ISecretStore>()));

        services.AddSingleton<IAIProvider>(sp => sp.GetRequiredService<OllamaLocalProvider>());
        services.AddSingleton<LocalFileAnalysisService>();
        services.AddSingleton<RoutedFileAnalysisService>(sp => new RoutedFileAnalysisService(
            new IAIProvider[]
            {
                sp.GetRequiredService<OllamaLocalProvider>(),
                sp.GetRequiredService<OpenAiProvider>(),
                sp.GetRequiredService<AnthropicProvider>(),
                sp.GetRequiredService<GeminiProvider>()
            }));
        services.AddSingleton<ProposalGenerationService>();

        services.AddSingleton<WorkbenchStateService>();
        services.AddSingleton<SettingsViewModel>(sp => new SettingsViewModel(
            sp.GetRequiredService<OllamaLocalProvider>(),
            endpointUrl => new OllamaLocalProvider(new OllamaOptions { EndpointUrl = endpointUrl }),
            sp.GetRequiredService<ISecretStore>(),
            new IAIProvider[]
            {
                sp.GetRequiredService<OpenAiProvider>(),
                sp.GetRequiredService<AnthropicProvider>(),
                sp.GetRequiredService<GeminiProvider>()
            }));
        services.AddSingleton<ShellViewModel>(sp => new ShellViewModel(sp.GetRequiredService<SettingsViewModel>()));

        services.AddSingleton<IEphemeralExtractionConsumer, EphemeralScanAnalysisBridge>();
        services.AddSingleton<IDeepInspectionAdapter>(sp =>
            DefaultParserRegistryFactory.CreateDefaultRegistry(
                ephemeralConsumer: sp.GetRequiredService<IEphemeralExtractionConsumer>()));
        services.AddSingleton<IFileScannerService, BoundedFileScanner>();

        services.AddSingleton<ScanSetupViewModel>(sp => new ScanSetupViewModel(
            sp.GetRequiredService<IFolderPickerService>(),
            sp.GetRequiredService<IDirectoryMetadataService>(),
            sp.GetRequiredService<IFileScannerService>(),
            sp.GetRequiredService<IScanSessionStore>(),
            sp.GetRequiredService<WorkbenchStateService>()));

        services.AddSingleton<OrganizeViewModel>();
        services.AddSingleton<ReviewViewModel>();
        services.AddSingleton<HistoryViewModel>();

        services.AddSingleton<MainWindow>();

        return services.BuildServiceProvider();
    }
}
