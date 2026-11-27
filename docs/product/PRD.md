# Product Requirements Document (PRD): AI File Organizer

**Status:** Phase 6 Implemented (Ready for Hardening in Phase 7)  
**Target Platform:** Windows Desktop (Windows 10/11, x64 / ARM64)  
**UI Stack:** C# + WinUI 3 + Windows App SDK  

---

## 1. Problem Statement & Product Goal

Users accumulate cluttered folders and drives (such as `Downloads`, `Desktop`, project archives, and external drives) containing mixed documents, media, exports, and archives with inconsistent naming. Manually triaging thousands of files is slow, while automated "auto-sort" scripts or autonomous AI agents are risky because a single mistaken move, rename, or overwrite can break references or lose data.

**AI File Organizer** is a native Windows desktop application that helps a user inspect a folder or drive, understand what is inside, describe how they want it organized in natural language, review every proposed change with clear rationale and conflict warnings, and explicitly approve a selected subset before any file is moved or renamed.

### Core Value Proposition
1. **Plan First, Act Only on Approval:** Scanning and proposing never alter the filesystem.
2. **Transparent & Reversible:** Every approved change is validated immediately before execution and recorded in a local SQLite operation journal supporting safe undo where reversible.
3. **Privacy-Respecting by Design:** Local-only AI operation is a first-class mode; cloud AI providers are opt-in with explicit pre-send data disclosure and zero logging of secrets or file contents.
4. **Honest Scope:** Explicit file-type support with bounded parsers rather than claiming universal understanding of arbitrary binary formats.

---

## 2. Target Audience & Primary Use Cases

### Target Users
- **Knowledge workers & creators:** Cleaning `Downloads`, `Documents`, client asset drops, or mixed media folders.
- **Developers & power users:** Organizing research PDFs, datasets, archives, and receipts without losing control over paths or risking broken local projects.
- **Privacy-conscious Windows users:** Users who want local-only inference (e.g., via Ollama) on sensitive tax, medical, legal, or personal documents.

### Primary Use Cases
1. **Quick Structural Cleanup (Surface Scan):** Reorganize a 15,000-file folder by file family, year/month, naming convention, or extension patterns using only filesystem metadata—no file contents read.
2. **Content-Aware Organization (Deep Scan):** Extract bounded text and metadata from documents (PDF, DOCX, TXT, CSV, etc.) and optional vision descriptions of images (JPG, PNG, WebP) to sort invoices, receipts, manuals, and photos into meaningful folders and normalized filenames.
3. **Safe Deduplication/Conflict Awareness:** Surface destination collisions before any move occurs and require explicit user resolution rather than silently overwriting.
4. **Post-Apply Recovery:** Undo a batch or individual reversible move from the operation journal if the user changes their mind.

---

## 3. Non-Goals (Out of Scope for v1)

- **No autonomous background "watch folder" auto-moving** without user review and approval.
- **No permanent file deletion or file overwriting** in the initial v1 baseline (v1 proposals are restricted to non-destructive `Move`, `Rename`, and `Move & Rename`; collisions only support `Skip` or `Keep Both / Auto-Suffix`. Any future explicit overwrite feature requires a separate safety, backup, and recovery design).
- **No automatic archive extraction** (ZIP manifests are inspected read-only; contents are not unpacked onto disk).
- **No audio/video transcription or video frame extraction** in v1 (basic media container metadata only).
- **No cloud storage sync engine integration** (e.g., programmatic OneDrive/Google Drive API orchestration beyond standard local Windows filesystem paths).
- **No bundled LLM weights** inside the application installer.

---

## 4. Product Scope & Functional Requirements

### 4.1 Source Selection & Exclusions
- **FR-1:** Users can select any local folder or drive root via native Windows App SDK pickers or validated path entry.
- **FR-2:** Default exclusions are visible, inspectable, and editable before scanning begins. Defaults include Windows system directories (`$Recycle.Bin`, `System Volume Information`, `Windows`, `Program Files`, `ProgramData`, `AppData`), common VCS/build noise (`.git`, `node_modules`, `bin`, `obj`) as toggleable presets, and hidden/system attributes (`FileAttributes.Hidden`, `FileAttributes.System`).
- **FR-3:** Users can add custom excluded paths or glob patterns. Excluded paths are strictly honored across scanning, deep extraction, AI prompt construction, and proposal generation.

### 4.2 Scan Modes
- **FR-4 (Surface Scan):** Inspects file paths, names, extensions, sizes, created/modified timestamps, attributes, and folder hierarchy only. Never opens file streams for content reading.
- **FR-5 (Deep Scan):** Performs surface metadata collection plus bounded content extraction according to the [File Support Matrix](./FILE_SUPPORT_MATRIX.md). Users can toggle which eligible file families undergo deep extraction and whether eligible images undergo optional vision analysis.
- **FR-6 (Scan Controls & Progress):**
  - Progress is reported by explicit stage (`Discovering`, `Inspecting Metadata`, `Extracting Content`, `Analyzing with AI`, `Generating Proposals`, `Completed` / `Cancelled`).
  - Displays live counts: `Discovered`, `Processed`, `Skipped`, and `Errors`.
  - Uses an **honest indeterminate progress indicator** while total item count is unknown during enumeration; switches to determinate progress only when the bounded denominator is known.
  - Supports **Pause**, **Resume**, and **Cancel** cleanly without corrupting session state.

### 4.3 AI Configuration, Privacy & Local-Only Mode
- **FR-7:** **Local-Only Mode** is available as a prominent toggle/mode. When enabled, all outbound network calls to cloud AI providers are disabled at the provider-routing layer.
- **FR-8:** Initial local AI integration connects to a user-managed local runner (Ollama) via an `IAIProvider` interface, supporting models such as `Gemma 4 E4B` for text and opt-in image analysis. The app must still launch, scan, and operate in metadata/manual mode without any AI model installed.
- **FR-9:** Cloud AI providers (Phase 5) sit behind separate adapters with credentials stored in Windows-protected credential storage (DPAPI `CurrentUser`-scoped encrypted store for the unpackaged desktop baseline).
- **FR-10 (Pre-Send Cloud Disclosure):** Before sending any file metadata, text snippets, or images to a cloud provider, the app presents a clear disclosure summarizing: target provider/model, item count, data types included (paths/metadata, bounded text snippets, resized images), and confirmation that excluded files are omitted.

### 4.4 Organization Instructions & Proposal Generation
- **FR-11:** Users enter a plain-language organization instruction (e.g., *"Group tax and receipt PDFs by year under Finance/, keep software installers in Installers/, and normalize filenames to YYYY-MM-DD_Title"*), optionally aided by starter templates.
- **FR-12:** AI outputs must conform to a strict JSON schema and are treated strictly as untrusted suggestions. The AI layer has zero filesystem tools.
- **FR-13:** Application code validates every proposed destination path against path-policy rules (no traversal, no reserved device names, valid NTFS characters, length checks, stay within allowed root unless explicitly overridden, no excluded paths) and checks for source/destination conflicts before presenting proposals.
- **FR-14:** If evidence for a file is weak, unsupported, or ambiguous, the system abstains (proposes `Keep / No Change`) with a clear explanation rather than guessing a risky move.

### 4.5 Review, Approval, Apply & Undo
- **FR-15:** The Review Workbench displays each proposal with:
  - Selection checkbox (batch select/deselect, filter by status/conflict/confidence)
  - Original relative/full path
  - Proposed destination path (inline-editable by the user)
  - Action (`Move`, `Rename`, `Move & Rename`, or `No Change`)
  - Rationale & evidence source (e.g., `Filename + Modified Date` vs `PDF Title + Text Snippet`)
  - Confidence / uncertainty badge (`High`, `Medium`, `Low / Abstain`)
  - Conflicts & warnings (e.g., `Destination already exists`, `Long path (>260 chars)`, `Cross-volume move — slower / limited undo`, `Source modified since scan`)
- **FR-16:** Users can approve, reject, or edit individual proposals. Nothing is touched until the user clicks the explicit **Apply Selected Changes** action and confirms any unresolved conflict policies.
- **FR-17 (Safe Apply & Revalidation):** Immediately before each file operation, the execution engine re-verifies that the source still exists, has not unexpectedly changed (size/timestamp check), and that the destination is safe and conflict-free. **Overwrite is disabled in the initial baseline**; collisions must resolve via `Skip` or `Keep Both` (auto-suffix).
- **FR-18 (Journal & Undo):** Every attempted and completed operation is recorded in a local SQLite journal. A dedicated results & history view displays succeeded, skipped, and failed items, and offers **Undo** for operations where reversal remains safe (same-path existence check, destination unmodified, target original location free). Cross-volume moves or externally altered files display explicit explanations if undo is partial or unavailable.

---

## 5. Safety & Privacy Invariants (Non-Negotiable)

These invariants govern every phase of design, implementation, and testing:

1. **No filesystem mutation before explicit user approval:** Scanning, extraction, AI inference, and proposal generation are strictly read-only on target user files.
2. **AI is advisory only:** AI providers have no tools or permissions to move, rename, overwrite, or delete files.
3. **Deterministic application-code validation:** Every AI proposal is schema-validated and path-policy-validated in C# before display and again before apply.
4. **TOCTOU revalidation before apply:** Source existence/integrity and destination safety are re-checked immediately prior to each move/rename.
5. **No overwrite in v1 / no silent overwrites:** Collisions are never overwritten silently or by default; Phase 6 / v1 only allows non-destructive conflict resolution (`Skip` or `Keep Both (Auto-Suffix)`). Any future explicit overwrite feature requires a separate safety and recovery design.
6. **Journaled & safely reversible:** Operations are journaled in SQLite; undo executes only after verifying reversal preconditions.
7. **Untrusted document input:** Extracted text from files is treated as untrusted data (potential prompt-injection payload), isolated from system instructions and unable to trigger actions.
8. **Local-only capable & explicit cloud disclosure:** Users can run entirely offline locally; cloud transmission requires prior disclosure of provider and payload scope.
9. **Exclusions & log hygiene:** Excluded paths are never scanned, extracted, or sent to AI. API keys, credentials, and extracted file contents are never written to log files or telemetry.
10. **Safe edge-case handling:** Symbolic links/reparse points are not followed by default; access-denied paths, long paths, encrypted/corrupt files, archives, cancellation, and post-scan file modifications are handled gracefully without crashes.

---

## 6. Success Metrics (Measured Post-Phase 6/7)

- **Safety:** `0` unapproved file modifications; `0` silent overwrites; `100%` of path-traversal/invalid-schema AI outputs rejected in automated tests.
- **Responsiveness:** UI remains interactive during 50,000+ item scans; cancellation stops active workers within `< 1 second`.
- **Quality (Measured on Benchmark Fixture Set):** Track proposal acceptance rate, user-edit rate, and abstention precision on ambiguous/unsupported files (reported empirically in Phase 7; never fabricated).
- **Accessibility:** Full keyboard navigation across all primary flows and accurate Narrator/UIA labels verified on Windows.
