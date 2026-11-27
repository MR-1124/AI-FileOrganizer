# Cloud AI Providers, Credentials & Disclosure Guide (Phase 5)

**Status:** Opt-In Only (Local-Only Mode is ON by default and hard-blocks all cloud calls at the routing layer.)

---

## 1. Supported Cloud Providers & Verified API Behavior

All cloud adapters target fixed, official HTTPS origins (`AllowAutoRedirect = false`) and never expose arbitrary user-editable base URLs when API keys are configured:

| Provider | Adapter | Official Endpoint | Authentication | Structured Output Mechanism | Vision Support (Separate Opt-In) |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **OpenAI** | `OpenAiProvider` | `https://api.openai.com` (`/v1/chat/completions`, `/v1/models`) | `Authorization: Bearer <key>` | `response_format` (`type: "json_schema"`, `strict: true`) | `image_url` (`data:{mime};base64,...`, `<= 2 MB`) on vision-capable models (`gpt-4.1-mini`, `gpt-4o-mini`, `gpt-4o`) |
| **Anthropic (Claude)** | `AnthropicProvider` | `https://api.anthropic.com` (`/v1/messages`, `/v1/models`) | `x-api-key` + `anthropic-version: 2023-06-01` | `output_config.format` (`type: "json_schema"`) | `type: "image"`, `source.type: "base64"` (`<= 2 MB`) on vision-capable models (`claude-sonnet-4-5`, `claude-haiku-4-5`) |
| **Google Gemini** | `GeminiProvider` | `https://generativelanguage.googleapis.com` (`/v1beta/models/{model}:generateContent`, `/v1beta/models`) | `x-goog-api-key` HTTP header (never query string) | `generationConfig.responseMimeType: "application/json"` + `responseJsonSchema` | `inlineData` (`mimeType`, base64 `data`, `<= 2 MB`) on vision-capable models (`gemini-2.5-flash`, `gemini-2.5-pro`) |

### Important Provider Caveats
- **Semantic Signals Only (Phase 5):** All three adapters emit `FileSemanticSignal` only (`ShortDescription`, `DetectedCategory`, `TopicLabels <= 5`, `Confidence`, `IsAbstained`, `AbstentionReason`) validated by `SemanticSignalValidator`. They cannot emit destination paths, moves, renames, or file tools.
- **No Automatic Fallback:** If local Ollama fails, the app **never** silently falls back to a cloud provider.
- **No Background Traffic:** Startup, opening Settings, and selecting a cloud provider make **zero** network requests. `Verify Key` and cloud analysis run only on explicit user action.
- **Response & Payload Caps:** Responses are capped at `256 KB`; vision image payloads are capped at `2 MB`; requests timeout after `45s` (`10s` for credential verification) with cooperative cancellation.

---

## 2. Windows DPAPI Secret Storage & Profile Portability

- **Storage Mechanism:** `DpapiSecretStore` encrypts API keys using `System.Security.Cryptography.ProtectedData` with `DataProtectionScope.CurrentUser` into `%LocalAppData%\AIFileOrganizer\secrets.dpapi`, applying current-user-only NTFS ACLs where supported.
- **Log & Exception Hygiene:** Plaintext keys are cleared from `SettingsViewModel.PendingApiKeyInput` immediately on save and are never written to SQLite, JSON settings, exception messages, or logs.
- **Backup & Profile Portability Limitation:** Because keys are encrypted with **Windows DPAPI (`CurrentUser`)**, `secrets.dpapi` is bound to your Windows user account on this specific PC. Copying `secrets.dpapi` to another PC or Windows user account will fail decryption cleanly (`Corrupted` status) and require re-entering your API keys.

---

## 3. Pre-Send Disclosure & Consent Rules

Before any cloud batch can dispatch through `RoutedFileAnalysisService`:
1. **Local-Only Mode must be explicitly turned OFF** in Settings.
2. **Pre-Send Disclosure (`CloudDisclosureDialog`)** displays:
   - Selected provider, model, and official HTTPS endpoint
   - Item count and explicit guarantee that excluded files (`ExcludedFilesCount`) are omitted
   - File families and metadata fields (`leafFileName`, `extension`, `sizeBytes`, `modifiedUtc`, safe structural tags—no full local paths, no GPS)
   - Explicit distinction between **Metadata-only**, **Bounded Text Excerpts**, and **Opt-In Images**
   - Collapsed-by-default bounded sample preview
3. **Fresh Consent Fingerprint:** Confirming issues a `CloudBatchConsentToken` bound to a SHA-256 `ScopeFingerprint` of `(providerId, modelId, itemCount, fileFamilies, includesText, includesImages)`. Any change to provider, model, families, text scope, or vision opt-in invalidates prior consent and requires fresh confirmation.
4. **Separate Vision Confirmation:** Sending image bytes requires both the Settings vision toggle AND checking the separate image-upload confirmation checkbox in the disclosure dialog.
