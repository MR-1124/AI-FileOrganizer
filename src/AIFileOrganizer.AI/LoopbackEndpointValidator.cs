using System.Net;

namespace AIFileOrganizer.AI;

/// <summary>
/// Configuration for the local Ollama adapter.
/// Enforces loopback-only endpoints by default in Phase 4.
/// </summary>
public sealed record OllamaOptions
{
    public string EndpointUrl { get; init; } = "http://localhost:11434";
    public TimeSpan HealthTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(45);
    public long MaxVisionImageBytes { get; init; } = 2L * 1024 * 1024;
    public int MaxResponseBytes { get; init; } = 256 * 1024;
    public int DefaultMaxContextTokens { get; init; } = 8192;
}

/// <summary>
/// Validates that a local AI runner endpoint resolves strictly to a local loopback host.
/// </summary>
public static class LoopbackEndpointValidator
{
    public static bool TryValidateLoopback(string? rawUrl, out Uri? validatedUri, out string errorMessage)
    {
        validatedUri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            errorMessage = "Endpoint URL cannot be empty.";
            return false;
        }

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri))
        {
            errorMessage = "Endpoint URL is not a valid absolute URI.";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            errorMessage = "Only HTTP/HTTPS loopback schemes are permitted.";
            return false;
        }

        if (!IsLoopbackHost(uri.Host))
        {
            errorMessage = $"Remote host '{uri.Host}' is blocked in Local-Only mode. Only localhost / 127.0.0.1 / ::1 are permitted.";
            return false;
        }

        validatedUri = new UriBuilder(uri) { Path = string.Empty, Query = string.Empty, Fragment = string.Empty }.Uri;
        errorMessage = string.Empty;
        return true;
    }

    private static bool IsLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);
    }
}
