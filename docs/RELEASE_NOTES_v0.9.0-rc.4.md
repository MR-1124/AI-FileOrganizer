# Release Notes — AI File Organizer `v0.9.0-rc.4` (Release Candidate)

> [!IMPORTANT]
> **`v0.9.0-rc.4` supersedes `v0.9.0-rc.3` (as well as `v0.9.0-rc.2` and `v0.9.0-rc.1`).**  
> Prior local candidates `rc.1`–`rc.3` were built before the project adopted **Apache License, Version 2.0 (`Apache-2.0`)** in root `LICENSE` and must not be distributed as licensed bundles (their artifacts and checksum manifests remain preserved untouched). `v0.9.0-rc.4` is built from commit `1f803f3` + RC4 version metadata with both `LICENSE` and `THIRD_PARTY_NOTICES.md` included in the portable ZIP root, the PowerShell installer-script bundle root, and `payload\` (installed to `%LocalAppData%\Programs\AIFileOrganizer\`).

**Release Candidate Tag:** `v0.9.0-rc.4`  
**Project License:** **Apache License, Version 2.0** (`LICENSE` — covers AI File Organizer's own source code and documentation only; third-party NuGet/Microsoft SDK dependencies remain under [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md), and separately licensed model weights, external AI provider APIs, and user files remain under their own terms).  
**Target Platform & Architecture:** Windows 11 (`24H2 Enterprise/Education`, `25H2`, `26H2+`) **`x64`** (`win-x64`; binary compile floor `10.0.17763.0`)  
**Deployment Model:** **Unpackaged** Win32 desktop (`WindowsPackageType=None`), **Self-Contained** (`.NET 10` runtime + `Microsoft.WindowsAppSDK 2.7.0` bundled app-locally — zero external runtime prerequisites or Administrator UAC required)  
**Deliverable Formats:** Self-contained **portable ZIP** (`AIFileOrganizer-0.9.0-rc.4-win-x64-portable.zip`), **PowerShell installer-script bundle** (`AIFileOrganizer-0.9.0-rc.4-win-x64-installer\` with `LICENSE`, `THIRD_PARTY_NOTICES.md`, `Install.cmd`, `Install-AIFileOrganizer.ps1`, `Uninstall-AIFileOrganizer.ps1`, `PackagingGuards.ps1`, and `payload\`), and versioned **checksum manifest** (`CHECKSUMS-0.9.0-rc.4-win-x64.sha256`). *(Note: No native `.exe` / Inno Setup installer binary is generated locally; an optional `.iss` template is stored under `packaging/` for CI use.)*  
**Signing Status:** **Unsigned local release candidate** (no code-signing certificate is bundled or forged; Windows SmartScreen requires authentic Authenticode publisher signing before external distribution).

---

## What Changed From `v0.9.0-rc.3` to `v0.9.0-rc.4`

- **Adopted Apache-2.0 & Updated Bundle Legal Notices (`LICENSE`, `packaging/Build-Release.ps1`):**
  - Bundles unmodified canonical Apache License 2.0 (`LICENSE`) and dependency notices (`THIRD_PARTY_NOTICES.md`) inside both deliverable formats: at the root of the portable ZIP (`payload\`) and at the root of the PowerShell installer-script bundle (and copied into `%LocalAppData%\Programs\AIFileOrganizer\` on install).
  - Updated `PackagingSafetyTests` to guard `LICENSE` and `THIRD_PARTY_NOTICES.md` inclusion in `Build-Release.ps1` and ensure fresh-checkout CI compatibility when `artifacts/` is absent.
- **Public Repository Hygiene & Windows CI (`.github/workflows/ci.yml`, `CONTRIBUTING.md`, `SECURITY.md`, `docs/guides/DATA_HANDLING.md`):**
  - Added Windows CI (`windows-latest`) running tracked-file hygiene checks, PowerShell `5.1` script parsing, Markdown link verification, and `Release x64` restore/build/test, plus code-grounded data-handling and security-reporting documentation.
- **Retained Packaging-Safety Guards (`PackagingGuards.ps1`, `Install-AIFileOrganizer.ps1`, `Uninstall-AIFileOrganizer.ps1`):**
  - Strictly locks per-user paths to `%LocalAppData%\Programs\AIFileOrganizer`, `%LocalAppData%\AIFileOrganizer`, and `%AppData%\Microsoft\Windows\Start Menu\Programs\AI File Organizer.lnk` with root/reparse/marker checks, non-overwriting versioned `Build-Release.ps1` outputs, and atomic `-RemoveUserData` preflight validation.

---

## Known Pre-Release Blockers & External Gates Remaining `Not verified`

- **External Clean VM Install/Upgrade/Uninstall (Gate C):** `Not verified` (Hyper-V, Windows Sandbox, VMware, and VirtualBox are absent on the build host, and live script execution against active HKCU/Start Menu/AppData is forbidden).
- **Interactive Desktop Accessibility & Visual DPI Checks (Gate D):** `Not verified` for interactive Narrator speech announcements, Accessibility Insights UIA pass, keyboard-only multi-screen traversal, and visual `100%`/`150%`/`200%` DPI inspection.
- **Authenticode Code Signing & Windows SmartScreen (Gates E1 & E2):** `Not verified` / **Unsigned** (`signtool.exe` and authentic publisher signing certificates are absent; SmartScreen reputation cannot be inferred without signing and distribution).
- **Deferred Hardware / Live AI Targets:** `ARM64` runtime (`Deferred (Post-v1)`), physical two-volume surprise disconnect (`Not verified`), and live Ollama / Cloud API key calls (`Not verified`; automated tests use mocked HTTP handlers); images `> 2 MB` skip pixel upload; files `> 128 MB` rely on size/`ModifiedUtc`/reparse drift checks instead of pre-approval SHA-256 hashing.
