using AIFileOrganizer.AI;
using AIFileOrganizer.ViewModels;

namespace AIFileOrganizer.UnitTests;

public sealed class SettingsLocalAiViewModelTests
{
    [Fact]
    public void InitialState_HasLocalAiAndVisionDisabled()
    {
        var vm = new SettingsViewModel();

        Assert.False(vm.IsLocalAiEnabled);
        Assert.False(vm.AllowVisionAnalysis);
        Assert.False(vm.CanEnableVision);
        Assert.Equal("http://localhost:11434", vm.OllamaEndpointUrl);
        Assert.False(vm.BuildLocalAnalysisSettings().IsEnabled);
    }

    [Fact]
    public async Task CheckOllamaConnection_RejectsRemoteEndpointWithoutCallingProvider()
    {
        var called = false;
        var provider = new FakeProvider(
            health: () =>
            {
                called = true;
                return Task.FromResult(new ProviderHealthResult(true, AIProviderErrorKind.None, "OK", []));
            },
            caps: _ => Task.FromResult(CreateCaps("none", false)));

        var vm = new SettingsViewModel(provider, _ => provider);
        vm.OllamaEndpointUrl = "https://api.openai.com";

        await vm.CheckOllamaConnectionCommand.ExecuteAsync(null);

        Assert.False(called);
        Assert.True(vm.HasEndpointValidationError);
        Assert.False(vm.IsOllamaConnected);
    }

    [Fact]
    public async Task CheckOllamaConnection_PopulatesModelsAndVisionCapability_AndClearsVisionOnTextOnlyModel()
    {
        var models = new List<LocalModelInfo>
        {
            new("gemma4:e4b", 5_200_000_000, "gemma4", "4.5B", "Q4_K_M", true, true),
            new("llama3.2", 2_000_000_000, "llama", "3B", "Q4_K_M", true, false)
        };

        var provider = new FakeProvider(
            health: () => Task.FromResult(new ProviderHealthResult(true, AIProviderErrorKind.None, "Connected (2 models)", models)),
            caps: id => Task.FromResult(CreateCaps(id, supportsVision: id == "gemma4:e4b")));

        var vm = new SettingsViewModel(provider, _ => provider);

        await vm.CheckOllamaConnectionCommand.ExecuteAsync(null);
        await Task.Delay(50); // allow model capability inspection task triggered by SelectedModel change to settle

        Assert.True(vm.IsOllamaConnected);
        Assert.Equal(2, vm.InstalledModels.Count);
        Assert.Equal("gemma4:e4b", vm.SelectedModelName);
        Assert.True(vm.SelectedModelSupportsVision);

        vm.IsLocalAiEnabled = true;
        Assert.True(vm.CanEnableVision);
        vm.AllowVisionAnalysis = true;
        Assert.True(vm.BuildLocalAnalysisSettings().AllowVision);

        // Switching to text-only model must disable vision opt-in cleanly
        vm.SelectedModel = models[1];
        await Task.Delay(50);

        Assert.False(vm.SelectedModelSupportsVision);
        Assert.False(vm.CanEnableVision);
        Assert.False(vm.AllowVisionAnalysis);
        Assert.False(vm.BuildLocalAnalysisSettings().AllowVision);

        // Disabling Local AI clears AllowVisionAnalysis
        vm.SelectedModel = models[0];
        await Task.Delay(50);
        vm.AllowVisionAnalysis = true;
        vm.IsLocalAiEnabled = false;
        Assert.False(vm.AllowVisionAnalysis);
        Assert.False(vm.BuildLocalAnalysisSettings().IsEnabled);
    }

    private static ProviderCapabilities CreateCaps(string modelId, bool supportsVision) =>
        new("ollama-local", "Ollama", modelId, true, true, supportsVision, true, 8192, supportsVision ? 2097152 : 0, true);

    private sealed class FakeProvider(
        Func<Task<ProviderHealthResult>> health,
        Func<string, Task<ProviderCapabilities>> caps) : IAIProvider
    {
        public string ProviderId => "fake-ollama";
        public Task<ProviderHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default) => health();
        public async Task<IReadOnlyList<LocalModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
            => (await health()).AvailableModels;
        public Task<ProviderCapabilities> GetCapabilitiesAsync(string modelId, CancellationToken cancellationToken = default) => caps(modelId);
        public Task<AIAnalysisResponse> AnalyzeFileAsync(FileAnalysisRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new AIAnalysisResponse(false, AIProviderErrorKind.UnsupportedCapability, null, "Not used"));
    }
}
