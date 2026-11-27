# ADR 0001: Technology Stack, Target Platform, and Packaging Baseline

**Status:** Accepted for Phase 2+ (Updated with Phase 2 Environment & Access Verification)  
**Date:** 2026-11-27  
**Decision Makers:** Architecture / Product Plan (Phase 1 & Phase 2 Verification)  

---

## 1. Context

AI File Organizer requires a native Windows desktop experience with:
- Responsive folder/drive picking, large virtualized review tables, split-pane diff inspection, and high-DPI accessibility.
- Local SQLite persistence, bounded concurrent file I/O, Windows-protected credential storage, and clean separation between UI, filesystem operations, and local/cloud AI providers.
- Long-term platform support without coupling to deprecated UI frameworks or bundling gigabytes of AI weights.

---

## 2. Decisions

### 2.1 UI Framework: C# + WinUI 3 + Windows App SDK
- **Decision:** Build the desktop UI in C# using **WinUI 3** and **`Microsoft.WindowsAppSDK` `2.7.0`** (the current stable release as of November 2026, released Nov 17, 2026).
- **Rationale:** Microsoft's primary recommended framework for new native Windows desktop applications. Provides native Fluent controls (`NavigationView`, `InfoBar`, `BreadcrumbBar`, Mica backdrop), modern desktop storage pickers (`Microsoft.Windows.Storage.Pickers.FolderPicker` introduced in 1.8+ and included in 2.7.0), and strong UI Automation (UIA) accessibility.
- **Alternatives Rejected:**
  - *Electron / WebView-first SPA:* Higher memory footprint, non-native file/accessibility feel, and temptation to copy generic web dashboard patterns.
  - *WPF:* Mature, but lacks built-in modern WinUI 3 Fluent styling and Windows App SDK storage/windowing primitives.

### 2.2 .NET Runtime: .NET 10 LTS
- **Decision:** Target **.NET 10 LTS** (`net10.0-windows10.0.26100.0` for the WinUI 3 app and `net10.0` for cross-layer libraries/tests).
- **Rationale:** .NET 10 (released Nov 2025) is an LTS release supported through **November 14, 2028**, providing 3 years of servicing and native compatibility with Windows App SDK 2.7.0.
- **Local Machine Verification:** `dotnet --list-sdks` reports both `10.0.404` and `11.0.100` installed (along with `Microsoft.NETCore.App 10.0.15` and `Microsoft.WindowsDesktop.App 10.0.15`), and Windows Kits `10.0.26100.0` is present. Verified in Phase 2 that `dotnet build AIFileOrganizer.slnx -p:Platform=x64` and `dotnet test` compile and run `net10.0` and `net10.0-windows10.0.26100.0` directly under the default `.NET 11.0.100` SDK with 0 warnings and 0 errors, without requiring a `global.json` pin or machine-wide SDK changes.

### 2.3 Minimum & Tested Windows OS Baseline
- **Decision:**
  - `TargetPlatformMinVersion`: **`10.0.17763.0`** (Windows 10, version 1809 — the binary compatibility floor of Windows App SDK 2.7.0).
  - **Supported & Tested Desktop Baseline:** Actively serviced **Windows 11** releases (**Windows 11 24H2 Enterprise/Education, 25H2, and 26H2+ x64**). Verified in this environment on **Windows build `26300` (`DisplayVersion` 26H2, x64)**.
- **Rationale:** Microsoft ended regular support for Windows 10 22H2 on October 14, 2025, and ended support for Windows 11 22H2 (Home/Pro Oct 2024; Enterprise Oct 2025) and 23H2 (Home/Pro Nov 2026). Promising support for end-of-life OS releases based solely on the SDK's theoretical `17763` floor would be misleading; ARM64 remains a planned target pending hardware verification in Phase 8.

### 2.4 Packaging & Access Strategy: Unpackaged Self-Contained (`WindowsPackageType=None`) Chosen
- **Decision:** Use **Unpackaged** Win32 desktop deployment (`<WindowsPackageType>None</WindowsPackageType>`) configured as **Self-Contained** for **`win-x64`** (`-p:SelfContained=true -p:WindowsAppSDKSelfContained=true`), running under the signed-in user's standard Windows token (never requesting Administrator elevation).
- **Evaluation vs Packaged MSIX:**
  - *Packaged MSIX* does **not** grant broad recursive drive/folder scanning via package identity alone; `broadFileSystemAccess` is a restricted capability requiring both a manifest declaration and manual user opt-in under Windows *Settings > Privacy & Security > File system*, plus signing certificates for local execution and AppData/Registry virtualization caveats.
  - *Unpackaged* is the simplest viable approach for scanning user-selected folders and fixed/removable drives: `Microsoft.Windows.Storage.Pickers.FolderPicker(AppWindow.Id)` works cleanly with the main window ID, drive enumeration (`DriveInfo.GetDrives()`) and directory traversal use standard `System.IO` constrained strictly by user exclusions and NTFS permissions, and local developer builds run directly without MSIX certificate setup.
- **Phase 8 Finalized Runtime & Distribution Decisions:**
  - **Self-Contained Runtime & App SDK (`WindowsAppSDKSelfContained=true` + `SelfContained=true`):** Verified via Microsoft Learn official unpackaged deployment guidance and tested `dotnet publish -c Release -r win-x64`. Bundling `.NET 10` and `Microsoft.WindowsAppSDK 2.7.0` app-locally removes clean-machine prerequisites (zero external runtime installs or admin UAC required).
  - **Architecture (`win-x64` RC; `ARM64` deferred):** `win-x64` (`v0.9.0-rc.4`, superseding pre-license `v0.9.0-rc.1`–`rc.3`) is built and verified on Windows 11 Build `26300`; `ARM64` remains unverified without ARM64 hardware.
  - **Per-User PowerShell Installer Bundle & Portable ZIP:** Because third-party installer toolchains (Inno Setup / WiX) are not installed in this environment, the release ships an audited per-user PowerShell installer-script bundle (`Install-AIFileOrganizer.ps1` / `Install.cmd` / `PackagingGuards.ps1` -> `%LocalAppData%\Programs\AIFileOrganizer`, `HKCU` Uninstall entry, Start Menu shortcut) plus `Uninstall-AIFileOrganizer.ps1` (preserving `%LocalAppData%\AIFileOrganizer` user DB & DPAPI vault by default, with strict path/reparse/marker guards and zero caller path overrides), a portable ZIP, versioned `CHECKSUMS-<version>-<rid>.sha256` manifests, and an optional Inno Setup 6 template (`packaging/AIFileOrganizer.iss`). Local RC artifacts are unsigned (Authenticode signing deferred to CI/release certificate provisioning).
  - **Secret Storage:** `ISecretStore` (`DpapiSecretStore`) uses **Windows DPAPI (`System.Security.Cryptography.ProtectedData` scoped to `CurrentUser`)** in `%LocalAppData%\AIFileOrganizer\secrets.dpapi` rather than MSIX `PasswordVault`.

### 2.5 Application Architecture & Key Libraries
- **MVVM & DI:** `CommunityToolkit.Mvvm` + `Microsoft.Extensions.DependencyInjection` + `Microsoft.Extensions.Logging` (with strict redaction filters).
- **Persistence:** `Microsoft.Data.Sqlite` (lightweight, embedded, parameterized queries, zero external DB service).
- **AI Abstraction:** Internal `IAIProvider` contract in `AIFileOrganizer.AI`, with option to use `Microsoft.Extensions.AI` or official vendor SDKs (`OpenAI`, `Anthropic`, `Google.GenAI`) inside individual adapter projects.

### 2.6 Local AI Strategy: Ollama First, Windows ML Open
- **Decision:**
  - **Phase 4 Primary Local Adapter:** Local HTTP integration with user-installed **Ollama** (`http://localhost:11434/api/chat`), with **Gemma 4 E4B** (`gemma4:e4b`) as the reference multimodal text + vision model using JSON-Schema constrained `format`.
  - **Weight Policy:** Never bundle LLM weights inside the app installer. The app remains fully functional for surface/deep scanning and manual/rule-based organization when Ollama is absent.
  - **Future Local Runtime:** Keep `IAIProvider` compatible with **Windows ML (`Microsoft.Windows.AI.MachineLearning` / ONNX Runtime)**. Adopting Windows ML for any specific model requires an explicit compatibility verification gate (ONNX model availability + CPU/GPU/NPU Execution Provider behavior on target hardware).

---

## 3. Consequences & Verification Gates

- **Positive:** Clean testability (`Core`, `Scanning`, `Execution`, and fake-provider `AI` tests run headless via `dotnet test` without launching UI); clear privacy boundary; sustainable LTS runtime.
- **Risks / Watchpoints:**
  1. Unpackaged framework-dependent builds rely on the **Windows App Runtime 2.7** (`2.7.0.0` is verified present on this machine); Phase 8 must handle clean-machine runtime/self-contained deployment cleanly.
  2. Credential storage in Phase 5 must use `CurrentUser`-scoped DPAPI rather than `PasswordVault` because the app runs unpackaged without MSIX Package Identity.
  3. Any future move to MSIX packaging would require adding `broadFileSystemAccess` privacy-setting UX and migrating DPAPI secret storage.
