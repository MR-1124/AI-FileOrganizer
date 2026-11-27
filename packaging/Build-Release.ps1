param(
    [string]$Configuration = "Release",
    [string]$RuntimeIdentifier = "win-x64",
    [string]$Version = "0.9.0-rc.3"
)

$ErrorActionPreference = 'Stop'

$guardsPath = Join-Path $PSScriptRoot "PackagingGuards.ps1"
if (-not (Test-Path -LiteralPath $guardsPath)) {
    throw "Required packaging guard module not found: '$guardsPath'."
}
. $guardsPath

Assert-SafeReleaseBuildInputs -Version $Version -RuntimeIdentifier $RuntimeIdentifier

$repoRoot = Split-Path -Parent $PSScriptRoot
$appProject = Join-Path $repoRoot "src\AIFileOrganizer.App\AIFileOrganizer.App.csproj"
$noticesFile = Join-Path $repoRoot "THIRD_PARTY_NOTICES.md"
$releaseNotesSource = Join-Path $repoRoot "docs\RELEASE_NOTES_v$Version.md"
if (-not (Test-Path -LiteralPath $releaseNotesSource)) {
    throw "Release notes file not found for version '$Version': '$releaseNotesSource'."
}

$releaseRoot = Join-Path $repoRoot "artifacts\release"
$installerBundleDir = Join-Path $releaseRoot "AIFileOrganizer-$Version-$RuntimeIdentifier-installer"
$payloadDir = Join-Path $installerBundleDir "payload"
$portableZipPath = Join-Path $releaseRoot "AIFileOrganizer-$Version-$RuntimeIdentifier-portable.zip"
$checksumsPath = Join-Path $releaseRoot "CHECKSUMS-$Version-$RuntimeIdentifier.sha256"

# Never recursively clear the artifacts directory. Use a new versioned staging directory;
# refuse to overwrite an existing release candidate or manifest so prior artifacts remain untouched.
Assert-SafeReleaseOutputPaths `
    -ReleaseRoot $releaseRoot `
    -InstallerBundleDir $installerBundleDir `
    -PortableZipPath $portableZipPath `
    -ChecksumsPath $checksumsPath
New-Item -ItemType Directory -Path $payloadDir -Force | Out-Null

Write-Host "Publishing self-contained unpackaged Release binary ($RuntimeIdentifier)..."
& dotnet publish $appProject `
    -c $Configuration `
    -r $RuntimeIdentifier `
    -p:Platform=x64 `
    -p:SelfContained=true `
    -p:WindowsAppSDKSelfContained=true `
    -o $payloadDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Remove debug symbol files (.pdb) from release payload
Get-ChildItem -Path $payloadDir -Recurse -Include *.pdb | Remove-Item -Force

# Copy mandatory notices and release notes
Copy-Item -Path $noticesFile -Destination (Join-Path $payloadDir "THIRD_PARTY_NOTICES.md") -Force
Copy-Item -Path $releaseNotesSource -Destination (Join-Path $payloadDir "RELEASE_NOTES.md") -Force

# Hygiene verification: forbid accidental DBs, DPAPI vaults, keys, env files, or model weights in payload
$forbidden = Get-ChildItem -Path $payloadDir -Recurse -File | Where-Object {
    $_.Extension -in @('.db', '.db-wal', '.db-shm', '.dpapi', '.key', '.pfx', '.pem', '.gguf', '.onnx', '.bin') -or
    $_.Name -like '.env*' -or
    $_.Name -like '*secret*'
}
if ($forbidden) {
    $names = ($forbidden | Select-Object -ExpandProperty FullName) -join ', '
    throw "Release payload hygiene check FAILED: found forbidden artifact(s): $names"
}

# Stage installer wrapper scripts and shared path guards
Copy-Item -Path $guardsPath -Destination (Join-Path $installerBundleDir "PackagingGuards.ps1") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Install-AIFileOrganizer.ps1") -Destination (Join-Path $installerBundleDir "Install-AIFileOrganizer.ps1") -Force
Copy-Item -Path (Join-Path $PSScriptRoot "Uninstall-AIFileOrganizer.ps1") -Destination (Join-Path $installerBundleDir "Uninstall-AIFileOrganizer.ps1") -Force

$installCmd = @"
@echo off
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install-AIFileOrganizer.ps1"
"@
Set-Content -Path (Join-Path $installerBundleDir "Install.cmd") -Value $installCmd -Encoding ASCII

# Package self-contained portable ZIP (guaranteed non-existent by Assert-SafeReleaseOutputPaths)
Compress-Archive -Path (Join-Path $payloadDir "*") -DestinationPath $portableZipPath -CompressionLevel Optimal

# Generate SHA-256 checksum manifest
$lines = @()
foreach ($artifact in @(
    $portableZipPath,
    (Join-Path $payloadDir "AIFileOrganizer.App.exe"),
    (Join-Path $installerBundleDir "PackagingGuards.ps1"),
    (Join-Path $installerBundleDir "Install-AIFileOrganizer.ps1"),
    (Join-Path $installerBundleDir "Uninstall-AIFileOrganizer.ps1"),
    (Join-Path $installerBundleDir "Install.cmd")
)) {
    $h = Get-FileHash -Path $artifact -Algorithm SHA256
    $size = (Get-Item $artifact).Length
    $rel = $artifact.Substring($releaseRoot.TrimEnd('\').Length + 1)
    $lines += "$($h.Hash)  $size  $rel"
}
Set-Content -Path $checksumsPath -Value $lines -Encoding UTF8

Write-Host "Release candidate staged cleanly in '$releaseRoot':"
$lines | ForEach-Object { Write-Host "  $_" }
