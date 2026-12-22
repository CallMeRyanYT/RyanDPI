<#
.SYNOPSIS
    Ultra-fast RyanPrivacy Windows build, test, parallel package, secret audit, and GitHub Release pipeline.
.DESCRIPTION
    Eliminates every build/release bottleneck:
    - Single-pass `dotnet test -c Release` (builds RyanDPI once + runs all xUnit tests)
    - Strips any stale `win-x64\` publish folder bloat (keeps Portable zip ~70 MB instead of 214 MB!)
    - Packages Portable ZIP (native tar.exe -a -cf) and Inno Setup EXE (multi-threaded lzma2/fast) IN PARALLEL
    - Enforces strict zero-secret / zero-.conf Git audit before publishing
#>
[CmdletBinding()]
param(
    [string]$Version = "",
    [switch]$SkipTests,
    [switch]$PublishRelease,
    [string]$ReleaseTitle = "",
    [string]$NotesFile = ""
)

$ErrorActionPreference = 'Stop'
$swTotal = [System.Diagnostics.Stopwatch]::StartNew()
$repoRoot = $PSScriptRoot
Push-Location $repoRoot

function Start-NativeAsync {
    param([string]$FilePath, [string]$Arguments)
    $resolved = if (Test-Path $FilePath) { $FilePath } else { (Get-Command $FilePath -ErrorAction Stop).Source }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $resolved
    $psi.Arguments = $Arguments
    $psi.WorkingDirectory = $repoRoot
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    return [System.Diagnostics.Process]::Start($psi)
}

try {
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $Version = (Get-Content (Join-Path $repoRoot 'VERSION') -Raw).Trim()
    }
    Write-Host "=== RyanPrivacy Fast Release Pipeline (v$Version) ===" -ForegroundColor Cyan

    # 0. Remove any leftover self-contained win-x64 publish subfolder that bloats Portable ZIP by +325 MB
    $relDir = Join-Path $repoRoot 'src\RyanDPI\bin\Release\net8.0-windows'
    $staleWinX64 = Join-Path $relDir 'win-x64'
    if (Test-Path $staleWinX64) {
        Write-Host "[CLEAN] Removing stale win-x64 subfolder from Release output..." -ForegroundColor Yellow
        Remove-Item -Path $staleWinX64 -Recurse -Force
    }

    # 1. Single-pass Build + Test (builds RyanDPI.csproj once as a dependency of RyanPrivacy.Tests!)
    $swBuild = [System.Diagnostics.Stopwatch]::StartNew()
    if ($SkipTests) {
        dotnet build src\RyanDPI\RyanDPI.csproj -c Release --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed ($LASTEXITCODE)" }
    } else {
        dotnet test tests\RyanPrivacy.Tests\RyanPrivacy.Tests.csproj -c Release --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet test failed ($LASTEXITCODE)" }
    }
    $swBuild.Stop()
    Write-Host ("[OK] Build & Test finished in {0:F1}s" -f $swBuild.Elapsed.TotalSeconds) -ForegroundColor Green

    $exeVer = (Get-Item (Join-Path $relDir 'RyanPrivacy.exe')).VersionInfo.FileVersion
    Write-Host "[OK] RyanPrivacy.exe FileVersion = $exeVer"

    # 2. Parallel Packaging: Native tar.exe Portable ZIP + Multi-threaded Inno Setup EXE simultaneously!
    $swPack = [System.Diagnostics.Stopwatch]::StartNew()
    $distDir = Join-Path $repoRoot 'dist'
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null

    $zipPath = Join-Path $distDir "RyanPrivacy-Portable-Windows-$Version.zip"
    $setupPath = Join-Path $distDir "RyanPrivacy-Setup-Windows-$Version.exe"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

    $iscc = Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
    if (-not (Test-Path $iscc)) { $iscc = 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe' }
    if (-not (Test-Path $iscc)) { throw "Inno Setup 6 ISCC.exe not found." }

    # Explicit clean file list for Portable ZIP (zero accidental bloat!)
    $portableItems = @(
        'RyanPrivacy.exe',
        'RyanPrivacy.dll',
        'RyanPrivacy.deps.json',
        'RyanPrivacy.runtimeconfig.json',
        'res',
        'Prerequisites'
    ) | Where-Object { Test-Path (Join-Path $relDir $_) }

    $issPath = Join-Path $repoRoot 'src\RyanDPI-Setup.iss'
    $tarArgStr = "-a -c -f `"$zipPath`" -C `"$relDir`" " + (($portableItems | ForEach-Object { "`"$_`"" }) -join ' ')
    $issArgStr = "/Q `"/DMyAppVersion=$Version`" `"$issPath`""

    $zipProc = Start-NativeAsync -FilePath 'tar.exe' -Arguments $tarArgStr
    $issProc = Start-NativeAsync -FilePath $iscc -Arguments $issArgStr

    $zipProc.WaitForExit()
    $issProc.WaitForExit()
    if ($zipProc.ExitCode -ne 0) { throw "tar.exe portable zip failed (exit $($zipProc.ExitCode))" }
    if ($issProc.ExitCode -ne 0) { throw "ISCC.exe setup compile failed (exit $($issProc.ExitCode))" }

    $swPack.Stop()
    $tarSecs = [math]::Round(($zipProc.ExitTime - $zipProc.StartTime).TotalSeconds, 1)
    $issSecs = [math]::Round(($issProc.ExitTime - $issProc.StartTime).TotalSeconds, 1)
    $setupMb = [math]::Round((Get-Item $setupPath).Length / 1MB, 2)
    $zipMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 2)
    Write-Host ("[OK] Parallel packaging finished in {0:F1}s (tar.exe={1}s, ISCC={2}s) | Setup={3} MB | Portable={4} MB" -f $swPack.Elapsed.TotalSeconds, $tarSecs, $issSecs, $setupMb, $zipMb) -ForegroundColor Green

    # 3. Secret & .conf Audit
    $prevPref = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $confTracked = git ls-files '*.conf'
    $confCount = (@($confTracked | Where-Object { $_ })).Count
    git grep -q 'yNknzFDU'
    $k1 = $LASTEXITCODE
    git grep -q 'YFVWl+zH'
    $k2 = $LASTEXITCODE
    $ErrorActionPreference = $prevPref
    if ($confCount -gt 0 -or $k1 -eq 0 -or $k2 -eq 0) {
        throw "SECRET AUDIT FAILED! trackedConf=$confCount key1Exit=$k1 key2Exit=$k2"
    }
    Write-Host "[OK] Secret audit PASSED (0 tracked .conf, 0 private keys)" -ForegroundColor Green

    # 4. Optional GitHub Release publish / replace assets
    if ($PublishRelease) {
        $swRel = [System.Diagnostics.Stopwatch]::StartNew()
        $tag = "v$Version"
        if ([string]::IsNullOrWhiteSpace($ReleaseTitle)) { $ReleaseTitle = "RyanPrivacy $tag" }

        $prevPref2 = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        gh release view $tag -R CallMeRyanYT/RyanDPI 1>$null 2>$null
        $relExists = ($LASTEXITCODE -eq 0)
        $ErrorActionPreference = $prevPref2

        if ($relExists) {
            Write-Host "[INFO] Release $tag already exists — updating assets in parallel (--clobber)..." -ForegroundColor Cyan
        } else {
            Write-Host "[INFO] Creating draft release $tag for atomic parallel upload..." -ForegroundColor Cyan
            $ghArgs = @('release', 'create', $tag, '-R', 'CallMeRyanYT/RyanDPI', '--draft', '--title', $ReleaseTitle)
            if (-not [string]::IsNullOrWhiteSpace($NotesFile) -and (Test-Path $NotesFile)) {
                $ghArgs += @('--notes-file', $NotesFile)
            } else {
                $ghArgs += @('--generate-notes')
            }
            & gh @ghArgs
            if ($LASTEXITCODE -ne 0) { throw "gh release create failed ($LASTEXITCODE)" }
        }

        # Upload Setup EXE and Portable ZIP concurrently to saturate upstream bandwidth
        $up1Arg = "release upload `"$tag`" `"$setupPath`" -R CallMeRyanYT/RyanDPI --clobber"
        $up2Arg = "release upload `"$tag`" `"$zipPath`" -R CallMeRyanYT/RyanDPI --clobber"
        $up1 = Start-NativeAsync -FilePath 'gh' -Arguments $up1Arg
        $up2 = Start-NativeAsync -FilePath 'gh' -Arguments $up2Arg
        $up1.WaitForExit()
        $up2.WaitForExit()
        if ($up1.ExitCode -ne 0) { throw "gh release upload (Setup EXE) failed ($($up1.ExitCode))" }
        if ($up2.ExitCode -ne 0) { throw "gh release upload (Portable ZIP) failed ($($up2.ExitCode))" }

        if ($relExists) {
            if (-not [string]::IsNullOrWhiteSpace($NotesFile) -and (Test-Path $NotesFile)) {
                gh release edit $tag -R CallMeRyanYT/RyanDPI --title $ReleaseTitle --notes-file $NotesFile
            }
        } else {
            gh release edit $tag -R CallMeRyanYT/RyanDPI --draft=false
            if ($LASTEXITCODE -ne 0) { throw "gh release publish (--draft=false) failed ($LASTEXITCODE)" }
        }
        $swRel.Stop()
        Write-Host ("[OK] GitHub Release $tag live in {0:F1}s" -f $swRel.Elapsed.TotalSeconds) -ForegroundColor Green
    }

    $swTotal.Stop()
    Write-Host ("=== DONE in {0:F1}s ===" -f $swTotal.Elapsed.TotalSeconds) -ForegroundColor Cyan
}
finally {
    Pop-Location
}
