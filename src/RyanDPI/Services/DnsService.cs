using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using RyanDPI.Models;

namespace RyanDPI.Services
{
    public sealed class AdapterDohEntry
    {
        [JsonPropertyName("subKey")]
        public string SubKey { get; set; } = string.Empty; // e.g. "Doh\\1.1.1.1" or "Doh6\\2606:4700:4700::1111"

        [JsonPropertyName("dohFlags")]
        public long DohFlags { get; set; }

        [JsonPropertyName("dohTemplate")]
        public string DohTemplate { get; set; } = string.Empty;
    }

    public sealed class AdapterDnsSnapshot
    {
        [JsonPropertyName("interfaceGuid")]
        public string InterfaceGuid { get; set; } = string.Empty;

        [JsonPropertyName("interfaceIndex")]
        public int InterfaceIndex { get; set; }

        [JsonPropertyName("interfaceName")]
        public string InterfaceName { get; set; } = string.Empty;

        [JsonPropertyName("isUp")]
        public bool IsUp { get; set; }

        [JsonPropertyName("ipv4Dhcp")]
        public bool Ipv4Dhcp { get; set; } = true;

        [JsonPropertyName("ipv4Servers")]
        public List<string> Ipv4Servers { get; set; } = new();

        [JsonPropertyName("ipv6Dhcp")]
        public bool Ipv6Dhcp { get; set; } = true;

        [JsonPropertyName("ipv6Servers")]
        public List<string> Ipv6Servers { get; set; } = new();

        [JsonPropertyName("dohEntries")]
        public List<AdapterDohEntry> DohEntries { get; set; } = new();
    }

    public sealed class DnsSystemSnapshot
    {
        [JsonPropertyName("capturedAtUtc")]
        public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;

        [JsonPropertyName("hadWindowsSecureDns")]
        public bool HadWindowsSecureDns { get; set; }

        [JsonPropertyName("netshEncryptionRaw")]
        public string NetshEncryptionRaw { get; set; } = string.Empty;

        [JsonPropertyName("adapters")]
        public List<AdapterDnsSnapshot> Adapters { get; set; } = new();
    }

    public sealed class DnsApplyResult
    {
        public bool Success { get; init; }
        public string Summary { get; init; } = string.Empty;
        public bool PreservedUserSecureDns { get; init; }
        public bool AppliedManagedDns { get; init; }
    }

    public sealed class DnsService
    {
        public const string DnsCryptServiceName = "dnscrypt-proxy";
        public const string PreservedSecureDnsBadgeText = "Keeping your Windows Secure DNS";

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly JsonSerializerOptions SnapshotJsonOpts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        private readonly string _engineDnsCryptDir;
        private readonly string _snapshotPath;

        public bool LastPreservedUserSecureDns { get; private set; }

        public string SnapshotFilePath => _snapshotPath;

        public DnsService(string engineRootDir, string? snapshotFilePathOverride = null)
        {
            _engineDnsCryptDir = Path.Combine(engineRootDir, "dnscrypt");
            _snapshotPath = snapshotFilePathOverride
                ?? Path.Combine(RyanDpiSettings.RyanPrivacyDataDirectory, "dns-snapshot.json");
        }

        public ComponentState GetDnsCryptState()
        {
            return ServiceControlHelper.QueryServiceState(DnsCryptServiceName);
        }

        public bool HasPendingDnsSnapshot() => File.Exists(_snapshotPath);

        /// <summary>
        /// Pure, unit-testable helper: inspects adapter DoH registry entries and optional `netsh dns show encryption`
        /// output to detect if the user already has Windows 11 Secure DNS (DoH) configured on an active adapter.
        /// Ignores loopback 127.0.0.1 / ::1 (RyanPrivacy's own dnscrypt-proxy).
        /// </summary>
        public static (bool HasExistingSecureDns, string Summary) DetectExistingWindowsSecureDns(
            IEnumerable<AdapterDnsSnapshot> adapters,
            string? netshEncryptionOutput = null)
        {
            var matchedServers = new List<string>();
            var adapterList = adapters.ToList();

            foreach (var a in adapterList.Where(x => x.IsUp || adapterList.Count == 1))
            {
                bool isLocalDnsCrypt = a.Ipv4Servers.Any(s => s.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase));
                if (isLocalDnsCrypt) continue;

                foreach (var doh in a.DohEntries)
                {
                    if (doh.DohFlags > 0 || !string.IsNullOrWhiteSpace(doh.DohTemplate))
                    {
                        var serverLabel = string.IsNullOrWhiteSpace(doh.DohTemplate)
                            ? doh.SubKey
                            : $"{doh.SubKey} ({doh.DohTemplate})";
                        matchedServers.Add(serverLabel);
                    }
                }
            }

            if (matchedServers.Count > 0)
            {
                return (true, $"Windows Secure DNS (DoH) active: {string.Join(", ", matchedServers.Take(2))}");
            }

            // Secondary check via `netsh dns show encryption` (for DoH auto-upgrade / system-level entries matching active adapter DNS)
            if (!string.IsNullOrWhiteSpace(netshEncryptionOutput))
            {
                var activeDnsIps = adapterList
                    .Where(a => a.IsUp)
                    .SelectMany(a => a.Ipv4Servers.Concat(a.Ipv6Servers))
                    .Where(ip => !ip.Equals("127.0.0.1") && !ip.Equals("::1"))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (activeDnsIps.Count > 0)
                {
                    string? currentIp = null;
                    foreach (var rawLine in netshEncryptionOutput.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var line = rawLine.Trim();
                        if (line.StartsWith("Encryption settings for ", StringComparison.OrdinalIgnoreCase))
                        {
                            currentIp = line["Encryption settings for ".Length..].Trim().TrimEnd(':');
                        }
                        else if (currentIp != null && activeDnsIps.Contains(currentIp) &&
                                 line.Contains("DNS-over-HTTPS", StringComparison.OrdinalIgnoreCase))
                        {
                            return (true, $"Windows Secure DNS (DoH) active on {currentIp}");
                        }
                    }
                }
            }

            return (false, "No Windows Secure DNS (DoH) detected");
        }

        /// <summary>
        /// Pure, unit-testable decision policy for "Preserve Existing Windows Secure DNS (DoH)" mode (DEFAULT ON).
        /// Keeps the user's configured Windows 11 DoH untouched whenever Preserve Mode is ON, active DoH is present,
        /// and plain ISP DNS poisoning is NOT detected.
        /// </summary>
        public static bool ShouldPreserveExistingSecureDns(
            bool preserveExistingSecureDnsSetting,
            bool hasExistingWindowsSecureDns,
            bool plainIspDnsPoisoned)
        {
            return preserveExistingSecureDnsSetting && hasExistingWindowsSecureDns && !plainIspDnsPoisoned;
        }

        public static string SerializeSnapshot(DnsSystemSnapshot snapshot) =>
            JsonSerializer.Serialize(snapshot, SnapshotJsonOpts);

        public static DnsSystemSnapshot? DeserializeSnapshot(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<DnsSystemSnapshot>(json, SnapshotJsonOpts);
        }

        /// <summary>
        /// <summary>
        /// Captures the exact live IPv4/IPv6 DNS servers (DHCP vs Static) and Windows 11 DohInterfaceSettings
        /// registry entries for all physical & active non-virtual adapters via pure native .NET + Registry APIs
        /// (ZERO PowerShell / hidden child-process spawns!).
        /// </summary>
        public DnsSystemSnapshot CaptureLiveDnsSnapshot()
        {
            var adapters = new List<AdapterDnsSnapshot>();
            try
            {
                foreach (var ni in EnumerateTargetAdaptersNative())
                {
                    var guid = ni.Id;
                    if (string.IsNullOrWhiteSpace(guid)) continue;

                    var ipProps = ni.GetIPProperties();
                    int ifIndex = 0;
                    try { ifIndex = ipProps.GetIPv4Properties()?.Index ?? 0; } catch { }
                    if (ifIndex <= 0)
                    {
                        try { ifIndex = ipProps.GetIPv6Properties()?.Index ?? 0; } catch { }
                    }

                    string v4Static = ReadInterfaceNameServerRegistry(isIpv6: false, guid);
                    string v6Static = ReadInterfaceNameServerRegistry(isIpv6: true, guid);

                    var v4Servers = ipProps.DnsAddresses
                        .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                        .Select(a => a.ToString())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var v6Servers = ipProps.DnsAddresses
                        .Where(a => a.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsIPv6SiteLocal)
                        .Select(a => a.ToString())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    var dohEntries = ReadDohEntriesFromRegistry(guid);

                    adapters.Add(new AdapterDnsSnapshot
                    {
                        InterfaceGuid = guid,
                        InterfaceIndex = ifIndex,
                        InterfaceName = ni.Name,
                        IsUp = ni.OperationalStatus == OperationalStatus.Up,
                        Ipv4Dhcp = string.IsNullOrWhiteSpace(v4Static),
                        Ipv4Servers = v4Servers,
                        Ipv6Dhcp = string.IsNullOrWhiteSpace(v6Static),
                        Ipv6Servers = v6Servers,
                        DohEntries = dohEntries
                    });
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"[DNS Snapshot] Native capture warning: {ex.Message}");
            }

            var (hasDoh, _) = DetectExistingWindowsSecureDns(adapters, netshEncryptionOutput: null);
            return new DnsSystemSnapshot
            {
                CapturedAtUtc = DateTime.UtcNow,
                HadWindowsSecureDns = hasDoh,
                NetshEncryptionRaw = string.Empty,
                Adapters = adapters
            };
        }

        private static List<NetworkInterface> EnumerateTargetAdaptersNative()
        {
            var result = new List<NetworkInterface>();
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                    continue;

                var desc = ni.Description ?? string.Empty;
                var name = ni.Name ?? string.Empty;
                if (desc.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("TAP", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("TUN", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                    desc.Contains("Npcap", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isPhysicalType =
                    ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.GigabitEthernet ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.FastEthernetT;

                if (isPhysicalType || ni.OperationalStatus == OperationalStatus.Up)
                {
                    result.Add(ni);
                }
            }
            return result;
        }

        private static string ReadInterfaceNameServerRegistry(bool isIpv6, string interfaceGuid)
        {
            try
            {
                var sub = isIpv6
                    ? $@"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\{interfaceGuid}"
                    : $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{interfaceGuid}";
                using var key = Registry.LocalMachine.OpenSubKey(sub, writable: false);
                return key?.GetValue("NameServer") as string ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static List<AdapterDohEntry> ReadDohEntriesFromRegistry(string interfaceGuid)
        {
            var list = new List<AdapterDohEntry>();
            try
            {
                var rootPath = $@"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\{interfaceGuid}\DohInterfaceSettings";
                using var root = Registry.LocalMachine.OpenSubKey(rootPath, writable: false);
                if (root == null) return list;

                foreach (var family in new[] { "Doh", "Doh6" })
                {
                    using var famKey = root.OpenSubKey(family, writable: false);
                    if (famKey == null) continue;
                    foreach (var ipSubName in famKey.GetSubKeyNames())
                    {
                        using var entryKey = famKey.OpenSubKey(ipSubName, writable: false);
                        if (entryKey == null) continue;
                        long flags = 0;
                        var rawFlags = entryKey.GetValue("DohFlags");
                        if (rawFlags is long l) flags = l;
                        else if (rawFlags is int i) flags = i;
                        var tmpl = entryKey.GetValue("DohTemplate") as string ?? string.Empty;
                        list.Add(new AdapterDohEntry
                        {
                            SubKey = $@"{family}\{ipSubName}",
                            DohFlags = flags,
                            DohTemplate = tmpl
                        });
                    }
                }
            }
            catch { }
            return list;
        }

        private static void WriteDohEntriesToRegistry(string interfaceGuid, IEnumerable<AdapterDohEntry> entries)
        {
            try
            {
                var parentPath = $@"SYSTEM\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\{interfaceGuid}";
                using var parent = Registry.LocalMachine.CreateSubKey(parentPath, writable: true);
                if (parent == null) return;
                try { parent.DeleteSubKeyTree("DohInterfaceSettings", throwOnMissingSubKey: false); } catch { }

                var list = entries.Where(e => !string.IsNullOrWhiteSpace(e.SubKey)).ToList();
                if (list.Count == 0) return;

                using var dohRoot = parent.CreateSubKey("DohInterfaceSettings", writable: true);
                if (dohRoot == null) return;
                foreach (var e in list)
                {
                    using var sub = dohRoot.CreateSubKey(e.SubKey, writable: true);
                    if (sub == null) continue;
                    sub.SetValue("DohFlags", e.DohFlags, RegistryValueKind.QWord);
                    if (!string.IsNullOrWhiteSpace(e.DohTemplate))
                    {
                        sub.SetValue("DohTemplate", e.DohTemplate, RegistryValueKind.String);
                    }
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"[DNS Registry] Could not update DoH entries for {interfaceGuid}: {ex.Message}");
            }
        }

        private static void ApplyAdapterDnsServersNative(string interfaceName, bool ipv4Dhcp, IEnumerable<string>? ipv4Servers, bool ipv6Dhcp, IEnumerable<string>? ipv6Servers)
        {
            if (string.IsNullOrWhiteSpace(interfaceName)) return;

            var v4List = (ipv4Servers ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
            if (ipv4Dhcp || v4List.Count == 0)
            {
                CommandRunner.RunArgs("netsh.exe", new[] { "interface", "ipv4", "set", "dnsservers", $"name={interfaceName}", "source=dhcp" }, 8000);
            }
            else
            {
                CommandRunner.RunArgs("netsh.exe", new[] { "interface", "ipv4", "set", "dnsservers", $"name={interfaceName}", "source=static", $"address={v4List[0]}", "validate=no" }, 8000);
                for (int i = 1; i < v4List.Count; i++)
                {
                    CommandRunner.RunArgs("netsh.exe", new[] { "interface", "ipv4", "add", "dnsservers", $"name={interfaceName}", $"address={v4List[i]}", $"index={i + 1}", "validate=no" }, 8000);
                }
            }

            var v6List = (ipv6Servers ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();
            if (ipv6Dhcp || v6List.Count == 0)
            {
                CommandRunner.RunArgs("netsh.exe", new[] { "interface", "ipv6", "set", "dnsservers", $"name={interfaceName}", "source=dhcp" }, 8000);
            }
            else
            {
                CommandRunner.RunArgs("netsh.exe", new[] { "interface", "ipv6", "set", "dnsservers", $"name={interfaceName}", "source=static", $"address={v6List[0]}", "validate=no" }, 8000);
                for (int i = 1; i < v6List.Count; i++)
                {
                    CommandRunner.RunArgs("netsh.exe", new[] { "interface", "ipv6", "add", "dnsservers", $"name={interfaceName}", $"address={v6List[i]}", $"index={i + 1}", "validate=no" }, 8000);
                }
            }
        }

        /// <summary>
        /// Saves a pre-modification DNS + Windows 11 DoH snapshot if no active un-restored snapshot already exists.
        /// Never overwrites the user's true original snapshot with 127.0.0.1!
        /// </summary>
        public bool EnsureSnapshotSavedBeforeModify(DnsSystemSnapshot? preCaptured = null)
        {
            try
            {
                if (File.Exists(_snapshotPath))
                {
                    LogService.Info("[DNS Snapshot] Preserving existing pre-RyanPrivacy DNS/DoH snapshot.");
                    return true;
                }

                var snap = preCaptured ?? CaptureLiveDnsSnapshot();
                if (snap.Adapters.Count == 0) return false;

                // Never accidentally save 127.0.0.1 as the user's "original" DNS
                bool allAlreadyLocalDnsCrypt = snap.Adapters
                    .Where(a => a.IsUp)
                    .All(a => a.Ipv4Servers.Any(ip => ip == "127.0.0.1"));
                if (allAlreadyLocalDnsCrypt && snap.Adapters.Any(a => a.IsUp))
                {
                    LogService.Info("[DNS Snapshot] Active adapters already point to 127.0.0.1; skipping overwrite of original snapshot.");
                    return false;
                }

                var dir = Path.GetDirectoryName(_snapshotPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_snapshotPath, SerializeSnapshot(snap), Utf8NoBom);
                LogService.Info($"[DNS Snapshot] Saved backup of {snap.Adapters.Count} adapter(s) (Windows Secure DNS={snap.HadWindowsSecureDns}) to {_snapshotPath}.");
                return true;
            }
            catch (Exception ex)
            {
                LogService.Warn($"[DNS Snapshot] Failed to persist backup: {ex.Message}");
                return false;
            }
        }

        public static async Task<bool> IsPlainSystemDnsPoisonedAsync()
        {
            try
            {
                using var cts = new CancellationTokenSource(3000);
                var addrs = await System.Net.Dns.GetHostAddressesAsync("discord.com", cts.Token);
                if (addrs == null || addrs.Length == 0) return true;
                // Detect classic ISP sinkhole / bogon DNS poisoning (0.0.0.0, 127.x.x.x, RFC1918 private IPs for discord.com)
                foreach (var a in addrs)
                {
                    if (IPAddress.IsLoopback(a) || a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any))
                        return true;
                    if (a.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var b = a.GetAddressBytes();
                        if (b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31))
                            return true;
                    }
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        public async Task<(bool Success, string Summary)> ApplyDnsModeAsync(
            DnsProtectionMode mode,
            string bundledSourceDir,
            bool preserveExistingSecureDns = true)
        {
            var res = await ApplyDnsModeDetailedAsync(mode, bundledSourceDir, preserveExistingSecureDns);
            return (res.Success, res.Summary);
        }

        public async Task<DnsApplyResult> ApplyDnsModeDetailedAsync(
            DnsProtectionMode mode,
            string bundledSourceDir,
            bool preserveExistingSecureDns = true)
        {
            LastPreservedUserSecureDns = false;

            if (mode == DnsProtectionMode.KeepSystemDns)
            {
                LogService.Info("DNS mode is set to 'Keep My Existing DNS'. Skipping DNS configuration.");
                return new DnsApplyResult
                {
                    Success = true,
                    Summary = LocalizationService.T("DnsSummary_Kept"),
                    PreservedUserSecureDns = false,
                    AppliedManagedDns = false
                };
            }

            // Capture current live DNS + Windows 11 DoH state BEFORE making any changes!
            var liveSnapshot = await Task.Run(CaptureLiveDnsSnapshot);
            var (hasExistingDoh, dohSummary) = DetectExistingWindowsSecureDns(liveSnapshot.Adapters, liveSnapshot.NetshEncryptionRaw);

            if (preserveExistingSecureDns && hasExistingDoh)
            {
                bool poisoned = await IsPlainSystemDnsPoisonedAsync();
                if (ShouldPreserveExistingSecureDns(preserveExistingSecureDns, hasExistingDoh, poisoned))
                {
                    LastPreservedUserSecureDns = true;
                    StopDnsCryptIfRunning();
                    LogService.Info($"[DNS Preserve] {dohSummary} — keeping user's existing Windows Secure DNS untouched (zero DoH clobbering!).");
                    return new DnsApplyResult
                    {
                        Success = true,
                        Summary = PreservedSecureDnsBadgeText,
                        PreservedUserSecureDns = true,
                        AppliedManagedDns = false
                    };
                }
                LogService.Warn($"[DNS Preserve] Existing Windows Secure DNS was detected, but DNS resolution for discord.com failed/poisoned — applying managed encrypted DNS after saving snapshot.");
            }

            // Snapshot exact original DNS & Windows 11 DoH BEFORE touching any adapter!
            await Task.Run(() => EnsureSnapshotSavedBeforeModify(liveSnapshot));

            switch (mode)
            {
                case DnsProtectionMode.WindowsNativeDoH:
                    LogService.Info("Applying Windows Native DoH (Google 8.8.8.8 + Quad9 9.9.9.9)...");
                    StopDnsCryptIfRunning();
                    var dohOk = await Task.Run(ApplyWindowsNativeDoH);
                    return new DnsApplyResult
                    {
                        Success = dohOk,
                        Summary = dohOk ? LocalizationService.T("DnsSummary_NativeDoH") : LocalizationService.T("DnsSummary_NativeDoHFail"),
                        AppliedManagedDns = dohOk
                    };

                case DnsProtectionMode.EncryptedDnsProxy:
                default:
                    LogService.Info("Configuring Encrypted DNS via DNSCrypt-Proxy (127.0.0.1 / ::1)...");
                    var proxyReady = await InstallAndVerifyDnsCryptAsync(bundledSourceDir);
                    if (proxyReady)
                    {
                        var adapterOk = await Task.Run(SetAdaptersToLocalDnsCrypt);
                        if (adapterOk)
                        {
                            LogService.Info("Encrypted DNS (DNSCrypt-Proxy) is active and verified.");
                            return new DnsApplyResult
                            {
                                Success = true,
                                Summary = LocalizationService.T("DnsSummary_EncryptedOk"),
                                AppliedManagedDns = true
                            };
                        }
                    }

                    // Safe fallback so the user is never left without DNS
                    LogService.Warn("DNSCrypt-Proxy could not start or respond on port 53. Falling back to Windows Native DoH...");
                    StopDnsCryptIfRunning();
                    var fallbackOk = await Task.Run(ApplyWindowsNativeDoH);
                    return new DnsApplyResult
                    {
                        Success = fallbackOk,
                        Summary = fallbackOk ? LocalizationService.T("DnsSummary_FallbackDoH") : LocalizationService.T("DnsSummary_AllFail"),
                        AppliedManagedDns = fallbackOk
                    };
            }
        }

        /// <summary>
        /// Restores the EXACT pre-RyanPrivacy IPv4/IPv6 DNS servers (DHCP or Static) AND Windows 11 Secure DNS (DoH)
        /// registry settings from dns-snapshot.json, verifies the restored state, and returns a detailed report.
        /// If no snapshot exists, safely reverts only 127.0.0.1/::1 adapters to DHCP without wiping unrelated user DoH!
        /// </summary>
        public async Task<(bool Success, string VerifiedReport)> RestoreOriginalDnsSnapshotAsync(bool removeDnsCryptService = false)
        {
            return await Task.Run(() =>
            {
                try
                {
                    if (removeDnsCryptService)
                    {
                        ServiceControlHelper.StopAndDeleteService(DnsCryptServiceName);
                    }
                    else
                    {
                        StopDnsCryptIfRunning();
                    }

                    if (File.Exists(_snapshotPath))
                    {
                        var json = File.ReadAllText(_snapshotPath, Utf8NoBom);
                        var snapshot = DeserializeSnapshot(json);
                        if (snapshot != null && snapshot.Adapters.Count > 0)
                        {
                            LogService.Info($"[DNS Restore] Restoring pre-RyanPrivacy DNS & Windows Secure DNS (DoH) snapshot natively ({snapshot.Adapters.Count} adapter(s))...");
                            var liveByGuid = NetworkInterface.GetAllNetworkInterfaces()
                                .Where(n => !string.IsNullOrWhiteSpace(n.Id))
                                .ToDictionary(n => n.Id, n => n, StringComparer.OrdinalIgnoreCase);

                            foreach (var a in snapshot.Adapters)
                            {
                                if (string.IsNullOrWhiteSpace(a.InterfaceGuid)) continue;
                                var liveName = liveByGuid.TryGetValue(a.InterfaceGuid, out var liveNi)
                                    ? liveNi.Name
                                    : a.InterfaceName;
                                var v4Clean = a.Ipv4Servers.Where(s => !string.IsNullOrWhiteSpace(s) && s != "127.0.0.1").ToList();
                                var v6Clean = a.Ipv6Servers.Where(s => !string.IsNullOrWhiteSpace(s) && s != "::1").ToList();
                                ApplyAdapterDnsServersNative(liveName, a.Ipv4Dhcp, v4Clean, a.Ipv6Dhcp, v6Clean);
                                WriteDohEntriesToRegistry(a.InterfaceGuid, a.DohEntries);
                            }

                            NativeDnsFlush.Flush();
                            try { File.Delete(_snapshotPath); } catch { }

                            var verified = VerifyLiveDnsSummary();
                            var report = $"Restored original Windows DNS & Secure DNS (DoH) from snapshot ({snapshot.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}).\n{verified}";
                            LogService.Info($"[DNS Restore] {report.Replace('\n', ' ')}");
                            return (true, report);
                        }
                    }

                    // No snapshot present: non-destructively revert ONLY adapters pointing to 127.0.0.1 / ::1
                    // so we NEVER wipe a user's existing Windows 11 Secure DNS (DoH)!
                    LogService.Info("[DNS Restore] No active snapshot file — restoring any adapters pointing to 127.0.0.1/::1 back to DHCP natively (preserving existing Windows Secure DNS)...");
                    foreach (var ni in EnumerateTargetAdaptersNative())
                    {
                        var dnsAddrs = ni.GetIPProperties().DnsAddresses.Select(a => a.ToString()).ToList();
                        bool hasLocalV4 = dnsAddrs.Contains("127.0.0.1");
                        bool hasLocalV6 = dnsAddrs.Contains("::1");
                        if (hasLocalV4 || hasLocalV6)
                        {
                            ApplyAdapterDnsServersNative(
                                ni.Name,
                                ipv4Dhcp: hasLocalV4,
                                ipv4Servers: hasLocalV4 ? null : dnsAddrs.Where(x => x.Contains('.')),
                                ipv6Dhcp: hasLocalV6,
                                ipv6Servers: hasLocalV6 ? null : dnsAddrs.Where(x => x.Contains(':')));
                        }
                    }
                    NativeDnsFlush.Flush();
                    var liveSummary = VerifyLiveDnsSummary();
                    var fbReport = $"Cleared local DNS proxy references (existing Windows Secure DNS preserved).\n{liveSummary}";
                    LogService.Info($"[DNS Restore] {fbReport.Replace('\n', ' ')}");
                    return (true, fbReport);
                }
                catch (Exception ex)
                {
                    LogService.Error($"[DNS Restore] Failed: {ex.Message}");
                    return (false, $"DNS restore error: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// Builds the exact PowerShell restore script for a saved DnsSystemSnapshot (pure & unit-testable).
        /// Uses InterfaceIndex & InterfaceGuid exclusively so spaces/Cyrillic in adapter names never break!
        /// </summary>
        public static string BuildRestoreSnapshotPowerShell(DnsSystemSnapshot snapshot)
        {
            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'SilentlyContinue'");

            foreach (var a in snapshot.Adapters)
            {
                if (string.IsNullOrWhiteSpace(a.InterfaceGuid)) continue;
                var guidEsc = a.InterfaceGuid.Replace("'", "''");

                sb.AppendLine($"$a = Get-NetAdapter | Where-Object {{ $_.InterfaceGuid -eq '{guidEsc}' }} | Select-Object -First 1");
                sb.AppendLine("if ($a) {");

                if (a.Ipv4Dhcp && a.Ipv6Dhcp)
                {
                    sb.AppendLine("    Set-DnsClientServerAddress -InterfaceIndex $a.InterfaceIndex -ResetServerAddresses");
                }
                else
                {
                    sb.AppendLine("    Set-DnsClientServerAddress -InterfaceIndex $a.InterfaceIndex -ResetServerAddresses");
                    var staticServers = new List<string>();
                    if (!a.Ipv4Dhcp) staticServers.AddRange(a.Ipv4Servers.Where(s => !string.IsNullOrWhiteSpace(s) && s != "127.0.0.1"));
                    if (!a.Ipv6Dhcp) staticServers.AddRange(a.Ipv6Servers.Where(s => !string.IsNullOrWhiteSpace(s) && s != "::1"));
                    if (staticServers.Count > 0)
                    {
                        var listLiteral = string.Join(", ", staticServers.Select(s => $"'{s.Replace("'", "''")}'"));
                        sb.AppendLine($"    Set-DnsClientServerAddress -InterfaceIndex $a.InterfaceIndex -ServerAddresses @({listLiteral})");
                    }
                }

                // Restore exact Windows 11 DohInterfaceSettings registry subkeys
                sb.AppendLine($"    $dohPath = 'HKLM:\\System\\CurrentControlSet\\Services\\Dnscache\\InterfaceSpecificParameters\\' + $a.InterfaceGuid + '\\DohInterfaceSettings'");
                sb.AppendLine("    if (Test-Path $dohPath) { Remove-Item -Path $dohPath -Recurse -Force }");
                foreach (var doh in a.DohEntries)
                {
                    if (string.IsNullOrWhiteSpace(doh.SubKey)) continue;
                    var subEsc = doh.SubKey.Replace("'", "''");
                    var tmplEsc = (doh.DohTemplate ?? string.Empty).Replace("'", "''");
                    sb.AppendLine($"    $p = Join-Path $dohPath '{subEsc}'");
                    sb.AppendLine("    New-Item -Path $p -Force | Out-Null");
                    sb.AppendLine($"    New-ItemProperty -Path $p -Name 'DohFlags' -Value ([int64]{doh.DohFlags}) -PropertyType Qword -Force | Out-Null");
                    if (!string.IsNullOrWhiteSpace(doh.DohTemplate))
                    {
                        sb.AppendLine($"    New-ItemProperty -Path $p -Name 'DohTemplate' -Value '{tmplEsc}' -PropertyType String -Force | Out-Null");
                    }
                }

                sb.AppendLine("}");
            }

            sb.AppendLine("Clear-DnsClientCache");
            sb.AppendLine("ipconfig /flushdns | Out-Null");
            return sb.ToString();
        }

        private string VerifyLiveDnsSummary()
        {
            var snap = CaptureLiveDnsSnapshot();
            var up = snap.Adapters.Where(a => a.IsUp).ToList();
            if (up.Count == 0) up = snap.Adapters.Take(2).ToList();
            var lines = new List<string>();
            foreach (var a in up)
            {
                var v4 = a.Ipv4Servers.Count > 0 ? string.Join(", ", a.Ipv4Servers) : "DHCP";
                var doh = a.DohEntries.Count > 0
                    ? $"DoH ON ({string.Join(", ", a.DohEntries.Select(d => string.IsNullOrWhiteSpace(d.DohTemplate) ? d.SubKey : d.DohTemplate))})"
                    : "DoH: System/Default";
                lines.Add($"• {a.InterfaceName}: IPv4=[{v4}] ({(a.Ipv4Dhcp ? "DHCP" : "Static")}) | {doh}");
            }
            return lines.Count > 0 ? string.Join("\n", lines) : "No active network adapters reported.";
        }

        public async Task<bool> ResetDnsToAutomaticAsync(bool removeDnsCryptService = true)
        {
            // Non-destructive: if a pre-RyanPrivacy DNS/DoH snapshot exists, restore it instead of wiping user DoH!
            if (HasPendingDnsSnapshot())
            {
                var (ok, _) = await RestoreOriginalDnsSnapshotAsync(removeDnsCryptService);
                return ok;
            }

            return await Task.Run(() =>
            {
                try
                {
                    LogService.Info("Resetting DNS settings to Automatic (DHCP)...");

                    if (removeDnsCryptService)
                    {
                        ServiceControlHelper.StopAndDeleteService(DnsCryptServiceName);
                    }
                    else
                    {
                        StopDnsCryptIfRunning();
                    }

                    foreach (var ni in EnumerateTargetAdaptersNative())
                    {
                        ApplyAdapterDnsServersNative(ni.Name, ipv4Dhcp: true, ipv4Servers: null, ipv6Dhcp: true, ipv6Servers: null);
                    }
                    NativeDnsFlush.Flush();
                    LogService.Info("DNS reset to DHCP completed natively.");
                    return true;
                }
                catch (Exception ex)
                {
                    LogService.Error($"DNS reset failed: {ex.Message}");
                    return false;
                }
            });
        }

        public void EnsureDnsCryptRunningIfInstalled()
        {
            var state = GetDnsCryptState();
            if (state == ComponentState.Stopped)
            {
                LogService.Info("Starting dnscrypt-proxy service natively...");
                ServiceControlHelper.StartService(DnsCryptServiceName, 12000);
            }
        }

        private void StopDnsCryptIfRunning()
        {
            var state = GetDnsCryptState();
            if (state == ComponentState.Running)
            {
                LogService.Info("Stopping dnscrypt-proxy service...");
                ServiceControlHelper.StopService(DnsCryptServiceName);
            }
        }

        private async Task<bool> InstallAndVerifyDnsCryptAsync(string bundledSourceDir)
        {
            try
            {
                var targetExe = Path.Combine(_engineDnsCryptDir, "dnscrypt-proxy.exe");
                var targetToml = Path.Combine(_engineDnsCryptDir, "dnscrypt-proxy.toml");

                var currentState = GetDnsCryptState();
                var needsServiceRegistration = currentState == ComponentState.NotInstalled;

                if (!needsServiceRegistration)
                {
                    var binPath = ServiceControlHelper.QueryServiceBinaryPath(DnsCryptServiceName);
                    if (!binPath.Contains(_engineDnsCryptDir, StringComparison.OrdinalIgnoreCase))
                    {
                        LogService.Info("Existing dnscrypt-proxy service points to another folder. Migrating cleanly to RyanDPI engine...");
                        ServiceControlHelper.StopAndDeleteService(DnsCryptServiceName);
                        needsServiceRegistration = true;
                        currentState = ComponentState.NotInstalled;
                    }
                }

                var bundledToml = Path.Combine(bundledSourceDir, "dnscrypt-proxy.toml");
                bool configUpdated = File.Exists(bundledToml) && File.Exists(targetToml) &&
                    !File.ReadAllBytes(bundledToml).SequenceEqual(File.ReadAllBytes(targetToml));

                if (needsServiceRegistration || !File.Exists(targetExe) || !File.Exists(targetToml) || configUpdated)
                {
                    if (configUpdated)
                    {
                        LogService.Info("Detected updated low-latency dnscrypt-proxy.toml; refreshing DNS proxy configuration...");
                    }
                    if (currentState == ComponentState.Running)
                    {
                        ServiceControlHelper.StopService(DnsCryptServiceName);
                        await Task.Delay(300);
                    }

                    if (!Directory.Exists(bundledSourceDir))
                    {
                        LogService.Error($"Bundled dnscrypt-proxy directory missing: {bundledSourceDir}");
                        return false;
                    }

                    Directory.CreateDirectory(_engineDnsCryptDir);
                    foreach (var file in Directory.GetFiles(bundledSourceDir))
                    {
                        var dest = Path.Combine(_engineDnsCryptDir, Path.GetFileName(file));
                        File.Copy(file, dest, overwrite: true);
                    }

                    if (!File.Exists(targetExe))
                    {
                        LogService.Error("Failed to copy dnscrypt-proxy.exe to engine directory.");
                        return false;
                    }
                }

                if (needsServiceRegistration || GetDnsCryptState() == ComponentState.NotInstalled)
                {
                    var installRes = CommandRunner.RunArgs(targetExe, new[] { "-service", "install" }, 20000, _engineDnsCryptDir);
                    LogService.Info($"dnscrypt-proxy service install exit code: {installRes.ExitCode}");

                    if (GetDnsCryptState() == ComponentState.NotInstalled)
                    {
                        LogService.Error($"dnscrypt-proxy service registration failed: {installRes.CombinedOutput}");
                        return false;
                    }

                    bool autoStart = RyanDpiSettings.Load().StartWithWindows;
                    ServiceControlHelper.UpdateServiceStartTypeAndClearRecovery(
                        DnsCryptServiceName,
                        autoStart: autoStart,
                        description: "RyanPrivacy encrypted DNS resolver (DNSCrypt-Proxy)");
                }

                if (GetDnsCryptState() != ComponentState.Running)
                {
                    var (started, err) = ServiceControlHelper.StartService(DnsCryptServiceName, 15000);
                    LogService.Info($"dnscrypt-proxy start ok={started}, err={err}");
                }

                for (int attempt = 1; attempt <= 8; attempt++)
                {
                    if (await ProbeLocalDnsAsync("discord.com", 2500))
                    {
                        LogService.Info($"DNSCrypt-Proxy live DNS verification passed (attempt {attempt}).");
                        return true;
                    }

                    LogService.Info($"Waiting for DNSCrypt-Proxy to warm up resolvers (attempt {attempt}/8)...");
                    await Task.Delay(1200);
                }

                LogService.Warn("DNSCrypt-Proxy did not respond on 127.0.0.1:53 within timeout.");
                return false;
            }
            catch (Exception ex)
            {
                LogService.Error($"DNSCrypt-Proxy setup error: {ex.Message}");
                return false;
            }
        }

        private static bool SetAdaptersToLocalDnsCrypt()
        {
            try
            {
                int count = 0;
                foreach (var ni in EnumerateTargetAdaptersNative())
                {
                    ApplyAdapterDnsServersNative(ni.Name, ipv4Dhcp: false, ipv4Servers: new[] { "127.0.0.1" }, ipv6Dhcp: false, ipv6Servers: new[] { "::1" });
                    count++;
                }
                NativeDnsFlush.Flush();
                LogService.Info($"Configured {count} physical/active adapter(s) to 127.0.0.1 / ::1 natively.");
                return count > 0;
            }
            catch (Exception ex)
            {
                LogService.Warn($"SetAdaptersToLocalDnsCrypt failed: {ex.Message}");
                return false;
            }
        }

        private static bool ApplyWindowsNativeDoH()
        {
            try
            {
                var dohEntries = new[]
                {
                    new AdapterDohEntry { SubKey = @"Doh\8.8.8.8", DohFlags = 1, DohTemplate = "https://dns.google/dns-query" },
                    new AdapterDohEntry { SubKey = @"Doh\9.9.9.9", DohFlags = 1, DohTemplate = "https://dns.quad9.net/dns-query" },
                    new AdapterDohEntry { SubKey = @"Doh6\2001:4860:4860::8888", DohFlags = 1, DohTemplate = "https://dns.google/dns-query" },
                    new AdapterDohEntry { SubKey = @"Doh6\2620:fe::9", DohFlags = 1, DohTemplate = "https://dns.quad9.net/dns-query" }
                };

                int count = 0;
                foreach (var ni in EnumerateTargetAdaptersNative())
                {
                    ApplyAdapterDnsServersNative(
                        ni.Name,
                        ipv4Dhcp: false,
                        ipv4Servers: new[] { "8.8.8.8", "9.9.9.9" },
                        ipv6Dhcp: false,
                        ipv6Servers: new[] { "2001:4860:4860::8888", "2620:fe::9" });
                    WriteDohEntriesToRegistry(ni.Id, dohEntries);
                    count++;
                }
                NativeDnsFlush.Flush();
                LogService.Info($"Configured Windows Native DoH on {count} physical/active adapter(s) natively.");
                return count > 0;
            }
            catch (Exception ex)
            {
                LogService.Warn($"ApplyWindowsNativeDoH failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Sends a minimal standard DNS A-record query directly to 127.0.0.1:53 via UDP
        /// to verify DNSCrypt-Proxy is alive and returning real non-error DNS answers.
        /// </summary>
        public static async Task<bool> ProbeLocalDnsAsync(string hostname, int timeoutMs = 2500)
        {
            try
            {
                var query = BuildDnsAQuery(hostname);
                using var udp = new UdpClient();
                udp.Client.ReceiveTimeout = timeoutMs;
                var endpoint = new IPEndPoint(IPAddress.Loopback, 53);

                await udp.SendAsync(query, query.Length, endpoint);

                using var cts = new CancellationTokenSource(timeoutMs);
                var response = await udp.ReceiveAsync(cts.Token);
                var data = response.Buffer;

                if (data.Length < 12) return false;
                if (data[0] != query[0] || data[1] != query[1]) return false;
                bool isResponse = (data[2] & 0x80) != 0;
                int rcode = data[3] & 0x0F;
                int anCount = (data[6] << 8) | data[7];
                return isResponse && rcode == 0 && anCount >= 1;
            }
            catch
            {
                return false;
            }
        }

        public static byte[] BuildDnsAQuery(string hostname)
        {
            using var ms = new MemoryStream();
            ms.WriteByte(0x52);
            ms.WriteByte(0x44);
            ms.WriteByte(0x01);
            ms.WriteByte(0x00);
            ms.Write(new byte[] { 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });

            foreach (var label in hostname.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                var bytes = Encoding.ASCII.GetBytes(label);
                ms.WriteByte((byte)bytes.Length);
                ms.Write(bytes);
            }
            ms.WriteByte(0x00);
            ms.Write(new byte[] { 0x00, 0x01, 0x00, 0x01 });
            return ms.ToArray();
        }
    }
}
