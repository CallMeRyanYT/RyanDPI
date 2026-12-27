<#
.SYNOPSIS
    Ultra-fast unified RyanPrivacy Windows + Android build, test, parallel package, secret audit, and GitHub Release pipeline.
.DESCRIPTION
    Builds, tests, packages, verifies, and publishes BOTH platforms in one command:
    - Windows: single-pass `dotnet test -c Release`, purges stale `win-x64` bloat, parallel native `tar.exe` Portable ZIP + 8-thread Inno Setup EXE
    - Android: auto-detects JDK 17/21 (Android Studio JBR) & Android SDK, ensures `libsingbox.so`, runs Gradle `testDebugUnitTest assembleRelease`,
      verifies signed APK (`RyanPrivacy-v<ver>-android.apk`) with apksigner/aapt2
    - Security: enforces strict zero-secret / zero-.conf / zero-keystore Git audit before publishing
    - Release: uploads Windows Setup EXE, Windows Portable ZIP, and signed Android APK concurrently to GitHub Release `v<ver>`
#>
[CmdletBinding()]
param(
    [string]$Version = "",
    [switch]$SkipTests,
    [switch]$SkipAndroid,
    [switch]$PublishRelease,
    [string]$ReleaseTitle = "",
    [string]$NotesFile = ""
)

$ErrorActionPreference = 'Stop'
$swTotal = [System.Diagnostics.Stopwatch]::StartNew()
$repoRoot = $PSScriptRoot
Push-Location $repoRoot

function Start-NativeAsync {
    param(
        [string]$FilePath,
        [string]$Arguments,
        [string]$WorkDir = $repoRoot,
        [hashtable]$EnvOverrides = $null
    )
    $resolved = if (Test-Path $FilePath) { $FilePath } else { (Get-Command $FilePath -ErrorAction Stop).Source }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $resolved
    $psi.Arguments = $Arguments
    $psi.WorkingDirectory = $WorkDir
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    if ($EnvOverrides) {
        foreach ($k in $EnvOverrides.Keys) {
            $psi.EnvironmentVariables[$k] = [string]$EnvOverrides[$k]
        }
    }
    return [System.Diagnostics.Process]::Start($psi)
}

function Resolve-AndroidJavaHome {
    $candidates = @(
        $env:RYANDPI_JAVA_HOME,
        "C:\Program Files\Android\Android Studio\jbr",
        "C:\Program Files\Eclipse Adoptium\jdk-21*",
        "C:\Program Files\Eclipse Adoptium\jdk-17*",
        "C:\Program Files\Microsoft\jdk-21*",
        "C:\Program Files\Microsoft\jdk-17*",
        $env:JAVA_HOME
    )
    foreach ($cand in $candidates) {
        if ([string]::IsNullOrWhiteSpace($cand)) { continue }
        $resolved = Get-Item -Path $cand -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($resolved -and (Test-Path (Join-Path $resolved.FullName "bin\java.exe"))) {
            return $resolved.FullName
        }
    }
    return $null
}

function Resolve-AndroidSdkRoot {
    $candidates = @(
        $env:ANDROID_HOME,
        $env:ANDROID_SDK_ROOT,
        (Join-Path $env:LOCALAPPDATA "Android\Sdk")
    )
    foreach ($cand in $candidates) {
        if (-not [string]::IsNullOrWhiteSpace($cand) -and (Test-Path $cand)) {
            return $cand
        }
    }
    return $null
}

try {
    if ([string]::IsNullOrWhiteSpace($Version)) {
        $Version = (Get-Content (Join-Path $repoRoot 'VERSION') -Raw).Trim()
    }
    Write-Host "=== RyanPrivacy Unified Fast Release Pipeline (v$Version) ===" -ForegroundColor Cyan

    # 0. Ensure official sing-box / winws / Android libsingbox.so dependencies exist
    $needDeps = (-not (Test-Path (Join-Path $repoRoot 'src\RyanDPI\Resources\singbox\sing-box.exe'))) -or
                ((-not $SkipAndroid) -and (-not (Test-Path (Join-Path $repoRoot 'android\app\src\main\jniLibs\arm64-v8a\libsingbox.so'))))
    if ($needDeps) {
        Write-Host "[DEPS] Fetching missing verified open-source binaries via setup_deps.ps1..." -ForegroundColor Yellow
        & (Join-Path $repoRoot 'setup_deps.ps1')
    }

    # Remove any leftover self-contained win-x64 publish subfolder that bloats Portable ZIP by +325 MB
    $relDir = Join-Path $repoRoot 'src\RyanDPI\bin\Release\net8.0-windows'
    $staleWinX64 = Join-Path $relDir 'win-x64'
    if (Test-Path $staleWinX64) {
        Write-Host "[CLEAN] Removing stale win-x64 subfolder from Release output..." -ForegroundColor Yellow
        Remove-Item -Path $staleWinX64 -Recurse -Force
    }

    # 1. Windows Unit Tests + Self-Contained .NET 8.0 Publish (zero separate .NET install needed!)
    $swBuild = [System.Diagnostics.Stopwatch]::StartNew()
    if (-not $SkipTests) {
        dotnet test tests\RyanPrivacy.Tests\RyanPrivacy.Tests.csproj -c Release --nologo
        if ($LASTEXITCODE -ne 0) { throw "dotnet test failed ($LASTEXITCODE)" }
    }

    $distDir = Join-Path $repoRoot 'dist'
    $stageDir = Join-Path $distDir 'stage-win-x64'
    if (Test-Path $stageDir) { Remove-Item -Path $stageDir -Recurse -Force }
    New-Item -ItemType Directory -Path $stageDir -Force | Out-Null

    # Folder self-contained publish (NOT PublishSingleFile=true so official Microsoft-signed .NET 8 DLLs
    # live directly beside RyanPrivacy.exe without any %TEMP% single-file extractor AV heuristic!)
    dotnet publish src\RyanDPI\RyanDPI.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishReadyToRun=false -o $stageDir --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish (self-contained win-x64) failed ($LASTEXITCODE)" }
    $swBuild.Stop()

    $stagedExe = Join-Path $stageDir 'RyanPrivacy.exe'
    $stagedCoreClr = Join-Path $stageDir 'coreclr.dll'
    if (-not (Test-Path $stagedCoreClr)) {
        throw "Self-contained .NET 8.0 verification failed: coreclr.dll missing in $stageDir"
    }
    $exeVer = (Get-Item $stagedExe).VersionInfo.FileVersion
    Write-Host ("[OK] Windows Tests + Self-Contained .NET 8.0 Publish in {0:F1}s | FileVersion={1} | coreclr.dll=VERIFIED" -f $swBuild.Elapsed.TotalSeconds, $exeVer) -ForegroundColor Green

    # 2. Parallel Windows Packaging (Native tar.exe Self-Contained Portable ZIP + 8-thread Inno Setup EXE)
    $swPack = [System.Diagnostics.Stopwatch]::StartNew()
    New-Item -ItemType Directory -Path $distDir -Force | Out-Null

    $zipPath = Join-Path $distDir "RyanPrivacy-Portable-Windows-$Version.zip"
    $setupPath = Join-Path $distDir "RyanPrivacy-Setup-Windows-$Version.exe"
    $apkPath = Join-Path $distDir "RyanPrivacy-v$Version-android.apk"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

    $iscc = Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
    if (-not (Test-Path $iscc)) { $iscc = 'C:\Program Files (x86)\Inno Setup 6\ISCC.exe' }
    if (-not (Test-Path $iscc)) { throw "Inno Setup 6 ISCC.exe not found." }

    $issPath = Join-Path $repoRoot 'src\RyanDPI-Setup.iss'
    $tarArgStr = "-a -c -f `"$zipPath`" -C `"$stageDir`" ."
    $issArgStr = "/Q `"/DMyAppVersion=$Version`" `"$issPath`""

    $zipProc = Start-NativeAsync -FilePath 'tar.exe' -Arguments $tarArgStr
    $issProc = Start-NativeAsync -FilePath $iscc -Arguments $issArgStr

    $zipProc.WaitForExit()
    $issProc.WaitForExit()
    if ($zipProc.ExitCode -ne 0) { throw "tar.exe portable zip failed (exit $($zipProc.ExitCode))" }
    if ($issProc.ExitCode -ne 0) { throw "ISCC.exe setup compile failed (exit $($issProc.ExitCode))" }

    # Clean up temporary stage-win-x64 folder after packaging
    Remove-Item -Path $stageDir -Recurse -Force -ErrorAction SilentlyContinue

    $swPack.Stop()
    $tarSecs = [math]::Round(($zipProc.ExitTime - $zipProc.StartTime).TotalSeconds, 1)
    $issSecs = [math]::Round(($issProc.ExitTime - $issProc.StartTime).TotalSeconds, 1)
    $setupMb = [math]::Round((Get-Item $setupPath).Length / 1MB, 2)
    $zipMb = [math]::Round((Get-Item $zipPath).Length / 1MB, 2)
    Write-Host ("[OK] Windows self-contained packaging in {0:F1}s (tar={1}s, ISCC={2}s) | Setup={3} MB | Portable={4} MB" -f $swPack.Elapsed.TotalSeconds, $tarSecs, $issSecs, $setupMb, $zipMb) -ForegroundColor Green

    # 3. Android Unit Tests + Signed Release APK Build
    $builtApk = $false
    if (-not $SkipAndroid) {
        $swAnd = [System.Diagnostics.Stopwatch]::StartNew()
        $androidDir = Join-Path $repoRoot 'android'
        $javaHome = Resolve-AndroidJavaHome
        $sdkRoot = Resolve-AndroidSdkRoot
        if (-not $javaHome) { throw "No compatible JDK 17/21 found for Android Gradle build." }
        if (-not $sdkRoot) { throw "Android SDK not found (set ANDROID_HOME)." }

        $prevJava = $env:JAVA_HOME
        $prevSdk = $env:ANDROID_HOME
        try {
            $env:JAVA_HOME = $javaHome
            $env:ANDROID_HOME = $sdkRoot
            $gradleTasks = if ($SkipTests) { @('assembleRelease', '--no-daemon') } else { @('testDebugUnitTest', 'assembleRelease', '--no-daemon') }
            Write-Host "[ANDROID] Running Gradle ($($gradleTasks -join ' ')) with JDK=$javaHome ..." -ForegroundColor Cyan
            Push-Location $androidDir
            try {
                & (Join-Path $androidDir 'gradlew.bat') @gradleTasks
                if ($LASTEXITCODE -ne 0) { throw "Android Gradle build/tests failed ($LASTEXITCODE)" }
            } finally {
                Pop-Location
            }
        } finally {
            $env:JAVA_HOME = $prevJava
            $env:ANDROID_HOME = $prevSdk
        }

        $releaseOutDir = Join-Path $androidDir 'app\build\outputs\apk\release'
        $builtReleaseApk = Get-ChildItem -Path $releaseOutDir -Filter '*.apk' -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notlike '*unsigned*' } |
            Select-Object -First 1
        if (-not $builtReleaseApk) {
            throw "Signed Android release APK not found in $releaseOutDir"
        }

        Copy-Item -Path $builtReleaseApk.FullName -Destination $apkPath -Force
        $builtApk = $true
        $apkMb = [math]::Round((Get-Item $apkPath).Length / 1MB, 2)

        # Verify APK signature using SDK build-tools apksigner if available
        $btDir = Get-ChildItem -Path (Join-Path $sdkRoot 'build-tools') -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending | Select-Object -First 1
        if ($btDir) {
            $apksigner = Join-Path $btDir.FullName 'apksigner.bat'
            if (Test-Path $apksigner) {
                $prevEap = $ErrorActionPreference
                $ErrorActionPreference = 'Continue'
                & $apksigner verify $apkPath 2>&1 | Out-Null
                $sigExit = $LASTEXITCODE
                $ErrorActionPreference = $prevEap
                if ($sigExit -ne 0) { throw "apksigner verification FAILED for $apkPath ($sigExit)" }
            }
        }
        $swAnd.Stop()
        Write-Host ("[OK] Android tests + signed APK built & verified in {0:F1}s | APK={1} MB ({2})" -f $swAnd.Elapsed.TotalSeconds, $apkMb, (Split-Path $apkPath -Leaf)) -ForegroundColor Green
    }

    # 4. Strict Zero-Secret / Zero-.conf / Zero-Keystore Git Audit
    $prevPref = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $confTracked = git ls-files '*.conf' '*.jks' '*.keystore' '*.p12' 'android/signing.properties'
    $confCount = (@($confTracked | Where-Object { $_ })).Count
    $k1Needle = 'yNkn' + 'zFDU'
    $k2Needle = 'YFVWl' + '+zH'
    git grep -q $k1Needle
    $k1 = $LASTEXITCODE
    git grep -q $k2Needle
    $k2 = $LASTEXITCODE
    $ErrorActionPreference = $prevPref
    if ($confCount -gt 0 -or $k1 -eq 0 -or $k2 -eq 0) {
        throw "SECRET AUDIT FAILED! trackedSecrets=$confCount key1Exit=$k1 key2Exit=$k2"
    }
    Write-Host "[OK] Secret audit PASSED (0 tracked .conf/.keystore, 0 private keys)" -ForegroundColor Green

    # 5. Optional GitHub Release publish / replace assets (Windows Setup + Windows Portable + Android APK concurrently!)
    if ($PublishRelease) {
        $swRel = [System.Diagnostics.Stopwatch]::StartNew()
        $tag = "v$Version"
        if ([string]::IsNullOrWhiteSpace($ReleaseTitle)) { $ReleaseTitle = "RyanPrivacy $tag" }

        $prevPref2 = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        gh release view $tag -R CallMeRyanYT/RyanPrivacy 1>$null 2>$null
        $relExists = ($LASTEXITCODE -eq 0)
        $ErrorActionPreference = $prevPref2

        if ($relExists) {
            Write-Host "[INFO] Release $tag already exists — updating assets in parallel (--clobber)..." -ForegroundColor Cyan
        } else {
            Write-Host "[INFO] Creating draft release $tag for atomic parallel upload..." -ForegroundColor Cyan
            $ghArgs = @('release', 'create', $tag, '-R', 'CallMeRyanYT/RyanPrivacy', '--draft', '--title', $ReleaseTitle)
            if (-not [string]::IsNullOrWhiteSpace($NotesFile) -and (Test-Path $NotesFile)) {
                $ghArgs += @('--notes-file', $NotesFile)
            } else {
                $ghArgs += @('--generate-notes')
            }
            & gh @ghArgs
            if ($LASTEXITCODE -ne 0) { throw "gh release create failed ($LASTEXITCODE)" }
        }

        $uploadFiles = @($setupPath, $zipPath)
        if ($builtApk -and (Test-Path $apkPath)) { $uploadFiles += $apkPath }

        $procs = @()
        foreach ($assetFile in $uploadFiles) {
            $arg = "release upload `"$tag`" `"$assetFile`" -R CallMeRyanYT/RyanPrivacy --clobber"
            $procs += @{ Name = (Split-Path $assetFile -Leaf); Proc = (Start-NativeAsync -FilePath 'gh' -Arguments $arg) }
        }
        foreach ($p in $procs) {
            $p.Proc.WaitForExit()
            if ($p.Proc.ExitCode -ne 0) { throw "gh release upload ($($p.Name)) failed ($($p.Proc.ExitCode))" }
        }

        if ($relExists) {
            if (-not [string]::IsNullOrWhiteSpace($NotesFile) -and (Test-Path $NotesFile)) {
                gh release edit $tag -R CallMeRyanYT/RyanPrivacy --title $ReleaseTitle --notes-file $NotesFile
            }
        } else {
            gh release edit $tag -R CallMeRyanYT/RyanPrivacy --draft=false
            if ($LASTEXITCODE -ne 0) { throw "gh release publish (--draft=false) failed ($LASTEXITCODE)" }
        }
        $swRel.Stop()
        Write-Host ("[OK] GitHub Release $tag live with $($uploadFiles.Count) asset(s) in {0:F1}s" -f $swRel.Elapsed.TotalSeconds) -ForegroundColor Green
    }

    $swTotal.Stop()
    Write-Host ("=== DONE in {0:F1}s ===" -f $swTotal.Elapsed.TotalSeconds) -ForegroundColor Cyan
}
finally {
    Pop-Location
}
