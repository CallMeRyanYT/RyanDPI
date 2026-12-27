using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace RyanDPI.Services
{
    public enum UpdateInstallMode
    {
        Installer,
        Portable
    }

    public sealed class UpdateCheckResult
    {
        public bool Success { get; init; }
        public bool UpdateAvailable { get; init; }
        public Version CurrentVersion { get; init; } = new(2, 1, 0);
        public Version? LatestVersion { get; init; }
        public string LatestVersionTag { get; init; } = string.Empty;
        public string ReleaseName { get; init; } = string.Empty;
        public string ReleasePageUrl { get; init; } = string.Empty;
        public string AssetName { get; init; } = string.Empty;
        public string DownloadUrl { get; init; } = string.Empty;
        public long ExpectedSize { get; init; }
        public string? ExpectedSha256 { get; init; }
        public UpdateInstallMode InstallMode { get; init; }
        public string? ErrorMessage { get; init; }
    }

    public sealed class UpdateProgress
    {
        public string Title { get; init; } = "Updating RyanDPI...";
        public string StepLabel { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
        public double Percent { get; init; }
    }

    public sealed class AutoUpdateService
    {
        public const string GitHubOwner = "CallMeRyanYT";
        public const string GitHubRepo = "RyanPrivacy";
        public const string LatestReleaseApiUrl = $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepo}/releases/latest";
        public const string ReleasesListApiUrl = $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepo}/releases?per_page=8";
        public const string ReleasesLatestWebUrl = $"https://github.com/{GitHubOwner}/{GitHubRepo}/releases/latest";
        public const string ReleasesPageUrl = $"https://github.com/{GitHubOwner}/{GitHubRepo}/releases";

        private static readonly string[] TrustedDownloadHosts =
        {
            "github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com",
            "github-releases.githubusercontent.com"
        };

        public static Version GetCurrentVersion()
        {
            var raw = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(2, 1, 0);
            return NormalizeVersion(raw);
        }

        public static string GetCurrentVersionString()
        {
            var infoVer = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (SemVer.TryParse(infoVer, out var parsed))
            {
                return parsed.ToString();
            }
            var v = GetCurrentVersion();
            return $"{v.Major}.{v.Minor}.{v.Build}";
        }

        public static SemVer GetCurrentSemVer()
        {
            var infoVer = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (SemVer.TryParse(infoVer, out var parsed))
            {
                return parsed;
            }
            var v = GetCurrentVersion();
            return new SemVer(v.Major, v.Minor, v.Build);
        }

        public static Version NormalizeVersion(Version v)
        {
            return new Version(
                Math.Max(0, v.Major),
                Math.Max(0, v.Minor),
                Math.Max(0, v.Build));
        }

        public static Version? ParseReleaseVersion(string? tagName)
        {
            if (!SemVer.TryParse(tagName, out var sv)) return null;
            return sv.ToSystemVersion();
        }

        public static bool IsTrustedGitHubDownloadUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;

            var host = uri.Host;
            return TrustedDownloadHosts.Any(trusted =>
                host.Equals(trusted, StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith("." + trusted, StringComparison.OrdinalIgnoreCase));
        }

        public static string? ParseSha256Digest(string? digest)
        {
            if (string.IsNullOrWhiteSpace(digest)) return null;
            var trimmed = digest.Trim();
            if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed["sha256:".Length..].Trim();
            }

            if (trimmed.Length != 64) return null;
            foreach (var c in trimmed)
            {
                bool isHex = (c >= '0' && c <= '9') ||
                             (c >= 'a' && c <= 'f') ||
                             (c >= 'A' && c <= 'F');
                if (!isHex) return null;
            }

            return trimmed.ToLowerInvariant();
        }

        public static UpdateInstallMode DetectInstallMode(string? currentBaseDir = null)
        {
            try
            {
                var baseDir = NormalizeDirPath(currentBaseDir ?? AppDomain.CurrentDomain.BaseDirectory);
                var registeredPath = GetRegisteredInstallPath();
                if (!string.IsNullOrWhiteSpace(registeredPath) &&
                    baseDir.Equals(NormalizeDirPath(registeredPath), StringComparison.OrdinalIgnoreCase))
                {
                    return UpdateInstallMode.Installer;
                }

                var defaultInstallDir = NormalizeDirPath(RyanDpiEngineService.InstallRootDir);
                var legacyInstallDir = NormalizeDirPath(RyanDpiEngineService.LegacyInstallRootDir);
                if (baseDir.Equals(defaultInstallDir, StringComparison.OrdinalIgnoreCase) ||
                    baseDir.Equals(legacyInstallDir, StringComparison.OrdinalIgnoreCase))
                {
                    return UpdateInstallMode.Installer;
                }
            }
            catch
            {
                // Fall back to portable mode if registry cannot be read
            }

            return UpdateInstallMode.Portable;
        }

        public static string? GetRegisteredInstallPath()
        {
            try
            {
                using var privKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\RyanPrivacy");
                var privPath = privKey?.GetValue("InstallPath") as string;
                if (!string.IsNullOrWhiteSpace(privPath))
                {
                    return privPath;
                }

                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\RyanDPI");
                var installPath = key?.GetValue("InstallPath") as string;
                if (!string.IsNullOrWhiteSpace(installPath))
                {
                    return installPath;
                }

                using var uninstKey = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{8D4F62C9-1A7B-4C94-9E35-72A8B1F4209E}_is1");
                var uninstLoc = uninstKey?.GetValue("InstallLocation") as string;
                if (!string.IsNullOrWhiteSpace(uninstLoc))
                {
                    return uninstLoc;
                }
            }
            catch
            {
                // Ignore registry read error
            }

            return null;
        }

        public async Task<UpdateCheckResult> CheckForUpdateAsync(string? dismissedVersion = null, CancellationToken ct = default)
        {
            var currentVersion = GetCurrentVersion();
            var mode = DetectInstallMode();

            // Attempt 1: Direct connection; Attempt 2 (only on network/TLS failure): retry via local RyanDPI SOCKS5 (127.0.0.1:1080)
            var result = await CheckForUpdateWithTransportAsync(currentVersion, mode, dismissedVersion, useLocalSocksProxy: false, ct);
            if (!result.Success && !ct.IsCancellationRequested && await IsLocalPortOpenAsync("127.0.0.1", 1080, 600, ct))
            {
                LogService.Info("Direct GitHub update check failed; retrying via local RyanDPI SOCKS5 engine...");
                var proxied = await CheckForUpdateWithTransportAsync(currentVersion, mode, dismissedVersion, useLocalSocksProxy: true, ct);
                if (proxied.Success || proxied.UpdateAvailable)
                {
                    return proxied;
                }
            }

            return result;
        }

        private async Task<UpdateCheckResult> CheckForUpdateWithTransportAsync(
            Version currentVersion,
            UpdateInstallMode mode,
            string? dismissedVersion,
            bool useLocalSocksProxy,
            CancellationToken ct)
        {
            try
            {
                using var http = CreateHttpClient(TimeSpan.FromSeconds(10), useLocalSocksProxy);

                // Layer 1: GitHub Releases /latest API (cache-busted so newly published releases appear immediately)
                UpdateCheckResult? latestApiResult = null;
                int latestStatusCode = 0;
                try
                {
                    using var req = CreateGitHubApiRequest(LatestReleaseApiUrl);
                    using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                    latestStatusCode = (int)resp.StatusCode;
                    if (resp.IsSuccessStatusCode)
                    {
                        var json = await resp.Content.ReadAsStringAsync(ct);
                        latestApiResult = ParseReleaseJson(json, currentVersion, mode, dismissedVersion);
                        if (latestApiResult.Success && latestApiResult.UpdateAvailable)
                        {
                            return latestApiResult;
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { /* Fall through to Layer 2 & Layer 3 */ }

                // Layer 2: Multi-release list API (/releases?per_page=8) — catches releases where "Set as latest"
                // wasn't toggled or where a newer stable release has Windows assets!
                if (latestStatusCode is not (403 or 429))
                {
                    try
                    {
                        using var listReq = CreateGitHubApiRequest(ReleasesListApiUrl);
                        using var listResp = await http.SendAsync(listReq, HttpCompletionOption.ResponseHeadersRead, ct);
                        if (listResp.IsSuccessStatusCode)
                        {
                            var listJson = await listResp.Content.ReadAsStringAsync(ct);
                            var listResult = ParseReleasesListJson(listJson, currentVersion, mode, dismissedVersion);
                            if (listResult.Success && listResult.UpdateAvailable)
                            {
                                return listResult;
                            }
                            if (latestApiResult == null && listResult.Success)
                            {
                                latestApiResult = listResult;
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { /* Fall through to Layer 3 */ }
                }

                // Layer 3: Zero-rate-limit GitHub Web redirect fallback (handles API 403/429 rate limits cleanly!)
                if (latestApiResult == null || !latestApiResult.Success)
                {
                    var webFallback = await CheckViaWebRedirectFallbackAsync(http, currentVersion, mode, dismissedVersion, ct);
                    if (webFallback != null)
                    {
                        return webFallback;
                    }
                }

                return latestApiResult ?? new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = currentVersion,
                    InstallMode = mode,
                    ErrorMessage = latestStatusCode > 0
                        ? $"GitHub API returned HTTP {latestStatusCode}."
                        : "Could not reach GitHub Releases."
                };
            }
            catch (OperationCanceledException)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = currentVersion,
                    InstallMode = mode,
                    ErrorMessage = "Update check timed out or was cancelled."
                };
            }
            catch (Exception ex)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = currentVersion,
                    InstallMode = mode,
                    ErrorMessage = ex.Message
                };
            }
        }

        private static HttpRequestMessage CreateGitHubApiRequest(string url)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("Accept", "application/vnd.github+json");
            req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
            req.Headers.TryAddWithoutValidation("Pragma", "no-cache");
            return req;
        }

        public static UpdateCheckResult ParseReleasesListJson(
            string json, Version currentVersion, UpdateInstallMode mode, string? dismissedVersion = null)
        {
            var releases = JsonSerializer.Deserialize<List<GitHubReleaseDto>>(json);
            if (releases == null || releases.Count == 0)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = currentVersion,
                    InstallMode = mode,
                    ErrorMessage = "Empty GitHub releases list."
                };
            }

            var normCurrent = NormalizeVersion(currentVersion);
            UpdateCheckResult? bestUpdate = null;
            SemVer bestSemVer = new(normCurrent.Major, normCurrent.Minor, normCurrent.Build);
            UpdateCheckResult? latestValidNoUpdate = null;

            foreach (var dto in releases)
            {
                if (dto == null || dto.Draft || dto.Prerelease || string.IsNullOrWhiteSpace(dto.TagName))
                    continue;

                var singleJson = JsonSerializer.Serialize(dto);
                var parsed = ParseReleaseJson(singleJson, currentVersion, mode, dismissedVersion);
                if (parsed.Success && parsed.UpdateAvailable && parsed.LatestVersion != null)
                {
                    var sv = new SemVer(parsed.LatestVersion.Major, parsed.LatestVersion.Minor, parsed.LatestVersion.Build);
                    if (bestUpdate == null || sv > bestSemVer)
                    {
                        bestUpdate = parsed;
                        bestSemVer = sv;
                    }
                }
                else if (parsed.Success && latestValidNoUpdate == null)
                {
                    latestValidNoUpdate = parsed;
                }
            }

            if (bestUpdate != null) return bestUpdate;
            if (latestValidNoUpdate != null) return latestValidNoUpdate;

            return new UpdateCheckResult
            {
                Success = true,
                UpdateAvailable = false,
                CurrentVersion = normCurrent,
                InstallMode = mode
            };
        }

        private static async Task<UpdateCheckResult?> CheckViaWebRedirectFallbackAsync(
            HttpClient http, Version currentVersion, UpdateInstallMode mode, string? dismissedVersion, CancellationToken ct)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Head, ReleasesLatestWebUrl);
                req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                var finalUrl = resp.RequestMessage?.RequestUri?.ToString();
                if (string.IsNullOrWhiteSpace(finalUrl)) return null;

                var tag = ExtractTagFromReleaseUrl(finalUrl);
                if (string.IsNullOrWhiteSpace(tag) || !SemVer.TryParse(tag, out var latestSv)) return null;

                var normCurrent = NormalizeVersion(currentVersion);
                var currentSv = new SemVer(normCurrent.Major, normCurrent.Minor, normCurrent.Build);
                if (latestSv <= currentSv)
                {
                    return new UpdateCheckResult
                    {
                        Success = true,
                        UpdateAvailable = false,
                        CurrentVersion = normCurrent,
                        LatestVersion = latestSv.ToSystemVersion(),
                        LatestVersionTag = tag,
                        ReleaseName = $"RyanPrivacy {tag}",
                        ReleasePageUrl = finalUrl,
                        InstallMode = mode
                    };
                }

                if (!string.IsNullOrWhiteSpace(dismissedVersion) &&
                    SemVer.TryParse(dismissedVersion, out var dismissedSv) &&
                    latestSv <= dismissedSv)
                {
                    return new UpdateCheckResult
                    {
                        Success = true,
                        UpdateAvailable = false,
                        CurrentVersion = normCurrent,
                        LatestVersion = latestSv.ToSystemVersion(),
                        LatestVersionTag = tag,
                        ReleaseName = $"RyanPrivacy {tag}",
                        ReleasePageUrl = finalUrl,
                        InstallMode = mode
                    };
                }

                var verStr = latestSv.ToString();
                var candidates = mode == UpdateInstallMode.Installer
                    ? new[]
                    {
                        ($"RyanPrivacy-Setup-Windows-{verStr}.exe", UpdateInstallMode.Installer),
                        ($"RyanPrivacy-Portable-Windows-{verStr}.zip", UpdateInstallMode.Portable),
                        ($"RyanDPI-Setup-Windows-{verStr}.exe", UpdateInstallMode.Installer)
                    }
                    : new[]
                    {
                        ($"RyanPrivacy-Portable-Windows-{verStr}.zip", UpdateInstallMode.Portable),
                        ($"RyanPrivacy-Setup-Windows-{verStr}.exe", UpdateInstallMode.Installer)
                    };

                foreach (var (assetName, resolvedMode) in candidates)
                {
                    var dlUrl = $"https://github.com/{GitHubOwner}/{GitHubRepo}/releases/download/{tag}/{assetName}";
                    using var headReq = new HttpRequestMessage(HttpMethod.Head, dlUrl);
                    using var headResp = await http.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, ct);
                    if (headResp.IsSuccessStatusCode)
                    {
                        return new UpdateCheckResult
                        {
                            Success = true,
                            UpdateAvailable = true,
                            CurrentVersion = normCurrent,
                            LatestVersion = latestSv.ToSystemVersion(),
                            LatestVersionTag = tag,
                            ReleaseName = $"RyanPrivacy v{verStr}",
                            ReleasePageUrl = finalUrl,
                            AssetName = assetName,
                            DownloadUrl = dlUrl,
                            ExpectedSize = headResp.Content.Headers.ContentLength ?? 0,
                            InstallMode = resolvedMode
                        };
                    }
                }
            }
            catch { }
            return null;
        }

        public static string? ExtractTagFromReleaseUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            const string marker = "/releases/tag/";
            int idx = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return null;
            var tag = url[(idx + marker.Length)..].Split('?', '#', '/')[0].Trim();
            return string.IsNullOrWhiteSpace(tag) ? null : Uri.UnescapeDataString(tag);
        }

        private static async Task<bool> IsLocalPortOpenAsync(string host, int port, int timeoutMs, CancellationToken ct)
        {
            try
            {
                using var tcp = new System.Net.Sockets.TcpClient();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeoutMs);
                await tcp.ConnectAsync(host, port, cts.Token);
                return tcp.Connected;
            }
            catch
            {
                return false;
            }
        }

        public static UpdateCheckResult ParseReleaseJson(string json, Version currentVersion, UpdateInstallMode mode, string? dismissedVersion = null)
        {
            var dto = JsonSerializer.Deserialize<GitHubReleaseDto>(json);
            if (dto == null || string.IsNullOrWhiteSpace(dto.TagName))
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = currentVersion,
                    InstallMode = mode,
                    ErrorMessage = "Invalid GitHub release payload."
                };
            }

            if (dto.Draft || dto.Prerelease)
            {
                return new UpdateCheckResult
                {
                    Success = true,
                    UpdateAvailable = false,
                    CurrentVersion = currentVersion,
                    InstallMode = mode
                };
            }

            if (!SemVer.TryParse(dto.TagName, out var latestSemVer))
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = currentVersion,
                    InstallMode = mode,
                    ErrorMessage = $"Could not parse release tag '{dto.TagName}'."
                };
            }

            var normCurrent = NormalizeVersion(currentVersion);
            var currentSemVer = new SemVer(normCurrent.Major, normCurrent.Minor, normCurrent.Build);
            var latestVersion = latestSemVer.ToSystemVersion();

            // Strict SemVer > check (NEVER !=)
            if (latestSemVer <= currentSemVer)
            {
                return new UpdateCheckResult
                {
                    Success = true,
                    UpdateAvailable = false,
                    CurrentVersion = normCurrent,
                    LatestVersion = latestVersion,
                    LatestVersionTag = dto.TagName,
                    ReleaseName = dto.Name ?? dto.TagName,
                    ReleasePageUrl = dto.HtmlUrl ?? ReleasesPageUrl,
                    InstallMode = mode
                };
            }

            var (selectedAsset, resolvedMode) = SelectBestAsset(dto.Assets, mode);
            if (selectedAsset == null || !IsTrustedGitHubDownloadUrl(selectedAsset.BrowserDownloadUrl))
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    UpdateAvailable = false,
                    CurrentVersion = normCurrent,
                    LatestVersion = latestVersion,
                    LatestVersionTag = dto.TagName,
                    InstallMode = mode,
                    ErrorMessage = "No valid installer or portable update package found in the GitHub release."
                };
            }

            // Anti-loop guard: if the asset filename itself encodes a version (e.g. RyanPrivacy-Setup-Windows-4.0.0.exe),
            // verify the asset version is ALSO strictly newer than the installed version!
            var assetSemVer = SemVer.ExtractVersionFromAssetName(selectedAsset.Name);
            var effectiveSemVer = (assetSemVer.HasValue && assetSemVer.Value < latestSemVer)
                ? assetSemVer.Value
                : latestSemVer;
            if (effectiveSemVer <= currentSemVer)
            {
                return new UpdateCheckResult
                {
                    Success = true,
                    UpdateAvailable = false,
                    CurrentVersion = normCurrent,
                    LatestVersion = effectiveSemVer.ToSystemVersion(),
                    LatestVersionTag = dto.TagName,
                    ReleaseName = dto.Name ?? dto.TagName,
                    ReleasePageUrl = dto.HtmlUrl ?? ReleasesPageUrl,
                    InstallMode = resolvedMode
                };
            }

            // Respect user-dismissed version during automatic checks
            if (!string.IsNullOrWhiteSpace(dismissedVersion) &&
                SemVer.TryParse(dismissedVersion, out var dismissedSv) &&
                effectiveSemVer <= dismissedSv)
            {
                return new UpdateCheckResult
                {
                    Success = true,
                    UpdateAvailable = false,
                    CurrentVersion = normCurrent,
                    LatestVersion = effectiveSemVer.ToSystemVersion(),
                    LatestVersionTag = dto.TagName,
                    ReleaseName = dto.Name ?? dto.TagName,
                    ReleasePageUrl = dto.HtmlUrl ?? ReleasesPageUrl,
                    InstallMode = resolvedMode
                };
            }

            return new UpdateCheckResult
            {
                Success = true,
                UpdateAvailable = true,
                CurrentVersion = normCurrent,
                LatestVersion = effectiveSemVer.ToSystemVersion(),
                LatestVersionTag = dto.TagName,
                ReleaseName = string.IsNullOrWhiteSpace(dto.Name) ? $"RyanPrivacy v{effectiveSemVer}" : dto.Name,
                ReleasePageUrl = string.IsNullOrWhiteSpace(dto.HtmlUrl) ? ReleasesPageUrl : dto.HtmlUrl,
                AssetName = selectedAsset.Name ?? "RyanPrivacy-Update",
                DownloadUrl = selectedAsset.BrowserDownloadUrl!,
                ExpectedSize = selectedAsset.Size,
                ExpectedSha256 = ParseSha256Digest(selectedAsset.Digest),
                InstallMode = resolvedMode
            };
        }

        private static (GitHubAssetDto? Asset, UpdateInstallMode ResolvedMode) SelectBestAsset(
            List<GitHubAssetDto>? assets, UpdateInstallMode preferredMode)
        {
            if (assets == null || assets.Count == 0)
            {
                return (null, preferredMode);
            }

            var validAssets = assets
                .Where(a => !string.IsNullOrWhiteSpace(a.Name) && IsTrustedGitHubDownloadUrl(a.BrowserDownloadUrl))
                .ToList();

            var setupExe = validAssets.FirstOrDefault(a =>
                               a.Name!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                               a.Name!.Contains("RyanPrivacy", StringComparison.OrdinalIgnoreCase) &&
                               a.Name!.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                           ?? validAssets.FirstOrDefault(a =>
                               a.Name!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                               a.Name!.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                           ?? validAssets.FirstOrDefault(a =>
                               a.Name!.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));

            var portableZip = validAssets.FirstOrDefault(a =>
                                  a.Name!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                  a.Name!.Contains("RyanPrivacy", StringComparison.OrdinalIgnoreCase) &&
                                  a.Name!.Contains("Portable", StringComparison.OrdinalIgnoreCase))
                              ?? validAssets.FirstOrDefault(a =>
                                  a.Name!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                                  a.Name!.Contains("Portable", StringComparison.OrdinalIgnoreCase))
                              ?? validAssets.FirstOrDefault(a =>
                                  a.Name!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

            if (preferredMode == UpdateInstallMode.Installer)
            {
                if (setupExe != null) return (setupExe, UpdateInstallMode.Installer);
                if (portableZip != null) return (portableZip, UpdateInstallMode.Portable);
            }
            else
            {
                if (portableZip != null) return (portableZip, UpdateInstallMode.Portable);
                if (setupExe != null) return (setupExe, UpdateInstallMode.Installer);
            }

            return (null, preferredMode);
        }

        public async Task<(bool Success, string? FilePath, string? ErrorMessage)> DownloadAndVerifyUpdateAsync(
            UpdateCheckResult update,
            IProgress<UpdateProgress>? progress = null,
            CancellationToken ct = default)
        {
            if (!update.UpdateAvailable || string.IsNullOrWhiteSpace(update.DownloadUrl))
            {
                return (false, null, "No update download URL provided.");
            }

            if (!IsTrustedGitHubDownloadUrl(update.DownloadUrl))
            {
                return (false, null, "Blocked untrusted download host.");
            }

            var updateRootDir = Path.Combine(Path.GetTempPath(), "RyanPrivacy-Update");
            try
            {
                Directory.CreateDirectory(updateRootDir);
                // Best-effort cleanup of stale older download runs (silently skip any still-running/AV-locked file!)
                CleanupOldUpdateStagingDirs(updateRootDir);

                var safeVer = (update.LatestVersion?.ToString() ?? "latest").Replace("..", "").Trim();
                var updateDir = BuildUniqueUpdateStagingDir(updateRootDir, safeVer);
                Directory.CreateDirectory(updateDir);

                var safeName = Path.GetFileName(update.AssetName);
                if (string.IsNullOrWhiteSpace(safeName))
                {
                    safeName = update.InstallMode == UpdateInstallMode.Installer
                        ? $"RyanPrivacy-Setup-Windows-{safeVer}.exe"
                        : $"RyanPrivacy-Portable-Windows-{safeVer}.zip";
                }

                var partPath = Path.Combine(updateDir, safeName + ".part");
                var finalPath = Path.Combine(updateDir, safeName);

                progress?.Report(new UpdateProgress
                {
                    Title = LocalizationService.Tf("Update_UpdatingTitle", update.LatestVersion!),
                    StepLabel = LocalizationService.T("Update_DownloadingStep"),
                    Detail = LocalizationService.Tf("Update_DownloadingFile", safeName),
                    Percent = 5
                });

                using var http = CreateHttpClient(TimeSpan.FromMinutes(5));
                using var resp = await http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    return (false, null, $"Download failed (HTTP {(int)resp.StatusCode}).");
                }

                // Verify final redirected URL is also a trusted GitHub host
                var finalUri = resp.RequestMessage?.RequestUri?.ToString();
                if (!string.IsNullOrWhiteSpace(finalUri) && !IsTrustedGitHubDownloadUrl(finalUri))
                {
                    return (false, null, "Download redirected to an untrusted host.");
                }

                var totalBytes = resp.Content.Headers.ContentLength ?? update.ExpectedSize;
                long receivedBytes = 0;

                await using (var netStream = await resp.Content.ReadAsStreamAsync(ct))
                await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    var buffer = new byte[65536];
                    int read;
                    var lastReport = Stopwatch.StartNew();

                    while ((read = await netStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                        receivedBytes += read;

                        if (lastReport.ElapsedMilliseconds >= 120 || (totalBytes > 0 && receivedBytes >= totalBytes))
                        {
                            lastReport.Restart();
                            var pct = totalBytes > 0
                                ? Math.Min(90, 5 + (receivedBytes * 85.0 / totalBytes))
                                : 50;
                            var mbDown = receivedBytes / (1024.0 * 1024.0);
                            var mbTotal = totalBytes > 0 ? $" / {totalBytes / (1024.0 * 1024.0):F1} MB" : "";
                            progress?.Report(new UpdateProgress
                            {
                                Title = LocalizationService.Tf("Update_UpdatingTitle", update.LatestVersion!),
                                StepLabel = totalBytes > 0 ? $"{(int)(receivedBytes * 100 / totalBytes)}%" : LocalizationService.T("Update_DownloadingStep"),
                                Detail = LocalizationService.Tf("Update_DownloadingPct", safeName, mbDown, mbTotal),
                                Percent = pct
                            });
                        }
                    }
                }

                progress?.Report(new UpdateProgress
                {
                    Title = LocalizationService.Tf("Update_UpdatingTitle", update.LatestVersion!),
                    StepLabel = LocalizationService.T("Update_VerifyingStep"),
                    Detail = LocalizationService.T("Update_VerifyingDetail"),
                    Percent = 94
                });

                var fileInfo = new FileInfo(partPath);
                if (!fileInfo.Exists || fileInfo.Length < 100_000)
                {
                    TryDelete(partPath);
                    return (false, null, "Downloaded update file is unexpectedly small or incomplete.");
                }

                if (update.ExpectedSize > 0 && fileInfo.Length != update.ExpectedSize)
                {
                    TryDelete(partPath);
                    return (false, null, $"Downloaded size mismatch (got {fileInfo.Length}, expected {update.ExpectedSize}).");
                }

                // Verify binary header magic bytes
                var header = new byte[2];
                await using (var fs = File.OpenRead(partPath))
                {
                    if (await fs.ReadAsync(header.AsMemory(0, 2), ct) != 2)
                    {
                        TryDelete(partPath);
                        return (false, null, "Could not read downloaded file header.");
                    }
                }

                bool isExe = safeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
                bool isZip = safeName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                if (isExe && (header[0] != 0x4D || header[1] != 0x5A)) // 'M','Z'
                {
                    TryDelete(partPath);
                    return (false, null, "Downloaded installer is not a valid Windows executable.");
                }
                if (isZip && (header[0] != 0x50 || header[1] != 0x4B)) // 'P','K'
                {
                    TryDelete(partPath);
                    return (false, null, "Downloaded archive is not a valid ZIP file.");
                }

                // Verify SHA-256 digest when provided by GitHub Releases API
                if (!string.IsNullOrWhiteSpace(update.ExpectedSha256))
                {
                    var actualHash = await ComputeFileSha256Async(partPath, ct);
                    if (!actualHash.Equals(update.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(partPath);
                        return (false, null, "SHA-256 checksum verification failed. Update aborted for safety.");
                    }
                    LogService.Info($"Auto-update SHA-256 verified: {actualHash}");
                }

                if (File.Exists(finalPath)) File.Delete(finalPath);
                File.Move(partPath, finalPath);

                progress?.Report(new UpdateProgress
                {
                    Title = LocalizationService.Tf("Update_InstallingTitle", update.LatestVersion!),
                    StepLabel = LocalizationService.T("Update_RestartingStep"),
                    Detail = LocalizationService.T("Update_RestartingDetail"),
                    Percent = 100
                });

                return (true, finalPath, null);
            }
            catch (OperationCanceledException)
            {
                return (false, null, "Update download was cancelled.");
            }
            catch (Exception ex)
            {
                LogService.Error($"Update download failed: {ex.Message}");
                return (false, null, ex.Message);
            }
        }

        public static string BuildUniqueUpdateStagingDir(string rootDir, string versionLabel)
        {
            var cleanVer = string.IsNullOrWhiteSpace(versionLabel) ? "update" : versionLabel.Trim();
            return Path.Combine(rootDir, $"{cleanVer}-{Guid.NewGuid():N}");
        }

        /// <summary>
        /// Silent Inno Setup arguments for auto-updates.
        /// Deliberately omits /RESTARTAPPLICATIONS so Windows Restart Manager never relaunches an older
        /// binary from a legacy install folder; Inno Setup's [Run] skipifnotsilent launches the new binary directly.
        /// </summary>
        public static string[] BuildInnoSilentUpdateArgs() =>
            new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/SP-" };

        private static void CleanupOldUpdateStagingDirs(string updateRootDir)
        {
            try
            {
                foreach (var f in Directory.GetFiles(updateRootDir))
                {
                    try { File.Delete(f); } catch { }
                }
                foreach (var d in Directory.GetDirectories(updateRootDir))
                {
                    try { Directory.Delete(d, recursive: true); } catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// Launches the verified update cleanly WITHOUT PowerShell AND WITHOUT copying the running EXE into %TEMP%:
        ///   - Installer mode: runs the SHA-256 verified Inno Setup installer directly with /VERYSILENT /CLOSEAPPLICATIONS (Inno [Run] relaunches the new version cleanly).
        ///   - Portable ZIP mode: extracts the SHA-256 verified ZIP into a sibling versioned folder (RyanPrivacy-vX.Y.Z) and launches it directly.
        /// </summary>
        public bool LaunchUpdaterAndPrepareExit(UpdateCheckResult update, string downloadedFilePath)
        {
            try
            {
                var targetDir = NormalizeDirPath(AppDomain.CurrentDomain.BaseDirectory);
                var newVersionStr = update.LatestVersion?.ToString() ?? update.LatestVersionTag.TrimStart('v', 'V');

                // Release single-instance mutex BEFORE launching updater so Inno Setup AppMutex never blocks
                App.ReleaseSingleInstanceMutex();

                if (update.InstallMode == UpdateInstallMode.Installer)
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = downloadedFilePath,
                        UseShellExecute = true,
                        WorkingDirectory = Path.GetDirectoryName(downloadedFilePath) ?? Path.GetTempPath()
                    };
                    foreach (var a in BuildInnoSilentUpdateArgs())
                        psi.ArgumentList.Add(a);

                    var proc = Process.Start(psi);
                    if (proc == null)
                    {
                        LogService.Error("Failed to start verified Inno Setup installer.");
                        return false;
                    }
                    LogService.Info($"Launched verified native installer directly for v{newVersionStr}. Exiting current instance...");
                    return true;
                }

                // Portable ZIP mode: extract directly to a clean sibling RyanPrivacy-v<ver> folder (ZERO self-copy to %TEMP%!)
                var parentDir = Directory.GetParent(targetDir)?.FullName
                    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                var extractDir = Path.Combine(parentDir, $"RyanPrivacy-v{newVersionStr}");
                Directory.CreateDirectory(extractDir);
                System.IO.Compression.ZipFile.ExtractToDirectory(downloadedFilePath, extractDir, overwriteFiles: true);
                TryDelete(downloadedFilePath);

                var newExe = Path.Combine(extractDir, "RyanPrivacy.exe");
                if (!File.Exists(newExe))
                {
                    LogService.Error($"Extracted portable update missing RyanPrivacy.exe in {extractDir}.");
                    return false;
                }

                var portPsi = new ProcessStartInfo
                {
                    FileName = newExe,
                    WorkingDirectory = extractDir,
                    UseShellExecute = true
                };
                portPsi.ArgumentList.Add("--updated");
                portPsi.ArgumentList.Add(newVersionStr);

                var portProc = Process.Start(portPsi);
                if (portProc == null)
                {
                    LogService.Error("Failed to launch extracted portable RyanPrivacy update.");
                    return false;
                }

                LogService.Info($"Extracted & launched verified portable v{newVersionStr} in {extractDir} (zero self-copy). Exiting current instance...");
                return true;
            }
            catch (Exception ex)
            {
                LogService.Error($"Failed to launch auto-updater: {ex.Message}");
                return false;
            }
        }

        private static string NormalizeDirPath(string path)
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static HttpClient CreateHttpClient(TimeSpan timeout, bool useLocalSocksProxy = false)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
                ConnectTimeout = TimeSpan.FromSeconds(6),
                UseProxy = useLocalSocksProxy,
                Proxy = useLocalSocksProxy ? new System.Net.WebProxy("socks5://127.0.0.1:1080") : null
            };
            var http = new HttpClient(handler)
            {
                Timeout = timeout
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"RyanPrivacy/{GetCurrentVersionString()}");
            return http;
        }

        private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
        {
            await using var stream = File.OpenRead(filePath);
            var hash = await SHA256.HashDataAsync(stream, ct);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // Ignore
            }
        }

        private sealed class GitHubReleaseDto
        {
            [JsonPropertyName("tag_name")]
            public string? TagName { get; set; }

            [JsonPropertyName("name")]
            public string? Name { get; set; }

            [JsonPropertyName("html_url")]
            public string? HtmlUrl { get; set; }

            [JsonPropertyName("draft")]
            public bool Draft { get; set; }

            [JsonPropertyName("prerelease")]
            public bool Prerelease { get; set; }

            [JsonPropertyName("assets")]
            public List<GitHubAssetDto>? Assets { get; set; }
        }

        private sealed class GitHubAssetDto
        {
            [JsonPropertyName("name")]
            public string? Name { get; set; }

            [JsonPropertyName("size")]
            public long Size { get; set; }

            [JsonPropertyName("digest")]
            public string? Digest { get; set; }

            [JsonPropertyName("browser_download_url")]
            public string? BrowserDownloadUrl { get; set; }
        }
    }
}
