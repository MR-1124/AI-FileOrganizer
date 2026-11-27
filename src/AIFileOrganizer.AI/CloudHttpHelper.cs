using System.Net;
using System.Text;
using AIFileOrganizer.Core.Services;

namespace AIFileOrganizer.AI;

/// <summary>
/// Shared HTTP, bounded-read, and error-mapping helpers for fixed-origin cloud adapters.
/// Never logs or exposes API credentials in errors or messages.
/// </summary>
internal static class CloudHttpHelper
{
    public static readonly TimeSpan DefaultHealthTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(45);
    public const int DefaultMaxResponseBytes = 256 * 1024;
    public const long DefaultMaxImageBytes = 2L * 1024 * 1024;

    public static HttpClient CreateHardenedClient()
    {
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[4096];
        using var ms = new MemoryStream();
        int total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new ResponseLimitExceededException();
            }

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static AIProviderErrorKind MapStatusToErrorKind(HttpStatusCode statusCode)
    {
        int code = (int)statusCode;
        return code switch
        {
            401 or 403 => AIProviderErrorKind.AuthenticationFailed,
            404 => AIProviderErrorKind.ModelNotFound,
            429 => AIProviderErrorKind.RateLimited,
            529 or >= 500 => AIProviderErrorKind.ServerError,
            _ => AIProviderErrorKind.InvalidResponse
        };
    }

    public static string DescribeHttpError(HttpStatusCode statusCode, string providerName, string? modelId)
    {
        int code = (int)statusCode;
        return code switch
        {
            401 or 403 => $"{providerName} rejected the API credential (HTTP {code}). Check or replace your saved API key.",
            404 => $"{providerName} reported model '{modelId}' was not found (HTTP 404).",
            429 => $"{providerName} rate limit or quota exceeded (HTTP 429). Wait and retry later.",
            529 or >= 500 => $"{providerName} experienced a temporary service error (HTTP {code}).",
            _ => $"{providerName} rejected the request (HTTP {code})."
        };
    }

    public static async Task<(bool Ok, string? ApiKey, AIAnalysisResponse? Failure)> TryPrepareCloudRequestAsync(
        ISecretStore secretStore,
        string secretKey,
        string providerName,
        FileAnalysisRequest request,
        ProviderCapabilities capabilities,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ModelId))
        {
            return (false, null, Fail(AIProviderErrorKind.ModelNotFound, $"No model selected for {providerName}."));
        }

        bool hasImage = !request.EphemeralImageBytes.IsEmpty;
        if (hasImage && !request.AllowVision)
        {
            return (false, null, Fail(AIProviderErrorKind.UnsupportedCapability, "Image upload blocked because vision opt-in is disabled."));
        }

        if (hasImage && !capabilities.SupportsVision)
        {
            return (false, null, Fail(AIProviderErrorKind.UnsupportedCapability, $"Selected {providerName} model '{request.ModelId}' does not advertise vision support."));
        }

        if (hasImage && request.EphemeralImageBytes.Length > capabilities.MaxImageBytes)
        {
            return (false, null, Fail(AIProviderErrorKind.ResourceLimit, $"Image exceeds {capabilities.MaxImageBytes / (1024 * 1024)} MB payload limit."));
        }

        var secretResult = await secretStore.GetSecretAsync(secretKey, ct).ConfigureAwait(false);
        if (!secretResult.IsFound)
        {
            var reason = secretResult.Status == SecretReadStatus.Corrupted
                ? $"{providerName} credential could not be decrypted by Windows DPAPI. Re-enter the API key in Settings."
                : $"No {providerName} API key is saved. Add one in Settings before verifying or running cloud analysis.";
            return (false, null, Fail(AIProviderErrorKind.AuthenticationFailed, reason));
        }

        return (true, secretResult.SecretValue, null);
    }

    public static AIAnalysisResponse Fail(AIProviderErrorKind kind, string message) =>
        new(false, kind, null, message);

    internal sealed class ResponseLimitExceededException : Exception;
}
