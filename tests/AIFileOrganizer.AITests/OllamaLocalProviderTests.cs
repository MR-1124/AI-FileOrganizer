using System.Net;
using System.Text;
using System.Text.Json;
using AIFileOrganizer.AI;
using AIFileOrganizer.Core.Models;
using Microsoft.Extensions.Logging;

namespace AIFileOrganizer.AITests;

public sealed class OllamaLocalProviderTests
{
    [Theory]
    [InlineData("http://localhost:11434", true)]
    [InlineData("http://127.0.0.1:11434", true)]
    [InlineData("http://[::1]:11434", true)]
    [InlineData("https://api.openai.com", false)]
    [InlineData("http://192.168.1.25:11434", false)]
    [InlineData("http://example.com:11434", false)]
    public void LoopbackValidator_EnforcesLocalLoopbackOnly(string url, bool expectedValid)
    {
        var isValid = LoopbackEndpointValidator.TryValidateLoopback(url, out _, out _);
        Assert.Equal(expectedValid, isValid);
    }

    [Fact]
    public async Task CheckHealthAsync_BlocksRemoteEndpointBeforeAnyHttpRequest()
    {
        var handler = new RecordingHttpHandler(_ => throw new InvalidOperationException("HTTP must not be called"));
        using var provider = new OllamaLocalProvider(
            new OllamaOptions { EndpointUrl = "https://remote-host.example:11434" },
            new HttpClient(handler));

        var health = await provider.CheckHealthAsync();

        Assert.False(health.IsReachable);
        Assert.Equal(AIProviderErrorKind.UnsupportedCapability, health.ErrorKind);
        Assert.Empty(handler.RecordedPaths);
    }

    [Fact]
    public async Task CheckHealthAsync_WhenServerUnreachable_ReturnsUnavailableCleanly()
    {
        var handler = new RecordingHttpHandler(_ => throw new HttpRequestException("Connection refused"));
        using var provider = new OllamaLocalProvider(new OllamaOptions(), new HttpClient(handler));

        var health = await provider.CheckHealthAsync();

        Assert.False(health.IsReachable);
        Assert.Equal(AIProviderErrorKind.Unavailable, health.ErrorKind);
        Assert.Empty(health.AvailableModels);
    }

    [Fact]
    public async Task CheckHealthAsync_ListsInstalledModelsWithoutAutoPulling()
    {
        var tagsJson =
            """
            {
              "models": [
                {
                  "name": "gemma4:e4b",
                  "size": 5200000000,
                  "details": { "family": "gemma4", "parameter_size": "4.5B", "quantization_level": "Q4_K_M" }
                }
              ]
            }
            """;

        var handler = new RecordingHttpHandler(req =>
        {
            Assert.Equal("/api/tags", req.RequestUri!.AbsolutePath);
            return JsonResponse(HttpStatusCode.OK, tagsJson);
        });

        using var provider = new OllamaLocalProvider(new OllamaOptions(), new HttpClient(handler));
        var health = await provider.CheckHealthAsync();

        Assert.True(health.IsReachable);
        var model = Assert.Single(health.AvailableModels);
        Assert.Equal("gemma4:e4b", model.Name);
        Assert.Equal("gemma4", model.Family);
        Assert.DoesNotContain("/api/pull", handler.RecordedPaths);
    }

    [Fact]
    public async Task GetCapabilitiesAsync_ParsesShowCapabilitiesAndContextLength()
    {
        var showJson =
            """
            {
              "capabilities": ["completion", "vision", "thinking"],
              "model_info": { "gemma4.context_length": 131072 }
            }
            """;

        var handler = new RecordingHttpHandler(_ => JsonResponse(HttpStatusCode.OK, showJson));
        using var provider = new OllamaLocalProvider(new OllamaOptions(), new HttpClient(handler));

        var caps = await provider.GetCapabilitiesAsync("gemma4:e4b");

        Assert.True(caps.IsLocal);
        Assert.True(caps.SupportsText);
        Assert.True(caps.SupportsVision);
        Assert.True(caps.SupportsStructuredJsonSchema);
        Assert.Equal(131072, caps.MaxContextTokens);
    }

    [Fact]
    public async Task AnalyzeFileAsync_TextRequest_SendsSchemaAndLogsZeroRawContent()
    {
        string? capturedRequestBody = null;
        var logger = new CapturingLogger<OllamaLocalProvider>();

        var handler = new RecordingHttpHandler(async (req, ct) =>
        {
            Assert.Equal("/api/chat", req.RequestUri!.AbsolutePath);
            capturedRequestBody = await req.Content!.ReadAsStringAsync(ct);
            var reply = new
            {
                message = new
                {
                    content = """{"shortDescription":"Tax return summary","detectedCategory":"Tax","topicLabels":["Tax","2026"],"confidence":"High","isAbstained":false}"""
                }
            };
            return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(reply));
        });

        using var provider = new OllamaLocalProvider(new OllamaOptions(), new HttpClient(handler), logger);
        var secretExcerpt = "SECRET_SSN_999_00_1111_RAW_DOCUMENT_TEXT";
        var request = new FileAnalysisRequest(
            Guid.NewGuid(), "gemma4:e4b", "taxes_2026.pdf", ".pdf", 1024, DateTimeOffset.UtcNow,
            DeepScanFamily.PdfDocuments, new Dictionary<string, string>(), secretExcerpt,
            ReadOnlyMemory<byte>.Empty, null, AllowVision: false);

        var response = await provider.AnalyzeFileAsync(request);

        Assert.True(response.IsSuccess);
        Assert.Equal("Tax", response.Signal!.DetectedCategory);
        Assert.NotNull(capturedRequestBody);
        Assert.Contains("\"stream\":false", capturedRequestBody);
        Assert.Contains("\"format\":", capturedRequestBody);
        Assert.DoesNotContain(secretExcerpt, string.Join('\n', logger.Messages));
    }

    [Fact]
    public async Task AnalyzeFileAsync_VisionOptIn_ValidatesModelCapabilityAndSendsBase64Images()
    {
        string? chatBody = null;
        var handler = new RecordingHttpHandler(async (req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/show")
            {
                return JsonResponse(HttpStatusCode.OK, """{"capabilities":["completion","vision"]}""");
            }

            chatBody = await req.Content!.ReadAsStringAsync(ct);
            return JsonResponse(HttpStatusCode.OK, """{"message":{"content":"{\"shortDescription\":\"Mountain landscape photo\",\"detectedCategory\":\"Photo\",\"topicLabels\":[\"Landscape\"],\"confidence\":\"High\",\"isAbstained\":false}"}}""");
        });

        using var provider = new OllamaLocalProvider(new OllamaOptions(), new HttpClient(handler));
        byte[] sampleImg = [0x89, 0x50, 0x4E, 0x47];
        var req = new FileAnalysisRequest(
            Guid.NewGuid(), "gemma4:e4b", "peak.png", ".png", sampleImg.Length, DateTimeOffset.UtcNow,
            DeepScanFamily.RasterImages, new Dictionary<string, string>(), null, sampleImg, "image/png", AllowVision: true);

        var result = await provider.AnalyzeFileAsync(req);

        Assert.True(result.IsSuccess);
        Assert.NotNull(chatBody);
        Assert.Contains(Convert.ToBase64String(sampleImg), chatBody);
    }

    [Fact]
    public async Task AnalyzeFileAsync_RejectsVisionWhenModelLacksVisionCapability()
    {
        var handler = new RecordingHttpHandler(req =>
        {
            Assert.Equal("/api/show", req.RequestUri!.AbsolutePath);
            return JsonResponse(HttpStatusCode.OK, """{"capabilities":["completion"]}""");
        });

        using var provider = new OllamaLocalProvider(new OllamaOptions(), new HttpClient(handler));
        var req = new FileAnalysisRequest(
            Guid.NewGuid(), "llama3.2", "photo.jpg", ".jpg", 4, DateTimeOffset.UtcNow,
            DeepScanFamily.RasterImages, new Dictionary<string, string>(), null, new byte[] { 1, 2, 3, 4 }, "image/jpeg", AllowVision: true);

        var result = await provider.AnalyzeFileAsync(req);

        Assert.False(result.IsSuccess);
        Assert.Equal(AIProviderErrorKind.UnsupportedCapability, result.ErrorKind);
        Assert.DoesNotContain("/api/chat", handler.RecordedPaths);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{\"error\":\"model not found\"}", AIProviderErrorKind.ModelNotFound)]
    [InlineData(HttpStatusCode.InternalServerError, "{\"error\":\"oom\"}", AIProviderErrorKind.ServerError)]
    [InlineData(HttpStatusCode.OK, "{\"message\":{\"content\":\"not-json\"}}", AIProviderErrorKind.InvalidResponse)]
    [InlineData(HttpStatusCode.OK, "not-valid-envelope", AIProviderErrorKind.InvalidResponse)]
    public async Task AnalyzeFileAsync_MapsHttpAndMalformedErrorsSafely(
        HttpStatusCode statusCode,
        string body,
        AIProviderErrorKind expectedKind)
    {
        var handler = new RecordingHttpHandler(_ => JsonResponse(statusCode, body));
        using var provider = new OllamaLocalProvider(new OllamaOptions(), new HttpClient(handler));

        var req = new FileAnalysisRequest(
            Guid.NewGuid(), "gemma4:e4b", "doc.txt", ".txt", 10, DateTimeOffset.UtcNow,
            DeepScanFamily.PlainAndStructuredText, new Dictionary<string, string>(), "hello",
            ReadOnlyMemory<byte>.Empty, null, AllowVision: false);

        var result = await provider.AnalyzeFileAsync(req);

        Assert.False(result.IsSuccess);
        Assert.Equal(expectedKind, result.ErrorKind);
    }

    [Fact]
    public async Task AnalyzeFileAsync_HandlesTimeoutAndCancellationAndOversizedResponse()
    {
        // 1. Timeout
        var slowHandler = new RecordingHttpHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return JsonResponse(HttpStatusCode.OK, "{}");
        });
        using (var timeoutProvider = new OllamaLocalProvider(
            new OllamaOptions { RequestTimeout = TimeSpan.FromMilliseconds(50) },
            new HttpClient(slowHandler)))
        {
            var r = await timeoutProvider.AnalyzeFileAsync(CreateTextRequest());
            Assert.Equal(AIProviderErrorKind.Timeout, r.ErrorKind);
        }

        // 2. Caller cancellation
        using (var cancelProvider = new OllamaLocalProvider(new OllamaOptions(), new HttpClient(slowHandler)))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(40));
            var r = await cancelProvider.AnalyzeFileAsync(CreateTextRequest(), cts.Token);
            Assert.Equal(AIProviderErrorKind.Cancelled, r.ErrorKind);
        }

        // 3. Oversized response
        var bigHandler = new RecordingHttpHandler(_ => JsonResponse(HttpStatusCode.OK, new string('x', 5000)));
        using (var cappedProvider = new OllamaLocalProvider(
            new OllamaOptions { MaxResponseBytes = 1024 },
            new HttpClient(bigHandler)))
        {
            var r = await cappedProvider.AnalyzeFileAsync(CreateTextRequest());
            Assert.Equal(AIProviderErrorKind.ResourceLimit, r.ErrorKind);
        }
    }

    private static FileAnalysisRequest CreateTextRequest() =>
        new(Guid.NewGuid(), "gemma4:e4b", "note.txt", ".txt", 10, DateTimeOffset.UtcNow,
            DeepScanFamily.PlainAndStructuredText, new Dictionary<string, string>(), "sample",
            ReadOnlyMemory<byte>.Empty, null, false);

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, string content) =>
        new(code) { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    private sealed class RecordingHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public RecordingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> syncResponder)
            : this((req, _) => Task.FromResult(syncResponder(req))) { }

        public RecordingHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> asyncResponder)
        {
            _responder = asyncResponder;
        }

        public List<string> RecordedPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RecordedPaths.Add(request.RequestUri!.AbsolutePath);
            return _responder(request, cancellationToken);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
