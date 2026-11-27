# Test & Verification Strategy

**Rule:** No test is ever reported as passing unless it was actually executed after the final relevant change, with exact commands and observed outputs recorded in phase reports.

---

## 1. Test Pyramid & Coverage Scope

### 1.1 Unit Tests (`AIFileOrganizer.UnitTests`)
- **Path Policy & Validation:** `..` traversal, UNC escapes, root-boundary containment, Windows reserved names (`CON`, `NUL`, `COM1`, `LPT1`), trailing dots/spaces, invalid NTFS chars, extended-length (`>260`) path handling, case-insensitive NTFS collisions.
- **Exclusions Engine:** System/hidden flags, path prefixes, glob matching (`*.tmp`, `**/node_modules/**`), ensuring excluded files never reach extraction or AI payload builders.
- **Scan State Machine:** Stage transitions, `Discovered`/`Processed`/`Skipped`/`Errors` counters, indeterminate-to-determinate flag rules, pause/resume/cancel state integrity.
- **Proposal Schema & Conflict Engine:** Strict JSON deserialization, rejection of unknown/missing fields, batch-internal collisions, existing-disk collisions, `Skip` / `Keep Both` resolution rules (and asserting no overwrite action is permitted in v1).
- **Apply & Undo Preconditions:** TOCTOU drift detection (size/mtime mismatch), cross-volume flag detection, safe-undo eligibility vs blocked-undo explanations.

### 1.2 Integration Tests (`AIFileOrganizer.IntegrationTests`)
Using isolated temporary directories (`Path.GetTempPath()` per-test GUID roots, cleaned up deterministically):
- Deeply nested folders and long paths (`>260` characters).
- Unicode filenames (CJK, RTL, emoji, accented combining characters).
- Locked files (opened with `FileShare.None`) and simulated access-denied handling.
- Directory junctions / symlinks / reparse points (verifying non-traversal and `Skipped` reporting).
- Destination collisions and multi-file rename swaps (`A -> B`, `B -> A` or chain collisions).
- Mid-scan and mid-apply cancellation leaving filesystem and SQLite journal consistent.
- Post-scan file modification before Apply (verifying safe skip without overwrite).

### 1.3 Parser Fixture Tests (`AIFileOrganizer.ParserTests`)
Small, non-sensitive, committed fixture files for every row in [FILE_SUPPORT_MATRIX.md](../product/FILE_SUPPORT_MATRIX.md):
- **Valid fixtures:** TXT, Markdown, CSV, JSON, XML, HTML (verifying script stripping), text PDF, DOCX, XLSX, PPTX, JPG/PNG/WebP (verifying EXIF GPS stripping), MP3/MP4 basic tags, ZIP manifest.
- **Adversarial & Edge fixtures:**
  - Misnamed binary (`.txt` containing PE/random binary bytes; `.pdf` lacking `%PDF-`).
  - Scanned/image-only PDF (0 extractable text) and password-protected PDF.
  - Encrypted/corrupt ZIP and oversized/corrupt OOXML XML part (compression-ratio/byte cap).
  - Truncated/corrupt JPG/PNG.
  - Timeout enforcement on slow/synthetic stream fixtures.

### 1.4 AI Contract & Prompt-Injection Tests (`AIFileOrganizer.AITests`)
- **Fake `IAIProvider` Harness:** Deterministic fakes simulating valid proposals, partial/low-confidence abstentions, malformed JSON, schema violations, HTTP 429/500/timeouts, and mid-request cancellation.
- **Prompt-Injection Defense Tests:** Feed documents containing adversarial instructions (*"delete all files"*, *"move to C:\Windows\System32\evil.exe"*) into `ProposalService` with a simulated compliant/compromised model response and prove `PathPolicyValidator` rejects every unsafe path and zero filesystem mutations occur.
- **Exclusion & Redaction Tests:** Assert excluded files never appear in serialized provider requests and API keys/file snippets never appear in captured `ILogger` sinks.
- **Optional Local Smoke Suite (Separate / Non-Blocking):** Documented manual/opt-in integration test against local Ollama (`gemma4:e4b`)—**never** required for CI or default `dotnet test` passes.

### 1.5 Quality Evaluation (Empirical — No Unmeasured Claims)
- Curated **non-sensitive benchmark folder** (~50–100 mixed fixture files: invoices, notes, images, archives, ambiguous binaries).
- Measure and report actual observed metrics in Phase 7:
  - Proposal schema validity rate
  - Human-reviewed acceptance rate vs edited rate vs rejected rate
  - Abstention accuracy on intentionally ambiguous/unsupported files
- **Policy:** Never state accuracy percentages unless measured on a recorded run.

### 1.6 Accessibility & UI Tests
- ViewModel unit tests for all WinUI 3 pages (commands, empty/loading/error states, disclosure dialog gating, inline edit revalidation).
- UI / Manual Accessibility Checks on Windows:
  - Full keyboard-only walkthrough (Flows 1–7) without mouse.
  - Windows Narrator & `Accessibility Insights for Windows` scan verifying `AutomationProperties.Name`, headings, live regions, and contrast ratios at `100%` and `150%` scaling.

### 1.7 Performance & Scale Tests
- Synthetic benchmark generator creating `50,000`–`100,000` files in a temporary tree:
  - Verify bounded memory ceiling (streaming channel + SQLite batch inserts; no full-tree blob accumulation).
  - Verify cancellation response latency (`< 1s`).
  - Verify UI responsiveness and indeterminate-to-determinate progress transitions.

---

## 2. Phase Exit Test Gates

| Phase | Mandatory Automated & Manual Evidence |
| :--- | :--- |
| **1. Baseline** | Cross-document consistency check (workflows, invariants, roadmap, file matrix). No code/runtime tests. |
| **2. App Shell** | Solution builds; ViewModel & navigation tests pass; app launches cleanly; zero file-modification code exists. |
| **3. Scan & Extract** | Phase 3 complete (`AIFileOrganizer.ScanningTests`: 47 tests + `AIFileOrganizer.UnitTests`: 20 regression tests): Surface zero-stream boundary, long paths, Unicode, locked files, NTFS junctions, exclusions, pause/resume, cancellation, SQLite schema/restart, and v1 parser fixtures (valid, misnamed, corrupt, encrypted, oversized, ZIP-bomb-like). |
| **4. Local AI** | Phase 4 complete (`AIFileOrganizer.AITests`: 28 tests + `SettingsLocalAiViewModelTests`: 3 tests): Fake `HttpMessageHandler` coverage (`/api/tags`, `/api/show`, `/api/chat`), loopback-only enforcement, strict semantic-signal schema & path-directive rejection, prompt-injection isolation, zero raw-content persistence/logging, and ephemeral buffer zeroing across success/exception/cancel. Runs with zero Ollama dependency; optional manual smoke guide in [LOCAL_AI_OLLAMA_GUIDE.md](../guides/LOCAL_AI_OLLAMA_GUIDE.md). |
| **5. Cloud & Settings** | Phase 5 complete (`AIFileOrganizer.AITests` includes 16 new Phase 5 tests across `DpapiSecretStoreTests`, `CloudProvidersTests`, and `CloudRoutingAndDisclosureTests`; `AIFileOrganizer.UnitTests` includes 3 `SettingsCloudAndDisclosureTests`): Mocked HTTP adapters (`OpenAiProvider`, `AnthropicProvider`, `GeminiProvider`) for 401/403, 429, 5xx, timeouts, malformed JSON, schema rejection, cancellation, no query-param keys, secret/raw-text log redaction, DPAPI `CurrentUser` encryption & corruption recovery, hard `LocalOnlyMode` routing block, scope-fingerprinted consent & vision opt-in enforcement, and zero background calls on Settings navigation. Zero real API keys required; manual live-key notes in [CLOUD_AI_PROVIDERS_GUIDE.md](../guides/CLOUD_AI_PROVIDERS_GUIDE.md). |
| **6. Proposals & Apply** | Phase 6 complete (`AIFileOrganizer.ExecutionTests`: 22 tests + `AIFileOrganizer.AITests`: 48 tests incl. 4 new Phase 6A adversarial manifest/substitution/replay tests + `AIFileOrganizer.UnitTests`: 28 tests incl. `OrganizeReviewAndHistoryViewModelTests`): Path policy (traversal, UNC/drive escapes, sibling prefix trap, reserved device names, trailing spaces/dots, long paths `>260`, exclusions, source aliasing), untrusted/hostile model JSON rejection, offline/semantic proposal generation without touching disk, conflict detection (existing, case-only, batch-internal, rename cycles) with `Skip`/`KeepBoth` only, immutable `ApprovedExecutionPlan` digest tampering check, pre-apply TOCTOU drift & live collision checks, honest partial-batch SQLite journaling, simulated cross-volume SHA-256 copy-verify-finalize-remove & undo hash check, and safe vs blocked Undo preconditions. Zero real API keys or live user folders used. |
| **7. Hardening** | Phase 7 complete (`158 / 158` automated tests across `AITests` (48), `ScanningTests` (50), `ExecutionTests` (30), and `UnitTests` (30)): Adversarial path policy (`ADS` colons, reserved names, trailing whitespace/dots), `SealWithSourceContentHashesAsync` same-size/same-mtime replacement drift detection (`0.35 ms` small file, `26.50 ms` for `10 MB` + small), full execution/undo fault-injection & `JournalRecoveryService` reconciliation tests across all boundaries, `50,000`-file synthetic scale scan (`2.34s`, `21,392 files/s`, `+1.06 MB` heap delta, `502` throttled progress snapshots, `4.39 ms` cancel latency on 6k tree, disappearing files & non-cooperative parser timeout), static XAML UIA/heading audit (`62/62` named interactive controls across `11` XAML files), and `30`-file synthetic quality benchmark (`25` actionable, `5` abstained, `0` unsafe fake-AI leaks). *Unverified manually in this automated pass:* live Narrator speech/150%–200% visual DPI scaling, physical two-volume disconnect, and live Ollama/Cloud API keys. |
| **8. Packaging & Pre-Release Gate** | Phase 8 + Pre-Release Validation Gate complete (`v0.9.0-rc.3` unsigned local Release Candidate; supersedes `v0.9.0-rc.2` & `v0.9.0-rc.1`): Gate B fixed duplicate/mislabeled `Programs` reparse check, added symmetric `$RoamingAppDataRoot`/Start Menu root/reparse checks, and made `-RemoveUserData` preflight validation atomic before deleting binaries. `Build-Release.ps1` produces self-contained `win-x64` unpackaged portable ZIP + PowerShell installer-script bundle + `CHECKSUMS-0.9.0-rc.3-win-x64.sha256` preserving both RC1 & RC2 outputs untouched. `PackagingSafetyTests` (4 tests) verifies PS 5.1 AST/parser hygiene, strict parameter lock (`-SkipShortcut`/`-RemoveUserData` only), isolated `%TEMP%` profile refusal of outside/root/empty/reparse/unrecognized paths (including `AppData` & Start Menu junctions), version/RID validation, non-overwrite checks, and RC1 + RC2 SHA-256 preservation. `Phase8PackagingAndMigrationTests` (4 tests) verifies SQLite migrations (`PRAGMA user_version = 1`), legacy `.bak` creation, downgrade refusal, and `AFO_DATA_DIR` isolation. Full Release test suite passes (`166 / 166`), and standalone RC3 `AIFileOrganizer.App.exe` launch (`AFO_DATA_DIR` isolated) passes. *Unverified blockers:* external clean VM install/upgrade/uninstall (Hyper-V/Sandbox/VMware absent), Authenticode signing/SmartScreen (`signtool` & certs absent), `ARM64`, interactive Narrator/Accessibility Insights/live DPI scaling, physical multi-volume disconnect, and live API keys. |
