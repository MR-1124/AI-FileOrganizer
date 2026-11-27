using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIFileOrganizer.Core.Services;
using Microsoft.Extensions.Logging;

namespace AIFileOrganizer.AI;

/// <summary>
/// Anthropic Messages API adapter targeting https://api.anthropic.com with output_config.format JSON schema.
/// Uses x-api-key and anthropic-version headers; never logs keys or file contents.
/// </summary>
public sealed class AnthropicProvider : IAIProvider, IDisposable
{
    private static readonly Uri BaseUri = new("https://api.anthropic.com", UriKind.Absolute);
    private const string AnthropicVersion = "2023-06-01";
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
    private readonly ILogger<AnthropicProvider>? _logger;

    public AnthropicProvider(
        ISecretStore secretStore,
        HttpClient? httpClient = null,
        TimeSpan? healthTimeout = null,
        TimeSpan? requestTimeout = null,
        int maxResponseBytes = CloudHttpHelper.DefaultMaxResponseBytes,
        ILogger<AnthropicProvider>? logger = null)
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

    public string ProviderId => AIProviderCatalog.AnthropicProviderId;

    public async Task<ProviderHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var secret = await _secretStore.GetSecretAsync(AIProviderCatalog.AnthropicSecretKey, cancellationToken).ConfigureAwait(false);
        if (!secret.IsFound)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.AuthenticationFailed,
                "No Anthropic API key saved in Windows DPAPI vault.", []);
        }

        using var timeoutCts = new CancellationTokenSource(_healthTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseUri, "/v1/models"));
            req.Headers.Add("x-api-key", secret.SecretValue);
            req.Headers.Add("anthropic-version", AnthropicVersion);

            using var resp = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new ProviderHealthResult(
                    false,
                    CloudHttpHelper.MapStatusToErrorKind(resp.StatusCode),
                    CloudHttpHelper.DescribeHttpError(resp.StatusCode, "Anthropic", null),
                    []);
            }

            var models = AIProviderCatalog.FindCloudProvider(ProviderId)!.SuggestedModels
                .Select(m => new LocalModelInfo(m.ModelId, 0, "anthropic", null, null, true, m.SupportsVision))
                .ToList();

            return new ProviderHealthResult(true, AIProviderErrorKind.None, "Anthropic API key verified (user-triggered check).", models);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.Cancelled, "Anthropic health check cancelled.", []);
        }
        catch (OperationCanceledException)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.Timeout, "Timed out reaching Anthropic API.", []);
        }
        catch (HttpRequestException)
        {
            return new ProviderHealthResult(false, AIProviderErrorKind.Unavailable, "Unable to reach api.anthropic.com.", []);
        }
    }

    public Task<IReadOnlyList<LocalModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var models = AIProviderCatalog.FindCloudProvider(ProviderId)!.SuggestedModels
            .Select(m => new LocalModelInfo(m.ModelId, 0, "anthropic", null, null, true, m.SupportsVision))
            .ToList();
        return Task.FromResult<IReadOnlyList<LocalModelInfo>>(models);
    }

    public Task<ProviderCapabilities> GetCapabilitiesAsync(string modelId, CancellationToken cancellationToken = default)
    {
        var known = AIProviderCatalog.FindModel(ProviderId, modelId);
        return Task.FromResult(new ProviderCapabilities(
            ProviderId: ProviderId,
            DisplayName: "Anthropic (Claude)",
            ModelId: modelId,
            IsLocal: false,
            SupportsText: true,
            SupportsVision: known?.SupportsVision ?? false,
            SupportsStructuredJsonSchema: true,
            MaxContextTokens: known?.MaxContextTokens ?? 200000,
            MaxImageBytes: (known?.SupportsVision ?? false) ? CloudHttpHelper.DefaultMaxImageBytes : 0,
            SupportsCancellation: true));
    }

    public async Task<AIAnalysisResponse> AnalyzeFileAsync(FileAnalysisRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Cancelled, "Anthropic analysis cancelled.");
        }

        var caps = await GetCapabilitiesAsync(request.ModelId, cancellationToken).ConfigureAwait(false);
        var (ok, apiKey, failure) = await CloudHttpHelper.TryPrepareCloudRequestAsync(
            _secretStore, AIProviderCatalog.AnthropicSecretKey, "Anthropic", request, caps, cancellationToken).ConfigureAwait(false);
        if (!ok)
        {
            return failure!;
        }

        using var timeoutCts = new CancellationTokenSource(_requestTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var userBlocks = new List<object>();
            if (request.AllowVision && !request.EphemeralImageBytes.IsEmpty)
            {
                var mime = string.IsNullOrWhiteSpace(request.ImageMimeType) ? "image/jpeg" : request.ImageMimeType;
                userBlocks.Add(new
                {
                    type = "image",
                    source = new
                    {
                        type = "base64",
                        media_type = mime,
                        data = Convert.ToBase64String(request.EphemeralImageBytes.Span)
                    }
                });
            }

            userBlocks.Add(new
            {
                type = "text",
                text = AnalysisPromptBuilder.BuildUserPrompt(request)
            });

            var payload = new
            {
                model = request.ModelId,
                max_tokens = 512,
                temperature = 0,
                system = AnalysisPromptBuilder.SystemPrompt,
                messages = new[]
                {
                    new { role = "user", content = userBlocks }
                },
                output_config = new
                {
                    format = new
                    {
                        type = "json_schema",
                        schema = AnalysisPromptBuilder.SemanticSignalJsonSchema
                    }
                }
            };

            using var httpReq = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, "/v1/messages"));
            httpReq.Headers.Add("x-api-key", apiKey);
            httpReq.Headers.Add("anthropic-version", AnthropicVersion);
            httpReq.Content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");

            using var resp = await _httpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return CloudHttpHelper.Fail(
                    CloudHttpHelper.MapStatusToErrorKind(resp.StatusCode),
                    CloudHttpHelper.DescribeHttpError(resp.StatusCode, "Anthropic", request.ModelId));
            }

            var rawBody = await CloudHttpHelper.ReadBoundedStringAsync(resp.Content, _maxResponseBytes, linked.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(rawBody);
            if (!doc.RootElement.TryGetProperty("content", out var contentArr)
                || contentArr.ValueKind != JsonValueKind.Array
                || contentArr.GetArrayLength() == 0)
            {
                return CloudHttpHelper.Fail(AIProviderErrorKind.InvalidResponse, "Anthropic returned an empty content array.");
            }

            string? textJson = null;
            foreach (var block in contentArr.EnumerateArray())
            {
                if (block.TryGetProperty("type", out var typeElem)
                    && typeElem.GetString() == "text"
                    && block.TryGetProperty("text", out var textElem))
                {
                    textJson = textElem.GetString();
                    break;
                }
            }

            var validated = SemanticSignalValidator.ParseAndValidate(textJson);
            _logger?.LogInformation("Anthropic analysis completed for CorrelationId={CorrelationId} Success={Success} ErrorKind={ErrorKind}",
                request.CorrelationId, validated.IsSuccess, validated.ErrorKind);

            return validated;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Cancelled, "Anthropic analysis cancelled.");
        }
        catch (OperationCanceledException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Timeout, $"Anthropic request timed out after {_requestTimeout.TotalSeconds:0.#}s.");
        }
        catch (CloudHttpHelper.ResponseLimitExceededException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.ResourceLimit, $"Anthropic response exceeded {_maxResponseBytes / 1024} KB limit.");
        }
        catch (HttpRequestException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.Unavailable, "Unable to reach Anthropic API.");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return CloudHttpHelper.Fail(AIProviderErrorKind.InvalidResponse, "Anthropic returned an invalid response structure.");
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
