# AI File Organizer

A native Windows desktop application (C# + WinUI 3 + Windows App SDK) that helps users inspect a cluttered folder or drive, describe how they want files organized, review every proposed move or rename with rationale and conflict checks, and explicitly approve changes before anything on disk is touched.

## Project Status

**Current Phase:** `v0.9.0-rc.4` Local Release Candidate *(Apache-2.0 Licensed Source/Docs + Bundled Legal Notices — Supersedes Pre-License `v0.9.0-rc.1`–`rc.3`; Unsigned Local Release Build; Stopped Before External Distribution)*  
**Repository contents:** Source code, tests, and documentation are intended for version control. Build outputs, local databases/credentials, and `artifacts/` release bundles are ignored; reproduce RC artifacts using the documented release build script. The local RC bundles are not included in the source repository.
**What Exists Today:**
- **Phase 2 Desktop Shell (`AIFileOrganizer.App`, `ViewModels`, `Core`):** Runnable WinUI 3 desktop shell (`Unpackaged`, `WindowsPackageType=None`) targeting `.NET 10 LTS` (`net10.0-windows10.0.26100.0`) with `Microsoft.WindowsAppSDK 2.7.0`, navigation shell, `Scan & Scope` setup/live-scan UI, and `Settings & Baseline` page.
- **Phase 3 Scanning & Persistence (`AIFileOrganizer.Scanning`, `AIFileOrganizer.Persistence`):** Bounded `Channel<T>` read-only scanner, shared `ExclusionRuleEvaluator`/`ExclusionMatcher`, mandatory reparse-point skip, versioned SQLite `scan_sessions`/`scanned_items` (`SqliteSchemaMigrator` with automatic pre-migration backups), `ParserRegistry`, and 6 bounded v1 parsers (`50,000` synthetic files scanned in `2.34s` / `+1.06 MB` managed heap delta in Phase 7 benchmark).
- **Phase 4 Local AI (`AIFileOrganizer.AI`):** Loopback-only `OllamaLocalProvider`, semantic-signal-only schema (`FileSemanticSignal`), `SemanticSignalValidator`, and scoped per-item ephemeral handoff (`EphemeralExtractionHandoff` zeroed immediately in `finally`).
- **Phase 5 & 6A Cloud AI, DPAPI & Manifest-Bound Disclosure (`AIFileOrganizer.AI`, `Persistence`, `ViewModels`, `App`):**
  - Opt-in fixed-origin cloud adapters for **OpenAI**, **Anthropic**, and **Google Gemini** behind `IAIProvider` (no arbitrary base URLs, zero background calls, zero automatic fallback from local to cloud).
  - Windows DPAPI (`CurrentUser` scope) credential store (`DpapiSecretStore : ISecretStore`) in `%LocalAppData%\AIFileOrganizer\secrets.dpapi`.
  - `Local-Only Mode` enabled by default and hard-blocked in `RoutedFileAnalysisService`; cloud runs bind `CloudBatchConsentToken` to an immutable `CloudBatchManifest` (ordered privacy-preserving `ItemIdentityHash` entries + permitted payload fields + single-use ordinal enforcement).
- **Phase 6 & 7 Proposals, Review, Hardened Apply, Crash Recovery & Safe Undo (`Core`, `AI`, `Execution`, `Persistence`, `ViewModels`, `App`):**
  - Advisory `ProposalGenerationService` & `ProposalAiResponseValidator` (read-only on disk), `ProposalPathPolicyValidator`, `ConflictAnalysisService` (`Skip` / `Keep Both` suffixing only — zero overwrite or delete), and SHA-256 `ApprovedExecutionPlan` (`ApprovalPlanBuilder`) strengthened pre-confirmation with bounded (`<= 128 MB`) SHA-256 source sealing.
  - Isolated `AIFileOrganizer.Execution` (`FileExecutionService`, `WindowsFileTransferEngine`, `JournalRecoveryService`, `UndoService`) enforcing pre-apply TOCTOU size/mtime/SHA-256 drift & collision revalidation, cross-volume copy+SHA-256+promote+remove, SQLite `operation_journal` crash recovery (`InterruptedRecovered`), and safe-only Undo.
  - Full WinUI 3 staging flow: `ScanSetupPage` → `OrganizePage` → `ReviewPage` (adaptive layout, keyboard navigation, `62/62` named interactive XAML controls) + `ApplyConfirmationDialog` → `HistoryPage`.
- **Phase 8 & Release Packaging (`packaging/`, `docs/guides/`):**
  - Self-contained unpackaged **`win-x64`** Release build (`SelfContained=true`, `WindowsAppSDKSelfContained=true` — bundles `.NET 10` + `WindowsAppSDK 2.7.0` with zero external runtime prerequisites), deliverable as a **portable ZIP** and a **PowerShell installer-script bundle** (not an `.exe` installer), bundling `LICENSE` (Apache-2.0) and `THIRD_PARTY_NOTICES.md` inside both formats, guarded by `PackagingGuards.ps1` (strict app-specific `%LocalAppData%` / `%AppData%` / Start Menu paths, reparse-point refusal, atomic `-RemoveUserData` preflight, non-overwriting versioned `CHECKSUMS-0.9.0-rc.4-win-x64.sha256`, preserving prior `rc.1`–`rc.3` artifacts).
- **Automated Tests:** `AIFileOrganizer.UnitTests` (38), `AIFileOrganizer.ScanningTests` (50), `AIFileOrganizer.AITests` (48), and `AIFileOrganizer.ExecutionTests` (30) — **166 / 166 passing** in Release mode with zero real API keys or Ollama required.

**Known Limits & Remaining Pre-Release Blockers:**
- Unsigned binaries (`v0.9.0-rc.4` is unsigned locally; Windows SmartScreen requires authentic Authenticode signing before external distribution).
- `win-x64` only (`ARM64` deferred); external clean Windows 11 VM install/upgrade/uninstall (no Hyper-V/Sandbox/VM available; live scripts never run against active HKCU), interactive Narrator / Accessibility Insights / `150%`–`200%` visual DPI checks, physical multi-volume disconnect, and live API/Ollama calls remain `Not verified`.

---

## Solution Structure

- `AIFileOrganizer.slnx` — Solution file (`Any CPU`, `x64`, `ARM64` configurations)
- `src/AIFileOrganizer.Core/` — Domain models & service contracts (`IScanSessionStore`, `IOrganizationStore`, `ISecretStore`, `IFileScannerService`, `IFileExecutionService`, `IUndoService`, `ProposalPathPolicyValidator`, `ConflictAnalysisService`, `ApprovalPlanBuilder`) (`net10.0`)
- `src/AIFileOrganizer.Execution/` — Isolated execution engine (`FileExecutionService`, `WindowsFileTransferEngine`, `UndoService`) — sole production component allowed to move/rename approved user files (`net10.0`)
- `src/AIFileOrganizer.Persistence/` — SQLite scan/proposal/journal stores (`SqliteScanSessionStore`, `SqliteOrganizationStore`) & Windows DPAPI (`CurrentUser`) `DpapiSecretStore` (`net10.0`)
- `src/AIFileOrganizer.Scanning/` — `BoundedFileScanner`, `ExclusionMatcher`, `ParserRegistry` (with ephemeral handoff), and v1 parsers (`net10.0`)
- `src/AIFileOrganizer.AI/` — `IAIProvider`, `OllamaLocalProvider`, `OpenAiProvider`, `AnthropicProvider`, `GeminiProvider`, `RoutedFileAnalysisService`, `CloudBatchManifest`/`CloudDisclosureSummary`, `ProposalGenerationService` (`net10.0`)
- `src/AIFileOrganizer.ViewModels/` — Testable MVVM ViewModels (`ShellViewModel`, `WorkbenchStateService`, `ScanSetupViewModel`, `OrganizeViewModel`, `ReviewViewModel`, `ApplyConfirmationViewModel`, `HistoryViewModel`, `SettingsViewModel`, `CloudDisclosureViewModel`) (`net10.0`)
- `src/AIFileOrganizer.App/` — WinUI 3 desktop shell (`ScanSetupPage`, `OrganizePage`, `ReviewPage`, `ApplyConfirmationDialog`, `HistoryPage`, `SettingsPage`, `CloudDisclosureDialog`, `EphemeralScanAnalysisBridge`) (`net10.0-windows10.0.26100.0`, unpackaged)
- `tests/AIFileOrganizer.UnitTests/` — Phase 2–8 ViewModel, workflow, and SQLite migration tests (`net10.0`)
- `tests/AIFileOrganizer.ScanningTests/` — Phase 3 scanner, SQLite, and parser fixture tests (`net10.0`)
- `tests/AIFileOrganizer.AITests/` — Phase 4, 5 & 6A AI contract, Ollama, Cloud adapter, DPAPI, routing, manifest, and disclosure tests (`net10.0`)
- `tests/AIFileOrganizer.ExecutionTests/` — Phase 6 path policy, proposal generation, conflict analysis, immutable approval, TOCTOU execution, cross-volume verify, and undo tests (`net10.0`)

---

## Developer Setup & Build / Run / Test

### Prerequisites (Verified Baseline)
- **OS:** Windows 11 (24H2 Enterprise/Education, 25H2, or 26H2+ x64; compile floor `10.0.17763.0`)
- **SDK:** .NET 10 SDK or newer (.NET SDK `10.0.404` and `11.0.100` verified; `.NET 10` runtime/targeting packs required)
- **Windows Kits / Runtime:** Windows 11 SDK `10.0.26100.0` and Windows App Runtime `2.7` (`Microsoft.WindowsAppRuntime.2 2.7.0.0` for unpackaged framework-dependent execution)
- **Local / Cloud AI (Optional):** See [Local AI Guide](docs/guides/LOCAL_AI_OLLAMA_GUIDE.md) and [Cloud AI Guide](docs/guides/CLOUD_AI_PROVIDERS_GUIDE.md).

### Commands
```powershell
# Build Release solution (x64)
dotnet build AIFileOrganizer.slnx -c Release -p:Platform=x64

# Run all 166 unit, scanning, AI, and execution tests (Release)
dotnet test AIFileOrganizer.slnx -c Release -p:Platform=x64 --no-build --verbosity normal

# Build self-contained unpackaged RC4 artifacts & versioned SHA-256 checksums
powershell.exe -NoProfile -ExecutionPolicy Bypass -File packaging\Build-Release.ps1 -Version 0.9.0-rc.4 -RuntimeIdentifier win-x64
```

### License & Third-Party Dependencies
- **Project License (Apache-2.0):** AI File Organizer's own source code and documentation are licensed under the **Apache License, Version 2.0** — see [LICENSE](LICENSE) and [LICENSE_DECISION.md](LICENSE_DECISION.md).
- **Separate Third-Party & External Terms:** Apache-2.0 covers only this project's own code and documentation; it does **not** replace or relicense third-party NuGet dependencies or Microsoft SDK terms ([THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)), separately licensed AI model weights, external cloud AI provider services, or user-created files.
- **Release Note on Existing RCs:** Local `v0.9.0-rc.1`, `v0.9.0-rc.2`, and `v0.9.0-rc.3` archives were built before [LICENSE](LICENSE) was added and must not be distributed as licensed bundles; a future release candidate must be rebuilt under a new version after review.

---

## Documentation Map

- **Repository, Licensing & Security**
  - [License (Apache-2.0)](LICENSE)
  - [License Decision Record](LICENSE_DECISION.md)
  - [Third-Party Notices](THIRD_PARTY_NOTICES.md)
  - [Contributing Guidelines](CONTRIBUTING.md)
  - [Security Policy](SECURITY.md)
  - [Data Handling Reference](docs/guides/DATA_HANDLING.md)
  - [External Release Validation Handoff](docs/guides/EXTERNAL_RELEASE_VALIDATION.md)
- **Product & UX**
  - [Product Requirements Document (PRD)](docs/product/PRD.md)
  - [UX Flows & Native Windows Design Specification](docs/product/UX_FLOWS.md)
  - [File Support Matrix](docs/product/FILE_SUPPORT_MATRIX.md)
- **Architecture & Decisions**
  - [System Architecture](docs/architecture/ARCHITECTURE.md)
  - [ADR 0001: Stack, Platform & Packaging Baseline](docs/architecture/decisions/0001-stack-and-platform.md)
- **Security, Guides, Testing & Delivery**
  - [Privacy & Threat Model](docs/security/PRIVACY_AND_THREAT_MODEL.md)
  - [Local AI Setup & Smoke Test Guide](docs/guides/LOCAL_AI_OLLAMA_GUIDE.md)
  - [Cloud AI Providers, Credentials & Disclosure Guide](docs/guides/CLOUD_AI_PROVIDERS_GUIDE.md)
  - [Install, Upgrade & Release Build Guide](docs/guides/INSTALL_AND_UPDATE.md)
  - [User Data, Credentials, Backup & Recovery Guide](docs/guides/USER_DATA_AND_RECOVERY.md)
  - [Release Notes v0.9.0-rc.4](docs/RELEASE_NOTES_v0.9.0-rc.4.md)
  - [Release Notes v0.9.0-rc.3 (Superseded)](docs/RELEASE_NOTES_v0.9.0-rc.3.md)
  - [Release Notes v0.9.0-rc.2 (Superseded)](docs/RELEASE_NOTES_v0.9.0-rc.2.md)
  - [Release Notes v0.9.0-rc.1 (Superseded)](docs/RELEASE_NOTES_v0.9.0-rc.1.md)
  - [Test & Verification Strategy](docs/testing/TEST_STRATEGY.md)
  - [Phased Implementation Roadmap](docs/IMPLEMENTATION_ROADMAP.md)
  - [Third-Party Notices](THIRD_PARTY_NOTICES.md)
