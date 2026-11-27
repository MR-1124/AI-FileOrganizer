using AIFileOrganizer.AI;
using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.AITests;

public sealed class CloudRoutingAndDisclosureTests
{
    [Fact]
    public async Task LocalOnlyDefault_HardBlocksCloudProviderEvenWithConsentToken_AndZeroesBuffer()
    {
        var cloudCalls = 0;
        var cloudProvider = new SpyProvider(AIProviderCatalog.OpenAiProviderId, _ =>
        {
            cloudCalls++;
            return Task.FromResult(SuccessSignal());
        });

        var router = new RoutedFileAnalysisService([cloudProvider]);
        var imgBuffer = new byte[] { 11, 22, 33 };
        var input = CreateInput("doc.txt", "SENSITIVE", imgBuffer);
        var (manifest, summary, consent) = CreateBundle(AIProviderCatalog.OpenAiProviderId, "gpt-4o-mini", [input], text: true, images: false);

        var policy = new AnalysisRoutingPolicy(
            LocalOnlyMode: true, // Hard block!
            IsAnalysisEnabled: true,
            SelectedProviderId: AIProviderCatalog.OpenAiProviderId,
            SelectedModelId: "gpt-4o-mini",
            AllowVision: false,
            DisclosedScope: summary,
            ConsentToken: consent,
            ApprovedManifest: manifest);

        var result = await router.AnalyzeSingleAsync(input, policy);

        Assert.False(result.IsSuccess);
        Assert.Equal(AIProviderErrorKind.CloudBlockedByLocalOnly, result.ErrorKind);
        Assert.Equal(0, cloudCalls);
        Assert.True(input.IsCleared);
        Assert.All(imgBuffer, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task MissingOrCancelledDisclosure_BlocksCloudDispatch()
    {
        var cloudCalls = 0;
        var cloudProvider = new SpyProvider(AIProviderCatalog.AnthropicProviderId, _ =>
        {
            cloudCalls++;
            return Task.FromResult(SuccessSignal());
        });

        var router = new RoutedFileAnalysisService([cloudProvider]);
        var input = CreateInput("doc.txt", "hello");
        var manifest = CloudBatchManifest.FromAnalysisInputs([input], includesTextExcerpts: true, includesImages: false);
        var summary = CloudDisclosureSummary.Create(
            AIProviderCatalog.FindCloudProvider(AIProviderCatalog.AnthropicProviderId)!,
            "claude-sonnet-4-5",
            manifest,
            excludedFilesCount: 2,
            estimatedPayloadBytes: 512);

        var policy = new AnalysisRoutingPolicy(
            LocalOnlyMode: false,
            IsAnalysisEnabled: true,
            SelectedProviderId: AIProviderCatalog.AnthropicProviderId,
            SelectedModelId: "claude-sonnet-4-5",
            AllowVision: false,
            DisclosedScope: summary,
            ConsentToken: null, // Cancelled / unconfirmed!
            ApprovedManifest: manifest);

        var result = await router.AnalyzeSingleAsync(input, policy);

        Assert.False(result.IsSuccess);
        Assert.Equal(AIProviderErrorKind.DisclosureRequired, result.ErrorKind);
        Assert.Equal(0, cloudCalls);
        Assert.True(input.IsCleared);
    }

    [Fact]
    public async Task StaleConsentWhenModelOrScopeOrVisionChanges_RequiresFreshConfirmation()
    {
        var cloudCalls = 0;
        var geminiProvider = new SpyProvider(AIProviderCatalog.GeminiProviderId, _ =>
        {
            cloudCalls++;
            return Task.FromResult(SuccessSignal());
        });
        var openAiProvider = new SpyProvider(AIProviderCatalog.OpenAiProviderId, _ =>
        {
            cloudCalls++;
            return Task.FromResult(SuccessSignal());
        });

        var router = new RoutedFileAnalysisService([geminiProvider, openAiProvider]);
        var seedInput = CreateInput("a.txt", "hi");
        var (manifest, summary, consent) = CreateBundle(AIProviderCatalog.GeminiProviderId, "gemini-2.5-flash", [seedInput], text: true, images: false);
        seedInput.Dispose();

        // 1. Model changed without fresh consent
        var modelChangedPolicy = new AnalysisRoutingPolicy(
            LocalOnlyMode: false,
            IsAnalysisEnabled: true,
            SelectedProviderId: AIProviderCatalog.GeminiProviderId,
            SelectedModelId: "gemini-2.5-pro",
            AllowVision: false,
            DisclosedScope: summary,
            ConsentToken: consent,
            ApprovedManifest: manifest);

        var r1 = await router.AnalyzeSingleAsync(
            CloneInput(seedInput),
            modelChangedPolicy);
        Assert.Equal(AIProviderErrorKind.DisclosureRequired, r1.ErrorKind);

        // 2. Provider changed without fresh consent
        var providerChangedPolicy = modelChangedPolicy with
        {
            SelectedProviderId = AIProviderCatalog.OpenAiProviderId,
            SelectedModelId = "gemini-2.5-flash"
        };
        var r2 = await router.AnalyzeSingleAsync(CloneInput(seedInput), providerChangedPolicy);
        Assert.Equal(AIProviderErrorKind.DisclosureRequired, r2.ErrorKind);

        // 3. Vision enabled after consenting to text-only disclosure
        var imgSeed = CreateInput("img.png", null, [1, 2, 3]);
        var (textOnlyManifest, textOnlySummary, textOnlyConsent) = CreateBundle(
            AIProviderCatalog.GeminiProviderId, "gemini-2.5-flash", [imgSeed], text: false, images: false);
        var visionAddedPolicy = new AnalysisRoutingPolicy(
            LocalOnlyMode: false,
            IsAnalysisEnabled: true,
            SelectedProviderId: AIProviderCatalog.GeminiProviderId,
            SelectedModelId: "gemini-2.5-flash",
            AllowVision: true,
            DisclosedScope: textOnlySummary,
            ConsentToken: textOnlyConsent,
            ApprovedManifest: textOnlyManifest);

        var r3 = await router.AnalyzeSingleAsync(imgSeed, visionAddedPolicy);
        Assert.Equal(AIProviderErrorKind.DisclosureRequired, r3.ErrorKind);
        Assert.Equal(0, cloudCalls);
    }

    [Fact]
    public async Task AdversarialBatchSubstitution_SameCountAndFamilyDifferentFile_IsBlockedBeforeAnyHttpCall()
    {
        var cloudCalls = 0;
        var cloudProvider = new SpyProvider(AIProviderCatalog.OpenAiProviderId, _ =>
        {
            cloudCalls++;
            return Task.FromResult(SuccessSignal());
        });

        var router = new RoutedFileAnalysisService([cloudProvider]);
        var approvedInput = CreateInput("public_notes.txt", "benign excerpt");
        var (manifest, summary, consent) = CreateBundle(
            AIProviderCatalog.OpenAiProviderId, "gpt-4o-mini", [approvedInput], text: true, images: false);
        approvedInput.Dispose();

        // Attacker swaps in a different file that has the EXACT same count (1) and family (PlainAndStructuredText)
        var substitutedInput = CreateInput("tax_return_2025.txt", "SECRET_SSN_CONTENT");
        var policy = new AnalysisRoutingPolicy(
            LocalOnlyMode: false,
            IsAnalysisEnabled: true,
            SelectedProviderId: AIProviderCatalog.OpenAiProviderId,
            SelectedModelId: "gpt-4o-mini",
            AllowVision: false,
            DisclosedScope: summary,
            ConsentToken: consent,
            ApprovedManifest: manifest);

        var batchResults = await router.AnalyzeBatchAsync([substitutedInput], policy);

        Assert.Single(batchResults);
        Assert.False(batchResults[0].IsSuccess);
        Assert.Equal(AIProviderErrorKind.DisclosureRequired, batchResults[0].ErrorKind);
        Assert.Equal(0, cloudCalls);
        Assert.True(substitutedInput.IsCleared);
    }

    [Fact]
    public async Task AdversarialBatchReordering_AndAddedOrRemovedItems_BlockEntireBatchZeroCalls()
    {
        var cloudCalls = 0;
        var cloudProvider = new SpyProvider(AIProviderCatalog.AnthropicProviderId, _ =>
        {
            cloudCalls++;
            return Task.FromResult(SuccessSignal());
        });

        var router = new RoutedFileAnalysisService([cloudProvider]);
        var itemA = CreateInput("alpha.txt", "alpha");
        var itemB = CreateInput("beta.txt", "beta");
        var (manifest, summary, consent) = CreateBundle(
            AIProviderCatalog.AnthropicProviderId, "claude-sonnet-4-5", [itemA, itemB], text: true, images: false);

        var policy = new AnalysisRoutingPolicy(
            LocalOnlyMode: false,
            IsAnalysisEnabled: true,
            SelectedProviderId: AIProviderCatalog.AnthropicProviderId,
            SelectedModelId: "claude-sonnet-4-5",
            AllowVision: false,
            DisclosedScope: summary,
            ConsentToken: consent,
            ApprovedManifest: manifest);

        // 1. Reordered [B, A] instead of [A, B] -> blocked BEFORE item 0 is even sent!
        var reorderedResults = await router.AnalyzeBatchAsync([CloneInput(itemB), CloneInput(itemA)], policy);
        Assert.All(reorderedResults, r => Assert.Equal(AIProviderErrorKind.DisclosureRequired, r.ErrorKind));

        // 2. Removed item (only 1 instead of 2)
        var removedResults = await router.AnalyzeBatchAsync([CloneInput(itemA)], policy);
        Assert.All(removedResults, r => Assert.Equal(AIProviderErrorKind.DisclosureRequired, r.ErrorKind));

        // 3. Added trailing extra item (3 instead of 2) -> blocked BEFORE first 2 items are sent!
        var itemC = CreateInput("gamma.txt", "gamma");
        var addedResults = await router.AnalyzeBatchAsync([CloneInput(itemA), CloneInput(itemB), itemC], policy);
        Assert.All(addedResults, r => Assert.Equal(AIProviderErrorKind.DisclosureRequired, r.ErrorKind));
        Assert.Equal(0, cloudCalls);

        // 4. Exact approved batch in exact order succeeds ONCE, then replay is rejected!
        var validResults = await router.AnalyzeBatchAsync([itemA, itemB], policy);
        Assert.Equal(2, validResults.Count);
        Assert.All(validResults, r => Assert.True(r.IsSuccess));
        Assert.Equal(2, cloudCalls);

        var replayResults = await router.AnalyzeBatchAsync([CloneInput(itemA), CloneInput(itemB)], policy);
        Assert.All(replayResults, r => Assert.Equal(AIProviderErrorKind.DisclosureRequired, r.ErrorKind));
        Assert.Equal(2, cloudCalls);
    }

    [Fact]
    public async Task AdversarialModifiedMetadataFields_OrUnauthorizedPerItemText_IsBlocked()
    {
        var cloudCalls = 0;
        var cloudProvider = new SpyProvider(AIProviderCatalog.OpenAiProviderId, _ =>
        {
            cloudCalls++;
            return Task.FromResult(SuccessSignal());
        });

        var router = new RoutedFileAnalysisService([cloudProvider]);

        // Item A approved with metadata ["author"] and NO text excerpt
        var approved = new EphemeralAnalysisInput(
            Guid.NewGuid(), "photo.png", ".png", 123, new DateTimeOffset(2026, 5, 1, 0, 0, 0, TimeSpan.Zero),
            DeepScanFamily.RasterImages,
            new Dictionary<string, string> { ["author"] = "Alice" },
            ephemeralTextExcerpt: null,
            ownedImageBytes: null,
            imageMimeType: null);

        var (manifest, summary, consent) = CreateBundle(
            AIProviderCatalog.OpenAiProviderId, "gpt-4o-mini", [approved], text: false, images: false);
        approved.Dispose();

        var policy = new AnalysisRoutingPolicy(
            LocalOnlyMode: false,
            IsAnalysisEnabled: true,
            SelectedProviderId: AIProviderCatalog.OpenAiProviderId,
            SelectedModelId: "gpt-4o-mini",
            AllowVision: false,
            DisclosedScope: summary,
            ConsentToken: consent,
            ApprovedManifest: manifest);

        // Attempt 1: Extra undisclosed metadata field ("gps_hint")
        var extraMetadata = new EphemeralAnalysisInput(
            approved.CorrelationId, approved.LeafFileName, approved.Extension, approved.SizeBytes, approved.ModifiedUtc,
            approved.DetectedFamily,
            new Dictionary<string, string> { ["author"] = "Alice", ["gps_hint"] = "Home" },
            ephemeralTextExcerpt: null,
            ownedImageBytes: null,
            imageMimeType: null);
        var r1 = await router.AnalyzeBatchAsync([extraMetadata], policy);
        Assert.Equal(AIProviderErrorKind.DisclosureRequired, r1[0].ErrorKind);

        // Attempt 2: Undisclosed text excerpt added
        var sneakyText = new EphemeralAnalysisInput(
            approved.CorrelationId, approved.LeafFileName, approved.Extension, approved.SizeBytes, approved.ModifiedUtc,
            approved.DetectedFamily,
            new Dictionary<string, string> { ["author"] = "Alice" },
            ephemeralTextExcerpt: "Injected text payload",
            ownedImageBytes: null,
            imageMimeType: null);
        var r2 = await router.AnalyzeBatchAsync([sneakyText], policy);
        Assert.Equal(AIProviderErrorKind.DisclosureRequired, r2[0].ErrorKind);

        Assert.Equal(0, cloudCalls);
    }

    [Fact]
    public void CloudManifestIdentityHash_NeverIncludesFullDirectoryPaths()
    {
        var ts = new DateTimeOffset(2026, 4, 15, 10, 0, 0, TimeSpan.Zero);
        var hashA = CloudBatchManifest.ComputeItemIdentityHash("invoice.pdf", ".pdf", 4096, ts, DeepScanFamily.PdfDocuments);
        var hashB = CloudBatchManifest.ComputeItemIdentityHash("invoice.pdf", ".pdf", 4096, ts, DeepScanFamily.PdfDocuments);

        Assert.Equal(hashA, hashB);
        Assert.DoesNotContain("invoice.pdf", hashA, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("C:", hashA, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LocalFailure_NeverFallsBackToCloudProvider()
    {
        var cloudCalls = 0;
        var localProvider = new SpyProvider(AIProviderCatalog.OllamaProviderId, _ =>
            Task.FromResult(new AIAnalysisResponse(false, AIProviderErrorKind.Unavailable, null, "Ollama down")));
        var cloudProvider = new SpyProvider(AIProviderCatalog.OpenAiProviderId, _ =>
        {
            cloudCalls++;
            return Task.FromResult(SuccessSignal());
        });

        var router = new RoutedFileAnalysisService([localProvider, cloudProvider]);
        var policy = new AnalysisRoutingPolicy(
            LocalOnlyMode: false,
            IsAnalysisEnabled: true,
            SelectedProviderId: AIProviderCatalog.OllamaProviderId,
            SelectedModelId: "gemma4:e4b",
            AllowVision: false,
            DisclosedScope: null,
            ConsentToken: null);

        var res = await router.AnalyzeSingleAsync(CreateInput("a.txt", "hello"), policy);

        Assert.False(res.IsSuccess);
        Assert.Equal(AIProviderErrorKind.Unavailable, res.ErrorKind);
        Assert.Equal(0, cloudCalls);
    }

    private static (CloudBatchManifest Manifest, CloudDisclosureSummary Summary, CloudBatchConsentToken Consent) CreateBundle(
        string providerId,
        string modelId,
        IReadOnlyList<EphemeralAnalysisInput> inputs,
        bool text,
        bool images)
    {
        var manifest = CloudBatchManifest.FromAnalysisInputs(inputs, text, images);
        var summary = CloudDisclosureSummary.Create(
            AIProviderCatalog.FindCloudProvider(providerId)!,
            modelId,
            manifest,
            excludedFilesCount: 2,
            estimatedPayloadBytes: 512);
        var consent = new CloudBatchConsentToken(
            Guid.NewGuid(),
            manifest.ManifestId,
            manifest.ManifestDigest,
            summary.ScopeFingerprint,
            DateTimeOffset.UtcNow,
            AllowsImages: images);
        return (manifest, summary, consent);
    }

    private static EphemeralAnalysisInput CreateInput(string name, string? text, byte[]? img = null) =>
        new(Guid.NewGuid(), name, Path.GetExtension(name), 100, new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero),
            img is not null ? DeepScanFamily.RasterImages : DeepScanFamily.PlainAndStructuredText,
            new Dictionary<string, string>(), text, img,
            img is null ? null : "image/png");

    private static EphemeralAnalysisInput CloneInput(EphemeralAnalysisInput original) =>
        new(original.CorrelationId, original.LeafFileName, original.Extension, original.SizeBytes,
            original.ModifiedUtc, original.DetectedFamily, original.SafeMetadata,
            original.EphemeralTextExcerpt,
            original.ImageBytes.IsEmpty ? null : original.ImageBytes.ToArray(),
            original.ImageMimeType);

    private static AIAnalysisResponse SuccessSignal() =>
        new(true, AIProviderErrorKind.None, new FileSemanticSignal("Desc", "Cat", ["Tag"], AnalysisConfidence.High, false, null), null);

    private sealed class SpyProvider(string id, Func<FileAnalysisRequest, Task<AIAnalysisResponse>> fn) : IAIProvider
    {
        public string ProviderId => id;
        public Task<ProviderHealthResult> CheckHealthAsync(CancellationToken ct = default)
            => Task.FromResult(new ProviderHealthResult(true, AIProviderErrorKind.None, "OK", []));
        public Task<IReadOnlyList<LocalModelInfo>> ListModelsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<LocalModelInfo>>([]);
        public Task<ProviderCapabilities> GetCapabilitiesAsync(string modelId, CancellationToken ct = default)
            => Task.FromResult(new ProviderCapabilities(id, id, modelId, id == AIProviderCatalog.OllamaProviderId, true, true, true, 8192, 2097152, true));
        public Task<AIAnalysisResponse> AnalyzeFileAsync(FileAnalysisRequest request, CancellationToken ct = default)
            => fn(request);
    }
}
