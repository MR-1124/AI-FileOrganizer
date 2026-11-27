# Release Notes — AI File Organizer `v0.9.0-rc.1` (Release Candidate — Superseded)

> [!WARNING]
> **SUPERSEDED BY [`v0.9.0-rc.2`](RELEASE_NOTES_v0.9.0-rc.2.md):** Do **not** distribute `v0.9.0-rc.1`. The packaging scripts shipped with `rc.1` lacked non-overwriting release guards and caller-path restrictions that were remediated in `v0.9.0-rc.2`. The historical record below is preserved unchanged for audit traceability.

**Release Candidate Tag:** `v0.9.0-rc.1` *(Superseded)*  
**Target Platform & Architecture:** Windows 11 (`24H2 Enterprise/Education`, `25H2`, `26H2+`) **`x64`** (`win-x64`; binary compile floor `10.0.17763.0`)  
**Deployment Model:** **Unpackaged** Win32 desktop (`WindowsPackageType=None`), **Self-Contained** (`.NET 10` runtime + `Microsoft.WindowsAppSDK 2.7.0` bundled app-locally — zero external runtime prerequisites or Administrator UAC required)  
**Signing Status:** **Unsigned local release candidate** (no code-signing certificate is bundled or forged; Windows SmartScreen may warn when launching externally copied binaries until signed by a publisher certificate).

---

## Key Capabilities Included in `v0.9.0-rc.1`

- **Read-Only Folder/Drive Scanning (`Scan & Scope`):**
  - Surface Scan (zero file content streams opened) and opt-in Deep Scan (`.txt`/structured text, `.pdf`, `.docx`/`.xlsx`/`.pptx`, `.jpg`/`.png`/`.webp` with GPS stripped, audio/video `2 MB` header-slice metadata, and `.zip` central-directory manifests without extraction).
  - Bounded `Channel<T>` traversal, default/custom exclusions, mandatory NTFS reparse-point skipping, pause/resume/cancel, and SQLite metadata persistence (`organizer.db`).
- **Local-First & Opt-In Cloud AI (`Settings` & `Organize & Prompt`):**
  - Works 100% offline with metadata rules (zero bundled LLM weights).
  - Optional local Ollama (`http://localhost:11434`, loopback-only) or opt-in cloud providers (`OpenAI`, `Anthropic`, `Google Gemini`).
  - `Local-Only Mode` is ON by default (`RoutedFileAnalysisService` hard block); cloud analysis requires an immutable `CloudBatchManifest` + `CloudDisclosureDialog` with single-use batch consent and DPAPI `CurrentUser` secrets (`secrets.dpapi`).
- **Review Workbench, Non-Overwriting Apply & Safe Undo (`Review & Apply`, `History & Undo`):**
  - Search/filter proposals, live-revalidated inline destination editing, non-destructive conflict resolution (`Skip` or `Keep Both` suffixing only — overwrite and delete do not exist in v1).
  - Pre-approval SHA-256 content sealing (`<= 128 MB` cap per file) and immutable `ApprovedExecutionPlan.PlanDigest` verified immediately before execution (`FileExecutionService`).
  - Versioned SQLite `operation_journal` (`PRAGMA user_version = 1` with automatic pre-migration `.bak` backup), interruption reconciliation (`JournalRecoveryService`), cross-volume copy+SHA-256+verify+promote+remove, and safe-only Undo.

---

## Known Limitations & Remaining Unverified Checks

- **Unsigned Binary (SmartScreen):** This local release candidate is unsigned; production distribution requires authentic Authenticode signing.
- **Architecture:** `win-x64` only in `v0.9.0-rc.1`. `ARM64` is not shipped or verified in this release candidate.
- **Image Vision & Pre-Approval Hash Bounds:**
  - Images `> 2 MB` skip Vision pixel upload and use metadata only (in-app resizing is deferred from v1).
  - Files `> 128 MB` skip pre-approval SHA-256 content sealing and use size + `ModifiedUtc` + reparse-point drift checks (explicitly disclosed in confirmation dialog).
- **Physical Multi-Drive Hardware & Live Screen-Reader Audits:** Cross-volume fault/recovery paths were tested via simulated cross-volume engine on a single volume (`%TEMP%`); physical second-volume surprise removal, live Windows Narrator speech walkthrough, Accessibility Insights UIA scan, and live `150%`/`200%` DPI scaling visual review remain unverified on interactive hardware.
- **No Auto-Updater / No Telemetry:** Upgrades are manual via running the newer per-user installer over `%LocalAppData%\Programs\AIFileOrganizer`; no telemetry or background network polling occurs.
