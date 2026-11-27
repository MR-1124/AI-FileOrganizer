# System Architecture: AI File Organizer

**Architecture Style:** Modular Desktop Application (MVVM + Clean Service Boundaries + Dependency Injection)  
**Primary Principle:** Separation of **Observation** (Scanning/Extraction), **Advice** (AI Providers), **Validation & Staging** (Proposal Engine), and **Execution** (Approved File Operations + SQLite Journal).

---

## 1. High-Level Solution Topology

To keep business logic testable without a live UI thread and prevent AI or UI layers from touching the filesystem directly, the future solution is organized into decoupled projects/assemblies:

```
+-------------------------------------------------------------------+
|                     AIFileOrganizer.App (WinUI 3)                 |
|  Views (XAML), Navigation, Accessibility, ViewModels (MVVM)       |
+---------------------------------+---------------------------------+
                                  | DI + IProgress<T> + Commands
        +-------------------------+-------------------------+
        v                         v                         v
+---------------+       +-------------------+     +-----------------+
| Core / Domain |       |  Scanning &       |     |  AI Providers   |
| Models, Policy|       |  Extraction       |     |  IAIProvider    |
| PathValidator |       |  FileScanner      |     |  OllamaAdapter  |
| Schemas       |       |  ParserRegistry   |     |  CloudAdapters  |
+-------+-------+       +---------+---------+     +--------+--------+
        ^                         |                        |
        |                         v                        v
+-------+-------------------------+------------------------+--------+
|                  Orchestration & Persistence                      |
|  ScanSessionService | ProposalService | FileExecutionService      |
|  SqliteSessionStore | OperationJournal | SecretVaultService       |
+-------------------------------------------------------------------+
```

### Component Responsibilities
1. **`AIFileOrganizer.Core`**: Immutable domain models (`ScanMode`, `DeepScanFamilyOption`, `ExclusionRule`, `DriveOption`, `TargetValidationResult`, `ScanConfiguration`), read-only directory metadata validation (`IDirectoryMetadataService`), and future `PathPolicyValidator`, JSON proposal schemas, and safety invariants. Zero UI or network dependencies.
2. **`AIFileOrganizer.ViewModels`**: Framework-independent MVVM ViewModels (`ShellViewModel`, `ScanSetupViewModel`, `SettingsViewModel`) using `CommunityToolkit.Mvvm`, testable headlessly on `net10.0` without a running UI thread.
3. **`AIFileOrganizer.Scanning`** *(Phase 3 Implemented)*: Iterative bounded `Channel<T>` directory enumerator (`BoundedFileScanner`), `ExclusionMatcher` (segment/path/glob/attribute + mandatory reparse-point skip), cooperative in-session `ScanPauseController`, `ParserRegistry` with `<= 4 KB` header sniffing and `BoundedCancellationStream`, `TextSanitizer`, and v1 format extractors (`PlainTextParser`, `PdfDocumentParser`, `OoxmlDocumentParser`, `RasterImageMetadataParser`, `MediaMetadataParser`, `ZipManifestParser`).
4. **`AIFileOrganizer.AI`** *(Phases 4–6 Implemented)*: `IAIProvider` abstraction, `ProviderCapabilities`, typed `AIProviderErrorKind` errors, path-free `FileAnalysisRequest`, semantic-only `FileSemanticSignal` schema (`SemanticSignalValidator`), manifest-bound `CloudBatchManifest` / `CloudDisclosureSummary` / `CloudBatchConsentToken` with `RoutedFileAnalysisService` single-use entry enforcement, plus advisory `ProposalGenerationService` + `ProposalAiResponseValidator` (zero filesystem mutations).
5. **`AIFileOrganizer.Execution`** *(Phase 6 Implemented)*: Isolated execution assembly depending only on `AIFileOrganizer.Core`. Implements `FileExecutionService`, `WindowsFileTransferEngine`, and `UndoService`. Only this module performs moves/renames inside approved user scope, requiring SHA-256 `ApprovedExecutionPlan` digest verification, pre-op TOCTOU drift/collision checks, unconditional no-overwrite, verified cross-volume copy+SHA-256+promote+remove, and safe-only undo.
6. **`AIFileOrganizer.Persistence`** *(Phases 3, 5 & 6 Implemented)*: Parameterized SQLite WAL store (`SqliteScanSessionStore` for `scan_sessions`/`scanned_items`, plus `SqliteOrganizationStore` for `organization_plans`, `organization_proposals`, and `operation_journal` intent/outcome/undo audit rows — zero raw file text or secrets); plus `DpapiSecretStore : ISecretStore`.
7. **`AIFileOrganizer.App` (WinUI 3)**: Shell, `ArchivistTokens.xaml`, `ScanSetupPage`, `OrganizePage`, `ReviewPage` (split-pane inspector & live edit validation), `ApplyConfirmationDialog`, `HistoryPage`, `SettingsPage`, `CloudDisclosureDialog`, and `WorkbenchStateService` orchestration.

---

## 2. End-to-End Data Flow

```
[User Selects Root + Exclusions + Surface/Deep Mode]
                         |
                         v
[1. Scanner (Channel<FileEntry>)] --(Surface)--> [SQLite Inventory (Metadata only)]
                         |
                   (Deep Scan, opt-in families)
                         v
[2. Bounded ParserRegistry (SemaphoreSlim)] --> [In-Memory / Ephemeral Extraction]
                         |
                         v
[3. User Enters Instruction + Provider Check (Local-Only or Cloud Disclosure)]
                         |
                         v
[4. ProposalService -> IAIProvider (Structured JSON Schema)]
                         |
                         v
[5. Deterministic PathPolicyValidator + ConflictDetector] --> [Staged Proposals]
                         |
                         v
[6. User Reviews / Edits / Rejects / Selects -> Explicit Approval Dialog]
                         |
                         v
[7. FileExecutionService: Revalidate Source & Dest -> Move/Rename -> SQLite Journal]
                         |
                         v
[8. Results View + Safe Undo Evaluation]
```

**Critical Boundary:** Steps 1–6 never write to user directories. Step 7 executes only on the exact `Guid` list of proposals explicitly approved by the user after passing pre-apply revalidation.

---

## 3. AI Provider & Capability Model

- **Phase 4 Local AI Contracts (`AIFileOrganizer.AI`):**
  - `IAIProvider` exposes `CheckHealthAsync`, `ListModelsAsync`, `GetCapabilitiesAsync`, and `AnalyzeFileAsync(FileAnalysisRequest, CancellationToken)`.
  - `FileAnalysisRequest` carries minimal path-free metadata (`LeafFileName`, `Extension`, `SizeBytes`, `ModifiedUtc`, `SafeMetadata`), bounded `EphemeralTextExcerpt`, and optional `EphemeralImageBytes` (only when `AllowVision == true` and `/api/show` advertises `"vision"`).
  - Phase 4 outputs **`FileSemanticSignal`** only (`ShortDescription`, `DetectedCategory`, `TopicLabels <= 5`, `Confidence`, `IsAbstained`, `AbstentionReason`), validated strictly by `SemanticSignalValidator` — **zero destination paths or file action fields exist**.
  - `OllamaLocalProvider` connects strictly to loopback endpoints (`localhost`, `127.0.0.1`, `::1`; redirects disabled), supports `/api/tags`, `/api/show`, and `/api/chat` (`stream: false`, `format` JSON Schema, `temperature: 0`, base64 `images`), and never auto-pulls models.
- **Phase 5 Cloud Providers & Routing (`AIFileOrganizer.AI`):**
  - `OpenAiProvider` (`https://api.openai.com/v1/chat/completions`, strict `response_format` `json_schema`), `AnthropicProvider` (`https://api.anthropic.com/v1/messages`, `output_config.format` `json_schema`), and `GeminiProvider` (`https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent` with `x-goog-api-key` header and `responseJsonSchema`) implement `IAIProvider` over fixed official HTTPS endpoints (`AllowAutoRedirect = false`) and produce the same `FileSemanticSignal` contract.
  - `RoutedFileAnalysisService` enforces `AnalysisRoutingPolicy`: `IsLocalOnlyMode == true` (the default) hard-blocks cloud calls (`CloudBlockedByLocalOnly`) with zero cloud fallback on local failure; cloud dispatch requires an immutable `CloudBatchManifest` (SHA-256 `ManifestDigest` over ordered entries, privacy-preserving `ItemIdentityHash`, and per-item payload permissions), matching `CloudDisclosureSummary` and `CloudBatchConsentToken`, and single-use entry reservation preventing replay, reordering, item substitution, or extra metadata fields.
- **Phase 6–7 Proposal & Hardening (`AIFileOrganizer.AI` + `AIFileOrganizer.Core`):**
  - `ProposalGenerationService` generates staged `OrganizationPlanRecord` snapshots from scan inventory, safe semantic tags, and user instructions (offline deterministic planning or untrusted JSON parsed strictly by `ProposalAiResponseValidator`).
  - `ProposalPathPolicyValidator` and `ConflictAnalysisService` validate containment, exclusion predicates (`ExclusionRuleEvaluator`), Windows NTFS rules (including Alternate Data Streams `:` rejection before Windows path normalization), existing/case-only/batch collisions, and rename cycles without creating directories or touching user files.
  - `ApprovalPlanBuilder` binds explicit user confirmation to a SHA-256 `ApprovedExecutionPlan.PlanDigest` and strengthens actionable sources (`<= 128 MB` cap) via `SealWithSourceContentHashesAsync` before confirmation (disclosing size/timestamp-only status for oversized/unhashed files; Surface Scan itself remains zero-content-read). Any selection, edit, conflict resolution, or stale-plan change invalidates confirmation immediately.
- **Future Local Runtimes (Windows ML):**
  - A `WindowsMlProvider` can implement `IAIProvider` later via `Microsoft.Windows.AI.MachineLearning` (ONNX Runtime).
  - Because Windows ML requires compatible ONNX-converted weights and supported hardware Execution Providers (CPU/GPU/NPU), model compatibility must be verified via an explicit capability probe before enabling any model on Windows ML.

---

## 4. Persistence Boundaries & Secret Storage

### 4.1 SQLite Database (`%LocalAppData%\AIFileOrganizer\organizer.db` — Phase 3/4 Active Schema)
- **Implemented in Phase 3 (`SqliteScanSessionStore`, WAL mode, `PRAGMA foreign_keys=ON`):**
  - `scan_sessions`: `session_id` (PK), `root_path`, `scan_mode`, `exclusions_json`, `enabled_families_json`, `status`, `stage`, `discovered_count`, `processed_count`, `skipped_count`, `error_count`, `started_utc`, `completed_utc`, `error_message`.
  - `scanned_items`: `item_id` (PK), `session_id` (FK → `scan_sessions` `ON DELETE CASCADE`), `relative_path`, `canonical_path`, `file_name`, `extension`, `size_bytes`, `created_utc`, `modified_utc`, `attributes`, `is_reparse_point`, `detected_family`, `extraction_status`, `metadata_json`, `status_reason`, with `UNIQUE(session_id, relative_path)` and `IX_scanned_items_session_id`.
- **Phase 4/5 Ephemeral Handoff & Persisted Signals:**
  - `ParserRegistry.InspectAsync` wraps extracted text and optional bounded (`<= 2 MB`) raster image bytes in a scoped `EphemeralExtractionHandoff` passed to `IEphemeralExtractionConsumer` (`EphemeralScanAnalysisBridge` → `RoutedFileAnalysisService`).
  - `EphemeralExtractionHandoff.Dispose()` and `EphemeralAnalysisInput.Dispose()` clear text references and call `CryptographicOperations.ZeroMemory` on any owned image byte buffer in `finally` across success, exception, timeout, and cancellation.
  - Only when the user explicitly enables AI analysis in Settings (local or explicitly consented cloud) are bounded semantic classification tags (`ai_status`, `ai_category`, `ai_topics`, `ai_confidence`, `ai_abstained`) recorded inside `scanned_items.metadata_json` (guarded against raw `text`/`image` keys).
- **Implemented in Phase 6 (`SqliteOrganizationStore`, shared WAL DB):**
  - `organization_plans` & `organization_proposals`: staged proposal rationales, evidence summaries, validation/conflict/selection states, `SourceDriftFingerprint`, and stale flags (never raw extracted text or secrets).
  - `operation_journal`: `journal_id`, `approval_id`, `plan_id`, `proposal_id`, `source_canonical_path`, `intended_destination_path`, `actual_destination_path`, `action`, `conflict_resolution`, `state` (`IntentPending`, `Succeeded`, `SkippedDrift`, `SkippedConflict`, `SkippedInvalid`, `Failed`, `Undone`, `UndoFailed`), `expected_source_snapshot_json`, `destination_snapshot_json`, `content_sha256`, `is_cross_volume`, timestamps.
- **NOT Persisted by Default:**
  - **Full extracted file text, image bytes, or GPS coordinates** are never persisted in SQLite (`EphemeralText` and image buffers are cleared immediately after the per-item analysis step, and never queued for cloud upload).
  - **API Keys / Credentials** are never stored in SQLite, `appsettings.json`, or logs.

### 4.2 Secret Storage
- Because the application uses **Unpackaged** Win32 deployment (`WindowsPackageType=None`) to support direct user-selected folder and drive access without MSIX restricted-capability friction, `ISecretStore` (`DpapiSecretStore`) uses **Windows DPAPI (`System.Security.Cryptography.ProtectedData` scoped to `CurrentUser` + app entropy)** stored in a user-only NTFS-ACL vault file (`%LocalAppData%\AIFileOrganizer\secrets.dpapi`)—never plaintext.
- `CurrentUser` DPAPI secrets are bound to the signed-in Windows user account on this machine and are non-portable across machines/accounts. If a future packaged MSIX channel is added, `ISecretStore` can swap in `Windows.Security.Credentials.PasswordVault` behind the same interface.

---

## 5. Concurrency, Cancellation & Large-Scan Behavior

Designed to handle `50,000–250,000+` files without UI freezes or unbounded memory growth:

1. **Bounded Pipeline (`System.Threading.Channels`):**
   - **Producer (Enumerator):** Iterates subdirectories with an explicit stack (`EnumerationOptions` with `IgnoreInaccessible = false, RecurseSubdirectories = false, AttributesToSkip = 0`), handling per-directory access errors safely, skipping reparse points and excluded paths before entry, and streaming candidates into a bounded `Channel<EnumeratedFileCandidate>(capacity: 2048)` with `BoundedChannelFullMode.Wait`.
   - **Consumers (Metadata / Extraction Workers):** Controlled concurrency (`Math.Clamp(Environment.ProcessorCount / 2, 1, 4)` by default, up to `8` configurable) drains the channel and forwards `ScannedFileRecord` rows to a persistence consumer batching `200` rows per SQLite transaction.
2. **Pause / Resume / Cancel:**
   - Cooperative `CancellationToken` cancels directory enumeration, stream reads (`BoundedCancellationStream`), and parser timeouts; final `Cancelled` status and counts are flushed to SQLite.
   - `ScanPauseController` provides **in-session live pause/resume** between queued items without dropping or duplicating items (`UNIQUE(session_id, relative_path)`). Cross-process/after-restart resume of a killed scan is explicitly out of scope in Phase 3.
3. **Progress Reporting:**
   - Workers update atomic `Interlocked` counters (`Discovered`, `Processed`, `Skipped`, `Errors`) and emit throttled `IProgress<ScanProgressSnapshot>` snapshots (every `100 ms` or `100` items, plus stage transitions).
   - While enumeration is active (`Stage == Enumerating`), `IsTotalKnown = false` indicates indeterminate progress with no fabricated ETA; once enumeration completes (`Stage == Inspecting` / `Completed`), `IsTotalKnown = true` switches to exact `Processed / Discovered`.

---

## 6. File Operation Validation, Collisions, Journaling & Undo

### 6.1 Deterministic Path Validation (`ProposalPathPolicyValidator` & `ConflictAnalysisService`)
Before any proposal is staged—and again on every inline edit and before apply—application code enforces:
- Canonicalize via `Path.GetFullPath` and verify target stays within the approved destination root (reject `..` traversal, UNC redirection, sibling prefix traps, or drive-letter escape).
- Validate raw path segments before Windows path normalization to reject reserved device names (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9`, with or without extensions), leading/trailing whitespace, trailing dots/spaces, and invalid NTFS characters.
- Enforce segment limit (`<= 255` chars) and path length (`<= 260` chars by default -> `PathTooLong`), exclusion containment (`ExclusionRuleEvaluator`), and source/destination aliasing (`AliasedToSource`).
- Detect existing disk files, case-insensitive NTFS collisions (`StringComparer.OrdinalIgnoreCase`), batch-internal duplicates, and rename cycles (`ConflictAnalysisService`), offering ONLY `Skip` or `Keep Both` auto-suffixing (never overwrite).

### 6.2 Safe Apply & Recovery Sequence (`FileExecutionService`, `WindowsFileTransferEngine` & `JournalRecoveryService`)
1. **Seal & Verify Immutable Snapshot (`SealWithSourceContentHashesAsync` + `VerifyDigest`):** Immediately prior to confirmation, bounded SHA-256 source digests (`<= 128 MB`) seal the `ApprovedExecutionPlan.PlanDigest`; execution rejects tampered or stale snapshots.
2. **Write Journal Intent (`IntentPending`)** in `SqliteOrganizationStore` before touching disk.
3. **Pre-Apply Revalidation (TOCTOU):**
   - Source exists, sits under approved scan root, passes exclusions, is not a reparse point, and matches `SourceDriftFingerprint` (`SizeBytes`, `ModifiedUtc`, plus live `SHA-256` verification whenever sealed); otherwise log `SkippedDrift`.
   - Revalidate destination path policy and live case-insensitive collision state; **overwrite is unconditionally refused**.
4. **Execute Non-Overwriting Move/Rename:**
   - Same-volume: `File.Move(source, dest, overwrite: false)`.
   - Cross-volume: check volume readiness and free space, copy to destination temp staging file (`.afo-stage-*.part`), flush to disk, independently verify byte length and SHA-256 digest before promoting non-destructively to destination (`overwrite: false`), then remove source ONLY after verified promotion.
5. **Update Journal (`Succeeded` / `Failed` / `Skipped*`)** with actual destination path, `DestinationSnapshot`, and `ContentSha256`.
6. **Crash / Interruption Reconciliation (`JournalRecoveryService`):** Reconciles stale `IntentPending` entries to `InterruptedRecovered` / `Failed` without blindly retrying moves or overwriting targets, cleaning orphaned `.afo-stage-*.part` files only when the original source is confirmed intact.

### 6.3 Undo Semantics & Honest Limitations (`UndoService`)
Undo is offered **only when safe**:
- **Eligible:** Journal entry status is `Succeeded`, destination file still exists cleanly matching `DestinationSnapshot` (plus `ContentSha256` verification for cross-volume moves), original source path is vacant (case-insensitive check), and source volume is ready/has space.
- **Not Safely Reversible (Undo disabled with explicit reason):**
  - Destination file was edited, moved, corrupted, or deleted externally after apply.
  - Original source path is now occupied (never overwrites).
  - Cross-volume move where original volume is unavailable or lacks free space.

---

## 7. Extensibility Points (No Core Rewrites)

- **New File Parsers:** Register a new `IFileContentParser` in DI; `ParserRegistry` automatically routes matching magic bytes and hint extensions.
- **New AI Providers:** Register a new `IAIProvider` in DI (e.g., Windows ML, Azure OpenAI, local llama.cpp server); Settings & Organize screens discover capabilities dynamically from `ProviderCapabilities`.
- **New Proposal Rules / Heuristics:** Deterministic rule engines (e.g., date/extension templates) implement `IProposalGenerator` alongside AI-backed generators, allowing seamless offline fallback without any AI model.
