using AIFileOrganizer.Core.Models;

namespace AIFileOrganizer.AI;

/// <summary>
/// Distinguishes local loopback inference from opt-in cloud AI services.
/// </summary>
public enum AIProviderKind
{
    LocalOllama = 0,
    CloudOpenAI = 1,
    CloudAnthropic = 2,
    CloudGemini = 3
}

/// <summary>
/// Curated model metadata for cloud and local provider selection.
/// </summary>
public sealed record ProviderModelOption(
    string ModelId,
    string DisplayName,
    bool SupportsVision,
    bool SupportsStructuredJsonSchema,
    int MaxContextTokens,
    long MaxImageBytes,
    string Notes);

/// <summary>
/// Provider descriptor distinguishing local vs cloud endpoints and supported capabilities.
/// Cloud endpoints are fixed to official HTTPS origins (never user-arbitrary URLs with API keys).
/// </summary>
public sealed record AIProviderDescriptor(
    string ProviderId,
    AIProviderKind Kind,
    string DisplayName,
    bool IsLocal,
    string OfficialEndpointDisplay,
    string? SecretStoreKey,
    IReadOnlyList<ProviderModelOption> SuggestedModels);

/// <summary>
/// Curated Phase 5 provider catalog matching official documentation.
/// </summary>
public static class AIProviderCatalog
{
    public const string OpenAiProviderId = "openai-cloud";
    public const string AnthropicProviderId = "anthropic-cloud";
    public const string GeminiProviderId = "gemini-cloud";
    public const string OllamaProviderId = "ollama-local";

    public const string OpenAiSecretKey = "cloud:openai:apikey";
    public const string AnthropicSecretKey = "cloud:anthropic:apikey";
    public const string GeminiSecretKey = "cloud:gemini:apikey";

    public static IReadOnlyList<AIProviderDescriptor> CloudProviders { get; } =
    [
        new(
            ProviderId: OpenAiProviderId,
            Kind: AIProviderKind.CloudOpenAI,
            DisplayName: "OpenAI",
            IsLocal: false,
            OfficialEndpointDisplay: "https://api.openai.com",
            SecretStoreKey: OpenAiSecretKey,
            SuggestedModels:
            [
                new("gpt-4.1-mini", "gpt-4.1-mini (Text + Vision · Strict JSON Schema)", true, true, 128000, 2L * 1024 * 1024, "Chat Completions structured outputs"),
                new("gpt-4o-mini", "gpt-4o-mini (Text + Vision · Strict JSON Schema)", true, true, 128000, 2L * 1024 * 1024, "Chat Completions structured outputs"),
                new("gpt-4o", "gpt-4o (Text + Vision · Strict JSON Schema)", true, true, 128000, 2L * 1024 * 1024, "Chat Completions structured outputs")
            ]),
        new(
            ProviderId: AnthropicProviderId,
            Kind: AIProviderKind.CloudAnthropic,
            DisplayName: "Anthropic (Claude)",
            IsLocal: false,
            OfficialEndpointDisplay: "https://api.anthropic.com",
            SecretStoreKey: AnthropicSecretKey,
            SuggestedModels:
            [
                new("claude-sonnet-4-5", "claude-sonnet-4-5 (Text + Vision · Structured Output)", true, true, 200000, 2L * 1024 * 1024, "Messages API output_config.format"),
                new("claude-haiku-4-5", "claude-haiku-4-5 (Text + Vision · Structured Output)", true, true, 200000, 2L * 1024 * 1024, "Messages API output_config.format")
            ]),
        new(
            ProviderId: GeminiProviderId,
            Kind: AIProviderKind.CloudGemini,
            DisplayName: "Google Gemini",
            IsLocal: false,
            OfficialEndpointDisplay: "https://generativelanguage.googleapis.com",
            SecretStoreKey: GeminiSecretKey,
            SuggestedModels:
            [
                new("gemini-2.5-flash", "gemini-2.5-flash (Text + Vision · Response JSON Schema)", true, true, 1000000, 2L * 1024 * 1024, "generateContent responseJsonSchema"),
                new("gemini-2.5-pro", "gemini-2.5-pro (Text + Vision · Response JSON Schema)", true, true, 1000000, 2L * 1024 * 1024, "generateContent responseJsonSchema")
            ])
    ];

    public static AIProviderDescriptor? FindCloudProvider(string? providerId) =>
        CloudProviders.FirstOrDefault(p => string.Equals(p.ProviderId, providerId, StringComparison.OrdinalIgnoreCase));

    public static ProviderModelOption? FindModel(string providerId, string? modelId)
    {
        var provider = FindCloudProvider(providerId);
        if (provider is null || string.IsNullOrWhiteSpace(modelId))
        {
            return null;
        }

        return provider.SuggestedModels.FirstOrDefault(
            m => string.Equals(m.ModelId, modelId, StringComparison.OrdinalIgnoreCase));
    }
}
