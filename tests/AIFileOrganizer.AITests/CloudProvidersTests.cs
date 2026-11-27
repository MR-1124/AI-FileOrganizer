using System.Net;
using System.Text;
using AIFileOrganizer.AI;
using AIFileOrganizer.Core.Models;
using AIFileOrganizer.Core.Services;
using Microsoft.Extensions.Logging;

namespace AIFileOrganizer.AITests;

public sealed class CloudProvidersTests
{
    private const string FakeOpenAiKey = "sk-openai-fake-secret-value";
    private const string FakeAnthropicKey = "sk-ant-fake-secret-value";
    private const string FakeGeminiKey = "AIza-fake-gemini-secret-value";

    [Fact]
    public async Task OpenAiProvider_ValidTextAndVision_SendsBearerAndStrictSchema_LogsNoSecrets()
    {
        string? authHeader = null;
        string? capturedBody = null;
        var logger = new CapturingLogger<OpenAiProvider>();
        var secrets = CreateSeededSecrets();

        var handler = new RecordingHandler(async (req, ct) =>
        {
            Assert.Equal("https://api.openai.com/v1/chat/completions", req.RequestUri!.ToString());
            authHeader = req.Headers.Authorization?.ToString();
            capturedBody = await req.Content!.ReadAsStringAsync(ct);

            var okJson = """
                {
                  "choices": [{
                    "message": {
                      "content": "{\"shortDescription\":\"Receipt image\",\"detectedCategory\":\"Receipt\",\"topicLabels\":[\"Receipt\",\"2026\"],\"confidence\":\"High\",\"isAbstained\":false,\"abstentionReason\":null}"
                    }
                  }]
                }
                """;
            return JsonResp(HttpStatusCode.OK, okJson);
        });

        using var provider = new OpenAiProvider(secrets, new HttpClient(handler), logger: logger);
        var img = new byte[] { 1, 2, 3, 4 };
        var req = new FileAnalysisRequest(
            Guid.NewGuid(), "gpt-4o-mini", "receipt.png", ".png", 4, DateTimeOffset.UtcNow,
            DeepScanFamily.RasterImages, new Dictionary<string, string>(), "SECRET_EXCERPT_XYZ",
            img, "image/png", AllowVision: true);

        var resp = await provider.AnalyzeFileAsync(req);

        Assert.True(resp.IsSuccess);
        Assert.Equal($"Bearer {FakeOpenAiKey}", authHeader);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"strict\":true", capturedBody);
        Assert.Contains("data:image/png;base64,", capturedBody);
        Assert.DoesNotContain(FakeOpenAiKey, string.Join('\n', logger.Lines));
        Assert.DoesNotContain("SECRET_EXCERPT_XYZ", string.Join('\n', logger.Lines));
    }

    [Fact]
    public async Task AnthropicProvider_ValidTextAndVision_SendsHeadersAndOutputConfig()
    {
        string? apiKeyHeader = null;
        string? versionHeader = null;
        string? capturedBody = null;
        var secrets = CreateSeededSecrets();

        var handler = new RecordingHandler(async (req, ct) =>
        {
            Assert.Equal("https://api.anthropic.com/v1/messages", req.RequestUri!.ToString());
            apiKeyHeader = req.Headers.GetValues("x-api-key").Single();
            versionHeader = req.Headers.GetValues("anthropic-version").Single();
            capturedBody = await req.Content!.ReadAsStringAsync(ct);

            var okJson = """
                {
                  "content": [{
                    "type": "text",
                    "text": "{\"shortDescription\":\"Architecture note\",\"detectedCategory\":\"Notes\",\"topicLabels\":[\"Architecture\"],\"confidence\":\"Medium\",\"isAbstained\":false,\"abstentionReason\":null}"
                  }]
                }
                """;
            return JsonResp(HttpStatusCode.OK, okJson);
        });

        using var provider = new AnthropicProvider(secrets, new HttpClient(handler));
        var img = new byte[] { 5, 6, 7 };
        var req = new FileAnalysisRequest(
            Guid.NewGuid(), "claude-sonnet-4-5", "diagram.jpg", ".jpg", 3, DateTimeOffset.UtcNow,
            DeepScanFamily.RasterImages, new Dictionary<string, string>(), null,
            img, "image/jpeg", AllowVision: true);

        var resp = await provider.AnalyzeFileAsync(req);

        Assert.True(resp.IsSuccess);
        Assert.Equal(FakeAnthropicKey, apiKeyHeader);
        Assert.Equal("2023-06-01", versionHeader);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"output_config\":", capturedBody);
        Assert.Contains("\"type\":\"base64\"", capturedBody);
    }

    [Fact]
    public async Task GeminiProvider_ValidTextAndVision_UsesHeaderAuthNotQueryParam_AndResponseJsonSchema()
    {
        string? keyHeader = null;
        string? requestUrl = null;
        string? capturedBody = null;
        var secrets = CreateSeededSecrets();

        var handler = new RecordingHandler(async (req, ct) =>
        {
            requestUrl = req.RequestUri!.ToString();
            keyHeader = req.Headers.GetValues("x-goog-api-key").Single();
            capturedBody = await req.Content!.ReadAsStringAsync(ct);

            var okJson = """
                {
                  "candidates": [{
                    "content": {
                      "parts": [{
                        "text": "{\"shortDescription\":\"Tax PDF summary\",\"detectedCategory\":\"Tax\",\"topicLabels\":[\"Tax\"],\"confidence\":\"High\",\"isAbstained\":false,\"abstentionReason\":null}"
                      }]
                    }
                  }]
                }
                """;
            return JsonResp(HttpStatusCode.OK, okJson);
        });

        using var provider = new GeminiProvider(secrets, new HttpClient(handler));
        var img = new byte[] { 8, 9, 10 };
        var req = new FileAnalysisRequest(
            Guid.NewGuid(), "gemini-2.5-flash", "scan.webp", ".webp", 3, DateTimeOffset.UtcNow,
            DeepScanFamily.RasterImages, new Dictionary<string, string>(), null,
            img, "image/webp", AllowVision: true);

        var resp = await provider.AnalyzeFileAsync(req);

        Assert.True(resp.IsSuccess);
        Assert.Equal(FakeGeminiKey, keyHeader);
        Assert.NotNull(requestUrl);
        Assert.DoesNotContain(FakeGeminiKey, requestUrl);
        Assert.Contains("generativelanguage.googleapis.com/v1beta/models/gemini-2.5-flash:generateContent", requestUrl);
        Assert.NotNull(capturedBody);
        Assert.Contains("\"responseJsonSchema\":", capturedBody);
        Assert.Contains("\"inlineData\":", capturedBody);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "{\"error\":\"bad key\"}", AIProviderErrorKind.AuthenticationFailed)]
    [InlineData(HttpStatusCode.Forbidden, "{\"error\":\"forbidden\"}", AIProviderErrorKind.AuthenticationFailed)]
    [InlineData(HttpStatusCode.TooManyRequests, "{\"error\":\"rate limit\"}", AIProviderErrorKind.RateLimited)]
    [InlineData(HttpStatusCode.InternalServerError, "{\"error\":\"server fail\"}", AIProviderErrorKind.ServerError)]
    [InlineData(HttpStatusCode.OK, "{not-valid-json", AIProviderErrorKind.InvalidResponse)]
    public async Task AllCloudProviders_MapAuthRateLimitServerAndMalformedErrors_WithoutLeakingKey(
        HttpStatusCode code, string body, AIProviderErrorKind expected)
    {
        var secrets = CreateSeededSecrets();
        var handler = new RecordingHandler((_, _) => Task.FromResult(JsonResp(code, body)));
        var http = new HttpClient(handler);

        IAIProvider[] providers =
        [
            new OpenAiProvider(secrets, http),
            new AnthropicProvider(secrets, http),
            new GeminiProvider(secrets, http)
        ];

        var models = new[] { "gpt-4o-mini", "claude-sonnet-4-5", "gemini-2.5-flash" };
        var keys = new[] { FakeOpenAiKey, FakeAnthropicKey, FakeGeminiKey };

        for (int i = 0; i < providers.Length; i++)
        {
            var req = new FileAnalysisRequest(
                Guid.NewGuid(), models[i], "doc.txt", ".txt", 10, DateTimeOffset.UtcNow,
                DeepScanFamily.PlainAndStructuredText, new Dictionary<string, string>(), "hello",
                ReadOnlyMemory<byte>.Empty, null, false);

            var resp = await providers[i].AnalyzeFileAsync(req);
            Assert.False(resp.IsSuccess);
            Assert.Equal(expected, resp.ErrorKind);
            Assert.DoesNotContain(keys[i], resp.ErrorMessage ?? string.Empty);
        }
    }

    [Fact]
    public async Task AllCloudProviders_HandleTimeoutCancellationAndSchemaRejection()
    {
        var secrets = CreateSeededSecrets();

        // Timeout
        var slowHandler = new RecordingHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return JsonResp(HttpStatusCode.OK, "{}");
        });

        using var openAiTimeout = new OpenAiProvider(secrets, new HttpClient(slowHandler), requestTimeout: TimeSpan.FromMilliseconds(40));
        var tRes = await openAiTimeout.AnalyzeFileAsync(TextReq("gpt-4o-mini"));
        Assert.Equal(AIProviderErrorKind.Timeout, tRes.ErrorKind);

        // Cancellation
        using var anthropicCancel = new AnthropicProvider(secrets, new HttpClient(slowHandler));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
        var cRes = await anthropicCancel.AnalyzeFileAsync(TextReq("claude-sonnet-4-5"), cts.Token);
        Assert.Equal(AIProviderErrorKind.Cancelled, cRes.ErrorKind);

        // Schema violation (model tries to return destinationPath)
        var pathInjectedHandler = new RecordingHandler((_, _) => Task.FromResult(JsonResp(HttpStatusCode.OK, """
            {
              "candidates": [{
                "content": { "parts": [{ "text": "{\"shortDescription\":\"Doc\",\"detectedCategory\":\"Doc\",\"topicLabels\":[\"A\"],\"confidence\":\"High\",\"isAbstained\":false,\"destinationPath\":\"C:/Evil\"}" }] }
              }]
            }
            """)));
        using var geminiInjected = new GeminiProvider(secrets, new HttpClient(pathInjectedHandler));
        var sRes = await geminiInjected.AnalyzeFileAsync(TextReq("gemini-2.5-flash"));
        Assert.Equal(AIProviderErrorKind.InvalidResponse, sRes.ErrorKind);
    }

    [Fact]
    public async Task CloudProviders_RejectUnoptedVisionAndMissingApiKeyBeforeHttp()
    {
        var emptySecrets = new FakeSecretStore();
        var called = false;
        var handler = new RecordingHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(JsonResp(HttpStatusCode.OK, "{}"));
        });

        using var openAi = new OpenAiProvider(emptySecrets, new HttpClient(handler));

        // 1. Unopted vision rejected
        var imgReq = new FileAnalysisRequest(
            Guid.NewGuid(), "gpt-4o-mini", "img.jpg", ".jpg", 3, DateTimeOffset.UtcNow,
            DeepScanFamily.RasterImages, new Dictionary<string, string>(), null,
            new byte[] { 1, 2, 3 }, "image/jpeg", AllowVision: false);
        var vRes = await openAi.AnalyzeFileAsync(imgReq);
        Assert.Equal(AIProviderErrorKind.UnsupportedCapability, vRes.ErrorKind);
        Assert.False(called);

        // 2. Missing key rejected without HTTP
        var authRes = await openAi.AnalyzeFileAsync(TextReq("gpt-4o-mini"));
        Assert.Equal(AIProviderErrorKind.AuthenticationFailed, authRes.ErrorKind);
        Assert.False(called);
    }

    private static FileAnalysisRequest TextReq(string model) =>
        new(Guid.NewGuid(), model, "sample.txt", ".txt", 10, DateTimeOffset.UtcNow,
            DeepScanFamily.PlainAndStructuredText, new Dictionary<string, string>(), "text",
            ReadOnlyMemory<byte>.Empty, null, false);

    private static FakeSecretStore CreateSeededSecrets() => new(new Dictionary<string, string>
    {
        [AIProviderCatalog.OpenAiSecretKey] = FakeOpenAiKey,
        [AIProviderCatalog.AnthropicSecretKey] = FakeAnthropicKey,
        [AIProviderCatalog.GeminiSecretKey] = FakeGeminiKey
    });

    private static HttpResponseMessage JsonResp(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => fn(request, cancellationToken);
    }

    private sealed class FakeSecretStore(Dictionary<string, string>? seed = null) : ISecretStore
    {
        private readonly Dictionary<string, string> _data = seed ?? new();
        public Task<SecretStoreOperationResult> SaveSecretAsync(string k, string v, CancellationToken ct = default)
        {
            _data[k] = v;
            return Task.FromResult(new SecretStoreOperationResult(true, SecretReadStatus.Found, "Saved"));
        }
        public Task<SecretReadResult> GetSecretAsync(string k, CancellationToken ct = default) =>
            Task.FromResult(_data.TryGetValue(k, out var v)
                ? new SecretReadResult(SecretReadStatus.Found, v, "OK")
                : new SecretReadResult(SecretReadStatus.NotFound, null, "Missing"));
        public Task<SecretStoreOperationResult> DeleteSecretAsync(string k, CancellationToken ct = default)
        {
            _data.Remove(k);
            return Task.FromResult(new SecretStoreOperationResult(true, SecretReadStatus.NotFound, "Deleted"));
        }
        public Task<bool> HasSecretAsync(string k, CancellationToken ct = default) => Task.FromResult(_data.ContainsKey(k));
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add(formatter(state, exception));
    }
}
