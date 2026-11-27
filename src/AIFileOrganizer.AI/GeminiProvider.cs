using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIFileOrganizer.Core.Services;
using Microsoft.Extensions.Logging;

namespace AIFileOrganizer.AI;

/// <summary>
/// Google Gemini generateContent adapter targeting https://generativelanguage.googleapis.com.
/// Authenticates via x-goog-api-key header (never query string) and requests responseJsonSchema output.
/// </summary>
public sealed class GeminiProvider : IAIProvider, IDisposable
{
    private static readonly Uri BaseUri = new("https://generativelanguage.googleapis.com", UriKind.Absolute);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly ISecretStore _secretStore;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly TimeSpan _healthTimeout;
    private readonly TimeSpan _requestTimeout;
    private readonly int _maxResponseBytes;
    private readonly ILogger<GeminiProvider>? _logger;

    public GeminiProvider(
        ISecretStore secretStore,
        HttpClient? httpClient = null,
        TimeSpan? healthTimeout = null,
        TimeSpan? requestTimeout = null,
        int maxResponseBytes = CloudHttpHelper.DefaultMaxResponseBytes,
        ILogger<GeminiProvider>? logger = null)
    {
        _secretStore = secretStore ?? throw new ArgumentNullException(nameof(secretStore));
        _healthTimeout = healthTimeout ?? CloudHttpHelper.DefaultHealthTimeout;
        _requestTimeout = requestTimeout ?? CloudHttpHelper.DefaultRequestTimeout;
        _maxResponseBytes = maxResponseBytes;
        _logger = logger;

        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = CloudHttpHelper.CreateHardenedClient();
            _ownsHttpClient = true;
        }
    }

    public string ProviderId => AIProviderCatalog.GeminiProviderId;

    public async Task<ProviderHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var secret = await _secretStore.GetSecretAsync(AIProviderCatalog.GeminiSecretKey, cancellationToken).ConfigureAwait(false);
        if (!secret.IsFound)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.AuthenticationFailed,
                "No Google Gemini API key saved in Windows DPAPI vault.", []);
        }

        using var timeoutCts = new CancellationTokenSource(_healthTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri, "/v1beta/models"));
            req.Headers.Add("x-goog-api-key", secret.SecretValue);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new ProviderHealthResult(
                    false,
                    CloudHttpHelper.MapStatusToErrorKind(resp.StatusCode),
                    CloudHttpHelper.DescribeHttpError(resp.StatusCode, "Google Gemini", null),
                    []);
            }

            var models = AIProviderCatalog.FindCloudProvider(ProviderId)!.SuggestedModels
                .Select(m => new LocalModelInfo(m.ModelId, 0, "gemini", null, null, true, m.SupportsVision))
                .ToList();

            return new ProviderHealthResult(true, AIProviderErrorKind.None, "Google Gemini API key verified (user-triggered check).", models);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.Cancelled, "Gemini health check cancelled.", []);
        }
        catch (OperationCanceledException)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.Timeout, "Timed out reaching Google Gemini API.", []);
        }
        catch (HttpRequestException)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.Unavailable, "Unable to reach generativelanguage.googleapis.com.", []);
        }
    }

    public Task<IReadOnlyList<LocalModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var models = AIProviderCatalog.FindCloudProvider(ProviderId)!.SuggestedModels
            .Select(m => new LocalModelInfo(m.ModelId, 0, "gemini", null, null, true, m.SupportsVision))
            .ToList();
        return Task.FromResult<IReadOnlyList<LocalModelInfo>>(models);
    }

    public Task<ProviderCapabilities> GetCapabilitiesAsync(string modelId, CancellationToken cancellationToken = default)
    {
        var known = AIProviderCatalog.FindModel(ProviderId, modelId);
        return Task.FromResult(new ProviderCapabilities(
            ProviderId: ProviderId,
            DisplayName: "Google Gemini",
            ModelId: modelId,
            IsLocal: false,
            SupportsText: true,
            SupportsVision: known?.SupportsVision ?? false,
            SupportsStructuredJsonSchema: true,
            MaxContextTokens: known?.MaxContextTokens ?? 1000000,
            MaxImageBytes: (known?.SupportsVision ?? false) ? CloudHttpHelper.DefaultMaxImageBytes : 0,
            SupportsCancellation: true));
    }

    public async Task<AIAnalysisResponse> AnalyzeFileAsync(FileAnalysisRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Cancelled, "Gemini analysis cancelled.");
        }

        var caps = await GetCapabilitiesAsync(request.ModelId, cancellationToken).ConfigureAwait(false);
        var (ok, apiKey, failure) = await CloudHttpHelper.TryPrepareCloudRequestAsync(
            _secretStore, AIProviderCatalog.GeminiSecretKey, "Google Gemini", request, caps, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return failure!;
        }

        using var timeoutCts = new CancellationTokenSource(_requestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var parts = new List<object>();
            if (request.AllowVision && !request.EphemeralImageBytes.IsEmpty)
            {
                var mime = string.IsNullOrWhiteSpace(request.ImageMimeType) ? "image/jpeg" : request.ImageMimeType;
                parts.Add(new
                {
                    inlineData = new
                    {
                        mimeType = mime,
                        data = Convert.ToBase64String(request.EphemeralImageBytes.Span)
                    }
                });
            }

            parts.Add(new { text = AnalysisPromptBuilder.BuildUserPrompt(request) });

            var payload = new
            {
                systemInstruction = new
                {
                    parts = new[] { new { text = AnalysisPromptBuilder.SystemPrompt } }
                },
                contents = new[]
                {
                    new { role = "user", parts }
                },
                generationConfig = new
                {
                    temperature = 0,
                    responseMimeType = "application/json",
                    responseJsonSchema = AnalysisPromptBuilder.SemanticSignalJsonSchema
                }
            };

            var relativePath = $"/v1beta/models/{Uri.EscapeDataString(request.ModelId)}:generateContent";
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, relativePath));
            httpReq.Headers.Add("x-goog-api-key", apiKey);
            httpReq.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");

            using var resp = await _httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return CloudHttpHelper.Fail(
                    CloudHttpHelper.MapStatusToErrorKind(resp.StatusCode),
                    CloudHttpHelper.DescribeHttpError(resp.StatusCode, "Google Gemini", request.ModelId));
            }

            var rawBody = await CloudHttpHelper.ReadBoundedStringAsync(resp.Content, _maxResponseBytes, linked.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(rawBody);
            if (!doc.RootElement.TryGetProperty("candidates", out var candidates)
                || candidates.ValueKind != JsonValueKind.Array
                || candidates.GetArrayLength() == 0)
            {
                return CloudHttpHelper.Fail(AIProviderErrorKind.InvalidResponse, "Google Gemini returned no candidates.");
            }

            var firstCandidate = candidates[0];
            if (!firstCandidate.TryGetProperty("content", out var content)
                || !content.TryGetProperty("parts", out var respParts)
                || respParts.ValueKind != JsonValueKind.Array
                || respParts.GetArrayLength() == 0)
            {
                return CloudHttpHelper.Fail(AIProviderErrorKind.InvalidResponse, "Google Gemini returned empty content parts.");
            }

            var textJson = respParts[0].TryGetProperty("text", out var textElem) && textElem.ValueKind == JsonValueKind.String
                ? textElem.GetString()
                : null;

            var validated = SemanticSignalValidator.ParseAndValidate(textJson);
            _logger?.LogInformation("Gemini analysis completed for CorrelationId={CorrelationId} Success={Success} ErrorKind={ErrorKind}",
                request.CorrelationId, validated.IsSuccess, validated.ErrorKind);

            return validated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Cancelled, "Gemini analysis cancelled.");
        }
        catch (OperationCanceledException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Timeout, $"Gemini request timed out after {_requestTimeout.TotalSeconds:0.#}s.");
        }
        catch (CloudHttpHelper.ResponseLimitExceededException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.ResourceLimit, $"Gemini response exceeded {_maxResponseBytes / 1024} KB limit.");
        }
        catch (HttpRequestException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Unavailable, "Unable to reach Google Gemini API.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.InvalidResponse, "Google Gemini returned an invalid response structure.");
        }
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
