# External Release Validation Handoff — AI File Organizer `v0.9.0-rc.4`

> [!IMPORTANT]
> **`v0.9.0-rc.4` is an unsigned local Release Candidate (`win-x64`) pending external validation.**  
> Prior local `v0.9.0-rc.1`, `v0.9.0-rc.2`, and `v0.9.0-rc.3` archives pre-dated root [LICENSE](../../LICENSE) (`Apache-2.0`) and **must not** be distributed as licensed release bundles (their historical artifacts and checksums remain preserved unchanged). `v0.9.0-rc.4` bundles both `LICENSE` and `THIRD_PARTY_NOTICES.md` inside every deliverable.  
> Local `Release` build and automated verification (`166 / 166` tests, PowerShell 5.1 guard/AST checks, checksum manifests, payload hygiene, legal-notice bundling checks, and isolated `AFO_DATA_DIR` EXE launch) passed on the build host. **External clean-VM install/upgrade/uninstall, interactive desktop accessibility/DPI checks, physical multi-volume interruption, authentic Authenticode signing, and Windows SmartScreen reputation remain `Not verified`.** Do **not** sign off for public release while any required gate below is `Not verified`.

---

## Deliverable Baseline & Scope

- **Candidate Tag:** `v0.9.0-rc.4` (supersedes pre-license [`v0.9.0-rc.3`](../RELEASE_NOTES_v0.9.0-rc.3.md), [`v0.9.0-rc.2`](../RELEASE_NOTES_v0.9.0-rc.2.md), and [`v0.9.0-rc.1`](../RELEASE_NOTES_v0.9.0-rc.1.md); prior RC directories and manifests in `artifacts\release\` must remain untouched).
- **Target Architecture & OS:** `win-x64` (`ARM64` deferred/unverified) on actively serviced Windows 11 (`24H2 Enterprise/Education`, `25H2`, `26H2+`).
- **Deployment Model:** Unpackaged Win32 (`WindowsPackageType=None`), self-contained (`SelfContained=true`, `WindowsAppSDKSelfContained=true` — bundles `.NET 10` and `Microsoft.WindowsAppSDK 2.7.0` app-locally).
- **Deliverable Formats:**
  - **Portable ZIP archive:** `AIFileOrganizer-0.9.0-rc.4-win-x64-portable.zip` (`101,060,788` bytes; includes `LICENSE` and `THIRD_PARTY_NOTICES.md` at archive root)
  - **PowerShell installer-script bundle:** `AIFileOrganizer-0.9.0-rc.4-win-x64-installer\` (`LICENSE`, `THIRD_PARTY_NOTICES.md`, `payload\`, `PackagingGuards.ps1`, `Install-AIFileOrganizer.ps1`, `Uninstall-AIFileOrganizer.ps1`, `Install.cmd`) — **not** an `.exe` / Inno Setup executable
  - **Checksum Manifest:** `CHECKSUMS-0.9.0-rc.4-win-x64.sha256`
- **Reference Docs:** [README](../../README.md) · [Release Notes v0.9.0-rc.4](../RELEASE_NOTES_v0.9.0-rc.4.md) · [Install & Update Guide](INSTALL_AND_UPDATE.md) · [User Data & Recovery Guide](USER_DATA_AND_RECOVERY.md) · [Data Handling Reference](DATA_HANDLING.md) · [ADR 0001](../architecture/decisions/0001-stack-and-platform.md) · [Test Strategy](../testing/TEST_STRATEGY.md)

---

## 1. Artifact Integrity Verification

Run in a clean read-only PowerShell session against `artifacts\release\` **without deleting or modifying RC1, RC2, RC3, or RC4 files**:

- [ ] **Verify RC4 manifest hashes & exact byte sizes** (`CHECKSUMS-0.9.0-rc.4-win-x64.sha256`):
  ```powershell
  $rel = ".\artifacts\release"
  Get-Content (Join-Path $rel "CHECKSUMS-0.9.0-rc.4-win-x64.sha256") | ForEach-Object {
      if ($_ -match '^([0-9A-Fa-f]{64})\s+(\d+)\s+(.+)$') {
          $p = Join-Path $rel $matches[3].Trim()
          $h = (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash
          $s = (Get-Item -LiteralPath $p).Length
          [PSCustomObject]@{ File = $matches[3].Trim(); SizeMatch = ($s -eq [int64]$matches[2]); HashMatch = ($h -ieq $matches[1]) }
      }
  }
  ```
- [ ] **Confirm expected RC4 hashes & formats (portable ZIP + PowerShell installer bundle, no `.exe` setup binary):**
  - `AIFileOrganizer-0.9.0-rc.4-win-x64-portable.zip` — `101060788` bytes — `B31E8374712210AFE1C8BEE41C0EB97EE16BB63586F8B7410595CA5FFCE33E95`
  - `AIFileOrganizer-0.9.0-rc.4-win-x64-installer\payload\AIFileOrganizer.App.exe` — `302592` bytes — `8E7042292435D4DE80A50946739B2BC560024CBBFB27E1E91B8C060F591BF691`
  - `AIFileOrganizer-0.9.0-rc.4-win-x64-installer\LICENSE` — `11358` bytes — `CFC7749B96F63BD31C3C42B5C471BF756814053E847C10F3EB003417BC523D30`
  - `AIFileOrganizer-0.9.0-rc.4-win-x64-installer\THIRD_PARTY_NOTICES.md` — `1646` bytes — `0C6D8578CEBFA68E1E8292FF169FB510F715BE84CB277A983F2D1842209142EB`
  - `AIFileOrganizer-0.9.0-rc.4-win-x64-installer\PackagingGuards.ps1` — `10754` bytes — `29DFFCB85A145AB0369C3011B7F7E9C71505CE1C4D39E8CF00D36B7C17494768`
  - `AIFileOrganizer-0.9.0-rc.4-win-x64-installer\Install-AIFileOrganizer.ps1` — `5042` bytes — `DCFA659830F257C5FD017F44D18D6CF76CF548BA8325E0354B362F26E526F087`
  - `AIFileOrganizer-0.9.0-rc.4-win-x64-installer\Uninstall-AIFileOrganizer.ps1` — `2913` bytes — `187A73CE326F7FCD2BE13FF758C116AFBC40D99CA2E4C7D6EC67752DBED1FE67`
  - `AIFileOrganizer-0.9.0-rc.4-win-x64-installer\Install.cmd` — `102` bytes — `637A657BEC5541AEDB02F965D9A8B9F385FD49F4F20F57BA7AB70151176EF65D`
- [ ] **Confirm historical RC1, RC2, and RC3 manifests remain unchanged:** verify `CHECKSUMS.sha256` (`4/4`), `CHECKSUMS-0.9.0-rc.2-win-x64.sha256` (`6/6`), and `CHECKSUMS-0.9.0-rc.3-win-x64.sha256` (`6/6`) report zero missing or mismatched files.
- [ ] **Inspect portable ZIP and installer bundle hygiene & legal notices:** confirm canonical `LICENSE` (`Apache-2.0`), `THIRD_PARTY_NOTICES.md`, and RC4 `RELEASE_NOTES.md` are present at portable ZIP root (`payload\`) and `LICENSE` + `THIRD_PARTY_NOTICES.md` are present at the PowerShell installer-script bundle root, `AIFileOrganizer.App.exe` / `AIFileOrganizer.App.dll` `ProductVersion` is `0.9.0-rc.4`, and zero `.db`, `.db-wal`, `.db-shm`, `.dpapi`, `.key`, `.pfx`, `.pem`, `.env*`, `*secret*`, `.gguf`, `.onnx`, test fixtures, or `.pdb` symbols exist.

---

## 2. Clean Windows 11 VM Installation, Upgrade & Uninstall

> [!WARNING]
> **Never execute `Install-AIFileOrganizer.ps1` or `Uninstall-AIFileOrganizer.ps1` against a developer workstation's active Windows profile.** Run exclusively inside a clean, snapshotted virtual machine or Windows Sandbox instance.

### Pre-Test Setup
1. Provision a clean **Windows 11 x64** (`24H2` / `25H2` / `26H2+`) VM with **no `.NET SDK`, no Visual Studio, and no separately installed Windows App Runtime**.
2. Sign in as a **standard (non-Administrator) user** and record `winver` / `[System.Environment]::OSVersion`.
3. **Take a clean VM snapshot** before copying any artifacts.
4. Copy only the RC4 deliverables plus synthetic disposable sample files (no real personal documents, real API keys, or model weights).

### Execution Steps & Expected Behavior
- [ ] **Portable launch (`AIFileOrganizer-0.9.0-rc.4-win-x64-portable.zip`):**
  - Extract to a user-writable VM folder (e.g., `C:\Users\<vmuser>\Desktop\AFO-Portable`) and confirm `LICENSE` and `THIRD_PARTY_NOTICES.md` exist at the extracted root.
  - Run `AIFileOrganizer.App.exe`. Verify the WinUI 3 shell opens without missing `.NET` or Windows App SDK runtime errors, displays `v0.9.0-rc.4 · Release Candidate`, and creates state only under `%LocalAppData%\AIFileOrganizer`. Close the app cleanly.
- [ ] **Per-user installer install (`Install.cmd` / `Install-AIFileOrganizer.ps1`):**
  - Run `Install.cmd` (or `powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-AIFileOrganizer.ps1`) as a standard user with **no UAC elevation**.
  - Verify install target is `%LocalAppData%\Programs\AIFileOrganizer` with `.afo-install-root`, `LICENSE`, `THIRD_PARTY_NOTICES.md`, `PackagingGuards.ps1`, `Uninstall-AIFileOrganizer.ps1`, and payload binaries (`549` files).
  - Verify Start Menu shortcut `%AppData%\Microsoft\Windows\Start Menu\Programs\AI File Organizer.lnk` and `HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AIFileOrganizer` (`DisplayVersion = 0.9.0-rc.4`).
  - Launch from the Start Menu shortcut and verify normal startup.
- [ ] **In-place upgrade & running-lock guard:**
  - Leave `AIFileOrganizer.App.exe` running and run `Install-AIFileOrganizer.ps1` — verify it **refuses cleanly** while running.
  - Close the app, place a simulated prior `.afo-install-root` / sentinel or re-run `Install-AIFileOrganizer.ps1` over the existing `%LocalAppData%\Programs\AIFileOrganizer` installation — verify binaries update cleanly while existing `%LocalAppData%\AIFileOrganizer\organizer.db` (and any test `secrets.dpapi` entry if created) remains untouched.
- [ ] **Repair / crash-recovery expectation check:**
  - Confirm manual upgrade/re-install is documented (`NoModify = 1`, `NoRepair = 1` in HKCU uninstall metadata) and verify interrupted-intent recovery (`JournalRecoveryService`) leaves source files intact on restart if tested on disposable data.
- [ ] **Default uninstall (data-preserving):**
  - Uninstall via Windows *Settings > Installed Apps* or `powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$env:LocalAppData\Programs\AIFileOrganizer\Uninstall-AIFileOrganizer.ps1"`.
  - Verify `%LocalAppData%\Programs\AIFileOrganizer`, Start Menu shortcut, and HKCU uninstall key are removed, **and** `%LocalAppData%\AIFileOrganizer\organizer.db` remains intact.
- [ ] **Explicit full user-data removal (`-RemoveUserData`):**
  - Re-install via `Install-AIFileOrganizer.ps1`, confirm `%LocalAppData%\AIFileOrganizer` exists, then run `Uninstall-AIFileOrganizer.ps1 -RemoveUserData`.
  - Verify `%LocalAppData%\AIFileOrganizer` is removed and **nothing outside** `%LocalAppData%\Programs\AIFileOrganizer`, `%LocalAppData%\AIFileOrganizer`, Start Menu shortcut, and the HKCU uninstall key was modified.
- [ ] **Revert the VM snapshot** immediately after recording results.

### Clean-VM Run Log Template

| Check | Windows Build & Arch | Account Type | Exact Command / Action | Observed Result | Evidence Retained (Screenshot / Log ID) |
| :--- | :--- | :--- | :--- | :--- | :--- |
| Portable Launch | `Not verified` | `Standard user` | Launch `AIFileOrganizer.App.exe` from extracted portable folder | `Not verified` | — |
| Per-User Install | `Not verified` | `Standard user` | `.\Install.cmd` | `Not verified` | — |
| Running-Process Refusal | `Not verified` | `Standard user` | `.\Install-AIFileOrganizer.ps1` while running | `Not verified` | — |
| Upgrade Preserves Data | `Not verified` | `Standard user` | Re-run installer after closing app | `Not verified` | — |
| Default Uninstall | `Not verified` | `Standard user` | Settings > Installed Apps / `Uninstall-AIFileOrganizer.ps1` | `Not verified` | — |
| Explicit `-RemoveUserData` | `Not verified` | `Standard user` | `.\Uninstall-AIFileOrganizer.ps1 -RemoveUserData` | `Not verified` | — |

---

## 3. Safe End-to-End Workflow (Inside Disposable VM Folder Only)

Create one isolated disposable folder (for example `C:\Users\<vmuser>\Documents\AFO_Disposable_QA`) populated with harmless synthetic files (`.txt`, `.pdf`, `.docx`, `.png`, `.zip`) and an exclusion subfolder, plus one intentional filename collision pair:

- [ ] **Source selection & Exclusions:** Pick `AFO_Disposable_QA` via `FolderPicker`; verify non-destructive exclusion pattern skips the excluded subfolder.
- [ ] **Surface Scan & Cancellation:** Run Surface Scan, verify zero modification timestamps/contents change, and test Cancel cleanly stops without crashing or corrupting SQLite.
- [ ] **Deep Scan & Local-Only Default:** Run Deep Scan, confirm `Local-Only Default` posture badge is active and zero outbound network calls occur when Local/Offline rules are used (no cloud API keys required).
- [ ] **Proposals, Collision (`Skip` / `Keep Both`), Approval & Apply:**
  - Inspect `OrganizePage` and `ReviewPage`; confirm conflicting target offers only `Skip` or `Keep Both` (verify **no Delete or Overwrite option exists** and source is never clobbered).
  - Open `ApplyConfirmationDialog`, review count/constraints, explicitly approve, and wait for completion.
- [ ] **Journal, Restart Persistence & Undo:**
  - Verify `HistoryPage` records every applied move/rename cleanly.
  - Confirm nothing outside `AFO_Disposable_QA` and `%LocalAppData%\AIFileOrganizer` was modified.
  - Restart `AIFileOrganizer.App.exe`, reopen `HistoryPage`, execute **Undo** on the applied batch, and verify all original disposable files/names are restored identically.
- [ ] **Optional Hardware Check (If Multi-Drive Hardware Available):** Test cross-volume move / surprise removal on disposable external drives (`Not verified` locally; record separately if deferred).

---

## 4. Accessibility & Visual Scaling Audit (Interactive Desktop)

Run on an interactive Windows 11 desktop session across all primary pages (`ScanSetupPage`, `OrganizePage`, `ReviewPage`, `HistoryPage`, `SettingsPage`) and modal dialogs (`ApplyConfirmationDialog`, `CloudDisclosureDialog`):

- [ ] **Keyboard-Only Navigation:** Unplug/ignore mouse; use `Tab`, `Shift+Tab`, `Arrow` keys, `Space`, `Enter`, and `Esc` from `Scan Setup` -> `Organize` -> `Review` (checkbox toggle + inline destination edit) -> `ApplyConfirmationDialog` -> `History & Undo` -> `Settings`. Confirm no keyboard traps and clear focus indicators.
- [ ] **Windows Narrator Walkthrough:** Launch Narrator (`Win + Ctrl + Enter`) and verify spoken labels, role/state announcements, live scan progress announcements, error messages, dialog titles/primary warnings, and Apply/Undo completion results.
- [ ] **Accessibility Insights for Windows (or Inspect):** Run UIA tree pass across each page/dialog and confirm `0` unlabeled interactive elements, valid landmarks/headings, and contrast compliance.
- [ ] **Dialog Focus & Cancel Behavior:** Verify `Esc` / Cancel returns focus cleanly to the invoking control without triggering apply or cloud dispatch.
- [ ] **Display Scaling & Responsive Window Sizes:** Inspect every page and dialog at **`100%`**, **`150%`**, and **`200%`** DPI scaling across minimum/narrow and maximized/wide window sizes (`ReviewPage` split vs stacked layout, zero clipped buttons or overlapping text).

### Accessibility & Visual Verification Log Template

| Screen / Dialog | Keyboard Only | Narrator Speech | Accessibility Insights UIA | `100%` / `150%` / `200%` DPI + Narrow/Wide | Blocking Issues |
| :--- | :--- | :--- | :--- | :--- | :--- |
| Shell & Navigation | `Not verified` | `Not verified` | `Not verified` | `Not verified` | Requires interactive desktop / screen reader |
| `ScanSetupPage` | `Not verified` | `Not verified` | `Not verified` | `Not verified` | Requires interactive desktop / DPI session |
| `OrganizePage` & `CloudDisclosureDialog` | `Not verified` | `Not verified` | `Not verified` | `Not verified` | Requires interactive desktop / DPI session |
| `ReviewPage` & `ApplyConfirmationDialog` | `Not verified` | `Not verified` | `Not verified` | `Not verified` | Requires interactive desktop / DPI session |
| `HistoryPage` & `SettingsPage` | `Not verified` | `Not verified` | `Not verified` | `Not verified` | Requires interactive desktop / DPI session |

---

## 5. Authenticode Signing & SmartScreen Readiness

> [!CAUTION]
> **Security Rules for Signing:**
> - **Never** store, copy, commit, or request private signing keys, `.pfx` passwords, or HSM tokens in this repository or chat logs.
> - **Never** sign with a self-signed or test certificate as evidence of public release readiness. `v0.9.0-rc.4` must remain explicitly labeled **Unsigned** until an authentic publisher certificate signs a release build.
> - **Never** modify RC4 artifacts in place after signing. Because Authenticode embeds a signature inside PE executables/scripts and alters SHA-256 digests, signing final binaries requires producing a new signed release tag (for example `v0.9.0-rc.5` or `v1.0.0`) with a newly generated checksum manifest covering the signed deliverables.

1. **Secure Signing Execution (Certificate Owner Only):**
   - Run the organization's approved signing pipeline (HSM / Azure Trusted Signing / enterprise `signtool.exe` timestamped with an RFC 3161 TSA server) over all executable binaries (`.exe`, `.dll`) and PowerShell scripts (`Install-AIFileOrganizer.ps1`, `Uninstall-AIFileOrganizer.ps1`, `PackagingGuards.ps1`), then re-pack the portable ZIP and compute fresh SHA-256 checksums.
2. **Signature Verification (Independent of SmartScreen):**
   - Run `Get-AuthenticodeSignature` on `AIFileOrganizer.App.exe`, `AIFileOrganizer.App.dll`, and `.ps1` scripts; verify `Status = Valid`, authentic publisher `Subject`, valid RFC 3161 `TimeStamperCertificate`, and intact chain.
3. **Microsoft SmartScreen Reputation Verification (Separate Gate):**
   - Valid Authenticode signatures do **not** automatically grant SmartScreen reputation unless using a qualifying reputation-established EV/Trusted Signing certificate or accumulated download telemetry.
   - Verify Mark-of-the-Web (`Zone.Identifier`) launch behavior on a clean Windows 11 VM for downloaded signed artifacts and record whether Windows Defender SmartScreen passes cleanly without an "Unrecognized app" warning.

---

## 6. External Release Sign-Off Table

*Status legend: `Passed` (verified with retained evidence), `Not verified` (pending required environment/credentials — blocks GA release), `Deferred (Post-v1)` (explicitly scoped out of v1 GA with documented release note).*

| Gate | Required Environment | Owner | Evidence to Retain | Pass Criteria | Status | Blocking Issue |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **Local Gate 0: Build, `166/166` Tests, AST Guards & RC4 Checksums** | Dev Windows 11 x64 Host (`.NET 10` / WinUI 3) | Build / Engineering | Build log, `dotnet test` (`166/166`), `CHECKSUMS-0.9.0-rc.4-win-x64.sha256`, `AFO_DATA_DIR` launch PID/HWND | `0` warnings/errors, `166/166` pass, RC1–RC4 manifests intact, `LICENSE` & `THIRD_PARTY_NOTICES.md` bundled, zero payload leaks | **Passed** *(for local RC4 verification)* | None for local gate; binaries remain unsigned |
| **Gate A: Independent Artifact Integrity Re-Check** | Maintainer Release Staging Machine | Release Maintainer | Manifest verification transcript + ZIP/payload listing | RC4 hashes & byte sizes match `CHECKSUMS-0.9.0-rc.4-win-x64.sha256`; RC1–RC3 untouched; clean payload | `Not verified` *(external re-check)* | Awaiting maintainer handoff review |
| **Gate B2: PowerShell 7 (`pwsh`) Guard Check** *(Optional if PS 7 supported)* | Windows 11 w/ PowerShell 7 installed | QA / Release Eng | `pwsh -NoProfile` parser + `PackagingSafetyTests` log | `0` parser errors, all guard tests pass under `pwsh` | `Not verified` | `pwsh.exe` not installed on local build host |
| **Gate C: Clean Windows 11 VM Install, Upgrade, Workflow & Uninstall** | Snapshotted clean Windows 11 x64 VM (standard user, no SDKs) | QA Maintainer | VM build ID, command logs, screenshots of install/HKCU/workflow/undo/uninstall + revert confirmation | Portable & installer launch, upgrade keeps DB/vault, disposable scan-to-undo succeeds, default uninstall preserves data, `-RemoveUserData` removes only app dir | `Not verified` | No Hyper-V / Windows Sandbox / VMware / VirtualBox available on local build host |
| **Gate D: Interactive Accessibility & Visual DPI (`100%`/`150%`/`200%`)** | Interactive Windows 11 desktop + Narrator + Accessibility Insights | Accessibility Reviewer / QA | Completed screen/dialog matrix, Accessibility Insights report, DPI screenshots | Keyboard-only flow complete, accurate Narrator announcements, `0` critical UIA errors, clean `100%`/`150%`/`200%` layout | `Not verified` | Interactive Narrator speech, Accessibility Insights, and live DPI visual inspection not run locally |
| **Gate E1: Authentic Authenticode Signing** | Approved HSM / Trusted Signing / enterprise `signtool` | Certificate Owner / SecOps | Signed candidate manifest, `Get-AuthenticodeSignature` outputs (subject + timestamp; zero keys) | New signed version passes `Get-AuthenticodeSignature` (`Status = Valid`) across binaries & scripts | `Not verified` | `signtool.exe` and authentic publisher signing certificate unavailable |
| **Gate E2: Windows SmartScreen Reputation** | Clean external VM downloading signed package with MOTW | Release Maintainer / QA | VM launch recording / screenshot on signed ZIP & installer | Clean launch without SmartScreen "Windows protected your PC" / "Unknown Publisher" block | `Not verified` | Blocked on Gate E1 signing + SmartScreen reputation |
| **Optional Gate F1: Physical Multi-Volume Interruption** | Two physical/USB NTFS/exFAT volumes on test machine | QA Hardware Tester | Recovery screenshots + SQLite `operation_journal` status | Surprise disconnect triggers `InterruptedRecovered` without file loss or overwrite | `Not verified` | No physical dual-volume surprise disconnect test executed locally |
| **Optional Gate F2: Live Local Ollama & Cloud Provider Smoke** | Test machine w/ local Ollama + non-prod sandbox API key | QA Maintainer | Redacted response + `CloudDisclosureDialog` screenshots | Loopback Ollama + cloud disclosure consent/abort behave per spec with zero unintended leaks | `Not verified` | No real Ollama weights or cloud API keys used in automated validation |
| **Deferred Target: `win-arm64` Packaging & Runtime** | Windows 11 ARM64 device | Future Milestone | ARM64 publish log + clean-device VM check | Parity with `win-x64` | `Deferred (Post-v1)` | No ARM64 hardware available (`win-x64` only for v1) |

> **Release Decision:** **`DO NOT RELEASE / UNSIGNED CANDIDATE ONLY`** — `v0.9.0-rc.4` must remain internal until **Gates A, C, D, E1, and E2** reach **`Passed`** with retained evidence on the final signed candidate.
