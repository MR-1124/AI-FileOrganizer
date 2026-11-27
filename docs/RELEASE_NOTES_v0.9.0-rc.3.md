# Release Notes — AI File Organizer `v0.9.0-rc.3` (Release Candidate — Superseded)

> [!WARNING]
> **SUPERSEDED BY [`v0.9.0-rc.4`](RELEASE_NOTES_v0.9.0-rc.4.md):** Do **not** distribute `v0.9.0-rc.3`. Although `rc.3` resolved the Gate B packaging guard defects, `rc.3` was built **before** the project adopted **Apache License, Version 2.0** in root `LICENSE`. Existing `rc.3` artifacts and checksums remain preserved for audit traceability; use `v0.9.0-rc.4` (or later) for licensed bundle packaging.

> [!IMPORTANT]
> **`v0.9.0-rc.3` superseded `v0.9.0-rc.2` (and `v0.9.0-rc.1`).** During the Pre-Release Validation Gate on `v0.9.0-rc.2`, Gate B identified three guard defects in `packaging/PackagingGuards.ps1` / `Uninstall-AIFileOrganizer.ps1`: (1) a copy-paste duplicate `Programs` reparse check inside `Assert-SafePerUserInstallDirectory` that threw `"Refusing uninstall ..."` before checking empty `$LocalAppData`, (2) missing drive-root/profile-root/reparse guards on `$env:AppData` (`$RoamingAppDataRoot`) and `Start Menu\Programs` shortcut paths, and (3) `-RemoveUserData` validation occurring after removing binaries rather than atomically upfront. Both `rc.1` and `rc.2` artifacts and manifests are preserved untouched; do not distribute superseded builds.

**Release Candidate Tag:** `v0.9.0-rc.3` *(Superseded)*  
**Target Platform & Architecture:** Windows 11 (`24H2 Enterprise/Education`, `25H2`, `26H2+`) **`x64`** (`win-x64`; binary compile floor `10.0.17763.0`)  
**Deployment Model:** **Unpackaged** Win32 desktop (`WindowsPackageType=None`), **Self-Contained** (`.NET 10` runtime + `Microsoft.WindowsAppSDK 2.7.0` bundled app-locally — zero external runtime prerequisites or Administrator UAC required)  
**Deliverable Formats:** Self-contained **portable ZIP** (`AIFileOrganizer-0.9.0-rc.3-win-x64-portable.zip`), **PowerShell installer-script bundle** (`AIFileOrganizer-0.9.0-rc.3-win-x64-installer\` with `Install.cmd`, `Install-AIFileOrganizer.ps1`, `Uninstall-AIFileOrganizer.ps1`, `PackagingGuards.ps1`, and `payload\`), and versioned **checksum manifest** (`CHECKSUMS-0.9.0-rc.3-win-x64.sha256`). *(Note: No native `.exe` / Inno Setup installer binary is generated locally; an optional `.iss` template is stored under `packaging/` for CI use.)*  
**Signing Status:** **Unsigned local release candidate** (no code-signing certificate is bundled or forged; Windows SmartScreen requires authentic Authenticode publisher signing before external distribution).

---

## Pre-Release Gate Fixes in `v0.9.0-rc.3`

- **Fixed `Assert-SafePerUserInstallDirectory` Copy-Paste / Ordering Bug (`packaging/PackagingGuards.ps1`):** Removed the duplicate `"Refusing uninstall ..."` reparse check and ordered empty-path checks before parent `Programs` checks so install validation accurately reports `"Refusing install through a reparse-point Programs directory"`.
- **Extended Root & Reparse Guards to `AppData` (`$RoamingAppDataRoot`) & Start Menu (`packaging/PackagingGuards.ps1`, `Install-AIFileOrganizer.ps1`, `Uninstall-AIFileOrganizer.ps1`):** Added symmetric drive-root, `$env:USERPROFILE`, and NTFS reparse-point checks to `$env:AppData` plus `Assert-SafeStartMenuShortcutPath` validating every ancestor of `%AppData%\Microsoft\Windows\Start Menu\Programs\AI File Organizer.lnk`.
- **Atomic Pre-Flight `-RemoveUserData` Validation (`packaging/Uninstall-AIFileOrganizer.ps1`):** Validates `Assert-SafePerUserDataDirectory` and `Assert-SafeStartMenuShortcutPath` before deleting shortcuts, HKCU registration, or binaries.

---

## Known Pre-Release Blockers & Unverified Checks

- **External Clean VM Install/Upgrade/Uninstall (Gate C):** **Not performed** (Hyper-V, Windows Sandbox, VMware, and VirtualBox are absent on this host, and live script execution against active HKCU/Start Menu/AppData is forbidden).
- **Interactive Desktop Accessibility & Visual DPI Checks (Gate D):** **Not performed** for interactive Narrator speech announcements, Accessibility Insights (`AccessibilityInsights.exe` absent), keyboard-only multi-screen traversal, and visual `100%`/`150%`/`200%` DPI inspection.
- **Authenticode Code Signing & SmartScreen (Gate E):** **Unsigned** (`signtool.exe` and code-signing certificates are absent; SmartScreen reputation is unknown).
- **Hardware / Live AI Limits:** `ARM64`, physical second-volume disconnect mid-move, and live Ollama / Cloud API keys remain unverified; images `> 2 MB` skip pixel upload; files `> 128 MB` use size/`ModifiedUtc`/reparse drift checks instead of pre-approval SHA-256 hashing.
