# Installation, Upgrade, and Build Guide (`v0.9.0-rc.3`)

> [!NOTE]
> `v0.9.0-rc.3` supersedes `v0.9.0-rc.2` (Gate B guard fixes for `AppData`/Start Menu/atomic preflight checks) and `v0.9.0-rc.1`. Prior RC packaging scripts are stale and must not be used.
> **License Bundle Notice:** Root `LICENSE` (**Apache-2.0**, covering AI File Organizer's own code and documentation) was added after `v0.9.0-rc.3` was built. Existing `rc.1`/`rc.2`/`rc.3` artifacts must not be distributed as licensed bundles; future release builds automatically include both `LICENSE` and `THIRD_PARTY_NOTICES.md` inside both the portable ZIP and PowerShell installer-script bundle.

## 1. Deployment Baseline & Runtime Prerequisites

AI File Organizer uses **Unpackaged Win32 deployment (`WindowsPackageType=None`)** configured as **fully self-contained** (`SelfContained=true`, `WindowsAppSDKSelfContained=true`) for **`win-x64`**:

- **Supported OS Baseline:** Actively serviced Windows 11 (`24H2 Enterprise/Education`, `25H2`, `26H2+` x64; verified on Build `26300`). Windows App SDK binary compile floor is `10.0.17763.0`.
- **Architecture:** **`win-x64`** (`ARM64` is not built or verified in `v0.9.0-rc.3`).
- **Deliverable Format:** `v0.9.0-rc.3` ships as a **portable ZIP archive** and a **PowerShell per-user installer-script bundle** (not an `.exe` / Inno Setup executable; `packaging\AIFileOrganizer.iss` is an optional template for CI environments with Inno Setup 6).
- **Offline / Clean-Machine Prerequisites:** **None.** Both `.NET 10` runtime binaries and `Microsoft.WindowsAppSDK 2.7.0` native framework binaries are bundled app-locally inside the release payload. No Administrator rights, Store account, or separate Windows App Runtime download are required.
- **Signing Status:** Local Release Candidate (`v0.9.0-rc.3`) binaries are **unsigned**. Windows SmartScreen may display an "Unknown Publisher" prompt if transferred across machines or downloaded from the internet until signed with an authentic Authenticode publisher certificate.

---

## 2. Installing or Upgrading (Per-User, No Admin Required)

### Option A: Per-User PowerShell Installer Bundle
1. Extract or open `AIFileOrganizer-0.9.0-rc.3-win-x64-installer\`.
2. Run **`Install.cmd`** (or execute in PowerShell):
   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-AIFileOrganizer.ps1
   ```
   *(Optional: pass `-SkipShortcut` to omit creating the Start Menu shortcut. Neither the installer nor uninstaller accepts caller-provided install, registry, shortcut, or data paths.)*
3. **Path-Safety Guards (`PackagingGuards.ps1`):** Files install exclusively into **`%LocalAppData%\Programs\AIFileOrganizer`**, and a per-user **Installed Apps** entry is registered under `HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AIFileOrganizer`. The installer refuses drive roots, profile roots, `%LocalAppData%` / `%AppData%` roots, NTFS junctions / reparse points (including `Programs` and `Start Menu\Programs` ancestors), unrecognized existing directories without `.afo-install-root` (or matching HKCU `InstallLocation` + executable), or upgrades while the target binary is running.
4. **Upgrading:** Close AI File Organizer if running, then run the newer `Install-AIFileOrganizer.ps1`. App binaries are replaced in place without recursively clearing unrelated directories, while user databases and DPAPI secrets in `%LocalAppData%\AIFileOrganizer` remain untouched. *(No automatic background updater exists; updates are manual.)*

### Option B: Portable ZIP
1. Extract `AIFileOrganizer-0.9.0-rc.3-win-x64-portable.zip` to any user-writable folder.
2. Run **`AIFileOrganizer.App.exe`**. User data still persists cleanly in `%LocalAppData%\AIFileOrganizer` (or `%AFO_DATA_DIR%` when set for isolated QA).

---

## 3. Uninstalling

- **Default (Preserves History & Credentials):**
  Run **AI File Organizer** uninstall from Windows *Settings > Installed Apps* or execute:
  ```powershell
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$env:LocalAppData\Programs\AIFileOrganizer\Uninstall-AIFileOrganizer.ps1"
  ```
  This verifies the app-specific path and `.afo-install-root` / HKCU registration (refusing unrecognized directories or reparse points), then removes installed binaries, Start Menu shortcut, and the `HKCU` uninstall entry while preserving `%LocalAppData%\AIFileOrganizer\` (`organizer.db` and `secrets.dpapi`).
- **Explicit Full Data Removal:**
  Pass `-RemoveUserData` to delete `%LocalAppData%\AIFileOrganizer` as well (validated against drive/profile/LocalAppData roots and reparse points):
  ```powershell
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$env:LocalAppData\Programs\AIFileOrganizer\Uninstall-AIFileOrganizer.ps1" -RemoveUserData
  ```

---

## 4. Reproducible Release Build & Checksum Verification

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File packaging\Build-Release.ps1 -Version 0.9.0-rc.3 -RuntimeIdentifier win-x64
```

`Build-Release.ps1` never deletes existing contents under `artifacts\release\` and refuses to overwrite an existing versioned bundle, ZIP, or checksum manifest. Outputs (ignored by `.gitignore` under `artifacts\release\`):
- `AIFileOrganizer-<version>-win-x64-portable.zip` (includes `LICENSE` and `THIRD_PARTY_NOTICES.md` at archive root)
- `AIFileOrganizer-<version>-win-x64-installer\` (`LICENSE`, `THIRD_PARTY_NOTICES.md`, `payload\` containing `LICENSE` and `THIRD_PARTY_NOTICES.md`, `Install.cmd`, `Install-AIFileOrganizer.ps1`, `Uninstall-AIFileOrganizer.ps1`, `PackagingGuards.ps1`)
- `CHECKSUMS-<version>-win-x64.sha256` (SHA-256 digests + byte sizes; verify via `Get-FileHash -Algorithm SHA256`)

An optional Inno Setup 6 script template (`packaging\AIFileOrganizer.iss`) is also checked in for future CI environments where Inno Setup is available.
