using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace AIFileOrganizer.AI;

/// <summary>
/// Local-only Ollama HTTP adapter implementing /api/tags, /api/show, and /api/chat.
/// Enforces loopback endpoints, never auto-pulls models, and never logs extracted file content.
/// </summary>
public sealed class OllamaLocalProvider : IAIProvider, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly OllamaOptions _options;
    private readonly ILogger<OllamaLocalProvider>? _logger;

    public OllamaLocalProvider(
        OllamaOptions? options = null,
        HttpClient? httpClient = null,
        ILogger<OllamaLocalProvider>? logger = null)
    {
        _options = options ?? new OllamaOptions();
        _logger = logger;

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false };
            _httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttpClient = true;
        }
    }

    public string ProviderId => "ollama-local";

    public async Task<ProviderHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        if (!LoopbackEndpointValidator.TryValidateLoopback(_options.EndpointUrl, out var baseUri, out var endpointError))
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.UnsupportedCapability, endpointError, []);
        }

        using var timeoutCts = new CancellationTokenSource(_options.HealthTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var models = await FetchTagsAsync(baseUri!, linked.Token).ConfigureAwait(false);
            var msg = models.Count == 0
                ? "Ollama is running, but no local models are installed. Install a model manually (for example: ollama pull gemma4:e4b)."
                : $"Ollama connected ({models.Count} local model{(models.Count == 1 ? string.Empty : "s")} installed).";

            return new ProviderHealthResult(true, AIProviderErrorKind.None, msg, models);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.Cancelled, "Health check cancelled.", []);
        }
        catch (OperationCanceledException)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.Timeout, "Timed out connecting to local Ollama.", []);
        }
        catch (HttpRequestException ex)
        {
            _logger?.LogInformation("Local Ollama unreachable at loopback endpoint: {Status}", ex.StatusCode?.ToString() ?? "ConnectionRefused");
            return new ProviderHealthResult(
                false,
                AIProviderErrorKind.Unavailable,
                "Ollama is not running or unreachable on localhost. Local AI remains optional.",
                []);
        }
        catch (JsonException)
        {
            return new ProviderHealthResult(
                false,
                AIProviderErrorKind.InvalidResponse,
                "Ollama returned an unreadable response from /api/tags.",
                []);
        }
    }

    public async Task<IReadOnlyList<LocalModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var health = await CheckHealthAsync(cancellationToken).ConfigureAwait(false);
        return health.AvailableModels;
    }

    public async Task<ProviderCapabilities> GetCapabilitiesAsync(string modelId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw new ArgumentException("Model ID cannot be empty.", nameof(modelId));
        }

        if (!LoopbackEndpointValidator.TryValidateLoopback(_options.EndpointUrl, out var baseUri, out var endpointError))
        {
            throw new InvalidOperationException(endpointError);
        }

        using var timeoutCts = new CancellationTokenSource(_options.HealthTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var showUri = new Uri(baseUri!, "/api/show");
        using var response = await _httpClient
            .PostAsJsonAsync(showUri, new OllamaShowRequest(modelId), JsonOptions, linked.Token)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new ProviderCapabilities(
                ProviderId, "Ollama (Local)", modelId, IsLocal: true,
                SupportsText: false, SupportsVision: false, SupportsStructuredJsonSchema: false,
                MaxContextTokens: 0, MaxImageBytes: 0, SupportsCancellation: true);
        }

        response.EnsureSuccessStatusCode();
        var body = await ReadBoundedStringAsync(response.Content, _options.MaxResponseBytes, linked.Token).ConfigureAwait(false);
        var show = JsonSerializer.Deserialize<OllamaShowResponse>(body, JsonOptions);

        var caps = show?.Capabilities ?? [];
        bool supportsCompletion = caps.Count == 0 || caps.Contains("completion", StringComparer.OrdinalIgnoreCase);
        bool supportsVision = caps.Contains("vision", StringComparer.OrdinalIgnoreCase);
        int contextTokens = ExtractContextLength(show?.ModelInfo) ?? _options.DefaultMaxContextTokens;

        return new ProviderCapabilities(
            ProviderId: ProviderId,
            DisplayName: "Ollama (Local)",
            ModelId: modelId,
            IsLocal: true,
            SupportsText: supportsCompletion,
            SupportsVision: supportsVision,
            SupportsStructuredJsonSchema: true,
            MaxContextTokens: contextTokens,
            MaxImageBytes: supportsVision ? _options.MaxVisionImageBytes : 0,
            SupportsCancellation: true);
    }

    public async Task<AIAnalysisResponse> AnalyzeFileAsync(FileAnalysisRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (cancellationToken.IsCancellationRequested)
        {
            return Fail(AIProviderErrorKind.Cancelled, "Analysis cancelled.");
        }

        if (!LoopbackEndpointValidator.TryValidateLoopback(_options.EndpointUrl, out var baseUri, out var endpointError))
        {
            return Fail(AIProviderErrorKind.UnsupportedCapability, endpointError);
        }

        if (string.IsNullOrWhiteSpace(request.ModelId))
        {
            return Fail(AIProviderErrorKind.ModelNotFound, "No local model is configured.");
        }

        bool hasImage = !request.EphemeralImageBytes.IsEmpty;
        if (hasImage && !request.AllowVision)
        {
            return Fail(AIProviderErrorKind.UnsupportedCapability, "Image payload rejected because vision opt-in is disabled.");
        }

        if (hasImage && request.EphemeralImageBytes.Length > _options.MaxVisionImageBytes)
        {
            return Fail(
                AIProviderErrorKind.ResourceLimit,
                $"Image payload exceeds {_options.MaxVisionImageBytes / (1024 * 1024)} MB local vision limit.");
        }

        using var timeoutCts = new CancellationTokenSource(_options.RequestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            if (hasImage)
            {
                var capabilities = await GetCapabilitiesAsync(request.ModelId, linked.Token).ConfigureAwait(false);
                if (!capabilities.SupportsText)
                {
                    return Fail(AIProviderErrorKind.ModelNotFound, $"Local model '{request.ModelId}' is not installed in Ollama.");
                }
                if (!capabilities.SupportsVision)
                {
                    return Fail(AIProviderErrorKind.UnsupportedCapability, $"Model '{request.ModelId}' does not advertise vision capability.");
                }
            }

            var userPrompt = AnalysisPromptBuilder.BuildUserPrompt(request);
            string[]? images = hasImage
                ? [Convert.ToBase64String(request.EphemeralImageBytes.Span)]
                : null;

            var payload = new OllamaChatRequest(
                Model: request.ModelId,
                Stream: false,
                Format: AnalysisPromptBuilder.SemanticSignalJsonSchema,
                Options: new OllamaChatOptions(Temperature: 0),
                Messages:
                [
                    new OllamaChatMessage("system", AnalysisPromptBuilder.SystemPrompt, null),
                    new OllamaChatMessage("user", userPrompt, images)
                ]);

            var chatUri = new Uri(baseUri!, "/api/chat");
            using var response = await _httpClient
                .PostAsJsonAsync(chatUri, payload, JsonOptions, linked.Token)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return Fail(AIProviderErrorKind.ModelNotFound, $"Model '{request.ModelId}' was not found in local Ollama.");
            }

            if ((int)response.StatusCode >= 500)
            {
                return Fail(AIProviderErrorKind.ServerError, $"Ollama returned server error {(int)response.StatusCode}.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return Fail(AIProviderErrorKind.InvalidResponse, $"Ollama rejected request with HTTP {(int)response.StatusCode}.");
            }

            var rawBody = await ReadBoundedStringAsync(response.Content, _options.MaxResponseBytes, linked.Token).ConfigureAwait(false);
            var chatResponse = JsonSerializer.Deserialize<OllamaChatResponse>(rawBody, JsonOptions);
            var contentJson = chatResponse?.Message?.Content;

            var validated = SemanticSignalValidator.ParseAndValidate(contentJson);
            _logger?.LogInformation(
                "Local analysis completed for CorrelationId={CorrelationId} Model={Model} Success={Success} ErrorKind={ErrorKind}",
                request.CorrelationId,
                request.ModelId,
                validated.IsSuccess,
                validated.ErrorKind);

            return validated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Fail(AIProviderErrorKind.Cancelled, "Local AI analysis cancelled.");
        }
        catch (OperationCanceledException)
        {
            return Fail(AIProviderErrorKind.Timeout, $"Ollama request timed out after {_options.RequestTimeout.TotalSeconds:0.#}s.");
        }
        catch (ResponseTooLargeException)
        {
            return Fail(AIProviderErrorKind.ResourceLimit, $"Ollama response exceeded {_options.MaxResponseBytes / 1024} KB limit.");
        }
        catch (HttpRequestException)
        {
            return Fail(AIProviderErrorKind.Unavailable, "Local Ollama server is unavailable.");
        }
        catch (JsonException)
        {
            return Fail(AIProviderErrorKind.InvalidResponse, "Ollama returned malformed JSON envelope.");
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private async Task<IReadOnlyList<LocalModelInfo>> FetchTagsAsync(Uri baseUri, CancellationToken ct)
    {
        var tagsUri = new Uri(baseUri, "/api/tags");
        using var response = await _httpClient.GetAsync(tagsUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var json = await ReadBoundedStringAsync(response.Content, _options.MaxResponseBytes, ct).ConfigureAwait(false);
        var parsed = JsonSerializer.Deserialize<OllamaTagsResponse>(json, JsonOptions);
        if (parsed?.Models is null)
        {
            return [];
        }

        return parsed.Models
            .Where(m => !string.IsNullOrWhiteSpace(m.Name))
            .Select(m => new LocalModelInfo(
                Name: m.Name!,
                SizeBytes: m.Size,
                Family: m.Details?.Family,
                ParameterSize: m.Details?.ParameterSize,
                QuantizationLevel: m.Details?.QuantizationLevel,
                SupportsCompletion: true,
                SupportsVision: null))
            .ToList();
    }

    private static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        int total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0) break;

            total += read;
            if (total > maxBytes)
            {
                throw new ResponseTooLargeException();
            }

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static int? ExtractContextLength(Dictionary<string, JsonElement>? modelInfo)
    {
        if (modelInfo is null) return null;
        foreach (var kv in modelInfo)
        {
            if (kv.Key.EndsWith(".context_length", StringComparison.OrdinalIgnoreCase)
                && kv.Value.ValueKind == JsonValueKind.Number
                && kv.Value.TryGetInt32(out int val)
                && val > 0)
            {
                return val;
            }
        }
        return null;
    }

    private static AIAnalysisResponse Fail(AIProviderErrorKind kind, string message) =>
        new(false, kind, null, message);

    private sealed class ResponseTooLargeException : Exception;

    private sealed record OllamaTagsResponse(List<OllamaTagModel>? Models);
    private sealed record OllamaTagModel(string? Name, long Size, OllamaModelDetails? Details);
    private sealed record OllamaModelDetails(
        string? Family,
        [property: JsonPropertyName("parameter_size")] string? ParameterSize,
        [property: JsonPropertyName("quantization_level")] string? QuantizationLevel);

    private sealed record OllamaShowRequest(string Model);
    private sealed record OllamaShowResponse(
        List<string>? Capabilities,
        OllamaModelDetails? Details,
        [property: JsonPropertyName("model_info")] Dictionary<string, JsonElement>? ModelInfo);

    private sealed record OllamaChatRequest(
        string Model,
        bool Stream,
        JsonElement Format,
        OllamaChatOptions Options,
        List<OllamaChatMessage> Messages);

    private sealed record OllamaChatOptions(double Temperature);
    private sealed record OllamaChatMessage(string Role, string Content, string[]? Images);
    private sealed record OllamaChatResponse(OllamaChatResponseMessage? Message);
    private sealed record OllamaChatResponseMessage(string? Content);
}
