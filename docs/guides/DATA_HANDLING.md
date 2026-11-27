# Data Handling Reference (Technical Architecture Summary)

> [!NOTE]
> This technical reference summarizes observed behavior from source inspection of **AI File Organizer `v0.9.0-rc.3`**. It is **not** legal advice and is **not** a substitute for a formal privacy policy or legal review.
> In particular: when **Local-Only Mode** is turned off and you explicitly approve a cloud batch, selected metadata, optional bounded excerpts, or `<= 2 MB` image bytes **are transmitted** to your chosen cloud provider.

---

## 1. Local-Only Mode (Default Posture)

By default (`AnalysisRoutingPolicy.DefaultLocalOnly`, `LocalOnlyMode = true`):
- **Hard cloud block:** `RoutedFileAnalysisService` blocks every cloud provider (`OpenAI`, `Anthropic`, `Google Gemini`) before any HTTP call or token lookup.
- **No external transmission:** Folder/drive scanning, metadata extraction, rule-based organization proposals, SHA-256 pre-approval sealing, execution, and undo stay entirely on the local device.
- **Optional local Ollama:** If configured, `OllamaLocalProvider` defaults to loopback (`http://localhost:11434`); non-loopback endpoints are rejected unless explicitly validated via HTTPS warning checks (`LoopbackEndpointValidator`). Zero LLM model weights are bundled with the app.

---

## 2. Opt-In Cloud AI Disclosure & Transmitted Data

Cloud analysis is disabled by default. To trigger any cloud request, a user must explicitly disable `LocalOnlyMode`, select a cloud provider and model, save a provider API key, and approve a single-use batch disclosure in `CloudDisclosureDialog` (`CloudBatchConsentToken` bound to an immutable `CloudBatchManifest` digest and ordinal sequence).

When explicitly approved for a batch, the following data leaves the device to the selected provider API:
- **Always included per item (`CloudBatchManifest.BaseMetadataFields` / `FileAnalysisRequest`):**
  - Leaf filename (`LeafFileName`), extension, byte size (`SizeBytes`), last-modified timestamp (`ModifiedUtc`), and detected file family (`DetectedFamily`).
  - Optional safe extracted metadata keys (`SafeMetadata` — for example document properties or image dimensions; EXIF GPS coordinates are stripped by `RasterImageMetadataParser`).
- **Conditionally included only if disclosed and enabled:**
  - Bounded extracted text excerpt (`EphemeralTextExcerpt`) from Deep Scan.
  - Raster image bytes (`<= 2 MB` cap) **only** when `AllowVision` is explicitly enabled both in settings and per-scan disclosure (`> 2 MB` images skip pixel upload and send metadata only).
- **Explicitly omitted:** Full local directory paths (for example `C:\Users\...\Folder\`) are never placed into `FileAnalysisRequest`; `CloudBatchManifestEntry` identifies items via privacy-preserving SHA-256 `ItemIdentityHash` values computed from leaf metadata.

---

## 3. Supported Cloud Providers & User Responsibility

`AIProviderCatalog` hardcodes three fixed official HTTPS origins (`AllowAutoRedirect = false`, zero arbitrary base-URL input alongside API keys):
1. **OpenAI** — `https://api.openai.com`
2. **Anthropic (Claude)** — `https://api.anthropic.com`
3. **Google Gemini** — `https://generativelanguage.googleapis.com`

Users provide their own API keys and provider accounts. **You are solely responsible for your provider account, API billing/quotas, data-retention settings, and compliance with the chosen provider's terms of service and privacy policy.** AI File Organizer does not proxy cloud requests through any developer-operated server.

---

## 4. Exclusions, Ephemeral Extraction & Logging Boundaries

- **Excluded paths:** Default exclusions (`DefaultConfigurationCatalog`: `$Recycle.Bin`, `System Volume Information`, `Windows`, `Program Files*`, `AppData`, hidden/system attributes, `.git`, `node_modules`, and mandatory `[Attribute: ReparsePoint]`) plus any user-added exclusion rules are evaluated before extraction (`ExclusionRuleEvaluator`) and never enter AI payloads or execution plans.
- **Ephemeral content:** Extracted document text and raster image bytes live only in memory inside `EphemeralExtractionHandoff` / `EphemeralAnalysisInput`, are cleared/zeroed (`CryptographicOperations.ZeroMemory`) in `finally` blocks immediately after inference, and are **never persisted** to SQLite, settings files, or disk queues.
- **Logs & redaction:** Diagnostic logging avoids raw document text, image bytes, API keys, and `Authorization` headers.

---

## 5. Local Storage, Credentials & Uninstall Behavior

Runtime application data is stored per-user under `%LocalAppData%\AIFileOrganizer` (overridable via `AFO_DATA_DIR` for isolated QA):
- `organizer.db` (+ `-wal` / `-shm` and `.pre-v*-*.bak` pre-migration backups) — SQLite WAL store for scan sessions, file inventory metadata, staged plans/proposals, and `operation_journal`. Contains **zero** API keys and **zero** raw extracted text/image bytes.
- `secrets.dpapi` — Windows DPAPI (`DataProtectionScope.CurrentUser` + application entropy) vault protected with a restricted per-user NTFS ACL holding optional cloud API keys. Bound to the signed-in Windows account on that PC (`secrets.dpapi` cannot be decrypted on a different account or machine).
- **Uninstall behavior (`Uninstall-AIFileOrganizer.ps1`):** Default uninstall removes only `%LocalAppData%\Programs\AIFileOrganizer`, the HKCU uninstall key, and the Start Menu shortcut while preserving `%LocalAppData%\AIFileOrganizer\`. User data is removed **only** when `-RemoveUserData` is explicitly passed and passes non-reparse path guards.

---

## 6. Telemetry & Analytics (Code Inspection)

Based on inspection of `src/`:
- **No usage analytics, telemetry, or crash-reporting SDKs** (such as Application Insights, Sentry, AppCenter, or third-party trackers) are present.
- **No automatic update checks** or background HTTP network calls run on startup or Settings navigation. External HTTP requests occur only when you initiate a local Ollama probe/analysis or explicitly confirm a cloud batch analysis.

---

## 7. Known Limits & Unverified Scenarios

- **Live provider transmissions:** Automated CI and local verification use mocked `HttpMessageHandler` adapters; live network calls with real OpenAI/Anthropic/Gemini keys or live Ollama model weights remain unverified in automated test runs.
- **External pre-release gates pending:** Clean Windows 11 VM install/upgrade/uninstall, interactive desktop accessibility/DPI checks, physical multi-volume disconnect tests, Authenticode code signing, and Windows SmartScreen checks remain `Not verified` (see [EXTERNAL_RELEASE_VALIDATION.md](EXTERNAL_RELEASE_VALIDATION.md)).
- **Size caps:** Files `> 128 MB` bypass pre-approval SHA-256 content hashing and rely on size, `ModifiedUtc`, and reparse checks before execution; images `> 2 MB` skip Vision pixel upload.
