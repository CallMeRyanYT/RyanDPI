using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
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
        /// Captures the exact live IPv4/IPv6 DNS servers (DHCP vs Static) and Windows 11 DohInterfaceSettings
        /// registry entries for all physical & active non-virtual adapters.
        /// </summary>
        public DnsSystemSnapshot CaptureLiveDnsSnapshot()
        {
            const string psScript = @"
$ErrorActionPreference = 'SilentlyContinue'
$seen = @{}
$targets = @()

$phys = Get-NetAdapter -Physical | Where-Object { $_.InterfaceDescription -notlike '*Bluetooth*' -and $_.Name -notlike '*Bluetooth*' }
foreach ($a in $phys) {
    if (-not $seen.ContainsKey($a.InterfaceIndex)) { $seen[$a.InterfaceIndex] = $true; $targets += $a }
}

$active = Get-NetAdapter | Where-Object {
    $_.Status -eq 'Up' -and
    $_.InterfaceDescription -notlike '*Virtual*' -and
    $_.InterfaceDescription -notlike '*Hyper-V*' -and
    $_.InterfaceDescription -notlike '*WSL*' -and
    $_.Name -notlike '*vEthernet*' -and
    $_.InterfaceDescription -notlike '*TAP*' -and
    $_.InterfaceDescription -notlike '*TUN*' -and
    $_.InterfaceDescription -notlike '*VPN*' -and
    $_.InterfaceDescription -notlike '*Tailscale*' -and
    $_.InterfaceDescription -notlike '*Bluetooth*'
}
foreach ($a in $active) {
    if (-not $seen.ContainsKey($a.InterfaceIndex)) { $seen[$a.InterfaceIndex] = $true; $targets += $a }
}

$outList = @()
foreach ($a in $targets) {
    $guid = $a.InterfaceGuid
    $v4Reg = Get-ItemProperty -Path ('HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\' + $guid) -ErrorAction SilentlyContinue
    $v6Reg = Get-ItemProperty -Path ('HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\' + $guid) -ErrorAction SilentlyContinue

    $v4Static = if ($v4Reg -and $v4Reg.NameServer) { [string]$v4Reg.NameServer } else { '' }
    $v6Static = if ($v6Reg -and $v6Reg.NameServer) { [string]$v6Reg.NameServer } else { '' }

    $v4Servers = @((Get-DnsClientServerAddress -InterfaceIndex $a.InterfaceIndex -AddressFamily IPv4).ServerAddresses | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    $v6Servers = @((Get-DnsClientServerAddress -InterfaceIndex $a.InterfaceIndex -AddressFamily IPv6).ServerAddresses | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })

    $dohEntries = @()
    $dohRoot = 'HKLM:\System\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\' + $guid + '\DohInterfaceSettings'
    if (Test-Path $dohRoot) {
        foreach ($family in @('Doh', 'Doh6')) {
            $famPath = Join-Path $dohRoot $family
            if (Test-Path $famPath) {
                Get-ChildItem -Path $famPath | ForEach-Object {
                    $props = Get-ItemProperty -Path $_.PSPath -ErrorAction SilentlyContinue
                    $flags = if ($null -ne $props.DohFlags) { [int64]$props.DohFlags } else { 0 }
                    $tmpl = if ($null -ne $props.DohTemplate) { [string]$props.DohTemplate } else { '' }
                    $dohEntries += [PSCustomObject]@{
                        subKey = ($family + '\' + $_.PSChildName)
                        dohFlags = $flags
                        dohTemplate = $tmpl
                    }
                }
            }
        }
    }

    $outList += [PSCustomObject]@{
        interfaceGuid = [string]$guid
        interfaceIndex = [int]$a.InterfaceIndex
        interfaceName = [string]$a.Name
        isUp = ($a.Status -eq 'Up')
        ipv4Dhcp = [string]::IsNullOrWhiteSpace($v4Static)
        ipv4Servers = $v4Servers
        ipv6Dhcp = [string]::IsNullOrWhiteSpace($v6Static)
        ipv6Servers = $v6Servers
        dohEntries = $dohEntries
    }
}
ConvertTo-Json -InputObject @($outList) -Depth 6 -Compress
";
            var res = CommandRunner.RunPowerShell(psScript, 25000);
            var adapters = new List<AdapterDnsSnapshot>();
            if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StdOut))
            {
                try
                {
                    var trimmed = res.StdOut.Trim();
                    if (trimmed.StartsWith("{"))
                    {
                        var single = JsonSerializer.Deserialize<AdapterDnsSnapshot>(trimmed, SnapshotJsonOpts);
                        if (single != null) adapters.Add(single);
                    }
                    else if (trimmed.StartsWith("["))
                    {
                        var many = JsonSerializer.Deserialize<List<AdapterDnsSnapshot>>(trimmed, SnapshotJsonOpts);
                        if (many != null) adapters.AddRange(many);
                    }
                }
                catch (Exception ex)
                {
                    LogService.Warn($"[DNS Snapshot] JSON parse warning: {ex.Message}");
                }
            }

            var netshEnc = CommandRunner.RunArgs("netsh.exe", new[] { "dns", "show", "encryption" }, 8000);
            var (hasDoh, _) = DetectExistingWindowsSecureDns(adapters, netshEnc.StdOut);

            return new DnsSystemSnapshot
            {
                CapturedAtUtc = DateTime.UtcNow,
                HadWindowsSecureDns = hasDoh,
                NetshEncryptionRaw = netshEnc.StdOut ?? string.Empty,
                Adapters = adapters
            };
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
                            LogService.Info($"[DNS Restore] Restoring pre-RyanPrivacy DNS & Windows Secure DNS (DoH) snapshot ({snapshot.Adapters.Count} adapter(s))...");
                            var restoreScript = BuildRestoreSnapshotPowerShell(snapshot);
                            var res = CommandRunner.RunPowerShell(restoreScript, 45000);
                            if (res.ExitCode == 0)
                            {
                                try { File.Delete(_snapshotPath); } catch { }
                            }

                            var verified = VerifyLiveDnsSummary();
                            var report = $"Restored original Windows DNS & Secure DNS (DoH) from snapshot ({snapshot.CapturedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}).\n{verified}";
                            LogService.Info($"[DNS Restore] {report.Replace('\n', ' ')}");
                            return (res.ExitCode == 0, report);
                        }
                    }

                    // No snapshot present: non-destructively revert ONLY adapters pointing to 127.0.0.1 / ::1
                    // so we NEVER wipe a user's existing Windows 11 Secure DNS (DoH)!
                    LogService.Info("[DNS Restore] No active snapshot file — restoring any adapters pointing to 127.0.0.1/::1 back to DHCP (preserving existing Windows Secure DNS)...");
                    const string safeFallbackPs = @"
$ErrorActionPreference = 'SilentlyContinue'
$adapters = Get-NetAdapter | Where-Object { $_.InterfaceDescription -notlike '*Bluetooth*' }
foreach ($a in $adapters) {
    $v4 = (Get-DnsClientServerAddress -InterfaceIndex $a.InterfaceIndex -AddressFamily IPv4).ServerAddresses
    $v6 = (Get-DnsClientServerAddress -InterfaceIndex $a.InterfaceIndex -AddressFamily IPv6).ServerAddresses
    if ($v4 -contains '127.0.0.1' -or $v6 -contains '::1') {
        Set-DnsClientServerAddress -InterfaceIndex $a.InterfaceIndex -ResetServerAddresses
    }
}
Clear-DnsClientCache
ipconfig /flushdns | Out-Null
";
                    var fbRes = CommandRunner.RunPowerShell(safeFallbackPs, 30000);
                    var liveSummary = VerifyLiveDnsSummary();
                    var fbReport = $"Cleared local DNS proxy references (existing Windows Secure DNS preserved).\n{liveSummary}";
                    LogService.Info($"[DNS Restore] {fbReport.Replace('\n', ' ')}");
                    return (fbRes.ExitCode == 0, fbReport);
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

                    const string psScript = @"
$ErrorActionPreference = 'SilentlyContinue'
$seen = @{}
$targets = @()

$phys = Get-NetAdapter -Physical
foreach ($a in $phys) {
    if (-not $seen.ContainsKey($a.InterfaceIndex)) { $seen[$a.InterfaceIndex] = $true; $targets += $a }
}

$active = Get-NetAdapter | Where-Object {
    $_.Status -eq 'Up' -and
    $_.InterfaceDescription -notlike '*Virtual*' -and
    $_.InterfaceDescription -notlike '*Hyper-V*' -and
    $_.InterfaceDescription -notlike '*WSL*' -and
    $_.Name -notlike '*vEthernet*' -and
    $_.InterfaceDescription -notlike '*TAP*' -and
    $_.InterfaceDescription -notlike '*TUN*' -and
    $_.InterfaceDescription -notlike '*VPN*' -and
    $_.InterfaceDescription -notlike '*Tailscale*' -and
    $_.InterfaceDescription -notlike '*Bluetooth*'
}
foreach ($a in $active) {
    if (-not $seen.ContainsKey($a.InterfaceIndex)) { $seen[$a.InterfaceIndex] = $true; $targets += $a }
}

foreach ($adapter in $targets) {
    Set-DnsClientServerAddress -InterfaceIndex $adapter.InterfaceIndex -ResetServerAddresses
}

Clear-DnsClientCache
ipconfig /flushdns | Out-Null
";

                    var result = CommandRunner.RunPowerShell(psScript, 45000);
                    LogService.Info($"DNS reset completed (exit code {result.ExitCode}).");
                    return result.ExitCode == 0;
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
                LogService.Info("Starting dnscrypt-proxy service...");
                CommandRunner.RunArgs("sc.exe", new[] { "start", DnsCryptServiceName }, 15000);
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
                    var qc = CommandRunner.RunArgs("sc.exe", new[] { "qc", DnsCryptServiceName }, 10000);
                    if (!qc.StdOut.Contains(_engineDnsCryptDir, StringComparison.OrdinalIgnoreCase))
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

                    CommandRunner.Run("sc.exe", $"config {DnsCryptServiceName} start= auto", 10000);
                    CommandRunner.Run("sc.exe", $"failure {DnsCryptServiceName} reset= 86400 actions= restart/5000/restart/10000/restart/30000", 10000);
                    CommandRunner.Run("sc.exe", $"description {DnsCryptServiceName} \"RyanDPI encrypted DNS resolver (DNSCrypt-Proxy)\"", 10000);
                }

                if (GetDnsCryptState() != ComponentState.Running)
                {
                    var startRes = CommandRunner.RunArgs("sc.exe", new[] { "start", DnsCryptServiceName }, 20000);
                    LogService.Info($"dnscrypt-proxy start exit code: {startRes.ExitCode}");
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
            // Uses Set-DnsClientServerAddress by InterfaceIndex (100% safe for adapter names with spaces/Cyrillic!)
            const string psScript = @"
$ErrorActionPreference = 'SilentlyContinue'
$seen = @{}
$targets = @()

$phys = Get-NetAdapter -Physical | Where-Object {
    $_.InterfaceDescription -notlike '*Bluetooth*' -and
    $_.Name -notlike '*Bluetooth*'
}
foreach ($a in $phys) {
    if (-not $seen.ContainsKey($a.InterfaceIndex)) { $seen[$a.InterfaceIndex] = $true; $targets += $a }
}

$active = Get-NetAdapter | Where-Object {
    $_.Status -eq 'Up' -and
    $_.InterfaceDescription -notlike '*Virtual*' -and
    $_.InterfaceDescription -notlike '*Hyper-V*' -and
    $_.InterfaceDescription -notlike '*WSL*' -and
    $_.Name -notlike '*vEthernet*' -and
    $_.InterfaceDescription -notlike '*TAP*' -and
    $_.InterfaceDescription -notlike '*TUN*' -and
    $_.InterfaceDescription -notlike '*VPN*' -and
    $_.InterfaceDescription -notlike '*Tailscale*' -and
    $_.InterfaceDescription -notlike '*Bluetooth*'
}
foreach ($a in $active) {
    if (-not $seen.ContainsKey($a.InterfaceIndex)) { $seen[$a.InterfaceIndex] = $true; $targets += $a }
}

foreach ($adapter in $targets) {
    Set-DnsClientServerAddress -InterfaceIndex $adapter.InterfaceIndex -ServerAddresses @('127.0.0.1', '::1')
}
Clear-DnsClientCache
ipconfig /flushdns | Out-Null
";
            var res = CommandRunner.RunPowerShell(psScript, 45000);
            LogService.Info($"Configured physical & active adapters (Ethernet + Wi-Fi) to 127.0.0.1 / ::1 (exit code {res.ExitCode}).");
            return res.ExitCode == 0;
        }

        private static bool ApplyWindowsNativeDoH()
        {
            const string psScript = @"
$ErrorActionPreference = 'SilentlyContinue'
$seen = @{}
$targets = @()

$phys = Get-NetAdapter -Physical | Where-Object {
    $_.InterfaceDescription -notlike '*Bluetooth*' -and
    $_.Name -notlike '*Bluetooth*'
}
foreach ($a in $phys) {
    if (-not $seen.ContainsKey($a.InterfaceIndex)) { $seen[$a.InterfaceIndex] = $true; $targets += $a }
}

$active = Get-NetAdapter | Where-Object {
    $_.Status -eq 'Up' -and
    $_.InterfaceDescription -notlike '*Virtual*' -and
    $_.InterfaceDescription -notlike '*Hyper-V*' -and
    $_.InterfaceDescription -notlike '*WSL*' -and
    $_.Name -notlike '*vEthernet*' -and
    $_.InterfaceDescription -notlike '*TAP*' -and
    $_.InterfaceDescription -notlike '*TUN*' -and
    $_.InterfaceDescription -notlike '*VPN*' -and
    $_.InterfaceDescription -notlike '*Tailscale*' -and
    $_.InterfaceDescription -notlike '*Bluetooth*'
}
foreach ($a in $active) {
    if (-not $seen.ContainsKey($a.InterfaceIndex)) { $seen[$a.InterfaceIndex] = $true; $targets += $a }
}

foreach ($adapter in $targets) {
    $adapterGuid = $adapter.InterfaceGuid
    Set-DnsClientServerAddress -InterfaceIndex $adapter.InterfaceIndex -ServerAddresses @('8.8.8.8', '9.9.9.9', '2001:4860:4860::8888', '2620:fe::9')

    $dohPath = 'HKLM:\System\CurrentControlSet\Services\Dnscache\InterfaceSpecificParameters\' + $adapterGuid + '\DohInterfaceSettings'
    try {
        if (Test-Path $dohPath) {
            Remove-Item -Path $dohPath -Recurse -Force -ErrorAction SilentlyContinue
        }

        $entries = @(
            @{ Sub = 'Doh\8.8.8.8'; Template = 'https://dns.google/dns-query' },
            @{ Sub = 'Doh\9.9.9.9'; Template = 'https://dns.quad9.net/dns-query' },
            @{ Sub = 'Doh6\2001:4860:4860::8888'; Template = 'https://dns.google/dns-query' },
            @{ Sub = 'Doh6\2620:fe::9'; Template = 'https://dns.quad9.net/dns-query' }
        )

        foreach ($entry in $entries) {
            $p = Join-Path $dohPath $entry.Sub
            New-Item -Path $p -Force | Out-Null
            New-ItemProperty -Path $p -Name 'DohFlags' -Value 1 -PropertyType Qword -Force | Out-Null
            New-ItemProperty -Path $p -Name 'DohTemplate' -Value $entry.Template -PropertyType String -Force | Out-Null
        }
    } catch {}
}

Clear-DnsClientCache
ipconfig /flushdns | Out-Null
";
            var res = CommandRunner.RunPowerShell(psScript, 45000);
            LogService.Info($"Configured Windows Native DoH on physical & active adapters (exit code {res.ExitCode}).");
            return res.ExitCode == 0;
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

    internal static class ServiceControlHelper
    {
        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SERVICE_QUERY_STATUS = 0x0004;
        private const uint SERVICE_STOP = 0x0020;
        private const uint DELETE = 0x00010000;
        private const uint SERVICE_CONTROL_STOP = 0x00000001;
        private const uint SERVICE_RUNNING = 0x00000004;
        private const int ERROR_SERVICE_DOES_NOT_EXIST = 1060;

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DeleteService(IntPtr hService);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        private static readonly Regex LocalizedStateCodeRegex =
            new(@"(?m)^\s*[^\r\n:]+:\s*(\d+)\s+[A-Z_]+", RegexOptions.Compiled);

        public static ComponentState QueryServiceState(string serviceName)
        {
            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm != IntPtr.Zero)
                {
                    svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_STATUS);
                    if (svc == IntPtr.Zero)
                    {
                        int err = Marshal.GetLastWin32Error();
                        if (err == ERROR_SERVICE_DOES_NOT_EXIST)
                        {
                            return ComponentState.NotInstalled;
                        }
                    }
                    else if (QueryServiceStatus(svc, out var status))
                    {
                        return status.dwCurrentState == SERVICE_RUNNING
                            ? ComponentState.Running
                            : ComponentState.Stopped;
                    }
                }
            }
            catch { }
            finally
            {
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }

            var res = CommandRunner.RunArgs("sc.exe", new[] { "query", serviceName }, 8000);
            if (res.ExitCode == ERROR_SERVICE_DOES_NOT_EXIST || res.CombinedOutput.Contains("1060"))
            {
                return ComponentState.NotInstalled;
            }
            if (res.ExitCode != 0 && string.IsNullOrWhiteSpace(res.StdOut))
            {
                return ComponentState.NotInstalled;
            }
            if (res.StdOut.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
            {
                return ComponentState.Running;
            }

            foreach (Match m in LocalizedStateCodeRegex.Matches(res.StdOut))
            {
                if (m.Groups[0].Value.Contains("STOPPED", StringComparison.OrdinalIgnoreCase) ||
                    m.Groups[0].Value.Contains("PENDING", StringComparison.OrdinalIgnoreCase) ||
                    m.Groups[0].Value.Contains("PAUSED", StringComparison.OrdinalIgnoreCase))
                {
                    return ComponentState.Stopped;
                }
            }

            return ComponentState.Stopped;
        }

        public static void StopService(string serviceName, int waitMs = 8000)
        {
            var state = QueryServiceState(serviceName);
            if (state == ComponentState.NotInstalled || state == ComponentState.Stopped) return;

            bool sentStop = false;
            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm != IntPtr.Zero)
                {
                    svc = OpenServiceW(scm, serviceName, SERVICE_STOP | SERVICE_QUERY_STATUS);
                    if (svc != IntPtr.Zero)
                    {
                        sentStop = ControlService(svc, SERVICE_CONTROL_STOP, out _);
                    }
                }
            }
            catch { }
            finally
            {
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }

            if (!sentStop)
            {
                CommandRunner.RunArgs("sc.exe", new[] { "stop", serviceName }, 15000);
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < waitMs)
            {
                if (QueryServiceState(serviceName) != ComponentState.Running) break;
                Thread.Sleep(200);
            }
        }

        public static void StopAndDeleteService(string serviceName, int waitDeleteMs = 8000)
        {
            var state = QueryServiceState(serviceName);
            if (state == ComponentState.NotInstalled) return;

            StopService(serviceName);

            bool deletedNative = false;
            IntPtr scm = IntPtr.Zero;
            IntPtr svc = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                if (scm != IntPtr.Zero)
                {
                    svc = OpenServiceW(scm, serviceName, DELETE);
                    if (svc != IntPtr.Zero)
                    {
                        deletedNative = DeleteService(svc);
                    }
                }
            }
            catch { }
            finally
            {
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }

            if (!deletedNative)
            {
                CommandRunner.RunArgs("sc.exe", new[] { "delete", serviceName }, 15000);
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < waitDeleteMs)
            {
                if (QueryServiceState(serviceName) == ComponentState.NotInstalled) break;
                Thread.Sleep(200);
            }
        }
    }
}
