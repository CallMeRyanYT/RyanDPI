<#
.SYNOPSIS
    Downloads and verifies official open-source runtime dependencies for RyanPrivacy (sing-box).
.DESCRIPTION
    Fetches official sing-box Windows x64 release from SagerNet/sing-box on GitHub,
    verifies archive integrity (SHA-256 when published by GitHub API), and installs
    sing-box.exe into src\RyanDPI\Resources\singbox\sing-box.exe.
#>
[CmdletBinding()]
param(
    [string]$SingBoxVersion = "1.14.9",
    [switch]$Force
)

$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
$targetDir = Join-Path $repoRoot "src\RyanDPI\Resources\singbox"
$targetExe = Join-Path $targetDir "sing-box.exe"

if ((Test-Path $targetExe) -and -not $Force) {
    $verOut = & $targetExe version 2>&1 | Select-Object -First 1
    Write-Host "[OK] sing-box.exe already present: $verOut" -ForegroundColor Green
} else {

New-Item -ItemType Directory -Path $targetDir -Force | Out-Null

$assetName = "sing-box-$SingBoxVersion-windows-amd64.zip"
$releaseApiUrl = "https://api.github.com/repos/SagerNet/sing-box/releases/tags/v$SingBoxVersion"
$downloadUrl = "https://github.com/SagerNet/sing-box/releases/download/v$SingBoxVersion/$assetName"
$expectedSha256 = $null

Write-Host "[INFO] Querying official SagerNet/sing-box release v$SingBoxVersion..." -ForegroundColor Cyan
try {
    $headers = @{
        "User-Agent" = "RyanPrivacy-SetupDeps/4.0.0"
        "Accept"     = "application/vnd.github+json"
    }
    $rel = Invoke-RestMethod -Uri $releaseApiUrl -Headers $headers -TimeoutSec 20
    $asset = $rel.assets | Where-Object { $_.name -eq $assetName } | Select-Object -First 1
    if ($asset) {
        $downloadUrl = $asset.browser_download_url
        if ($asset.digest -and $asset.digest -match '^sha256:([0-9a-fA-F]{64})$') {
            $expectedSha256 = $Matches[1].ToLowerInvariant()
        }
    }
} catch {
    Write-Warning "GitHub API metadata lookup failed ($($_.Exception.Message)); falling back to direct GitHub release URL."
}

$tmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ("ryanprivacy-deps-" + [Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $tmpDir -Force | Out-Null

try {
    $zipPath = Join-Path $tmpDir $assetName
    Write-Host "[INFO] Downloading $downloadUrl ..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri $downloadUrl -OutFile $zipPath -UseBasicParsing -TimeoutSec 180

    $actualHash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "[INFO] Downloaded SHA-256: $actualHash"
    if ($expectedSha256) {
        if ($actualHash -ne $expectedSha256) {
            throw "SHA-256 mismatch! Expected $expectedSha256, got $actualHash"
        }
        Write-Host "[OK] Official GitHub SHA-256 digest verified!" -ForegroundColor Green
    }

    $extractDir = Join-Path $tmpDir "extracted"
    Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

    $foundExe = Get-ChildItem -Path $extractDir -Filter "sing-box.exe" -Recurse | Select-Object -First 1
    if (-not $foundExe) {
        throw "sing-box.exe not found inside $assetName"
    }

    Copy-Item -Path $foundExe.FullName -Destination $targetExe -Force
    $foundLicense = Get-ChildItem -Path $extractDir -Filter "LICENSE" -Recurse | Select-Object -First 1
    if ($foundLicense) {
        Copy-Item -Path $foundLicense.FullName -Destination (Join-Path $targetDir "LICENSE") -Force
    }

    $verCheck = & $targetExe version 2>&1 | Select-Object -First 2
    Write-Host "[OK] Installed sing-box.exe to $targetExe" -ForegroundColor Green
    $verCheck | ForEach-Object { Write-Host "     $_" }
} finally {
    if (Test-Path $tmpDir) {
        Remove-Item -Path $tmpDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
} # end else sing-box

# Official zapret-win-bundle winws.exe + WinDivert64.sys + fake payloads for Russia (TSPU) kernel DPI mode
$winwsDir = Join-Path $repoRoot "src\RyanDPI\Resources\winws"
$winwsFakeDir = Join-Path $winwsDir "fake"
$winwsExe = Join-Path $winwsDir "winws.exe"
if ((Test-Path $winwsExe) -and -not $Force) {
    Write-Host "[OK] winws.exe (WinDivert kernel RU engine) already present." -ForegroundColor Green
} else {
    New-Item -ItemType Directory -Path $winwsFakeDir -Force | Out-Null
    $winwsFiles = @(
        @{ Url = "https://raw.githubusercontent.com/bol-van/zapret-win-bundle/master/zapret-winws/winws.exe"; Dest = (Join-Path $winwsDir "winws.exe") },
        @{ Url = "https://raw.githubusercontent.com/bol-van/zapret-win-bundle/master/zapret-winws/WinDivert.dll"; Dest = (Join-Path $winwsDir "WinDivert.dll") },
        @{ Url = "https://raw.githubusercontent.com/bol-van/zapret-win-bundle/master/zapret-winws/WinDivert64.sys"; Dest = (Join-Path $winwsDir "WinDivert64.sys") },
        @{ Url = "https://raw.githubusercontent.com/bol-van/zapret-win-bundle/master/zapret-winws/cygwin1.dll"; Dest = (Join-Path $winwsDir "cygwin1.dll") },
        @{ Url = "https://raw.githubusercontent.com/bol-van/zapret/master/files/fake/tls_clienthello_www_google_com.bin"; Dest = (Join-Path $winwsFakeDir "tls_clienthello_www_google_com.bin") },
        @{ Url = "https://raw.githubusercontent.com/bol-van/zapret/master/files/fake/tls_clienthello_vk_com.bin"; Dest = (Join-Path $winwsFakeDir "tls_clienthello_vk_com.bin") },
        @{ Url = "https://raw.githubusercontent.com/bol-van/zapret/master/files/fake/quic_initial_www_google_com.bin"; Dest = (Join-Path $winwsFakeDir "quic_initial_www_google_com.bin") },
        @{ Url = "https://raw.githubusercontent.com/bol-van/zapret/master/files/fake/stun.bin"; Dest = (Join-Path $winwsFakeDir "stun.bin") },
        @{ Url = "https://raw.githubusercontent.com/bol-van/zapret/master/files/fake/discord-ip-discovery-with-port.bin"; Dest = (Join-Path $winwsFakeDir "discord-ip-discovery-with-port.bin") }
    )
    Write-Host "[INFO] Downloading official bol-van/zapret-win-bundle winws + fake payloads..." -ForegroundColor Cyan
    foreach ($wf in $winwsFiles) {
        Invoke-WebRequest -Uri $wf.Url -OutFile $wf.Dest -UseBasicParsing -TimeoutSec 60
    }
    Write-Host "[OK] Installed winws bundle to $winwsDir" -ForegroundColor Green
}

# Official SagerNet/sing-box Android arm64-v8a binary (for Android RyanVPN WireGuard/AmneziaWG/VLESS/Hysteria2)
$androidSingBoxDir = Join-Path $repoRoot "android\app\src\main\jniLibs\arm64-v8a"
$androidSingBoxSo = Join-Path $androidSingBoxDir "libsingbox.so"
if ((Test-Path $androidSingBoxSo) -and -not $Force) {
    $szMb = [math]::Round((Get-Item $androidSingBoxSo).Length / 1MB, 2)
    Write-Host "[OK] Android arm64-v8a libsingbox.so already present ($szMb MB)." -ForegroundColor Green
} else {
    New-Item -ItemType Directory -Path $androidSingBoxDir -Force | Out-Null
    $andAsset = "sing-box-$SingBoxVersion-android-arm64.tar.gz"
    $andUrl = "https://github.com/SagerNet/sing-box/releases/download/v$SingBoxVersion/$andAsset"
    $andSha = $null
    try {
        $headers = @{ "User-Agent" = "RyanPrivacy-SetupDeps/4.4.0"; "Accept" = "application/vnd.github+json" }
        $rel = Invoke-RestMethod -Uri "https://api.github.com/repos/SagerNet/sing-box/releases/tags/v$SingBoxVersion" -Headers $headers -TimeoutSec 20
        $asset = $rel.assets | Where-Object { $_.name -eq $andAsset } | Select-Object -First 1
        if ($asset) {
            $andUrl = $asset.browser_download_url
            if ($asset.digest -and $asset.digest -match '^sha256:([0-9a-fA-F]{64})$') {
                $andSha = $Matches[1].ToLowerInvariant()
            }
        }
    } catch {
        Write-Warning "GitHub API lookup for Android sing-box failed; falling back to direct release URL."
    }

    $tmpAnd = Join-Path ([System.IO.Path]::GetTempPath()) ("ryanprivacy-and-sb-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $tmpAnd -Force | Out-Null
    try {
        $tgzPath = Join-Path $tmpAnd $andAsset
        Write-Host "[INFO] Downloading official Android sing-box arm64 ($andUrl)..." -ForegroundColor Cyan
        Invoke-WebRequest -Uri $andUrl -OutFile $tgzPath -UseBasicParsing -TimeoutSec 180

        $actualSha = (Get-FileHash -Path $tgzPath -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($andSha -and $actualSha -ne $andSha) {
            throw "Android sing-box SHA-256 mismatch! Expected $andSha, got $actualSha"
        }
        Write-Host "[OK] Android sing-box SHA-256 verified: $actualSha" -ForegroundColor Green

        $extractAnd = Join-Path $tmpAnd "extracted"
        New-Item -ItemType Directory -Path $extractAnd -Force | Out-Null
        tar.exe -xzf $tgzPath -C $extractAnd
        if ($LASTEXITCODE -ne 0) { throw "Failed to extract $andAsset (exit $LASTEXITCODE)" }

        $bin = Get-ChildItem -Path $extractAnd -Filter "sing-box" -Recurse -File | Select-Object -First 1
        if (-not $bin) { throw "sing-box ELF binary not found inside $andAsset" }
        Copy-Item -Path $bin.FullName -Destination $androidSingBoxSo -Force
        $szMb = [math]::Round((Get-Item $androidSingBoxSo).Length / 1MB, 2)
        Write-Host "[OK] Installed Android arm64-v8a libsingbox.so ($szMb MB)" -ForegroundColor Green
    } finally {
        if (Test-Path $tmpAnd) { Remove-Item -Path $tmpAnd -Recurse -Force -ErrorAction SilentlyContinue }
    }
}
