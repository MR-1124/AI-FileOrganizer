# UX Flows & Native Windows Design Specification

**Design Philosophy (Adapted from `frontend-design` Principles):**  
AI File Organizer is a **high-trust Windows desktop staging workbench**, not a generic SaaS web dashboard. Users are trusting the software with years of personal and professional files. Every visual choice—typography, density, muted precision palette, native Windows Mica surfaces, and restrained motion—exists to communicate **read-only safety, clear provenance, and decisive user control**.

---

## 1. Visual Identity & Design System (WinUI 3)

### 1.1 Aesthetic Direction
- **Identity:** *Archivist Staging Bench* — crisp, tactile, calm, high-legibility desktop utility built natively with WinUI 3 (`NavigationView`, `CommandBar`, `InfoBar`, `TeachingTip`, `BreadcrumbBar`, structured data-table/list-detail panes).
- **Avoided Clichés:** No floating marketing-style hero metric cards, no neon/purple gradients, no decorative animations, no fake AI chat bubbles masquerading as file operations, and no hidden "magic" buttons.

### 1.2 Color Palette (Named Tokens — Light & Dark Native Adaptation)
Built atop WinUI 3 `MicaBackdrop` (fallback solid surface on Windows 10) with high-contrast semantic tokens:

| Token | Light Mode Hex | Dark Mode Hex | Role |
| :--- | :--- | :--- | :--- |
| `SurfaceBase` | `#F6F7F9` | `#16181C` | Window & main canvas base beneath Mica |
| `SurfaceElevated` | `#FFFFFF` | `#1F2228` | Review workbench table, inspector pane, dialogs |
| `SurfaceSubtle` | `#ECEFF3` | `#272B33` | Excluded-rule chips, header strips, diff baselines |
| `InkPrimary` | `#14181F` | `#F1F3F6` | File names, primary headings, table values |
| `InkSecondary` | `#525C6B` | `#A0AAB8` | Timestamps, sizes, rationale captions |
| `AccentPrimary` | `#0F5C99` | `#4DA3E8` | Primary CTA ("Start Scan", "Apply Approved"), active nav |
| `SemanticSafe` | `#156F3E` | `#4CC38A` | Validated proposals, applied success, local-only lock |
| `SemanticCaution` | `#9A5B04` | `#F0B44C` | Low confidence, cross-volume move, name collision |
| `SemanticBlocked` | `#B42318` | `#F97066` | Path-policy violation, error, access denied, skipped |

### 1.3 Typography & Hierarchy
- **UI Display & Body:** `Segoe UI Variable` (`Display`, `Text` optical sizes per WinUI 3 type ramp).
- **Monospace Data:** `Cascadia Mono` (fallback `Consolas`) for file paths, extensions, byte sizes, SHA/mtime indicators, and proposed path diffs so visual alignment in tables is effortless.
- **Type Scale Restraint:** Clear hierarchy between Page Header (`24px` SemiBold), Section Header (`16px` SemiBold), Table Row Primary (`14px` Regular/Medium), and Metadata/Path (`12px` Mono/Regular).

### 1.4 Layout & Motion
- **Shell:** Left `NavigationView` (compact/expanded responsive) with 4 primary destinations plus Settings:
  1. **Scan & Scope** (Target folder/drive, exclusions, scan mode, live progress)
  2. **Organize & Prompt** (AI provider mode, privacy disclosure, instruction prompt, generate proposals)
  3. **Review & Apply** (Split-pane table + inspector workbench, conflict resolution, explicit apply gate)
  4. **History & Undo** (Session list, operation journal, per-batch & per-item safe undo)
  5. **Settings** (Local Ollama config, cloud adapters, credential status, parser limits, diagnostics)
- **Motion:** Functional only—standard WinUI `EntranceNavigationTransitionInfo` / `DrillInNavigationTransitionInfo` (150–250 ms ease-out), respecting Windows `SystemSettings` *Animation Effects* (`UISettings.AnimationsEnabled`). No looping decorative animations.

---

## 2. End-to-End User Workflows

### Flow 1: Choose Folder or Drive & Configure Exclusions
1. User lands on **Scan & Scope** (empty state explains: *"Nothing is moved or modified during scanning. Select a folder or drive to begin."*).
2. User clicks **Browse Folder** (Windows App SDK `FolderPicker`) or selects a detected drive from a quick list.
3. App immediately resolves canonical path, checks read permissions, and shows:
   - Target root path (`Cascadia Mono`)
   - Drive filesystem type (e.g., NTFS, exFAT, network share warning)
   - Editable **Exclusions Drawer / Panel**:
     - Default system/hidden exclusions (`Hidden files`, `System files`, `Reparse points / Symlinks`, `$Recycle.Bin`, `AppData`, `.git`, `node_modules`) with clear lock/toggle indicators.
     - **Add Exclusion** button for custom folder paths or glob patterns (e.g., `*.tmp`, `Archive_Locked/**`).
4. **Error/Empty states:** If path is inaccessible or empty, an inline `InfoBar` clearly states why and disables **Start Scan**.

### Flow 2: Choose Surface Scan or Deep Scan
1. User chooses scan mode via two clear radio-cards with explicit behavioral badges:
   - **Surface Scan (Metadata Only):** *"Reads paths, names, extensions, sizes, and timestamps. Zero file contents are opened."*
   - **Deep Scan (Content & Metadata):** *"Extracts bounded text and metadata from supported file types."*
2. When **Deep Scan** is selected, an inline **Eligible File Families** checklist expands (Text/Code, PDF, Office Docs, Archives Manifest, Media Metadata, Images) plus an explicit opt-in toggle: **Analyze selected images with Vision AI** (off by default, showing privacy/time impact).
3. A persistent **Mode Pill** in the top bar displays the active AI privacy posture (`Local-Only` vs `Cloud Provider: <Name>`).

### Flow 3: Follow Progress, Pause, Resume, Cancel
1. Clicking **Start Scan** transitions the workspace into an active **Scan Progress** panel (keeping Exclusions read-only while active).
2. **Stage Stepper:** `1. Discovering Paths` → `2. Reading Metadata` → `3. Extracting Content` (skipped in Surface mode) → `4. Ready for Instructions`.
3. **Honest Progress Bar:**
   - During `Discovering Paths`, the progress bar is **indeterminate** (`IsIndeterminate="True"`), labeled *"Discovering files… count unknown"*—never a fabricated percentage or ETA.
   - Once discovery completes (or within bounded queue phases with known denominator), transitions to determinate progress (`Processed / Discovered`).
4. **Live Telemetry Strip:** Four distinct counters: `Discovered`, `Processed`, `Skipped (Excluded / Symlink)`, `Errors (Access Denied / Corrupt)`. Clicking `Skipped` or `Errors` opens a filterable drawer showing exact reasons (never raw file contents).
5. **Controls:** **Pause** (halts worker dispatch cleanly; preserves state), **Resume**, and **Cancel** (requests immediate cancellation, finalizes partial session safely, and allows either discarding or proceeding with already-scanned items if desired).

### Flow 4: Enter Organization Instruction & Privacy Check
1. User moves to **Organize & Prompt** (or clicks **Continue to Organize** from completed scan).
2. Screen summarizes scan inventory (e.g., `1,420 files inspected: 812 Docs, 340 Images, 120 Archives, 148 Unsupported/Metadata-only`).
3. User selects or edits an organization instruction in a multi-line prompt box (with clickable starter templates such as *By Category & Year*, *Invoice/Receipt Cleanup*, *Media by Date*).
4. User verifies AI Provider selection:
   - **Local-Only (Ollama / Gemma 4 E4B):** Shows local connection status (`Connected` / `Model Not Installed` / `Offline Metadata-Rules Only`).
   - **Cloud Provider (Phase 5):** Before sending anything, a mandatory **Data-Sharing Disclosure Dialog** displays:
     - Destination provider & model name
     - Exact item count and total payload size estimate
     - What is sent (e.g., *Relative filenames, sizes, timestamps, and up to 2 KB bounded text excerpts for 412 files; 0 excluded files; 34 resized image thumbnails*)
     - Explicit **Confirm & Generate Proposals** vs **Switch to Local-Only** action.
5. Clicking **Generate Proposals** shows stage progress (`Preparing Payload` → `Querying Provider` → `Validating Paths & Conflicts`) with **Cancel** support.

### Flow 5: Review Proposals, Edit, Resolve Conflicts
1. User enters the **Review & Apply** split-pane workbench:
   - **Top Filter & Summary Bar:** Counts for `Proposed Changes`, `Conflicts`, `Low Confidence / Abstain`, `Selected for Apply`. Quick filters (`All`, `Moves/Renames`, `Conflicts Only`, `Low Confidence`, `Abstained`).
   - **Left/Center Proposals Table (`DataGrid` / `ListView`):** Columns: `[Checkbox]`, `Action`, `Source Path`, `→ Proposed Destination`, `Confidence`, `Status/Warnings`.
   - **Right Inspector Pane (for selected row):**
     - Full side-by-side path diff (`Current` vs `Proposed`) with inline editable destination path/filename box (live re-validated on edit!).
     - **Rationale:** Why the AI/rule suggested this placement + which signals were used (`Metadata only` vs `Extracted PDF snippet`).
     - **Confidence & Warnings:** e.g., `Medium Confidence`, `Cross-volume move (slow; undo requires copy-back)`, `Long path (>260 chars)`.
     - **Conflict Resolution Controls (when destination exists or two proposals collide):** `Skip` or `Keep Both (Append _1)` (non-destructive only in v1; overwrite is disabled in the initial baseline).
2. Individual proposals can be checked/unchecked, edited, or rejected (`Mark No Change`). Unresolved conflicts block approval of those specific rows until resolved.

### Flow 6: Explicit Approval Gate
1. Clicking **Apply Selected (N)** opens a concise **Final Approval Confirmation Dialog**:
   - Lists exact counts: `N Moves`, `M Renames`, `K Conflicts Resolved (Skip / Keep Both)`, `Cross-volume operations: X`.
   - States clearly: *"No files have been modified yet. Confirm to apply these N changes."*
   - Primary button requires deliberate click (**Apply N Changes**); Escape cancels safely.

### Flow 7: Apply Progress, Results & Safe Undo
1. During Apply, a deterministic progress bar steps through the approved queue (`Revalidating → Moving → Journaling`).
2. **Results Summary View:**
   - Shows `Succeeded`, `Skipped (Pre-Apply Drift / Conflict)`, and `Failed` with exact per-file error reasons (e.g., *"File locked by another process"* or *"Source modified after scan"*).
   - **Undo Controls:**
     - **Undo Entire Batch** or per-item **Undo** button for eligible operations.
     - If an item crossed volumes or was modified externally after apply, the Undo button is disabled or flagged with an explicit tooltip/reason (*"Cannot safely undo: destination file was modified after move"* or *"Cross-volume move: original volume free space / permissions required"*).

---

## 3. Accessibility & Keyboard Navigation Baseline

- **Keyboard-First:** All panes, filters, table rows, inline destination editors, checkboxes, and dialogs are reachable via `Tab` / `Shift+Tab` / Arrow keys; `Space` toggles row selection; `Enter` opens inspector edit; `Ctrl+F` focuses proposal filter.
- **Screen Readers (Narrator / UIA):** Every icon-only button, progress bar, confidence badge, and conflict icon exposes `AutomationProperties.Name` and `AutomationProperties.HelpText`. Live scan counters announce updates politely without spamming screen-reader focus.
- **Apply Cross-Volume Implementation Note:** Cross-volume moves copy to a destination temporary staging file (`.afo-stage-*.part`), flush to disk, verify byte length and SHA-256 digest before promoting non-destructively to the target path, remove the source only after full promotion verification, and verify SHA-256 again on cross-volume Undo.
- **High Contrast & Scaling:** All colors bind to `ThemeResource` / `HighContrast` brushes; layout tested at `100%`, `150%`, and `200%` DPI scaling without clipped text or overlapping buttons.
