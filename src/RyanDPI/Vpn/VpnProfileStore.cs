using System.IO;
using System.Text;
using System.Text.Json;
using RyanDPI.Models;
using RyanDPI.Services;

namespace RyanDPI.Vpn
{
    /// <summary>
    /// Manages local WireGuard .conf profiles stored strictly inside the user's runtime data folder
    /// (%APPDATA%\RyanPrivacy\profiles\) and metadata in %APPDATA%\RyanPrivacy\vpn-settings.json.
    /// Zero profiles or secrets are ever bundled inside the repository or release packages.
    /// </summary>
    public sealed class VpnProfileStore
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public string DataDirectory { get; }
        public string ProfilesDirectory => Path.Combine(DataDirectory, "profiles");
        public string SettingsPath => Path.Combine(DataDirectory, "vpn-settings.json");

        public VpnSettingsModel Settings { get; private set; } = new();

        public VpnProfileStore(string? dataDirectoryOverride = null)
        {
            DataDirectory = dataDirectoryOverride ?? RyanDpiSettings.RyanPrivacyDataDirectory;
            Directory.CreateDirectory(DataDirectory);
            Directory.CreateDirectory(ProfilesDirectory);
        }

        public VpnSettingsModel LoadAndDiscover()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    var json = File.ReadAllText(SettingsPath, Utf8NoBom);
                    var loaded = JsonSerializer.Deserialize<VpnSettingsModel>(json, JsonOpts);
                    if (loaded != null)
                    {
                        loaded.Profiles ??= new List<VpnProfileRecord>();
                        loaded.SplitTunnelApps ??= new List<string>();
                        foreach (var p in loaded.Profiles)
                        {
                            p.BackupProfileIds ??= new List<string>();
                        }
                        Settings = loaded;
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"Could not read vpn-settings.json ({ex.Message}); initializing clean VPN settings.");
                Settings = new VpnSettingsModel();
            }

            DiscoverProfilesDirectory();
            return Settings;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                Directory.CreateDirectory(ProfilesDirectory);
                var json = JsonSerializer.Serialize(Settings, JsonOpts);
                File.WriteAllText(SettingsPath, json, Utf8NoBom);
            }
            catch (Exception ex)
            {
                LogService.Warn($"Could not save vpn-settings.json: {ex.Message}");
            }
        }

        public string GetProfileConfigPath(VpnProfileRecord profile) =>
            Path.Combine(ProfilesDirectory, Path.GetFileName(profile.FileName));

        public bool TryLoadParsedConfig(VpnProfileRecord profile, out ParsedWireGuardConfig? parsed, out string error)
        {
            return WireGuardConfigParser.TryParseFile(GetProfileConfigPath(profile), out parsed, out error);
        }

        public bool TryLoadUnifiedProfile(VpnProfileRecord profile, out ParsedAnyVpnProfile? parsed, out string error)
        {
            return ObfuscatedProtocolParser.TryParseFile(GetProfileConfigPath(profile), out parsed, out error);
        }

        public VpnProfileRecord? FindById(string? id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            return Settings.Profiles.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        }

        public void DiscoverProfilesDirectory()
        {
            Directory.CreateDirectory(ProfilesDirectory);
            bool changed = false;

            // Remove stale entries whose profile file was deleted externally (.conf, .json, .uri, .txt)
            var supportedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".conf", ".json", ".uri", ".txt" };
            var existingFiles = new HashSet<string>(
                Directory.GetFiles(ProfilesDirectory, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => supportedExts.Contains(Path.GetExtension(f)))
                    .Select(Path.GetFileName)
                    .Where(n => !string.IsNullOrWhiteSpace(n))!,
                StringComparer.OrdinalIgnoreCase);

            int removed = Settings.Profiles.RemoveAll(p => !existingFiles.Contains(p.FileName));
            if (removed > 0) changed = true;

            // Auto-register newly dropped .conf / .json / .uri files in %APPDATA%\RyanPrivacy\profiles\
            foreach (var fileName in existingFiles.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                var existing = Settings.Profiles.FirstOrDefault(p => p.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
                var fullPath = Path.Combine(ProfilesDirectory, fileName);
                if (!ObfuscatedProtocolParser.TryParseFile(fullPath, out var parsed, out _) || parsed == null)
                    continue;

                if (existing != null)
                {
                    if (existing.Protocol != parsed.Protocol)
                    {
                        existing.Protocol = parsed.Protocol;
                        changed = true;
                    }
                    continue;
                }

                var (cc, cn, serverLabel) = parsed.WireGuard != null
                    ? GeoIpCountryDetector.DetectOffline(parsed.WireGuard, fileName)
                    : DetectCountryOfflineFromTag(parsed.ServerTag, fileName);
                var id = MakeUniqueId(Path.GetFileNameWithoutExtension(fileName));
                Settings.Profiles.Add(new VpnProfileRecord
                {
                    Id = id,
                    DisplayName = $"{cn} ({serverLabel})",
                    FileName = fileName,
                    Protocol = parsed.Protocol,
                    CountryCode = cc,
                    CountryName = cn,
                    ServerLabel = serverLabel,
                    FailoverStrategy = FailoverStrategy.SingleSessionStandby
                });
                changed = true;
            }

            // Ensure valid selected profile
            if (string.IsNullOrWhiteSpace(Settings.SelectedProfileId) ||
                FindById(Settings.SelectedProfileId) == null)
            {
                Settings.SelectedProfileId = Settings.Profiles
                    .FirstOrDefault(p => !p.IsBackupOnly)?.Id
                    ?? Settings.Profiles.FirstOrDefault()?.Id
                    ?? string.Empty;
                changed = true;
            }

            if (string.IsNullOrWhiteSpace(Settings.SmartBridgeFallbackProfileId) ||
                FindById(Settings.SmartBridgeFallbackProfileId) == null)
            {
                Settings.SmartBridgeFallbackProfileId = Settings.SelectedProfileId;
                changed = true;
            }

            if (changed) Save();
        }

        public (bool Success, VpnProfileRecord? Profile, string Message) ImportConfFile(string sourcePath)
        {
            if (!File.Exists(sourcePath))
                return (false, null, "Selected .conf file does not exist.");

            var rawText = File.ReadAllText(sourcePath);
            var fileName = Path.GetFileName(sourcePath);
            return ImportRawConfig(rawText, fileName);
        }

        public (bool Success, VpnProfileRecord? Profile, string Message) ImportRawConfig(string rawText, string suggestedFileName)
        {
            if (!ObfuscatedProtocolParser.TryParseAny(rawText, suggestedFileName, out var parsed, out var error) || parsed == null)
            {
                return (false, null, $"Invalid VPN config (expected WireGuard/AmneziaWG .conf, vless://, hysteria2://, or sing-box JSON): {error}");
            }

            Directory.CreateDirectory(ProfilesDirectory);

            var baseName = Path.GetFileNameWithoutExtension(suggestedFileName);
            if (string.IsNullOrWhiteSpace(baseName))
            {
                baseName = string.IsNullOrWhiteSpace(parsed.ServerTag)
                    ? parsed.Protocol.ToString().ToLowerInvariant() + "_profile"
                    : parsed.ServerTag.Replace('#', '_');
            }
            var safeBase = SanitizeFileName(baseName);
            if (string.IsNullOrWhiteSpace(safeBase)) safeBase = "vpn_profile";

            string ext = parsed.Protocol switch
            {
                VpnProtocolType.WireGuard or VpnProtocolType.AmneziaWG => ".conf",
                _ => rawText.TrimStart().StartsWith("{") ? ".json" : ".uri"
            };

            var targetFileName = $"{safeBase}{ext}";
            int suffix = 2;
            while (File.Exists(Path.Combine(ProfilesDirectory, targetFileName)) &&
                   Settings.Profiles.Any(p => p.FileName.Equals(targetFileName, StringComparison.OrdinalIgnoreCase)))
            {
                targetFileName = $"{safeBase}_{suffix++}{ext}";
            }

            var targetPath = Path.Combine(ProfilesDirectory, targetFileName);
            File.WriteAllText(targetPath, rawText.Replace("\r\n", "\n"), Utf8NoBom);

            var (cc, cn, serverLabel) = parsed.WireGuard != null
                ? GeoIpCountryDetector.DetectOffline(parsed.WireGuard, targetFileName)
                : DetectCountryOfflineFromTag(parsed.ServerTag, targetFileName);

            var record = new VpnProfileRecord
            {
                Id = MakeUniqueId(Path.GetFileNameWithoutExtension(targetFileName)),
                DisplayName = $"{cn} ({serverLabel})",
                FileName = targetFileName,
                Protocol = parsed.Protocol,
                CountryCode = cc,
                CountryName = cn,
                ServerLabel = serverLabel,
                FailoverStrategy = FailoverStrategy.SingleSessionStandby
            };

            Settings.Profiles.Add(record);
            if (string.IsNullOrWhiteSpace(Settings.SelectedProfileId))
            {
                Settings.SelectedProfileId = record.Id;
            }
            if (string.IsNullOrWhiteSpace(Settings.SmartBridgeFallbackProfileId))
            {
                Settings.SmartBridgeFallbackProfileId = record.Id;
            }
            Save();

            return (true, record, $"Imported [{record.ProtocolBadge}] {record.DisplayName} ({parsed.EndpointDisplay}).");
        }

        private static (string CountryCode, string CountryName, string ServerLabel) DetectCountryOfflineFromTag(string tag, string fileName)
        {
            var probe = new ParsedWireGuardConfig
            {
                SourceFileName = fileName,
                DetectedServerTag = tag ?? string.Empty
            };
            return GeoIpCountryDetector.DetectOffline(probe, fileName);
        }

        public (int ImportedCount, int FailedCount) ImportFolder(string folderPath)
        {
            int ok = 0, fail = 0;
            if (!Directory.Exists(folderPath)) return (0, 0);
            var supportedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".conf", ".json", ".uri", ".txt" };
            foreach (var file in Directory.GetFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f => supportedExts.Contains(Path.GetExtension(f))))
            {
                var (s, _, _) = ImportConfFile(file);
                if (s) ok++; else fail++;
            }
            return (ok, fail);
        }

        public bool DeleteProfile(string profileId)
        {
            var prof = FindById(profileId);
            if (prof == null) return false;

            var confPath = GetProfileConfigPath(prof);
            try { if (File.Exists(confPath)) File.Delete(confPath); } catch { }

            Settings.Profiles.Remove(prof);
            foreach (var p in Settings.Profiles)
            {
                p.BackupProfileIds.RemoveAll(b => b.Equals(profileId, StringComparison.OrdinalIgnoreCase));
            }
            if (Settings.SelectedProfileId.Equals(profileId, StringComparison.OrdinalIgnoreCase))
            {
                Settings.SelectedProfileId = Settings.Profiles.FirstOrDefault()?.Id ?? string.Empty;
            }
            if (Settings.SmartBridgeFallbackProfileId.Equals(profileId, StringComparison.OrdinalIgnoreCase))
            {
                Settings.SmartBridgeFallbackProfileId = Settings.SelectedProfileId;
            }
            Save();
            return true;
        }

        public void AttachBackup(string primaryId, string backupId)
        {
            var primary = FindById(primaryId);
            var backup = FindById(backupId);
            if (primary == null || backup == null || primary.Id.Equals(backup.Id, StringComparison.OrdinalIgnoreCase))
                return;

            if (!primary.BackupProfileIds.Contains(backup.Id, StringComparer.OrdinalIgnoreCase))
            {
                primary.BackupProfileIds.Add(backup.Id);
                Save();
            }
        }

        public void DetachBackup(string primaryId, string backupId)
        {
            var primary = FindById(primaryId);
            if (primary == null) return;
            primary.BackupProfileIds.RemoveAll(b => b.Equals(backupId, StringComparison.OrdinalIgnoreCase));
            Save();
        }

        public async Task EnrichCountryMetadataAsync(CancellationToken ct = default)
        {
            bool anyUpdated = false;
            foreach (var prof in Settings.Profiles.ToList())
            {
                if (!TryLoadUnifiedProfile(prof, out var parsed, out _) || parsed == null) continue;
                var geo = await GeoIpCountryDetector.LookupEndpointCachedAsync(parsed.EndpointHost, ct);
                if (geo != null && !string.IsNullOrWhiteSpace(geo.CountryCode) && geo.CountryCode != "XX")
                {
                    if (!prof.CountryCode.Equals(geo.CountryCode, StringComparison.OrdinalIgnoreCase) ||
                        prof.CountryName == "Unknown" || prof.CountryName == "Custom / Unknown")
                    {
                        prof.CountryCode = geo.CountryCode;
                        prof.CountryName = geo.CountryName;
                        if (prof.DisplayName.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase) ||
                            prof.DisplayName.StartsWith("Custom / Unknown", StringComparison.OrdinalIgnoreCase))
                        {
                            prof.DisplayName = $"{geo.CountryName} ({prof.ServerLabel})";
                        }
                        anyUpdated = true;
                    }
                }
            }
            if (anyUpdated) Save();
        }

        private string MakeUniqueId(string rawBase)
        {
            var clean = SanitizeFileName(rawBase).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(clean)) clean = "profile";
            var candidate = clean;
            int idx = 2;
            while (Settings.Profiles.Any(p => p.Id.Equals(candidate, StringComparison.OrdinalIgnoreCase)))
            {
                candidate = $"{clean}_{idx++}";
            }
            return candidate;
        }

        private static string SanitizeFileName(string raw)
        {
            var sb = new StringBuilder();
            foreach (var c in raw)
            {
                if (char.IsLetterOrDigit(c) || c is '-' or '_') sb.Append(c);
                else if (c is ' ' or '.') sb.Append('_');
            }
            return sb.ToString().Trim('_');
        }
    }
}
