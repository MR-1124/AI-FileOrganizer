param(
    [switch]$RemoveUserData
)

$ErrorActionPreference = 'Stop'

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$guardsPath = Join-Path $scriptRoot "PackagingGuards.ps1"
if (-not (Test-Path -LiteralPath $guardsPath)) {
    throw "Required packaging guard module missing: '$guardsPath'."
}
. $guardsPath

Assert-SafeAppDataBaseRoots -LocalAppDataRoot $env:LocalAppData -RoamingAppDataRoot $env:AppData -UserProfileRoot $env:USERPROFILE

$InstallDir = Join-Path $env:LocalAppData "Programs\AIFileOrganizer"
$DataDir = Join-Path $env:LocalAppData "AIFileOrganizer"
$StartMenuShortcutPath = Join-Path $env:AppData "Microsoft\Windows\Start Menu\Programs\AI File Organizer.lnk"
$UninstallRegistryKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\AIFileOrganizer"

$registeredInstall = $null
if (Test-Path -LiteralPath $UninstallRegistryKey) {
    $registeredInstall = (Get-ItemProperty -LiteralPath $UninstallRegistryKey -Name InstallLocation -ErrorAction SilentlyContinue).InstallLocation
}
$resolvedInstallDir = Assert-SafePerUserUninstallDirectory `
    -CandidateInstallDir $InstallDir `
    -LocalAppDataRoot $env:LocalAppData `
    -UserProfileRoot $env:USERPROFILE `
    -RegisteredInstallLocation ([string]$registeredInstall)
$targetExe = Join-Path $resolvedInstallDir "AIFileOrganizer.App.exe"

$running = Get-Process -Name "AIFileOrganizer.App" -ErrorAction SilentlyContinue | Where-Object {
    try { $_.Path -eq $targetExe } catch { $false }
}
if ($running) {
    throw "AI File Organizer is currently running from '$targetExe'. Close the application cleanly before uninstalling."
}

$resolvedDataDir = $null
if ($RemoveUserData) {
    $resolvedDataDir = Assert-SafePerUserDataDirectory `
        -CandidateDataDir $DataDir `
        -LocalAppDataRoot $env:LocalAppData `
        -UserProfileRoot $env:USERPROFILE
}

$resolvedShortcutPath = Assert-SafeStartMenuShortcutPath `
    -CandidateShortcutPath $StartMenuShortcutPath `
    -RoamingAppDataRoot $env:AppData `
    -UserProfileRoot $env:USERPROFILE

if (Test-Path -LiteralPath $resolvedShortcutPath) {
    Remove-Item -LiteralPath $resolvedShortcutPath -Force
}

if (Test-Path -LiteralPath $UninstallRegistryKey) {
    Remove-Item -LiteralPath $UninstallRegistryKey -Force
}

if (Test-Path -LiteralPath $resolvedInstallDir) {
    Remove-Item -LiteralPath $resolvedInstallDir -Recurse -Force
}

Write-Host "Removed AI File Organizer binaries from '$resolvedInstallDir'."

if ($RemoveUserData -and $null -ne $resolvedDataDir) {
    if (Test-Path -LiteralPath $resolvedDataDir) {
        Remove-Item -LiteralPath $resolvedDataDir -Recurse -Force
        Write-Host "Explicit -RemoveUserData specified: removed local database and DPAPI vault at '$resolvedDataDir'."
    }
}
else {
    Write-Host "Preserved user database, journal, and DPAPI credentials at '$DataDir'. Pass -RemoveUserData to delete them explicitly."
}
