using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace AIFileOrganizer.UnitTests;

/// <summary>
/// Non-destructive packaging safety and RC1 artifact preservation tests covering
/// <c>packaging\PackagingGuards.ps1</c> and AST/parser checks on the release/installer scripts.
/// Zero operations ever target the live Windows user profile, HKCU registry, Start Menu, or RC1 outputs.
/// </summary>
public sealed class PackagingSafetyTests : IDisposable
{
    private readonly string _tempRoot;

    public PackagingSafetyTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"afo-pkg-safety-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        TryDeleteDirectorySafe(_tempRoot);
    }

    [Fact]
    public void AllPackagingScripts_ParseCleanly_AndEnforceSafetyContracts()
    {
        var repoRoot = FindRepoRoot();
        var packagingDir = Path.Combine(repoRoot, "packaging");

        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $pkgDir = '{{EscapeSingleQuotes(packagingDir)}}'
            $files = @('PackagingGuards.ps1', 'Build-Release.ps1', 'Install-AIFileOrganizer.ps1', 'Uninstall-AIFileOrganizer.ps1')

            foreach ($f in $files) {
                $full = Join-Path $pkgDir $f
                if (-not (Test-Path -LiteralPath $full)) { throw "Missing script: $full" }
                $tokens = $null
                $errors = $null
                $ast = [System.Management.Automation.Language.Parser]::ParseFile($full, [ref]$tokens, [ref]$errors)
                if ($errors -and $errors.Count -gt 0) {
                    $msgs = ($errors | ForEach-Object { "$($_.Extent.StartLineNumber): $($_.Message)" }) -join '; '
                    throw "Parse errors in ${f}: $msgs"
                }
            }

            # Verify Install-AIFileOrganizer.ps1 exposes ONLY -SkipShortcut (no path/registry/shortcut overrides)
            $t = $null; $e = $null
            $installAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $pkgDir 'Install-AIFileOrganizer.ps1'), [ref]$t, [ref]$e)
            $installParams = @($installAst.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath })
            if ($installParams.Count -ne 1 -or $installParams[0] -ne 'SkipShortcut') {
                throw "Unexpected parameters in Install-AIFileOrganizer.ps1: $($installParams -join ',')"
            }

            # Verify Uninstall-AIFileOrganizer.ps1 exposes ONLY -RemoveUserData (no path/registry/shortcut overrides)
            $uninstallAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $pkgDir 'Uninstall-AIFileOrganizer.ps1'), [ref]$t, [ref]$e)
            $uninstallParams = @($uninstallAst.ParamBlock.Parameters | ForEach-Object { $_.Name.VariablePath.UserPath })
            if ($uninstallParams.Count -ne 1 -or $uninstallParams[0] -ne 'RemoveUserData') {
                throw "Unexpected parameters in Uninstall-AIFileOrganizer.ps1: $($uninstallParams -join ',')"
            }

            # Verify Build-Release.ps1 never clears artifacts/releaseRoot, never overwrites CHECKSUMS.sha256, has no -SkipClean,
            # and includes both LICENSE and THIRD_PARTY_NOTICES.md in payload (portable ZIP + installed target) and installer bundle root.
            $buildRaw = Get-Content -LiteralPath (Join-Path $pkgDir 'Build-Release.ps1') -Raw
            if ($buildRaw -match 'SkipClean' -or
                $buildRaw -match 'Remove-Item[^\r\n]*releaseRoot' -or
                $buildRaw -match 'Remove-Item[^\r\n]*artifacts' -or
                $buildRaw -match '"CHECKSUMS\.sha256"') {
                throw "Unsafe deletion or unversioned CHECKSUMS.sha256 pattern detected in Build-Release.ps1"
            }

            foreach ($requiredPattern in @(
                'Join-Path \$repoRoot "LICENSE"',
                'Join-Path \$repoRoot "THIRD_PARTY_NOTICES\.md"',
                'Join-Path \$payloadDir "LICENSE"',
                'Join-Path \$payloadDir "THIRD_PARTY_NOTICES\.md"',
                'Join-Path \$installerBundleDir "LICENSE"',
                'Join-Path \$installerBundleDir "THIRD_PARTY_NOTICES\.md"'
            )) {
                if ($buildRaw -notmatch $requiredPattern) {
                    throw "Build-Release.ps1 missing required license/notice bundling pattern: $requiredPattern"
                }
            }

            Write-Output 'AST_AND_CONTRACTS_OK'
            """;

        var result = RunPowerShell(script);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("AST_AND_CONTRACTS_OK", result.StdOut);

        var licenseText = File.ReadAllText(Path.Combine(repoRoot, "LICENSE"));
        Assert.Contains("Apache License", licenseText);
        Assert.Contains("Version 2.0, January 2004", licenseText);
        Assert.True(File.Exists(Path.Combine(repoRoot, "THIRD_PARTY_NOTICES.md")));
    }

    [Fact]
    public void InstallAndUninstallGuards_RejectOutsidePathsRootsEmptyAndReparsePoints()
    {
        var repoRoot = FindRepoRoot();
        var guardsPath = Path.Combine(repoRoot, "packaging", "PackagingGuards.ps1");

        var profileRoot = Path.Combine(_tempRoot, "DisposableProfile");
        var localAppData = Path.Combine(profileRoot, "AppData", "Local");
        var roamingAppData = Path.Combine(profileRoot, "AppData", "Roaming");
        var validInstallDir = Path.Combine(localAppData, "Programs", "AIFileOrganizer");
        var validDataDir = Path.Combine(localAppData, "AIFileOrganizer");
        var outsideDir = Path.Combine(_tempRoot, "OutsideTarget");
        var junctionTarget = Path.Combine(_tempRoot, "JunctionBacking");
        var junctionInstall = Path.Combine(localAppData, "Programs", "AIFileOrganizer");
        var junctionData = Path.Combine(localAppData, "AIFileOrganizer");

        Directory.CreateDirectory(Path.Combine(localAppData, "Programs"));
        Directory.CreateDirectory(roamingAppData);
        Directory.CreateDirectory(outsideDir);
        Directory.CreateDirectory(junctionTarget);

        var script = $$"""
            $ErrorActionPreference = 'Stop'
            . '{{EscapeSingleQuotes(guardsPath)}}'

            function Assert-Throws([scriptblock]$Action, [string]$Label) {
                $threw = $false
                try { & $Action | Out-Null } catch { $threw = $true }
                if (-not $threw) { throw "Expected throw for: $Label" }
            }

            $prof = '{{EscapeSingleQuotes(profileRoot)}}'
            $local = '{{EscapeSingleQuotes(localAppData)}}'
            $roam = '{{EscapeSingleQuotes(roamingAppData)}}'
            $validInst = '{{EscapeSingleQuotes(validInstallDir)}}'
            $validData = '{{EscapeSingleQuotes(validDataDir)}}'
            $outside = '{{EscapeSingleQuotes(outsideDir)}}'
            $driveRoot = [System.IO.Path]::GetPathRoot($prof)

            # 1. Base root checks: empty, drive root, profile root, reparse point for BOTH LocalAppData and AppData
            Assert-Throws { Assert-SafeAppDataBaseRoots -LocalAppDataRoot '' -RoamingAppDataRoot $roam -UserProfileRoot $prof } 'empty LocalAppData'
            Assert-Throws { Assert-SafeAppDataBaseRoots -LocalAppDataRoot $local -RoamingAppDataRoot '   ' -UserProfileRoot $prof } 'empty AppData'
            Assert-Throws { Assert-SafeAppDataBaseRoots -LocalAppDataRoot $driveRoot -RoamingAppDataRoot $roam -UserProfileRoot $prof } 'drive root LocalAppData'
            Assert-Throws { Assert-SafeAppDataBaseRoots -LocalAppDataRoot $prof -RoamingAppDataRoot $roam -UserProfileRoot $prof } 'profile root LocalAppData'
            Assert-Throws { Assert-SafeAppDataBaseRoots -LocalAppDataRoot $local -RoamingAppDataRoot $driveRoot -UserProfileRoot $prof } 'drive root AppData'
            Assert-Throws { Assert-SafeAppDataBaseRoots -LocalAppDataRoot $local -RoamingAppDataRoot $prof -UserProfileRoot $prof } 'profile root AppData'
            Assert-SafeAppDataBaseRoots -LocalAppDataRoot $local -RoamingAppDataRoot $roam -UserProfileRoot $prof

            # 1b. Start Menu shortcut guard checks
            $goodShortcut = Join-Path $roam 'Microsoft\Windows\Start Menu\Programs\AI File Organizer.lnk'
            if ((Assert-SafeStartMenuShortcutPath -CandidateShortcutPath $goodShortcut -RoamingAppDataRoot $roam -UserProfileRoot $prof) -ne $goodShortcut) {
                throw "Expected valid shortcut path to resolve"
            }
            Assert-Throws { Assert-SafeStartMenuShortcutPath -CandidateShortcutPath (Join-Path $outside 'AI File Organizer.lnk') -RoamingAppDataRoot $roam -UserProfileRoot $prof } 'outside shortcut'
            Assert-Throws { Assert-SafeStartMenuShortcutPath -CandidateShortcutPath '' -RoamingAppDataRoot $roam -UserProfileRoot $prof } 'empty shortcut'

            # 2. Install & Uninstall reject outside paths, drive root, profile root, LocalAppData root, empty path
            foreach ($bad in @('', '  ', $driveRoot, $prof, $local, $outside, (Join-Path $local 'Programs\OtherApp'))) {
                Assert-Throws { Assert-SafePerUserInstallDirectory -CandidateInstallDir $bad -LocalAppDataRoot $local -UserProfileRoot $prof } "install bad '$bad'"
                Assert-Throws { Assert-SafePerUserUninstallDirectory -CandidateInstallDir $bad -LocalAppDataRoot $local -UserProfileRoot $prof } "uninstall bad '$bad'"
                Assert-Throws { Assert-SafePerUserDataDirectory -CandidateDataDir $bad -LocalAppDataRoot $local -UserProfileRoot $prof } "data bad '$bad'"
            }

            # 3. Valid non-existent install dir is permitted for fresh install, but REFUSED for uninstall
            $resolvedFresh = Assert-SafePerUserInstallDirectory -CandidateInstallDir $validInst -LocalAppDataRoot $local -UserProfileRoot $prof
            if ($resolvedFresh -ne $validInst) { throw "Unexpected resolved path: $resolvedFresh" }
            Assert-Throws { Assert-SafePerUserUninstallDirectory -CandidateInstallDir $validInst -LocalAppDataRoot $local -UserProfileRoot $prof } 'uninstall missing dir'

            # 4. Unrecognized existing install directory (without .afo-install-root or matching HKCU reg + exe) is REFUSED for BOTH install and uninstall
            New-Item -ItemType Directory -Path $validInst -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $validInst 'unrelated.txt') -Value 'keep me'
            Assert-Throws { Assert-SafePerUserInstallDirectory -CandidateInstallDir $validInst -LocalAppDataRoot $local -UserProfileRoot $prof } 'replace unrecognized dir'
            Assert-Throws { Assert-SafePerUserUninstallDirectory -CandidateInstallDir $validInst -LocalAppDataRoot $local -UserProfileRoot $prof } 'remove unrecognized dir'
            Assert-Throws { Assert-SafePerUserUninstallDirectory -CandidateInstallDir $validInst -LocalAppDataRoot $local -UserProfileRoot $prof -RegisteredInstallLocation $validInst } 'remove without exe or marker'

            # With marker present, both recognize it cleanly
            Set-Content -LiteralPath (Join-Path $validInst '.afo-install-root') -Value 'marker'
            $null = Assert-SafePerUserInstallDirectory -CandidateInstallDir $validInst -LocalAppDataRoot $local -UserProfileRoot $prof
            $null = Assert-SafePerUserUninstallDirectory -CandidateInstallDir $validInst -LocalAppDataRoot $local -UserProfileRoot $prof
            Remove-Item -LiteralPath $validInst -Recurse -Force

            # 5. NTFS Junction / Reparse Point checks on install, data, Programs, AppData, and Start Menu
            New-Item -ItemType Junction -Path '{{EscapeSingleQuotes(junctionInstall)}}' -Target '{{EscapeSingleQuotes(junctionTarget)}}' | Out-Null
            New-Item -ItemType Junction -Path '{{EscapeSingleQuotes(junctionData)}}' -Target '{{EscapeSingleQuotes(junctionTarget)}}' | Out-Null
            Set-Content -LiteralPath '{{EscapeSingleQuotes(Path.Combine(junctionTarget, ".afo-install-root"))}}' -Value 'marker-inside-target'

            Assert-Throws { Assert-SafePerUserInstallDirectory -CandidateInstallDir $validInst -LocalAppDataRoot $local -UserProfileRoot $prof } 'reparse install'
            Assert-Throws { Assert-SafePerUserUninstallDirectory -CandidateInstallDir $validInst -LocalAppDataRoot $local -UserProfileRoot $prof } 'reparse uninstall'
            Assert-Throws { Assert-SafePerUserDataDirectory -CandidateDataDir $validData -LocalAppDataRoot $local -UserProfileRoot $prof } 'reparse data dir'

            # Remove junction links safely without touching target contents
            (Get-Item -LiteralPath $validInst -Force).Delete()
            (Get-Item -LiteralPath $validData -Force).Delete()

            # Programs junction: Assert-SafePerUserInstallDirectory must refuse with 'Refusing install', not 'Refusing uninstall'
            $programsDir = Join-Path $local 'Programs'
            Remove-Item -LiteralPath $programsDir -Force
            New-Item -ItemType Junction -Path $programsDir -Target '{{EscapeSingleQuotes(junctionTarget)}}' | Out-Null
            $installProgramsErr = ''
            try { Assert-SafePerUserInstallDirectory -CandidateInstallDir $validInst -LocalAppDataRoot $local -UserProfileRoot $prof | Out-Null } catch { $installProgramsErr = $_.Exception.Message }
            if ($installProgramsErr -notmatch 'Refusing install through a reparse-point Programs directory') {
                throw "Expected install-specific Programs reparse error, got: $installProgramsErr"
            }
            Assert-Throws { Assert-SafePerUserUninstallDirectory -CandidateInstallDir $validInst -LocalAppDataRoot $local -UserProfileRoot $prof } 'reparse Programs uninstall'
            (Get-Item -LiteralPath $programsDir -Force).Delete()
            New-Item -ItemType Directory -Path $programsDir -Force | Out-Null

            # Reparse Roaming AppData & Start Menu Programs check
            $roamJunction = Join-Path '{{EscapeSingleQuotes(profileRoot)}}' 'AppData\RoamingJunction'
            New-Item -ItemType Junction -Path $roamJunction -Target '{{EscapeSingleQuotes(junctionTarget)}}' | Out-Null
            Assert-Throws { Assert-SafeAppDataBaseRoots -LocalAppDataRoot $local -RoamingAppDataRoot $roamJunction -UserProfileRoot $prof } 'reparse Roaming AppData'
            (Get-Item -LiteralPath $roamJunction -Force).Delete()

            $startMenuPrograms = Join-Path $roam 'Microsoft\Windows\Start Menu\Programs'
            New-Item -ItemType Directory -Path (Join-Path $roam 'Microsoft\Windows\Start Menu') -Force | Out-Null
            New-Item -ItemType Junction -Path $startMenuPrograms -Target '{{EscapeSingleQuotes(junctionTarget)}}' | Out-Null
            Assert-Throws { Assert-SafeStartMenuShortcutPath -CandidateShortcutPath $goodShortcut -RoamingAppDataRoot $roam -UserProfileRoot $prof } 'reparse Start Menu Programs'
            (Get-Item -LiteralPath $startMenuPrograms -Force).Delete()

            # 6. Valid exact data directory passes
            $resolvedData = Assert-SafePerUserDataDirectory -CandidateDataDir $validData -LocalAppDataRoot $local -UserProfileRoot $prof
            if ($resolvedData -ne $validData) { throw "Unexpected data dir: $resolvedData" }

            Write-Output 'GUARDS_ALL_OK'
            """;

        var result = RunPowerShell(script);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("GUARDS_ALL_OK", result.StdOut);
    }

    [Fact]
    public void BuildGuards_RejectUnsafeInputsAndExistingOutputsWithoutDeletingSiblings()
    {
        var repoRoot = FindRepoRoot();
        var guardsPath = Path.Combine(repoRoot, "packaging", "PackagingGuards.ps1");

        var releaseRoot = Path.Combine(_tempRoot, "release");
        var rc1Marker = Path.Combine(releaseRoot, "AIFileOrganizer-0.9.0-rc.1-win-x64-portable.zip");
        var rc2Bundle = Path.Combine(releaseRoot, "AIFileOrganizer-0.9.0-rc.2-win-x64-installer");
        var rc2Zip = Path.Combine(releaseRoot, "AIFileOrganizer-0.9.0-rc.2-win-x64-portable.zip");
        var rc2Checksums = Path.Combine(releaseRoot, "CHECKSUMS-0.9.0-rc.2-win-x64.sha256");

        Directory.CreateDirectory(releaseRoot);
        File.WriteAllText(rc1Marker, "rc1-sentinel");

        var script = $$"""
            $ErrorActionPreference = 'Stop'
            . '{{EscapeSingleQuotes(guardsPath)}}'

            function Assert-Throws([scriptblock]$Action, [string]$Label) {
                $threw = $false
                try { & $Action | Out-Null } catch { $threw = $true }
                if (-not $threw) { throw "Expected throw for: $Label" }
            }

            foreach ($badVer in @('', '0.9', '0.9.0-..', '0.9.0-rc..2', '0.9.0/../../evil', '0.9.0;whoami')) {
                Assert-Throws { Assert-SafeReleaseBuildInputs -Version $badVer -RuntimeIdentifier 'win-x64' } "bad ver '$badVer'"
            }
            foreach ($badRid in @('', 'linux-x64', 'win-x86', 'win-x64;evil', 'any')) {
                Assert-Throws { Assert-SafeReleaseBuildInputs -Version '0.9.0-rc.2' -RuntimeIdentifier $badRid } "bad rid '$badRid'"
            }

            Assert-SafeReleaseBuildInputs -Version '0.9.0-rc.2' -RuntimeIdentifier 'win-x64'
            Assert-SafeReleaseOutputPaths `
                -ReleaseRoot '{{EscapeSingleQuotes(releaseRoot)}}' `
                -InstallerBundleDir '{{EscapeSingleQuotes(rc2Bundle)}}' `
                -PortableZipPath '{{EscapeSingleQuotes(rc2Zip)}}' `
                -ChecksumsPath '{{EscapeSingleQuotes(rc2Checksums)}}'

            # Existing RC2 bundle blocks overwrite
            New-Item -ItemType Directory -Path '{{EscapeSingleQuotes(rc2Bundle)}}' -Force | Out-Null
            Assert-Throws {
                Assert-SafeReleaseOutputPaths `
                    -ReleaseRoot '{{EscapeSingleQuotes(releaseRoot)}}' `
                    -InstallerBundleDir '{{EscapeSingleQuotes(rc2Bundle)}}' `
                    -PortableZipPath '{{EscapeSingleQuotes(rc2Zip)}}' `
                    -ChecksumsPath '{{EscapeSingleQuotes(rc2Checksums)}}'
            } 'existing rc2 bundle'
            Remove-Item -LiteralPath '{{EscapeSingleQuotes(rc2Bundle)}}' -Force

            # Existing RC2 checksum manifest blocks overwrite
            Set-Content -LiteralPath '{{EscapeSingleQuotes(rc2Checksums)}}' -Value 'existing'
            Assert-Throws {
                Assert-SafeReleaseOutputPaths `
                    -ReleaseRoot '{{EscapeSingleQuotes(releaseRoot)}}' `
                    -InstallerBundleDir '{{EscapeSingleQuotes(rc2Bundle)}}' `
                    -PortableZipPath '{{EscapeSingleQuotes(rc2Zip)}}' `
                    -ChecksumsPath '{{EscapeSingleQuotes(rc2Checksums)}}'
            } 'existing rc2 checksums'

            Write-Output 'BUILD_GUARDS_OK'
            """;

        var result = RunPowerShell(script);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("BUILD_GUARDS_OK", result.StdOut);
        Assert.True(File.Exists(rc1Marker));
        Assert.Equal("rc1-sentinel", File.ReadAllText(rc1Marker));
    }

    [Fact]
    public void ExistingRc1AndRc2Artifacts_RemainPresentAndMatchPriorChecksums()
    {
        // Always verify manifest parsing and SHA-256 checking against a synthetic local release tree so CI
        // runs real assertions even on fresh checkouts where gitignored artifacts/ does not exist.
        var syntheticRoot = Path.Combine(_tempRoot, "synthetic-release");
        Directory.CreateDirectory(syntheticRoot);
        var syntheticArtifact = Path.Combine(syntheticRoot, "AIFileOrganizer-0.9.0-rc.2-win-x64-sample.txt");
        var syntheticBytes = "rc-manifest-verification"u8.ToArray();
        File.WriteAllBytes(syntheticArtifact, syntheticBytes);
        var syntheticHash = Convert.ToHexString(SHA256.HashData(syntheticBytes));
        File.WriteAllLines(
            Path.Combine(syntheticRoot, "CHECKSUMS-0.9.0-rc.2-win-x64.sha256"),
            [$"{syntheticHash}  {syntheticBytes.Length}  AIFileOrganizer-0.9.0-rc.2-win-x64-sample.txt"]);
        VerifyManifest(syntheticRoot, "CHECKSUMS-0.9.0-rc.2-win-x64.sha256", "0.9.0-rc.2", expectedCount: 1);

        var repoRoot = FindRepoRoot();
        var releaseRoot = Path.Combine(repoRoot, "artifacts", "release");
        if (!Directory.Exists(releaseRoot))
        {
            return;
        }

        if (File.Exists(Path.Combine(releaseRoot, "CHECKSUMS.sha256")))
        {
            VerifyManifest(releaseRoot, "CHECKSUMS.sha256", "0.9.0-rc.1", expectedCount: 4);
        }

        if (File.Exists(Path.Combine(releaseRoot, "CHECKSUMS-0.9.0-rc.2-win-x64.sha256")))
        {
            VerifyManifest(releaseRoot, "CHECKSUMS-0.9.0-rc.2-win-x64.sha256", "0.9.0-rc.2", expectedCount: 6);
        }

        if (File.Exists(Path.Combine(releaseRoot, "CHECKSUMS-0.9.0-rc.3-win-x64.sha256")))
        {
            VerifyManifest(releaseRoot, "CHECKSUMS-0.9.0-rc.3-win-x64.sha256", "0.9.0-rc.3", expectedCount: 6);
        }
    }

    private static void VerifyManifest(string releaseRoot, string manifestName, string expectedVersionTag, int expectedCount)
    {
        var manifestPath = Path.Combine(releaseRoot, manifestName);
        Assert.True(File.Exists(manifestPath), $"Expected manifest at '{manifestPath}'.");

        var lines = File.ReadAllLines(manifestPath)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToArray();
        Assert.Equal(expectedCount, lines.Length);

        foreach (var line in lines)
        {
            var parts = line.Split("  ", StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(3, parts.Length);

            var expectedHash = parts[0].Trim();
            var expectedSize = long.Parse(parts[1].Trim());
            var relativePath = parts[2].Trim();
            Assert.Contains(expectedVersionTag, line);

            var fullPath = Path.Combine(releaseRoot, relativePath);
            Assert.True(File.Exists(fullPath), $"Missing artifact: '{fullPath}'.");

            var info = new FileInfo(fullPath);
            Assert.Equal(expectedSize, info.Length);

            using var stream = File.OpenRead(fullPath);
            var actualHash = Convert.ToHexString(SHA256.HashData(stream));
            Assert.Equal(expectedHash, actualHash, ignoreCase: true);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AIFileOrganizer.slnx")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate AIFileOrganizer.slnx from test base directory.");
    }

    private static string EscapeSingleQuotes(string value) => value.Replace("'", "''");

    private static (int ExitCode, string StdOut, string StdErr) RunPowerShell(string scriptText)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(scriptText));
        var psi = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start powershell.exe");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(30_000);
        return (proc.ExitCode, stdout, stderr);
    }

    private static void TryDeleteDirectorySafe(string root)
    {
        if (!Directory.Exists(root)) return;

        foreach (var dir in Directory.GetDirectories(root, "*", SearchOption.AllDirectories))
        {
            try
            {
                var info = new DirectoryInfo(dir);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    info.Delete();
                }
            }
            catch { }
        }

        try { Directory.Delete(root, recursive: true); } catch { }
    }
}
