# Release Notes — AI File Organizer `v0.9.0-rc.2` (Release Candidate — Superseded)

> [!WARNING]
> **SUPERSEDED BY [`v0.9.0-rc.3`](RELEASE_NOTES_v0.9.0-rc.3.md):** Do **not** distribute `v0.9.0-rc.2`. Gate B identified guard defects in `PackagingGuards.ps1` / `Uninstall-AIFileOrganizer.ps1` (duplicate `"Refusing uninstall ..."` check inside `Assert-SafePerUserInstallDirectory`, missing root/reparse guards on `$env:AppData` & Start Menu paths, and post-binary `-RemoveUserData` validation) that were remediated in `v0.9.0-rc.3`.

> [!IMPORTANT]
> **`v0.9.0-rc.2` superseded `v0.9.0-rc.1`.** `v0.9.0-rc.1` was built from earlier packaging scripts that were replaced due to path-safety risks (recursive clearing of `artifacts\release` during build and caller-overridable install/uninstall/registry/data paths). Do **not** distribute `v0.9.0-rc.1` or describe it as containing these packaging safeguards.

**Release Candidate Tag:** `v0.9.0-rc.2` *(Superseded)*  
**Target Platform & Architecture:** Windows 11 (`24H2 Enterprise/Education`, `25H2`, `26H2+`) **`x64`** (`win-x64`; binary compile floor `10.0.17763.0`)  
**Deployment Model:** **Unpackaged** Win32 desktop (`WindowsPackageType=None`), **Self-Contained** (`.NET 10` runtime + `Microsoft.WindowsAppSDK 2.7.0` bundled app-locally — zero external runtime prerequisites or Administrator UAC required)  
**Deliverable Formats:** Self-contained **portable ZIP** (`AIFileOrganizer-0.9.0-rc.2-win-x64-portable.zip`), **PowerShell installer-script bundle** (`AIFileOrganizer-0.9.0-rc.2-win-x64-installer\` with `Install.cmd`, `Install-AIFileOrganizer.ps1`, `Uninstall-AIFileOrganizer.ps1`, `PackagingGuards.ps1`, and `payload\`), and versioned **checksum manifest** (`CHECKSUMS-0.9.0-rc.2-win-x64.sha256`). *(Note: No native `.exe` / Inno Setup installer binary is generated in this local build; an optional `.iss` template is stored under `packaging/` for CI use.)*  
**Signing Status:** **Unsigned local release candidate** (no code-signing certificate is bundled or forged; Windows SmartScreen requires authentic Authenticode publisher signing before external distribution).

---

## Packaging-Safety Remediation in `v0.9.0-rc.2`

- **Removed Dangerous Build Cleanups & Overwrites (`packaging/Build-Release.ps1`):**
  - Eliminated recursive deletion of `artifacts\release\`; preserves existing release candidates (including prior `rc.1` files and its `CHECKSUMS.sha256` manifest).
  - Enforces strict SemVer & RID input validation (`Assert-SafeReleaseBuildInputs`, rejecting `..` segments or unsupported platforms) and refuses to overwrite any existing versioned bundle, portable ZIP, or `CHECKSUMS-<version>-<rid>.sha256` manifest.
- **Locked App-Specific Install & Uninstall Paths (`packaging/Install-AIFileOrganizer.ps1`, `Uninstall-AIFileOrganizer.ps1`, `PackagingGuards.ps1`):**
  - Removed caller-overridable `-InstallDir`, `-DataDir`, `-UninstallRegistryKey`, and `-StartMenuShortcutPath` parameters; scripts expose only `[switch]$SkipShortcut` (install) and `[switch]$RemoveUserData` (uninstall).
  - Strictly resolves install binaries only to `%LocalAppData%\Programs\AIFileOrganizer` and optional `-RemoveUserData` cleanup only to `%LocalAppData%\AIFileOrganizer`, rejecting empty paths, drive roots, profile roots, `%LocalAppData%` roots, sibling paths, NTFS junctions / reparse points, and unrecognized directories without the `.afo-install-root` marker or matching HKCU `InstallLocation` + `AIFileOrganizer.App.exe`.
  - Refuses in-place upgrade or uninstall while `AIFileOrganizer.App.exe` is running from the target install directory, and preserves SQLite/DPAPI user data by default on uninstall.

---

## Core Product Capabilities Included in `v0.9.0-rc.2`

- **Read-Only Folder/Drive Scanning (`Scan & Scope`):** Surface Scan (zero file streams opened), opt-in Deep Scan (bounded text, PDF, OOXML, image with GPS stripped, `2 MB` header audio/video, non-extracting ZIP manifest), bounded `Channel<T>` traversal, exclusions, mandatory NTFS junction skipping, pause/resume/cancel, and SQLite persistence (`organizer.db`).
- **Local-First & Opt-In Cloud AI (`Settings` & `Organize & Prompt`):** 100% offline fallback (zero bundled weights), optional loopback Ollama (`http://localhost:11434`), opt-in fixed-origin cloud providers (`OpenAI`, `Anthropic`, `Google Gemini`) gated behind `LocalOnlyMode` default, immutable `CloudBatchManifest` + `CloudDisclosureDialog`, and DPAPI `CurrentUser` secrets (`secrets.dpapi`).
- **Review, Sealed Apply, Crash Recovery & Safe Undo (`Review & Apply`, `History & Undo`):** Deterministic `ProposalPathPolicyValidator`, non-destructive conflict resolution (`Skip` / `Keep Both` suffixing only — overwrite and delete do not exist in v1), bounded pre-approval SHA-256 sealing (`<= 128 MB`), `FileExecutionService` TOCTOU verification, `PRAGMA user_version = 1` SQLite migrations with online WAL backups (`SqliteSchemaMigrator`), crash reconciliation (`JournalRecoveryService`), and safe-only Undo.

---

## Known Limitations & Unverified Checks

- **Unsigned Candidate:** `v0.9.0-rc.2` is unsigned locally; Windows SmartScreen warnings apply until signed with an authentic Authenticode certificate in CI/release.
- **Per-User Installer Execution Scope:** `Install-AIFileOrganizer.ps1` and `Uninstall-AIFileOrganizer.ps1` hardcode the real `HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AIFileOrganizer` key by design (preventing registry override risks), so RC2 automated tests verified parser/AST rules, shared `PackagingGuards.ps1` validation inside an isolated disposable `%TEMP%` profile (including real NTFS junction refusal), and standalone RC2 payload execution (`AFO_DATA_DIR`), without mutating the live user HKCU registry or Start Menu.
- **Interactive / Hardware / External Checks Unverified Locally:** External clean Windows 11 VM install, `ARM64` hardware builds, live Windows Narrator speech / Accessibility Insights UIA scan / live `150%`–`200%` visual DPI review, physical multi-volume disconnect mid-transfer, and live Ollama / Cloud API key calls remain unverified in this local build.
- **Image & Pre-Approval Caps:** Images `> 2 MB` skip Vision pixel upload (metadata only); files `> 128 MB` skip pre-approval SHA-256 content sealing and rely on size + `ModifiedUtc` + reparse checks.
- **No Auto-Updater / No Telemetry:** Upgrades are manual; zero background telemetry exists.
