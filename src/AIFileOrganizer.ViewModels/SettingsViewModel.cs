using System.Collections.ObjectModel;
using AIFileOrganizer.AI;
using AIFileOrganizer.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AIFileOrganizer.ViewModels;

/// <summary>
/// ViewModel for Settings, Local AI (Ollama), and Opt-In Cloud AI + DPAPI Credentials (Phase 5).
/// Local-Only mode is enabled by default and blocks cloud calls at the routing layer.
/// </summary>
public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly IAIProvider? _aiProvider;
    private readonly Func<string, IAIProvider>? _providerFactory;
    private readonly ISecretStore? _secretStore;
    private readonly IReadOnlyDictionary<string, IAIProvider> _cloudProvidersById;

    public SettingsViewModel(
        IAIProvider? aiProvider = null,
        Func<string, IAIProvider>? providerFactory = null,
        ISecretStore? secretStore = null,
        IEnumerable<IAIProvider>? cloudProviders = null)
    {
        _aiProvider = aiProvider;
        _providerFactory = providerFactory;
        _secretStore = secretStore;
        _cloudProvidersById = (cloudProviders ?? [])
            .ToDictionary(p => p.ProviderId, StringComparer.OrdinalIgnoreCase);

        InstalledModels = new ObservableCollection<LocalModelInfo>();
        CloudProviders = new ObservableCollection<AIProviderDescriptor>(AIProviderCatalog.CloudProviders);
        CloudModelOptions = new ObservableCollection<ProviderModelOption>();

        SelectedCloudProvider = CloudProviders[0];
        PopulateCloudModels(SelectedCloudProvider);
    }

    public string RuntimeTarget => ".NET 10 LTS (net10.0-windows10.0.26100.0)";

    public string UiStack => "WinUI 3 · Windows App SDK 2.7.0";

    public string DeploymentMode => "Unpackaged Desktop Win32 (Standard User Token)";

    public string SupportedOsBaseline => "Windows 11 (24H2 Enterprise/Education, 25H2, 26H2+ x64); compile floor 10.0.17763.0";

    public string PrivacyDefaultPolicy => "Local-Only Default · Zero Pre-Approval Writes · No Overwrite in v1";

    public string LocalAiScopeNotice =>
        "Phase 4–5 produce semantic file descriptions and topic labels only. Deep scanning never sends content to AI unless enabled, and no files are organized or moved.";

    public string ModelPrerequisiteNote =>
        "Models are user-managed and never bundled or auto-downloaded. Example vision-capable model: 'gemma4:e4b' (ollama pull gemma4:e4b). Local RAM/VRAM requirements and speed depend on the chosen model and hardware.";

    public string CloudPrivacyNote =>
        "Local-Only Mode is ON by default and hard-blocks cloud calls. API keys are encrypted with Windows DPAPI (CurrentUser scope — tied to this Windows user profile on this PC). No background network calls occur; verification and cloud batches require explicit user action and pre-send disclosure.";

    public ObservableCollection<LocalModelInfo> InstalledModels { get; }

    public ObservableCollection<AIProviderDescriptor> CloudProviders { get; }

    public ObservableCollection<ProviderModelOption> CloudModelOptions { get; }

    // --- Local-Only Master & Cloud Configuration ---

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCloudConfigurationActive))]
    [NotifyPropertyChangedFor(nameof(CanEnableCloudVision))]
    [NotifyPropertyChangedFor(nameof(ActivePostureSummary))]
    public partial bool IsLocalOnlyMode { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnableCloudVision))]
    public partial bool IsCloudAnalysisEnabled { get; set; }

    [ObservableProperty]
    public partial bool AllowCloudVisionAnalysis { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedCloudEndpointDisplay))]
    public partial AIProviderDescriptor? SelectedCloudProvider { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnableCloudVision))]
    [NotifyPropertyChangedFor(nameof(CloudCapabilitiesSummary))]
    public partial ProviderModelOption? SelectedCloudModel { get; set; }

    [ObservableProperty]
    public partial string PendingApiKeyInput { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool HasSavedCloudCredential { get; private set; }

    [ObservableProperty]
    public partial string CloudCredentialStatusMessage { get; private set; } =
        "No credential checked yet. Keys are stored locally with Windows DPAPI (CurrentUser).";

    [ObservableProperty]
    public partial bool IsVerifyingCloudProvider { get; private set; }

    [ObservableProperty]
    public partial string CloudVerificationMessage { get; private set; } =
        "Idle. No background cloud checks are performed.";

    // --- Local Ollama Configuration ---

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnableVision))]
    public partial bool IsLocalAiEnabled { get; set; }

    [ObservableProperty]
    public partial bool AllowVisionAnalysis { get; set; }

    [ObservableProperty]
    public partial string OllamaEndpointUrl { get; set; } = "http://localhost:11434";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasEndpointValidationError))]
    public partial string? EndpointValidationError { get; private set; }

    [ObservableProperty]
    public partial bool IsCheckingOllama { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OllamaStatusLabel))]
    public partial bool IsOllamaConnected { get; private set; }

    [ObservableProperty]
    public partial string OllamaConnectionMessage { get; private set; } =
        "Not checked yet. Click 'Check Ollama Status' to probe localhost:11434 without downloading models.";

    [ObservableProperty]
    public partial LocalModelInfo? SelectedModel { get; set; }

    [ObservableProperty]
    public partial string SelectedModelName { get; private set; } = "None selected";

    [ObservableProperty]
    public partial string TextCapabilityIndicator { get; private set; } = "Unknown";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanEnableVision))]
    public partial bool SelectedModelSupportsVision { get; private set; }

    [ObservableProperty]
    public partial string VisionCapabilityIndicator { get; private set; } = "Unknown";

    public bool IsCloudConfigurationActive => !IsLocalOnlyMode;

    public bool CanEnableCloudVision =>
        !IsLocalOnlyMode && IsCloudAnalysisEnabled && (SelectedCloudModel?.SupportsVision ?? false);

    public string SelectedCloudEndpointDisplay =>
        SelectedCloudProvider?.OfficialEndpointDisplay ?? "None";

    public string CloudCapabilitiesSummary => SelectedCloudModel is null
        ? "Select a model"
        : $"Text: Supported | Vision: {(SelectedCloudModel.SupportsVision ? "Supported (Separate Opt-In)" : "Not Supported")} | Structured Schema: {(SelectedCloudModel.SupportsStructuredJsonSchema ? "Supported" : "Best-Effort")}";

    public string ActivePostureSummary => IsLocalOnlyMode
        ? "Local-Only Mode Active (Cloud Hard-Blocked)"
        : IsCloudAnalysisEnabled && SelectedCloudProvider is not null
            ? $"Cloud Opt-In Selected: {SelectedCloudProvider.DisplayName} (Requires Pre-Send Disclosure)"
            : "Cloud Mode Selected (Analysis Disabled)";

    public bool HasEndpointValidationError => !string.IsNullOrWhiteSpace(EndpointValidationError);

    public bool CanEnableVision => IsLocalAiEnabled && SelectedModelSupportsVision;

    public string OllamaStatusLabel => IsOllamaConnected ? "Connected (Loopback)" : "Unavailable / Not Checked";

    public IReadOnlyList<PhaseSettingPlaceholder> UpcomingSections { get; } =
    [
        new("Phase 3 · Scanning & Parsers (Backend Ready)", "Bounded Channel<T> scanner, SQLite metadata persistence, and 6 v1 parsers implemented."),
        new("Phase 4–5 · Local & Opt-In Cloud AI (Implemented)", "Loopback Ollama plus opt-in OpenAI / Anthropic / Gemini adapters behind DPAPI secrets, Local-Only block, and pre-send disclosure."),
        new("Phase 6 · Proposals, Review, Apply & Undo (Not Implemented)", "Organization prompt proposals, split-pane review workbench, TOCTOU-revalidated moves, and safe undo.")
    ];

    partial void OnIsLocalOnlyModeChanged(bool value)
    {
        if (value)
        {
            IsCloudAnalysisEnabled = false;
            AllowCloudVisionAnalysis = false;
        }
    }

    partial void OnIsCloudAnalysisEnabledChanged(bool value)
    {
        if (!value)
        {
            AllowCloudVisionAnalysis = false;
        }
    }

    partial void OnSelectedCloudProviderChanged(AIProviderDescriptor? value)
    {
        PendingApiKeyInput = string.Empty;
        CloudVerificationMessage = "Idle. Click 'Verify Saved Key' to test connectivity on demand.";
        PopulateCloudModels(value);
        _ = RefreshCloudCredentialStatusAsync(CancellationToken.None);
    }

    partial void OnSelectedCloudModelChanged(ProviderModelOption? value)
    {
        if (value is null || !value.SupportsVision)
        {
            AllowCloudVisionAnalysis = false;
        }
    }

    partial void OnIsLocalAiEnabledChanged(bool value)
    {
        if (!value)
        {
            AllowVisionAnalysis = false;
        }
    }

    partial void OnSelectedModelChanged(LocalModelInfo? value)
    {
        if (value is null)
        {
            SelectedModelName = "None selected";
            TextCapabilityIndicator = "Unknown";
            VisionCapabilityIndicator = "Unknown";
            SelectedModelSupportsVision = false;
            AllowVisionAnalysis = false;
            return;
        }

        SelectedModelName = value.Name;
        _ = InspectSelectedModelCapabilitiesAsync(value.Name, CancellationToken.None);
    }

    [RelayCommand]
    private async Task RefreshCloudCredentialStatusAsync(CancellationToken cancellationToken)
    {
        if (_secretStore is null || SelectedCloudProvider?.SecretStoreKey is null)
        {
            HasSavedCloudCredential = false;
            CloudCredentialStatusMessage = "Secret store unavailable in this view instance.";
            return;
        }

        var read = await _secretStore.GetSecretAsync(SelectedCloudProvider.SecretStoreKey, cancellationToken);
        HasSavedCloudCredential = read.IsFound;
        CloudCredentialStatusMessage = read.IsFound
            ? $"{SelectedCloudProvider.DisplayName} API key is saved in Windows DPAPI (CurrentUser)."
            : read.Message;
    }

    [RelayCommand]
    private async Task SaveCloudApiKeyAsync(CancellationToken cancellationToken)
    {
        if (_secretStore is null || SelectedCloudProvider?.SecretStoreKey is null)
        {
            CloudCredentialStatusMessage = "Secret store is not configured.";
            return;
        }

        var keyMaterial = PendingApiKeyInput?.Trim() ?? string.Empty;
        PendingApiKeyInput = string.Empty; // Minimize plaintext lifetime in ViewModel immediately

        if (string.IsNullOrWhiteSpace(keyMaterial))
        {
            CloudCredentialStatusMessage = "Enter a non-empty API key before saving.";
            return;
        }

        var result = await _secretStore.SaveSecretAsync(SelectedCloudProvider.SecretStoreKey, keyMaterial, cancellationToken);
        HasSavedCloudCredential = result.Succeeded;
        CloudCredentialStatusMessage = result.Message;
    }

    [RelayCommand]
    private async Task DeleteCloudApiKeyAsync(CancellationToken cancellationToken)
    {
        PendingApiKeyInput = string.Empty;
        if (_secretStore is null || SelectedCloudProvider?.SecretStoreKey is null)
        {
            return;
        }

        var result = await _secretStore.DeleteSecretAsync(SelectedCloudProvider.SecretStoreKey, cancellationToken);
        HasSavedCloudCredential = false;
        CloudCredentialStatusMessage = result.Message;
        CloudVerificationMessage = "Credential removed. No cloud requests will succeed without a saved key.";
    }

    [RelayCommand]
    private async Task VerifyCloudCredentialAsync(CancellationToken cancellationToken)
    {
        if (IsLocalOnlyMode)
        {
            CloudVerificationMessage = "Verification blocked: Local-Only Mode is active. Turn off Local-Only Mode to test a cloud API key.";
            return;
        }

        if (SelectedCloudProvider is null
            || !_cloudProvidersById.TryGetValue(SelectedCloudProvider.ProviderId, out var provider))
        {
            CloudVerificationMessage = "Selected cloud provider adapter is not available.";
            return;
        }

        IsVerifyingCloudProvider = true;
        CloudVerificationMessage = $"Checking {SelectedCloudProvider.DisplayName} API credential on {SelectedCloudProvider.OfficialEndpointDisplay}…";

        try
        {
            var health = await provider.CheckHealthAsync(cancellationToken);
            CloudVerificationMessage = health.StatusMessage;
        }
        catch (OperationCanceledException)
        {
            CloudVerificationMessage = "Cloud credential check cancelled.";
        }
        finally
        {
            IsVerifyingCloudProvider = false;
        }
    }

    [RelayCommand]
    private async Task CheckOllamaConnectionAsync(CancellationToken cancellationToken)
    {
        if (!LoopbackEndpointValidator.TryValidateLoopback(OllamaEndpointUrl, out _, out var endpointError))
        {
            EndpointValidationError = endpointError;
            IsOllamaConnected = false;
            OllamaConnectionMessage = endpointError;
            InstalledModels.Clear();
            SelectedModel = null;
            return;
        }

        EndpointValidationError = null;
        IsCheckingOllama = true;
        OllamaConnectionMessage = "Checking local Ollama runner on loopback…";

        try
        {
            var provider = ResolveProvider();
            var health = await provider.CheckHealthAsync(cancellationToken);

            IsOllamaConnected = health.IsReachable;
            OllamaConnectionMessage = health.StatusMessage;

            var previousName = SelectedModel?.Name;
            InstalledModels.Clear();
            foreach (var model in health.AvailableModels)
            {
                InstalledModels.Add(model);
            }

            if (InstalledModels.Count == 0)
            {
                SelectedModel = null;
                TextCapabilityIndicator = health.IsReachable ? "No model installed" : "Unavailable";
                VisionCapabilityIndicator = health.IsReachable ? "No model installed" : "Unavailable";
                SelectedModelSupportsVision = false;
                AllowVisionAnalysis = false;
                return;
            }

            var match = previousName is not null
                ? InstalledModels.FirstOrDefault(m => string.Equals(m.Name, previousName, StringComparison.OrdinalIgnoreCase))
                : null;
            SelectedModel = match ?? InstalledModels[0];
        }
        catch (OperationCanceledException)
        {
            OllamaConnectionMessage = "Ollama status check cancelled.";
        }
        finally
        {
            IsCheckingOllama = false;
        }
    }

    public LocalAnalysisSettings BuildLocalAnalysisSettings()
    {
        var modelId = SelectedModel?.Name ?? string.Empty;
        var canUse = IsLocalAiEnabled && !string.IsNullOrWhiteSpace(modelId);
        return new LocalAnalysisSettings(
            IsEnabled: canUse,
            ModelId: modelId,
            AllowVision: canUse && AllowVisionAnalysis && SelectedModelSupportsVision);
    }

    public AnalysisRoutingPolicy BuildAnalysisRoutingPolicy(
        CloudDisclosureSummary? disclosedScope = null,
        CloudBatchConsentToken? consentToken = null,
        CloudBatchManifest? approvedManifest = null)
    {
        if (IsLocalOnlyMode || !IsCloudAnalysisEnabled)
        {
            var local = BuildLocalAnalysisSettings();
            return new AnalysisRoutingPolicy(
                LocalOnlyMode: IsLocalOnlyMode,
                IsAnalysisEnabled: local.IsEnabled,
                SelectedProviderId: AIProviderCatalog.OllamaProviderId,
                SelectedModelId: local.ModelId,
                AllowVision: local.AllowVision,
                DisclosedScope: null,
                ConsentToken: null,
                ApprovedManifest: null);
        }

        var cloudProviderId = SelectedCloudProvider?.ProviderId ?? string.Empty;
        var cloudModelId = SelectedCloudModel?.ModelId ?? string.Empty;
        var canVision = AllowCloudVisionAnalysis && (SelectedCloudModel?.SupportsVision ?? false);

        return new AnalysisRoutingPolicy(
            LocalOnlyMode: false,
            IsAnalysisEnabled: !string.IsNullOrWhiteSpace(cloudProviderId) && !string.IsNullOrWhiteSpace(cloudModelId),
            SelectedProviderId: cloudProviderId,
            SelectedModelId: cloudModelId,
            AllowVision: canVision,
            DisclosedScope: disclosedScope,
            ConsentToken: consentToken,
            ApprovedManifest: approvedManifest);
    }

    private void PopulateCloudModels(AIProviderDescriptor? provider)
    {
        CloudModelOptions.Clear();
        if (provider is null)
        {
            SelectedCloudModel = null;
            return;
        }

        foreach (var model in provider.SuggestedModels)
        {
            CloudModelOptions.Add(model);
        }

        SelectedCloudModel = CloudModelOptions.FirstOrDefault();
    }

    private async Task InspectSelectedModelCapabilitiesAsync(string modelId, CancellationToken cancellationToken)
    {
        try
        {
            var provider = ResolveProvider();
            var caps = await provider.GetCapabilitiesAsync(modelId, cancellationToken);

            TextCapabilityIndicator = caps.SupportsText ? "Supported" : "Not Supported";
            SelectedModelSupportsVision = caps.SupportsVision;
            VisionCapabilityIndicator = caps.SupportsVision ? "Supported (Opt-In)" : "Not Supported";

            if (!caps.SupportsVision)
            {
                AllowVisionAnalysis = false;
            }
        }
        catch (Exception)
        {
            TextCapabilityIndicator = "Unknown";
            SelectedModelSupportsVision = false;
            VisionCapabilityIndicator = "Unknown";
            AllowVisionAnalysis = false;
        }
    }

    private IAIProvider ResolveProvider()
    {
        if (_providerFactory is not null)
        {
            return _providerFactory(OllamaEndpointUrl);
        }

        return _aiProvider ?? new OllamaLocalProvider(new OllamaOptions { EndpointUrl = OllamaEndpointUrl });
    }
}

public sealed record PhaseSettingPlaceholder(string Title, string Description);
