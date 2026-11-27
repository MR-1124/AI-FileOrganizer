using AIFileOrganizer.AI;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.ViewModels;

namespace AIFileOrganizer.UnitTests;

public sealed class SettingsCloudAndDisclosureTests
{
    [Fact]
    public void SettingsViewModel_DefaultsToLocalOnly_AndMakesZeroBackgroundCloudCalls()
    {
        var cloudCalls = 0;
        var spyCloud = new SpyCloudProvider(AIProviderCatalog.OpenAiProviderId, () =>
        {
            cloudCalls++;
            return Task.FromResult(new ProviderHealthResult(true, AIProviderErrorKind.None, "OK", []));
        });

        var vm = new SettingsViewModel(
            secretStore: new FakeSecretStore(),
            cloudProviders: [spyCloud]);

        Assert.True(vm.IsLocalOnlyMode);
        Assert.False(vm.IsCloudAnalysisEnabled);
        Assert.False(vm.AllowCloudVisionAnalysis);
        Assert.False(vm.CanEnableCloudVision);

        vm.SelectedCloudProvider = AIProviderCatalog.FindCloudProvider(AIProviderCatalog.AnthropicProviderId);
        Assert.Equal(0, cloudCalls);

        var policy = vm.BuildAnalysisRoutingPolicy();
        Assert.True(policy.LocalOnlyMode);
        Assert.Equal(AIProviderCatalog.OllamaProviderId, policy.SelectedProviderId);
    }

    [Fact]
    public async Task SettingsViewModel_SaveDeleteVerifyApiKey_NeverRetainsPlaintextInput()
    {
        var secrets = new FakeSecretStore();
        var verifyCalls = 0;
        var spyCloud = new SpyCloudProvider(AIProviderCatalog.OpenAiProviderId, () =>
        {
            verifyCalls++;
            return Task.FromResult(new ProviderHealthResult(true, AIProviderErrorKind.None, "Verified", []));
        });

        var vm = new SettingsViewModel(secretStore: secrets, cloudProviders: [spyCloud]);
        vm.PendingApiKeyInput = "sk-fake-secret-999";

        await vm.SaveCloudApiKeyCommand.ExecuteAsync(null);

        Assert.Equal(string.Empty, vm.PendingApiKeyInput);
        Assert.True(vm.HasSavedCloudCredential);

        // Verification blocked while Local-Only is ON
        await vm.VerifyCloudCredentialCommand.ExecuteAsync(null);
        Assert.Equal(0, verifyCalls);

        // Turn off Local-Only and verify explicitly
        vm.IsLocalOnlyMode = false;
        await vm.VerifyCloudCredentialCommand.ExecuteAsync(null);
        Assert.Equal(1, verifyCalls);

        // Delete key
        await vm.DeleteCloudApiKeyCommand.ExecuteAsync(null);
        Assert.False(vm.HasSavedCloudCredential);
        Assert.False(await secrets.HasSecretAsync(AIProviderCatalog.OpenAiSecretKey));
    }

    [Fact]
    public void CloudDisclosureViewModel_RequiresExplicitConfirmationAndSeparateVisionCheck()
    {
        var manifest = CloudBatchManifest.Create(
        [
            new CloudBatchManifestItem(Guid.NewGuid(), "a.png", ".png", 34000, DateTimeOffset.UtcNow, DeepScanFamily.RasterImages, false, true),
            new CloudBatchManifestItem(Guid.NewGuid(), "b.png", ".png", 34000, DateTimeOffset.UtcNow, DeepScanFamily.RasterImages, false, true),
            new CloudBatchManifestItem(Guid.NewGuid(), "c.png", ".png", 34400, DateTimeOffset.UtcNow, DeepScanFamily.RasterImages, false, true)
        ],
        includesTextExcerpts: false,
        includesImages: true);

        var summary = CloudDisclosureSummary.Create(
            AIProviderCatalog.FindCloudProvider(AIProviderCatalog.GeminiProviderId)!,
            "gemini-2.5-flash",
            manifest,
            excludedFilesCount: 5,
            estimatedPayloadBytes: 102400);

        var dialogVm = new CloudDisclosureViewModel(summary);

        Assert.False(dialogVm.IsPreviewExpanded);
        Assert.True(dialogVm.RequiresSeparateVisionConfirmation);
        Assert.False(dialogVm.CanConfirm);

        dialogVm.IsBatchConfirmed = true;
        Assert.False(dialogVm.CanConfirm); // Separate vision confirmation still required!

        dialogVm.IsVisionUploadConfirmed = true;
        Assert.True(dialogVm.CanConfirm);

        dialogVm.ConfirmCommand.Execute(null);
        Assert.NotNull(dialogVm.IssuedConsentToken);
        Assert.True(dialogVm.IssuedConsentToken!.AllowsImages);
        Assert.Equal(summary.ManifestId, dialogVm.IssuedConsentToken.ManifestId);
        Assert.Equal(summary.ManifestDigest, dialogVm.IssuedConsentToken.ManifestDigest);
        Assert.Equal(summary.ScopeFingerprint, dialogVm.IssuedConsentToken.ScopeFingerprint);

        dialogVm.CancelCommand.Execute(null);
        Assert.True(dialogVm.WasCancelled);
        Assert.Null(dialogVm.IssuedConsentToken);
    }

    private sealed class SpyCloudProvider(string id, Func<Task<ProviderHealthResult>> health) : IAIProvider
    {
        public string ProviderId => id;
        public Task<ProviderHealthResult> CheckHealthAsync(CancellationToken ct = default) => health();
        public Task<IReadOnlyList<LocalModelInfo>> ListModelsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LocalModelInfo>>([]);
        public Task<ProviderCapabilities> GetCapabilitiesAsync(string modelId, CancellationToken ct = default)
            => Task.FromResult(new ProviderCapabilities(id, id, modelId, false, true, true, true, 128000, 2097152, true));
        public Task<AIAnalysisResponse> AnalyzeFileAsync(FileAnalysisRequest request, CancellationToken ct = default)
            => Task.FromResult(new AIAnalysisResponse(false, AIProviderErrorKind.UnsupportedCapability, null, "Not used"));
    }

    private sealed class FakeSecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _data = new(StringComparer.Ordinal);
        public Task<SecretStoreOperationResult> SaveSecretAsync(string k, string v, CancellationToken ct = default)
        {
            _data[k] = v;
            return Task.FromResult(new SecretStoreOperationResult(true, SecretReadStatus.Found, "Saved."));
        }
        public Task<SecretReadResult> GetSecretAsync(string k, CancellationToken ct = default) =>
            Task.FromResult(_data.TryGetValue(k, out var v)
                ? new SecretReadResult(SecretReadStatus.Found, v, "OK")
                : new SecretReadResult(SecretReadStatus.NotFound, null, "Not saved."));
        public Task<SecretStoreOperationResult> DeleteSecretAsync(string k, CancellationToken ct = default)
        {
            _data.Remove(k);
            return Task.FromResult(new SecretStoreOperationResult(true, SecretReadStatus.NotFound, "Deleted."));
        }
        public Task<bool> HasSecretAsync(string k, CancellationToken ct = default) => Task.FromResult(_data.ContainsKey(k));
    }
}
