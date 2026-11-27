# Shared non-destructive packaging path and input validation guards for AI File Organizer.
# Sourced by Build-Release.ps1, Install-AIFileOrganizer.ps1, and Uninstall-AIFileOrganizer.ps1.

function Test-ReparsePointPath {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return $false
    }

    $item = Get-Item -LiteralPath $Path -Force
    return (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)
}

function Assert-SafeReleaseBuildInputs {
    param(
        [string]$Version,
        [string]$RuntimeIdentifier
    )

    if ([string]::IsNullOrWhiteSpace($Version) -or
        $Version -notmatch '^\d+\.\d+\.\d+(-[A-Za-z0-9]+(\.[A-Za-z0-9]+)*)?$') {
        throw "Invalid release version '$Version'."
    }

    if ([string]::IsNullOrWhiteSpace($RuntimeIdentifier) -or
        $RuntimeIdentifier -notmatch '^win-(x64|arm64)$') {
        throw "Unsupported or unsafe runtime identifier '$RuntimeIdentifier'."
    }
}

function Assert-SafeReleaseOutputPaths {
    param(
        [Parameter(Mandatory = $true)][string]$ReleaseRoot,
        [Parameter(Mandatory = $true)][string]$InstallerBundleDir,
        [Parameter(Mandatory = $true)][string]$PortableZipPath,
        [Parameter(Mandatory = $true)][string]$ChecksumsPath
    )

    if (Test-Path -LiteralPath $ReleaseRoot) {
        if (Test-ReparsePointPath -Path $ReleaseRoot) {
            throw "Refusing release output through a reparse point: '$ReleaseRoot'."
        }
    }
    if (Test-Path -LiteralPath $InstallerBundleDir) {
        throw "Release staging directory already exists: '$InstallerBundleDir'. Choose a new -Version or archive it manually."
    }
    if (Test-Path -LiteralPath $PortableZipPath) {
        throw "Portable artifact already exists: '$PortableZipPath'. Choose a new -Version or archive it manually."
    }
    if (Test-Path -LiteralPath $ChecksumsPath) {
        throw "Checksum manifest already exists: '$ChecksumsPath'. Choose a new -Version or archive it manually."
    }
}

function Assert-SafeAppDataBaseRoots {
    param(
        [string]$LocalAppDataRoot,
        [string]$RoamingAppDataRoot,
        [string]$UserProfileRoot = $env:USERPROFILE
    )

    foreach ($entry in @(
        @{ Name = 'LocalAppData'; Value = $LocalAppDataRoot },
        @{ Name = 'AppData'; Value = $RoamingAppDataRoot }
    )) {
        $label = $entry.Name
        $candidate = $entry.Value
        if ([string]::IsNullOrWhiteSpace($candidate)) {
            throw "$label path cannot be empty."
        }

        $resolved = [System.IO.Path]::GetFullPath($candidate).TrimEnd('\')
        $driveRoot = [System.IO.Path]::GetPathRoot($resolved).TrimEnd('\')
        if ([string]::Equals($resolved, $driveRoot, [StringComparison]::OrdinalIgnoreCase)) {
            throw "$label cannot resolve to a drive root: '$resolved'."
        }
        if (-not [string]::IsNullOrWhiteSpace($UserProfileRoot)) {
            $resolvedProfile = [System.IO.Path]::GetFullPath($UserProfileRoot).TrimEnd('\')
            if ([string]::Equals($resolved, $resolvedProfile, [StringComparison]::OrdinalIgnoreCase)) {
                throw "$label cannot resolve to the user profile root: '$resolved'."
            }
        }
        if (Test-ReparsePointPath -Path $resolved) {
            throw "Refusing operation through a reparse-point $label directory: '$resolved'."
        }
    }
}

function Assert-SafeStartMenuShortcutPath {
    param(
        [string]$CandidateShortcutPath,
        [string]$RoamingAppDataRoot,
        [string]$UserProfileRoot = $env:USERPROFILE
    )

    if ([string]::IsNullOrWhiteSpace($CandidateShortcutPath) -or [string]::IsNullOrWhiteSpace($RoamingAppDataRoot)) {
        throw "Refusing empty Start Menu shortcut or AppData path."
    }

    $resolvedShortcut = [System.IO.Path]::GetFullPath($CandidateShortcutPath)
    $expectedShortcut = [System.IO.Path]::GetFullPath((Join-Path $RoamingAppDataRoot "Microsoft\Windows\Start Menu\Programs\AI File Organizer.lnk"))
    if (-not [string]::Equals($resolvedShortcut, $expectedShortcut, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing Start Menu shortcut outside dedicated per-user Programs folder '$expectedShortcut'."
    }

    foreach ($sub in @("Microsoft", "Microsoft\Windows", "Microsoft\Windows\Start Menu", "Microsoft\Windows\Start Menu\Programs")) {
        $ancestor = [System.IO.Path]::GetFullPath((Join-Path $RoamingAppDataRoot $sub)).TrimEnd('\')
        if (Test-ReparsePointPath -Path $ancestor) {
            throw "Refusing Start Menu shortcut operation through a reparse point: '$ancestor'."
        }
    }

    if (Test-ReparsePointPath -Path $resolvedShortcut) {
        throw "Refusing Start Menu shortcut operation on a reparse point: '$resolvedShortcut'."
    }

    return $resolvedShortcut
}

function Assert-SafeAppLeafPath {
    param(
        [string]$CandidatePath,
        [string]$ExpectedExactPath,
        [string]$LocalAppDataRoot,
        [string]$UserProfileRoot,
        [string]$OperationLabel
    )

    if ([string]::IsNullOrWhiteSpace($CandidatePath) -or [string]::IsNullOrWhiteSpace($LocalAppDataRoot)) {
        throw "Refusing empty path for $OperationLabel."
    }

    $resolvedCandidate = [System.IO.Path]::GetFullPath($CandidatePath).TrimEnd('\')
    $resolvedExpected = [System.IO.Path]::GetFullPath($ExpectedExactPath).TrimEnd('\')
    $resolvedLocal = [System.IO.Path]::GetFullPath($LocalAppDataRoot).TrimEnd('\')
    $driveRoot = [System.IO.Path]::GetPathRoot($resolvedCandidate).TrimEnd('\')

    if ([string]::Equals($resolvedCandidate, $driveRoot, [StringComparison]::OrdinalIgnoreCase) -or
        [string]::IsNullOrWhiteSpace((Split-Path -Leaf $resolvedCandidate))) {
        throw "Refusing to use a drive root or empty directory for ${OperationLabel}: '$resolvedCandidate'."
    }

    if ([string]::Equals($resolvedCandidate, $resolvedLocal, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to target LocalAppData root directly for ${OperationLabel}: '$resolvedCandidate'."
    }

    if (-not [string]::IsNullOrWhiteSpace($UserProfileRoot)) {
        $resolvedProfile = [System.IO.Path]::GetFullPath($UserProfileRoot).TrimEnd('\')
        if ([string]::Equals($resolvedCandidate, $resolvedProfile, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to target user profile root for ${OperationLabel}: '$resolvedCandidate'."
        }
    }

    if (-not [string]::Equals($resolvedCandidate, $resolvedExpected, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing $OperationLabel outside the dedicated per-user application directory '$resolvedExpected'."
    }

    if (Test-ReparsePointPath -Path $resolvedCandidate) {
        throw "Refusing $OperationLabel through a reparse point: '$resolvedCandidate'."
    }

    return $resolvedCandidate
}

function Assert-SafePerUserInstallDirectory {
    param(
        [string]$CandidateInstallDir,
        [string]$LocalAppDataRoot,
        [string]$UserProfileRoot = $env:USERPROFILE,
        [string]$RegisteredInstallLocation = $null
    )

    if ([string]::IsNullOrWhiteSpace($CandidateInstallDir) -or [string]::IsNullOrWhiteSpace($LocalAppDataRoot)) {
        throw "Refusing empty path for install."
    }

    $expectedInstallDir = Join-Path $LocalAppDataRoot "Programs\AIFileOrganizer"
    $resolvedInstallDir = Assert-SafeAppLeafPath `
        -CandidatePath $CandidateInstallDir `
        -ExpectedExactPath $expectedInstallDir `
        -LocalAppDataRoot $LocalAppDataRoot `
        -UserProfileRoot $UserProfileRoot `
        -OperationLabel "install"

    $programsDir = [System.IO.Path]::GetFullPath((Join-Path $LocalAppDataRoot "Programs")).TrimEnd('\')
    if (Test-ReparsePointPath -Path $programsDir) {
        throw "Refusing install through a reparse-point Programs directory: '$programsDir'."
    }

    if (Test-Path -LiteralPath $resolvedInstallDir) {
        $targetExe = Join-Path $resolvedInstallDir "AIFileOrganizer.App.exe"
        $hasMarker = Test-Path -LiteralPath (Join-Path $resolvedInstallDir ".afo-install-root")
        $hasRegisteredExe = [string]::Equals([string]$RegisteredInstallLocation, $resolvedInstallDir, [StringComparison]::OrdinalIgnoreCase) -and
            (Test-Path -LiteralPath $targetExe)

        if (-not ($hasMarker -or $hasRegisteredExe)) {
            throw "Refusing to replace an existing directory that is not a recognized AI File Organizer installation: '$resolvedInstallDir'."
        }
    }

    return $resolvedInstallDir
}

function Assert-SafePerUserUninstallDirectory {
    param(
        [string]$CandidateInstallDir,
        [string]$LocalAppDataRoot,
        [string]$UserProfileRoot = $env:USERPROFILE,
        [string]$RegisteredInstallLocation = $null
    )

    if ([string]::IsNullOrWhiteSpace($CandidateInstallDir) -or [string]::IsNullOrWhiteSpace($LocalAppDataRoot)) {
        throw "Refusing empty path for uninstall."
    }

    $expectedInstallDir = Join-Path $LocalAppDataRoot "Programs\AIFileOrganizer"
    $resolvedInstallDir = Assert-SafeAppLeafPath `
        -CandidatePath $CandidateInstallDir `
        -ExpectedExactPath $expectedInstallDir `
        -LocalAppDataRoot $LocalAppDataRoot `
        -UserProfileRoot $UserProfileRoot `
        -OperationLabel "uninstall"

    $programsDir = [System.IO.Path]::GetFullPath((Join-Path $LocalAppDataRoot "Programs")).TrimEnd('\')
    if (Test-ReparsePointPath -Path $programsDir) {
        throw "Refusing uninstall through a reparse-point Programs directory: '$programsDir'."
    }

    $targetExe = Join-Path $resolvedInstallDir "AIFileOrganizer.App.exe"
    $hasMarker = Test-Path -LiteralPath (Join-Path $resolvedInstallDir ".afo-install-root")
    $hasRegisteredExe = [string]::Equals([string]$RegisteredInstallLocation, $resolvedInstallDir, [StringComparison]::OrdinalIgnoreCase) -and
        (Test-Path -LiteralPath $targetExe)

    if (-not ($hasMarker -or $hasRegisteredExe)) {
        throw "Refusing to remove an unrecognized directory. The expected AI File Organizer install marker/registration was not found at '$resolvedInstallDir'."
    }

    return $resolvedInstallDir
}

function Assert-SafePerUserDataDirectory {
    param(
        [string]$CandidateDataDir,
        [string]$LocalAppDataRoot,
        [string]$UserProfileRoot = $env:USERPROFILE
    )

    $expectedDataDir = Join-Path $LocalAppDataRoot "AIFileOrganizer"
    return Assert-SafeAppLeafPath `
        -CandidatePath $CandidateDataDir `
        -ExpectedExactPath $expectedDataDir `
        -LocalAppDataRoot $LocalAppDataRoot `
        -UserProfileRoot $UserProfileRoot `
        -OperationLabel "user-data removal"
}
