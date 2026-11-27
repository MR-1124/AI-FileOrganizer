param(
    [switch]$SkipShortcut
)

$ErrorActionPreference = 'Stop'

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$guardsPath = Join-Path $scriptRoot "PackagingGuards.ps1"
if (-not (Test-Path -LiteralPath $guardsPath)) {
    throw "Required packaging guard module missing: '$guardsPath'."
}
. $guardsPath

Assert-SafeAppDataBaseRoots -LocalAppDataRoot $env:LocalAppData -RoamingAppDataRoot $env:AppData -UserProfileRoot $env:USERPROFILE

$payloadDir = Join-Path $scriptRoot "payload"
$uninstallerSource = Join-Path $scriptRoot "Uninstall-AIFileOrganizer.ps1"
$InstallDir = Join-Path $env:LocalAppData "Programs\AIFileOrganizer"
$StartMenuShortcutPath = Join-Path $env:AppData "Microsoft\Windows\Start Menu\Programs\AI File Organizer.lnk"
$UninstallRegistryKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AIFileOrganizer"

if (-not (Test-Path -LiteralPath (Join-Path $payloadDir "AIFileOrganizer.App.exe"))) {
    throw "Installer payload missing: '$payloadDir\AIFileOrganizer.App.exe' not found."
}

$registeredInstall = $null
if (Test-Path -LiteralPath $UninstallRegistryKey) {
    $registeredInstall = (Get-ItemProperty -LiteralPath $UninstallRegistryKey -Name InstallLocation -ErrorAction SilentlyContinue).InstallLocation
}
$resolvedInstallDir = Assert-SafePerUserInstallDirectory `
    -CandidateInstallDir $InstallDir `
    -LocalAppDataRoot $env:LocalAppData `
    -UserProfileRoot $env:USERPROFILE `
    -RegisteredInstallLocation ([string]$registeredInstall)
$targetExe = Join-Path $resolvedInstallDir "AIFileOrganizer.App.exe"

# Ensure running instance from target install directory is not locking binaries before upgrade/install
$running = Get-Process -Name "AIFileOrganizer.App" -ErrorAction SilentlyContinue | Where-Object {
    try { $_.Path -eq $targetExe } catch { $false }
}
if ($running) {
    throw "AI File Organizer is currently running from '$targetExe'. Close the application cleanly before installing or upgrading."
}

Write-Host "Installing AI File Organizer (v0.9.0-rc.3, unpackaged per-user self-contained) to '$resolvedInstallDir'..."
New-Item -ItemType Directory -Path $resolvedInstallDir -Force | Out-Null

# Replace only files supplied by this release payload. Do not recursively clear the install directory.
Copy-Item -Path (Join-Path $payloadDir "*") -Destination $resolvedInstallDir -Recurse -Force
Copy-Item -Path $guardsPath -Destination (Join-Path $resolvedInstallDir "PackagingGuards.ps1") -Force
if (Test-Path -LiteralPath $uninstallerSource) {
    Copy-Item -Path $uninstallerSource -Destination (Join-Path $resolvedInstallDir "Uninstall-AIFileOrganizer.ps1") -Force
}
Set-Content -LiteralPath (Join-Path $resolvedInstallDir ".afo-install-root") -Value "AI File Organizer managed install directory" -Encoding ASCII

# Register per-user HKCU Uninstall entry (no Administrator elevation required)
$regParent = Split-Path -Parent $UninstallRegistryKey
if (-not (Test-Path $regParent)) {
    New-Item -Path $regParent -Force | Out-Null
}
New-Item -Path $UninstallRegistryKey -Force | Out-Null

$installedUninstaller = Join-Path $resolvedInstallDir "Uninstall-AIFileOrganizer.ps1"
$uninstallCmd = "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$installedUninstaller`""
$payloadKb = [int]((Get-ChildItem -Path $resolvedInstallDir -Recurse -File | Measure-Object -Property Length -Sum).Sum / 1KB)

Set-ItemProperty -Path $UninstallRegistryKey -Name "DisplayName" -Value "AI File Organizer (Preview RC)"
Set-ItemProperty -Path $UninstallRegistryKey -Name "DisplayVersion" -Value "0.9.0-rc.3"
Set-ItemProperty -Path $UninstallRegistryKey -Name "Publisher" -Value "AI File Organizer"
Set-ItemProperty -Path $UninstallRegistryKey -Name "InstallLocation" -Value $resolvedInstallDir
Set-ItemProperty -Path $UninstallRegistryKey -Name "DisplayIcon" -Value $targetExe
Set-ItemProperty -Path $UninstallRegistryKey -Name "UninstallString" -Value $uninstallCmd
Set-ItemProperty -Path $UninstallRegistryKey -Name "EstimatedSize" -Value $payloadKb -Type DWord
Set-ItemProperty -Path $UninstallRegistryKey -Name "NoModify" -Value 1 -Type DWord
Set-ItemProperty -Path $UninstallRegistryKey -Name "NoRepair" -Value 1 -Type DWord

if (-not $SkipShortcut) {
    $resolvedShortcutPath = Assert-SafeStartMenuShortcutPath `
        -CandidateShortcutPath $StartMenuShortcutPath `
        -RoamingAppDataRoot $env:AppData `
        -UserProfileRoot $env:USERPROFILE
    $shortcutDir = Split-Path -Parent $resolvedShortcutPath
    if (-not (Test-Path -LiteralPath $shortcutDir)) {
        New-Item -ItemType Directory -Path $shortcutDir -Force | Out-Null
    }
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($resolvedShortcutPath)
    $shortcut.TargetPath = $targetExe
    $shortcut.WorkingDirectory = $resolvedInstallDir
    $shortcut.Description = "AI File Organizer - Safe Desktop Staging Workbench"
    $shortcut.Save()
}

Write-Host "Install complete. User database and credentials remain preserved in '$env:LocalAppData\AIFileOrganizer'."
