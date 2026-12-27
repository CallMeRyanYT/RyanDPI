using System.IO;
using System.Text.Json;

namespace RyanDPI.Models
{
    public enum RegionPreset
    {
        GlobalUniversal, // Worldwide zero-lag DPI bypass (Turkey + Russia TSPU + all DPI blocks)
        Turkey,          // Turkey BTK zero-retransmit preset (Discord, Roblox, Roblox Studio, Wattpad)
        Russia,          // Russia TSPU-first preset (Discord + Voice, YouTube, Instagram, Roblox)
        Brazil           // Brazil ANPD Discord Screen Share / Video unlock (Discord-Only Split Tunnel, 0ms Game Lag)
    }

    public enum BrazilTunnelMode
    {
        BuiltInWarpMasque, // Free zero-login Cloudflare WARP over HTTP/3 MASQUE (usque on 127.0.0.1:1082)
        CustomSocks5       // User-provided non-Brazil SOCKS5 proxy (US/AR/EU — 100% guaranteed non-BR IP)
    }

    public enum RussiaDpiEngine
    {
        KernelWinWs, // Official zapret winws.exe + WinDivert64.sys kernel engine (recommended for Russia TSPU)
        ByeDpi       // User-space ciadpi.exe + ProxiFyre engine
    }

    public enum DnsProtectionMode
    {
        EncryptedDnsProxy, // dnscrypt-proxy (127.0.0.1 / ::1) - works on Win 10 & 11
        WindowsNativeDoH,  // Windows 11 native DoH (Google 8.8.8.8 + Quad9 9.9.9.9)
        KeepSystemDns      // Do not touch adapter DNS settings
    }

    public enum BypassProfile
    {
        AutoUniversal, // 7-stage zero-retransmit Global adaptive chain (any unlisted country)
        TurkeyBtk,     // Ultra-lean 3-stage Turkey BTK chain (0ms Stage 1, lowest RAM/latency)
        RussiaTspu,    // Russia TSPU-first chain (YouTube, Discord, Instagram, Roblox on packet 1)
        ClassicByeDpi, // Classic lightweight ByeDPI strategy with full-speed buffers
        StrictIsp,     // Aggressive TLS record + OOB + fake SNI TTL chain
        Custom         // User-defined custom ciadpi.exe parameters
    }

    public sealed class RyanDpiSettings
    {
        public const int DefaultSocksPort = 1080;
        public const int UsqueSocksPort = 1082;

        // 10-stage Global Zero-Lag strategy (Windows, Android & iOS parity):
        // - Dedicated --hosts :googlevideo.com fast-track FIRST: double TLS record split (1+s & -5+se right inside
        //   google|video.com) + byte-2 split + disorder + 3-byte SNI multi-split (4:14:3+s) for YouTube videos.
        // - General --auto=none chain: Stage 1 (--tlsrec 1+s) gives 0ms latency in Turkey / light DPI, followed
        //   by the proven v3.1.6 Russia Discord/YouTube chain (--split 2 --disorder -1+s --tlsrec 1+s & --oob 1+s).
        // Per-IP 24h caching (-u 86400 -L 3) locks onto the fastest working stage with zero extra lag!
        public const string AutoUniversalStrategy =
            "--hosts :googlevideo.com --tlsrec 1+s --tlsrec -5+se --split 2 --disorder 1+s --split 4:14:3+s " +
            "--auto=torst,redirect,ssl_err --hosts :googlevideo.com --split 2 --disoob 1+s --tlsrec -5+se --split 4:14:3+s " +
            "--auto=torst,redirect,ssl_err --hosts :googlevideo.com --fake -1 --ttl 3 --fake-sni www.wikipedia.org --fake-tls-mod=rand --tlsrec -5+se --disorder 1+s --split 4:14:3+s " +
            "--auto=none --tlsrec 1+s --mod-http=h,d " +
            "--auto=torst,redirect,ssl_err --tlsrec 1+s --split 1 --mod-http=h,d " +
            "--auto=torst,redirect,ssl_err --split 2 --disorder -1+s --tlsrec 1+s --mod-http=h,d " +
            "--auto=torst,redirect,ssl_err --oob 1+s --tlsrec 1+s " +
            "--auto=torst,redirect,ssl_err --fake -1 --ttl 5 --fake-sni www.wikipedia.org --fake-tls-mod=rand --disorder 3+s --tlsrec -5+se " +
            "--auto=torst,redirect,ssl_err --split 1 --disorder 3+s --mod-http=h,d " +
            "--auto=torst,redirect,ssl_err";

        // Ultra-lean 3-stage Turkey BTK chain: 0ms Stage 1 (--tlsrec 1+s) + Superonline split/OOB fallbacks.
        // Skips Russia/Iran fake-SNI stages so slow sites never waste time on unnecessary retries.
        public const string TurkeyBtkStrategy =
            "--tlsrec 1+s --mod-http=h,d " +
            "--auto=torst,redirect,ssl_err --tlsrec 1+s --split 1 --mod-http=h,d " +
            "--auto=torst,redirect,ssl_err --oob 1+s --tlsrec 1+s " +
            "--auto=torst,redirect,ssl_err";

        // Russia TSPU-first ByeDPI chain (fast -T 1 escalation for Rostelecom/MTS/Beeline/Megafon/Dom.ru):
        // - Dedicated --hosts :googlevideo.com fast-track FIRST (zero impact on Discord or any other app!).
        // - General Russia TSPU chain (--auto=none): starts directly with disorder+tlsrec+split (bypasses modern
        //   stateful RU TSPU without wasting 4-6s on plain --split 1 silent drops), escalating quickly in 1s to
        //   --oob / --disoob / --fake --ttl 4/6 and caching per-IP for 24h!
        public const string RussiaTspuStrategy =
            "--hosts :googlevideo.com --tlsrec 1+s --tlsrec -5+se --split 2 --disorder 1+s --split 4:14:3+s " +
            "--auto=torst,redirect,ssl_err --hosts :googlevideo.com --split 2 --disoob 1+s --tlsrec -5+se --split 4:14:3+s " +
            "--auto=torst,redirect,ssl_err --hosts :googlevideo.com --fake -1 --ttl 4 --fake-sni www.wikipedia.org --fake-tls-mod=rand --tlsrec -5+se --disorder 1+s --split 4:14:3+s " +
            "--auto=none --split 2 --disorder -1+s --tlsrec 1+s --mod-http=h,d " +
            "--auto=torst,redirect,ssl_err --oob 1+s --tlsrec 1+s --mod-http=h,d " +
            "--auto=torst,redirect,ssl_err --disoob 1+s --tlsrec -5+se --split 2 " +
            "--auto=torst,redirect,ssl_err --fake -1 --ttl 5 --fake-sni www.wikipedia.org --fake-tls-mod=rand --disorder 3+s --tlsrec -5+se " +
            "--auto=torst,redirect,ssl_err --fake -1 --ttl 7 --fake-sni www.google.com --fake-tls-mod=rand --split 1 --disorder 3+s --tlsrec 1+s " +
            "--auto=torst,redirect,ssl_err";

        public const string ClassicByeDpiStrategy =
            "--tlsrec 1+s --mod-http=h,d --auto=torst --split 1 --disorder 3+s";

        public const string StrictIspStrategy =
            "--split 2 --disorder -1+s --tlsrec -5+se --mod-http=h,d " +
            "--auto=torst,redirect,ssl_err --oob 1+s --tlsrec -5+se " +
            "--auto=torst,redirect,ssl_err --fake -1 --ttl 5 --fake-sni www.wikipedia.org --fake-tls-mod=rand --disorder 3+s --tlsrec -5+se " +
            "--auto=torst,redirect,ssl_err --split 1 --disorder 3+s --tlsrec -5+se --mod-http=h,d " +
            "--auto=torst,redirect,ssl_err";

        public bool IsDarkTheme { get; set; } = true;
        public string Language { get; set; } = "en";
        public bool AutoUpdateOnStartup { get; set; } = true;

        // Global / Country preset settings
        public bool RegionConfigured { get; set; } = false;
        public RegionPreset Region { get; set; } = RegionPreset.GlobalUniversal;
        public BrazilTunnelMode BrazilTunnel { get; set; } = BrazilTunnelMode.BuiltInWarpMasque;
        public bool BrazilIncludeBrowsers { get; set; } = false;
        public bool BrazilIncludeUdp { get; set; } = true;
        public string CustomSocksEndpoint { get; set; } = string.Empty;
        public string CustomSocksUsername { get; set; } = string.Empty;
        public string CustomSocksPassword { get; set; } = string.Empty;

        public DnsProtectionMode DnsMode { get; set; } = DnsProtectionMode.EncryptedDnsProxy;
        public bool PreserveExistingSecureDns { get; set; } = true;
        public BypassProfile Profile { get; set; } = BypassProfile.AutoUniversal;
        public RussiaDpiEngine RussiaEngine { get; set; } = RussiaDpiEngine.KernelWinWs;
        public string ActiveRussiaStrategyId { get; set; } = "ru-winws-multisplit-badseq";
        public string CustomStrategyArgs { get; set; } = AutoUniversalStrategy;
        public bool BypassLan { get; set; } = true;
        public bool TunnelUdp { get; set; } = false;
        public bool VmVpnHarmonyMode { get; set; } = true;
        // Always-on built-in engine protection for Discord & Discord Phoenix WebRTC Go Live UDP media.
        public bool DiscordScreenShareSafeMode
        {
            get => true;
            set { }
        }
        public string DismissedUpdateVersion { get; set; } = string.Empty;
        public List<string> ExcludedApps { get; set; } = new();

        // Auto-start Windows services on boot for ByeDPI/ProxiFyre/DNSCrypt modes (Turkey/Global/Brazil);
        // Russia Kernel WinWS stays cleanly in-session by default (StartWithWindows=false) so WinDivert never locks on reboot.
        public bool StartWithWindows { get; set; } = true;
        public bool AutoStartMigratedV444 { get; set; } = false;

        public static string RyanPrivacyDataDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RyanPrivacy");

        public static string LegacySettingsDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RyanDPI");

        public static string SettingsDirectory => RyanPrivacyDataDirectory;

        public static string SettingsFilePath => Path.Combine(SettingsDirectory, "dpi-settings.json");

        public static string LegacySettingsFilePath => Path.Combine(LegacySettingsDirectory, "settings.json");

        public bool UsesBuiltInUsqueService =>
            Region == RegionPreset.Brazil && BrazilTunnel == BrazilTunnelMode.BuiltInWarpMasque;

        public bool UsesKernelWinWsEngine =>
            Region == RegionPreset.Russia && RussiaEngine == RussiaDpiEngine.KernelWinWs;

        public int ActiveLocalEnginePort =>
            UsesBuiltInUsqueService ? UsqueSocksPort : DefaultSocksPort;

        public void ApplyRegionPreset(RegionPreset region)
        {
            Region = region;
            RegionConfigured = true;

            switch (region)
            {
                case RegionPreset.Turkey:
                    Profile = BypassProfile.TurkeyBtk;
                    DnsMode = DnsProtectionMode.EncryptedDnsProxy;
                    TunnelUdp = false;
                    StartWithWindows = true;
                    break;

                case RegionPreset.Russia:
                    Profile = BypassProfile.RussiaTspu;
                    RussiaEngine = RussiaDpiEngine.KernelWinWs;
                    if (string.IsNullOrWhiteSpace(ActiveRussiaStrategyId))
                        ActiveRussiaStrategyId = "ru-winws-multisplit-badseq";
                    DnsMode = DnsProtectionMode.EncryptedDnsProxy;
                    TunnelUdp = true;
                    StartWithWindows = false; // Clean in-session WinWS by default (no orphan WinDivert across reboots)
                    break;

                case RegionPreset.Brazil:
                    Profile = BypassProfile.AutoUniversal;
                    DnsMode = DnsProtectionMode.KeepSystemDns;
                    BrazilIncludeUdp = true;
                    StartWithWindows = true;
                    break;

                default: // GlobalUniversal
                    Profile = BypassProfile.AutoUniversal;
                    DnsMode = DnsProtectionMode.EncryptedDnsProxy;
                    TunnelUdp = false;
                    StartWithWindows = true;
                    break;
            }
        }

        public string BuildCiadpiArguments()
        {
            // Low-RAM, lowest-latency loopback settings:
            // -i 127.0.0.1 -p 1080 : Loopback-only local SOCKS5 proxy
            // -c 2048              : Supports 2,048 concurrent sockets at half the RAM footprint
            // -b 65536             : 64 KB socket buffer (saturates 2.5 Gbps while keeping RSS tiny)
            // -u 86400 -T 1/2 -L 3 : 24h per-IP strategy cache, 1s fast escalation on RU TSPU (2s elsewhere)
            int fallbackTimeoutSec = (Profile == BypassProfile.RussiaTspu || Region == RegionPreset.Russia) ? 1 : 2;
            var baseFlags = $"-i 127.0.0.1 -p {DefaultSocksPort} -c 2048 -b 65536 -u 86400 -T {fallbackTimeoutSec} -L 3";

            var rawStrategy = Profile switch
            {
                BypassProfile.TurkeyBtk => TurkeyBtkStrategy,
                BypassProfile.RussiaTspu => Services.RussiaTspuStrategyService.ResolveActiveByeDpiStrategyArgs(this),
                BypassProfile.ClassicByeDpi => ClassicByeDpiStrategy,
                BypassProfile.StrictIsp => StrictIspStrategy,
                BypassProfile.Custom => string.IsNullOrWhiteSpace(CustomStrategyArgs)
                    ? AutoUniversalStrategy
                    : CustomStrategyArgs,
                _ => AutoUniversalStrategy
            };

            // Normalize whitespace/newlines so sc.exe binPath never breaks on multi-line pasted flags
            var sanitized = string.Join(" ",
                rawStrategy.Replace("\r", " ").Replace("\n", " ")
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries));

            // Discord Screen Share & Phoenix Safe Mode is always ON by design:
            // never inject -a 1 UDP fake packets into WebRTC Go Live video streams (UDP 50000-65535),
            // preventing outgoing/incoming black screens on standard Discord and Discord Phoenix (Rust).
            return $"{baseFlags} {sanitized}";
        }

        /// <summary>
        /// Escapes arguments safely for embedding inside sc.exe binPath="...".
        /// </summary>
        public string BuildScBinPathValue(string executablePath)
        {
            var args = BuildCiadpiArguments().Replace("\"", "\\\"");
            return $"\\\"{executablePath}\\\" {args}";
        }

        public static string BuildUsqueScBinPathValue(string hostExePath, string usqueExePath, string usqueConfigPath)
        {
            return $"\\\"{hostExePath}\\\" --service-usque \\\"{usqueExePath}\\\" \\\"{usqueConfigPath}\\\" {UsqueSocksPort}";
        }

        public static string BuildPsiphonScBinPathValue(string hostExePath, string psiphonExePath, string usqueExePath, string psiphonDataDir)
        {
            return Services.CommandRunner.BuildScBinPath(
                hostExePath, "--service-psiphon", psiphonExePath, usqueExePath, psiphonDataDir, UsqueSocksPort.ToString());
        }

        public static string BuildWinWsScBinPathValue(string hostExePath, string winwsExePath, string argsFilePath)
        {
            return Services.CommandRunner.BuildScBinPath(
                hostExePath, "--service-winws", winwsExePath, argsFilePath);
        }

        public static RyanDpiSettings Load()
        {
            try
            {
                string? sourcePath = null;
                bool migratedFromLegacy = false;
                if (File.Exists(SettingsFilePath))
                {
                    sourcePath = SettingsFilePath;
                }
                else if (File.Exists(LegacySettingsFilePath))
                {
                    sourcePath = LegacySettingsFilePath;
                    migratedFromLegacy = true;
                }

                if (sourcePath != null)
                {
                    var json = File.ReadAllText(sourcePath);
                    var loaded = JsonSerializer.Deserialize<RyanDpiSettings>(json);
                    if (loaded != null)
                    {
                        loaded.ExcludedApps ??= new List<string>();
                        loaded.Language = Services.LocalizationService.NormalizeLanguage(loaded.Language);
                        loaded.CustomSocksEndpoint ??= string.Empty;
                        loaded.CustomSocksUsername ??= string.Empty;
                        loaded.CustomSocksPassword ??= string.Empty;
                        loaded.DismissedUpdateVersion ??= string.Empty;
                        if (string.IsNullOrWhiteSpace(loaded.ActiveRussiaStrategyId))
                        {
                            loaded.ActiveRussiaStrategyId = "ru-winws-multisplit-badseq";
                        }
                        if (string.IsNullOrWhiteSpace(loaded.CustomStrategyArgs))
                        {
                            loaded.CustomStrategyArgs = AutoUniversalStrategy;
                        }
                        bool needsSave = migratedFromLegacy;
                        if (!loaded.AutoStartMigratedV444)
                        {
                            // One-time v4.4.4 migration: restore automatic start on reboot for Turkey/Global/Brazil
                            // (v4.4.0-v4.4.3 accidentally defaulted StartWithWindows=false for all regions)
                            if (loaded.Region != RegionPreset.Russia)
                            {
                                loaded.StartWithWindows = true;
                            }
                            loaded.AutoStartMigratedV444 = true;
                            needsSave = true;
                        }
                        if (needsSave)
                        {
                            loaded.Save();
                        }
                        return loaded;
                    }
                }
            }
            catch
            {
                // Fall back to clean defaults if settings file is corrupted
            }

            return new RyanDpiSettings();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(SettingsDirectory);
                var options = new JsonSerializerOptions { WriteIndented = true };
                var json = JsonSerializer.Serialize(this, options);
                File.WriteAllText(SettingsFilePath, json);
            }
            catch
            {
                // Non-fatal
            }
        }
    }
}
