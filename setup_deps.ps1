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
    exit 0
}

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
