using AIFileOrganizer.AI;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using AIFileOrganizer.Persistence;
using AIFileOrganizer.Scanning;
using AIFileOrganizer.Scanning.Parsing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace AIFileOrganizer.AITests;

public sealed class EphemeralHandoffPipelineTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _scanRoot;

    public EphemeralHandoffPipelineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-ai-pipe-{Guid.NewGuid():N}");
        _scanRoot = Path.Combine(_tempRoot, "scan");
        Directory.CreateDirectory(_scanRoot);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task LocalFileAnalysisService_ClearsOwnedImageBufferAndText_AcrossSuccessExceptionAndCancellation()
    {
        // 1. Success path zeroes buffer
        var imgBytesSuccess = new byte[] { 10, 20, 30, 40 };
        var input1 = new EphemeralAnalysisInput(
            Guid.NewGuid(), "pic.png", ".png", 4, DateTimeOffset.UtcNow, DeepScanFamily.RasterImages,
            new Dictionary<string, string>(), "SECRET_TEXT_1", imgBytesSuccess, "image/png");

        var okProvider = new StubAIProvider(_ => Task.FromResult(new AIAnalysisResponse(
            true, AIProviderErrorKind.None,
            new FileSemanticSignal("A test PNG", "Image", ["PNG"], AnalysisConfidence.Medium, false, null),
            null)));

        var service1 = new LocalFileAnalysisService(okProvider);
        var res1 = await service1.AnalyzeSingleAsync(input1, new LocalAnalysisSettings(true, "gemma4:e4b", true));

        Assert.True(res1.IsSuccess);
        Assert.True(input1.IsCleared);
        Assert.Null(input1.EphemeralTextExcerpt);
        Assert.All(imgBytesSuccess, b => Assert.Equal(0, b));

        // 2. Exception path zeroes buffer
        var imgBytesFail = new byte[] { 55, 66, 77, 88 };
        var input2 = new EphemeralAnalysisInput(
            Guid.NewGuid(), "pic2.png", ".png", 4, DateTimeOffset.UtcNow, DeepScanFamily.RasterImages,
            new Dictionary<string, string>(), "SECRET_TEXT_2", imgBytesFail, "image/png");

        var throwingProvider = new StubAIProvider(_ => throw new InvalidOperationException("boom"));
        var service2 = new LocalFileAnalysisService(throwingProvider);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service2.AnalyzeSingleAsync(input2, new LocalAnalysisSettings(true, "gemma4:e4b", true)));

        Assert.True(input2.IsCleared);
        Assert.Null(input2.EphemeralTextExcerpt);
        Assert.All(imgBytesFail, b => Assert.Equal(0, b));

        // 3. Cancellation path zeroes buffer
        var imgBytesCancel = new byte[] { 99, 100, 101, 102 };
        var input3 = new EphemeralAnalysisInput(
            Guid.NewGuid(), "pic3.png", ".png", 4, DateTimeOffset.UtcNow, DeepScanFamily.RasterImages,
            new Dictionary<string, string>(), "SECRET_TEXT_3", imgBytesCancel, "image/png");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var res3 = await service1.AnalyzeSingleAsync(input3, new LocalAnalysisSettings(true, "gemma4:e4b", true), cts.Token);

        Assert.True(input3.IsCleared);
        Assert.Null(input3.EphemeralTextExcerpt);
        Assert.All(imgBytesCancel, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task DeepScanWithLocalAiOptIn_AnalyzesIncludedFilesOnly_DiscardsRawContent_AndRespectsExclusions()
    {
        var included = Path.Combine(_scanRoot, "invoice.txt");
        var excluded = Path.Combine(_scanRoot, "secret.tmp");
        const string secretIncludedText = "CONFIDENTIAL_INVOICE_LINE_42";
        const string secretExcludedText = "EXCLUDED_SECRET_99";

        await File.WriteAllTextAsync(included, secretIncludedText);
        await File.WriteAllTextAsync(excluded, secretExcludedText);

        var exclusions = new List<ExclusionRule>
        {
            new(Guid.NewGuid(), "*.tmp", ExclusionKind.CustomPathOrGlob, "Temp files", false, true)
        };

        var observedRequests = new List<FileAnalysisRequest>();
        var logger = new TestLogger();
        var provider = new StubAIProvider(req =>
        {
            observedRequests.Add(req);
            return Task.FromResult(new AIAnalysisResponse(
                true, AIProviderErrorKind.None,
                new FileSemanticSignal("Invoice summary", "Invoice", ["Billing"], AnalysisConfidence.High, false, null),
                null));
        });

        var analysisService = new LocalFileAnalysisService(provider, logger);
        var settings = new LocalAnalysisSettings(IsEnabled: true, ModelId: "gemma4:e4b", AllowVision: false);
        var handoffCapture = new List<EphemeralExtractionHandoff>();
        var consumer = new TestBridgeConsumer(analysisService, settings, handoffCapture);

        var registry = DefaultParserRegistryFactory.CreateDefaultRegistry(ephemeralConsumer: consumer);
        var dbPath = Path.Combine(_tempRoot, "phase4.db");
        var store = new SqliteScanSessionStore(dbPath);
        var scanner = new BoundedFileScanner(store, registry);

        var config = new ScanConfiguration(
            _scanRoot,
            ScanMode.Deep,
            [DeepScanFamily.PlainAndStructuredText],
            EnableVisionAnalysis: false,
            ActiveExclusions: exclusions);

        var run = await scanner.RunScanAsync(config);

        Assert.Equal(ScanSessionStatus.Completed, run.Session.Status);
        Assert.Equal(1, run.Session.ProcessedCount);
        Assert.Single(observedRequests);
        Assert.Equal("invoice.txt", observedRequests[0].LeafFileName);
        Assert.Contains(secretIncludedText, observedRequests[0].EphemeralTextExcerpt);
        Assert.DoesNotContain(observedRequests, r => r.LeafFileName == "secret.tmp");

        // Verify handoff was cleared immediately after consumption
        var handoff = Assert.Single(handoffCapture);
        Assert.True(handoff.IsCleared);
        Assert.Null(handoff.Extraction.EphemeralText);

        // Verify raw content never enters SQLite or logs
        var items = await store.GetSessionItemsPageAsync(run.Session.SessionId, 0, 10);
        var row = Assert.Single(items);
        Assert.NotNull(row.SafeMetadataJson);
        Assert.Contains("Invoice", row.SafeMetadataJson);
        Assert.DoesNotContain(secretIncludedText, row.SafeMetadataJson);
        Assert.DoesNotContain(secretExcludedText, row.SafeMetadataJson);
        Assert.DoesNotContain(secretIncludedText, string.Join('\n', logger.Entries));
    }

    [Fact]
    public async Task DeepScanWhenLocalAiDisabled_SendsZeroRequestsToProvider()
    {
        await File.WriteAllTextAsync(Path.Combine(_scanRoot, "readme.txt"), "hello world");

        var callCount = 0;
        var provider = new StubAIProvider(_ =>
        {
            callCount++;
            return Task.FromResult(new AIAnalysisResponse(true, AIProviderErrorKind.None, null, null));
        });

        var service = new LocalFileAnalysisService(provider);
        var consumer = new TestBridgeConsumer(service, new LocalAnalysisSettings(IsEnabled: false, "gemma4:e4b", false), []);
        var registry = DefaultParserRegistryFactory.CreateDefaultRegistry(ephemeralConsumer: consumer);
        var store = new SqliteScanSessionStore(Path.Combine(_tempRoot, "disabled.db"));
        var scanner = new BoundedFileScanner(store, registry);

        var config = new ScanConfiguration(
            _scanRoot, ScanMode.Deep, [DeepScanFamily.PlainAndStructuredText], false, []);

        var run = await scanner.RunScanAsync(config);

        Assert.Equal(1, run.Session.ProcessedCount);
        Assert.Equal(0, callCount);
    }

    private sealed class TestBridgeConsumer(
        LocalFileAnalysisService service,
        LocalAnalysisSettings settings,
        List<EphemeralExtractionHandoff> captured) : IEphemeralExtractionConsumer
    {
        public async Task<IReadOnlyDictionary<string, string>?> ConsumeAsync(
            EphemeralExtractionHandoff handoff,
            ScanConfiguration configuration,
            CancellationToken cancellationToken)
        {
            captured.Add(handoff);
            if (!settings.IsEnabled)
            {
                return null;
            }

            using var input = new EphemeralAnalysisInput(
                Guid.NewGuid(),
                handoff.Candidate.FileName,
                handoff.Candidate.Extension,
                handoff.Candidate.SizeBytes,
                handoff.Candidate.ModifiedUtc,
                handoff.Extraction.Family,
                handoff.Extraction.SafeMetadata,
                handoff.Extraction.EphemeralText,
                handoff.ImageBytes.IsEmpty ? null : handoff.ImageBytes.ToArray(),
                handoff.ImageMimeType);

            var res = await service.AnalyzeSingleAsync(input, settings, cancellationToken);
            if (!res.IsSuccess || res.Signal is null)
            {
                return new Dictionary<string, string> { ["ai_status"] = res.ErrorKind.ToString() };
            }

            var tags = new Dictionary<string, string>
            {
                ["ai_status"] = "Analyzed",
                ["ai_confidence"] = res.Signal.Confidence.ToString(),
                ["ai_abstained"] = res.Signal.IsAbstained ? "true" : "false"
            };
            if (!string.IsNullOrWhiteSpace(res.Signal.DetectedCategory))
            {
                tags["ai_category"] = res.Signal.DetectedCategory;
            }
            if (res.Signal.TopicLabels.Count > 0)
            {
                tags["ai_topics"] = string.Join(", ", res.Signal.TopicLabels);
            }
            return tags;
        }
    }

    private sealed class StubAIProvider(Func<FileAnalysisRequest, Task<AIAnalysisResponse>> analyze) : IAIProvider
    {
        public string ProviderId => "stub";
        public Task<ProviderHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ProviderHealthResult(true, AIProviderErrorKind.None, "OK", []));
        public Task<IReadOnlyList<LocalModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<LocalModelInfo>>([]);
        public Task<ProviderCapabilities> GetCapabilitiesAsync(string modelId, CancellationToken cancellationToken = default)
            => Task.FromResult(new ProviderCapabilities("stub", "Stub", modelId, true, true, true, true, 8192, 2097152, true));
        public Task<AIAnalysisResponse> AnalyzeFileAsync(FileAnalysisRequest request, CancellationToken cancellationToken = default)
            => analyze(request);
    }

    private sealed class TestLogger : ILogger<LocalFileAnalysisService>
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add(formatter(state, exception));
    }
}
