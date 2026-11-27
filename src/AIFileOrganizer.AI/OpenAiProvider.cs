using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIFileOrganizer.Core.Services;
using Microsoft.Extensions.Logging;

namespace AIFileOrganizer.AI;

/// <summary>
/// OpenAI Chat Completions adapter targeting https://api.openai.com with strict json_schema structured output.
/// Uses Bearer authentication from ISecretStore and never logs keys or file contents.
/// </summary>
public sealed class OpenAiProvider : IAIProvider, IDisposable
{
    private static readonly Uri BaseUri = new("https://api.openai.com", UriKind.Absolute);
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
    private readonly ILogger<OpenAiProvider>? _logger;

    public OpenAiProvider(
        ISecretStore secretStore,
        HttpClient? httpClient = null,
        TimeSpan? healthTimeout = null,
        TimeSpan? requestTimeout = null,
        int maxResponseBytes = CloudHttpHelper.DefaultMaxResponseBytes,
        ILogger<OpenAiProvider>? logger = null)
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

    public string ProviderId => AIProviderCatalog.OpenAiProviderId;

    public async Task<ProviderHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var secret = await _secretStore.GetSecretAsync(AIProviderCatalog.OpenAiSecretKey, cancellationToken).ConfigureAwait(false);
        if (!secret.IsFound)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.AuthenticationFailed,
                "No OpenAI API key saved in Windows DPAPI vault.", []);
        }

        using var timeoutCts = new CancellationTokenSource(_healthTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri, "/v1/models"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret.SecretValue);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new ProviderHealthResult(
                    false,
                    CloudHttpHelper.MapStatusToErrorKind(resp.StatusCode),
                    CloudHttpHelper.DescribeHttpError(resp.StatusCode, "OpenAI", null),
                    []);
            }

            var catalogModels = AIProviderCatalog.FindCloudProvider(ProviderId)!.SuggestedModels
                .Select(m => new LocalModelInfo(m.ModelId, 0, "openai", null, null, true, m.SupportsVision))
                .ToList();

            return new ProviderHealthResult(true, AIProviderErrorKind.None, "OpenAI API key verified (user-triggered check).", catalogModels);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.Cancelled, "OpenAI health check cancelled.", []);
        }
        catch (OperationCanceledException)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.Timeout, "Timed out reaching OpenAI API.", []);
        }
        catch (HttpRequestException)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.Unavailable, "Unable to reach api.openai.com.", []);
        }
    }

    public Task<IReadOnlyList<LocalModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var models = AIProviderCatalog.FindCloudProvider(ProviderId)!.SuggestedModels
            .Select(m => new LocalModelInfo(m.ModelId, 0, "openai", null, null, true, m.SupportsVision))
            .ToList();
        return Task.FromResult<IReadOnlyList<LocalModelInfo>>(models);
    }

    public Task<ProviderCapabilities> GetCapabilitiesAsync(string modelId, CancellationToken cancellationToken = default)
    {
        var known = AIProviderCatalog.FindModel(ProviderId, modelId);
        return Task.FromResult(new ProviderCapabilities(
            ProviderId: ProviderId,
            DisplayName: "OpenAI",
            ModelId: modelId,
            IsLocal: false,
            SupportsText: true,
            SupportsVision: known?.SupportsVision ?? false,
            SupportsStructuredJsonSchema: true,
            MaxContextTokens: known?.MaxContextTokens ?? 128000,
            MaxImageBytes: (known?.SupportsVision ?? false) ? CloudHttpHelper.DefaultMaxImageBytes : 0,
            SupportsCancellation: true));
    }

    public async Task<AIAnalysisResponse> AnalyzeFileAsync(FileAnalysisRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Cancelled, "OpenAI analysis cancelled.");
        }

        var caps = await GetCapabilitiesAsync(request.ModelId, cancellationToken).ConfigureAwait(false);
        var (ok, apiKey, failure) = await CloudHttpHelper.TryPrepareCloudRequestAsync(
            _secretStore, AIProviderCatalog.OpenAiSecretKey, "OpenAI", request, caps, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return failure!;
        }

        using var timeoutCts = new CancellationTokenSource(_requestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var userContent = new List<object>
            {
                new { type = "text", text = AnalysisPromptBuilder.BuildUserPrompt(request) }
            };

            if (request.AllowVision && !request.EphemeralImageBytes.IsEmpty)
            {
                var mime = string.IsNullOrWhiteSpace(request.ImageMimeType) ? "image/jpeg" : request.ImageMimeType;
                var dataUrl = $"data:{mime};base64,{Convert.ToBase64String(request.EphemeralImageBytes.Span)}";
                userContent.Add(new { type = "image_url", image_url = new { url = dataUrl } });
            }

            var payload = new
            {
                model = request.ModelId,
                temperature = 0,
                messages = new object[]
                {
                    new { role = "system", content = AnalysisPromptBuilder.SystemPrompt },
                    new { role = "user", content = userContent }
                },
                response_format = new
                {
                    type = "json_schema",
                    json_schema = new
                    {
                        name = "file_semantic_signal",
                        strict = true,
                        schema = AnalysisPromptBuilder.SemanticSignalJsonSchema
                    }
                }
            };

            using var httpReq = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, "/v1/chat/completions"));
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            httpReq.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");

            using var resp = await _httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return CloudHttpHelper.Fail(
                    CloudHttpHelper.MapStatusToErrorKind(resp.StatusCode),
                    CloudHttpHelper.DescribeHttpError(resp.StatusCode, "OpenAI", request.ModelId));
            }

            var rawBody = await CloudHttpHelper.ReadBoundedStringAsync(resp.Content, _maxResponseBytes, linked.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(rawBody);
            if (!doc.RootElement.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                return CloudHttpHelper.Fail(AIProviderErrorKind.InvalidResponse, "OpenAI returned no completion choices.");
            }

            var message = choices[0].GetProperty("message");
            if (message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(refusal.GetString()))
            {
                return CloudHttpHelper.Fail(AIProviderErrorKind.InvalidResponse, "OpenAI declined to process this item.");
            }

            var contentJson = message.TryGetProperty("content", out var contentElem) && contentElem.ValueKind == JsonValueKind.String
                ? contentElem.GetString()
                : null;

            var validated = SemanticSignalValidator.ParseAndValidate(contentJson);
            _logger?.LogInformation("OpenAI analysis completed for CorrelationId={CorrelationId} Success={Success} ErrorKind={ErrorKind}",
                request.CorrelationId, validated.IsSuccess, validated.ErrorKind);

            return validated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Cancelled, "OpenAI analysis cancelled.");
        }
        catch (OperationCanceledException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Timeout, $"OpenAI request timed out after {_requestTimeout.TotalSeconds:0.#}s.");
        }
        catch (CloudHttpHelper.ResponseLimitExceededException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.ResourceLimit, $"OpenAI response exceeded {_maxResponseBytes / 1024} KB limit.");
        }
        catch (HttpRequestException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Unavailable, "Unable to reach OpenAI API.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.InvalidResponse, "OpenAI returned an invalid response structure.");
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
