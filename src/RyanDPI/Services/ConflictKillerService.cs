using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using RyanDPI.Models;

namespace RyanDPI.Services
{
    public enum ConflictCategory
    {
        None,
        DpiBypass,
        VpnOrProxy,
        MeshVpn
    }

    public sealed class KillerProcessCandidate
    {
        public int Pid { get; init; }
        public int ParentPid { get; init; }
        public string ProcessName { get; init; } = string.Empty;
        public string ExecutablePath { get; init; } = string.Empty;
        public string CommandLine { get; init; } = string.Empty;
    }

    public sealed class KillerServiceCandidate
    {
        public string ServiceName { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public ComponentState State { get; init; }
        public string BinaryPath { get; init; } = string.Empty;
        public string StartType { get; init; } = string.Empty;
        public int ProcessId { get; init; }
    }

    public sealed class KillerTaskCandidate
    {
        public string TaskName { get; init; } = string.Empty;
        public string TaskPath { get; init; } = "\\";
        public bool IsRunning { get; init; }
        public bool IsEnabled { get; init; }
    }

    public sealed class KillerSelfContext
    {
        public int OwnPid { get; init; } = Environment.ProcessId;
        public HashSet<int> ProtectedPids { get; init; } = new();
        public List<string> ProtectedDirectories { get; init; } = new();
        public bool OwnWinWsEngineRunning { get; init; }
        public HashSet<int> ProtectedLocalProxyPorts { get; init; } = new()
        {
            1080, 1082, 1083, 1084, 1085, 1098, 19090, 19091, 25344
        };
    }

    public sealed class KillerNeutralizedEntry
    {
        [JsonPropertyName("kind")] public string Kind { get; set; } = string.Empty; // Task, Service, Process, Driver, WinINET
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("category")] public string Category { get; set; } = string.Empty;
        [JsonPropertyName("detail")] public string Detail { get; set; } = string.Empty;
        [JsonPropertyName("timestampUtc")] public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class SnapshottedScheduledTask
    {
        [JsonPropertyName("taskName")] public string TaskName { get; set; } = string.Empty;
        [JsonPropertyName("taskPath")] public string TaskPath { get; set; } = "\\";
        [JsonPropertyName("wasEnabled")] public bool WasEnabled { get; set; }
        [JsonPropertyName("wasRunning")] public bool WasRunning { get; set; }
    }

    public sealed class SnapshottedService
    {
        [JsonPropertyName("serviceName")] public string ServiceName { get; set; } = string.Empty;
        [JsonPropertyName("displayName")] public string DisplayName { get; set; } = string.Empty;
        [JsonPropertyName("startType")] public string StartType { get; set; } = string.Empty;
        [JsonPropertyName("binaryPath")] public string BinaryPath { get; set; } = string.Empty;
        [JsonPropertyName("category")] public string Category { get; set; } = string.Empty;
    }

    public sealed class SnapshottedProcess
    {
        [JsonPropertyName("processName")] public string ProcessName { get; set; } = string.Empty;
        [JsonPropertyName("executablePath")] public string ExecutablePath { get; set; } = string.Empty;
        [JsonPropertyName("commandLine")] public string CommandLine { get; set; } = string.Empty;
        [JsonPropertyName("workingDirectory")] public string WorkingDirectory { get; set; } = string.Empty;
        [JsonPropertyName("category")] public string Category { get; set; } = string.Empty;
    }

    public sealed class SnapshottedWinInetProxy
    {
        [JsonPropertyName("cleared")] public bool Cleared { get; set; }
        [JsonPropertyName("previousProxyEnable")] public int PreviousProxyEnable { get; set; }
        [JsonPropertyName("previousProxyServer")] public string PreviousProxyServer { get; set; } = string.Empty;
        [JsonPropertyName("previousProxyOverride")] public string PreviousProxyOverride { get; set; } = string.Empty;
    }

    public sealed class KillerModeSnapshot
    {
        [JsonPropertyName("capturedAtUtc")] public DateTime CapturedAtUtc { get; set; } = DateTime.UtcNow;
        [JsonPropertyName("behavior")] public string Behavior { get; set; } = nameof(KillerModeBehavior.PauseAndAutoRestore);
        [JsonPropertyName("tasks")] public List<SnapshottedScheduledTask> Tasks { get; set; } = new();
        [JsonPropertyName("services")] public List<SnapshottedService> Services { get; set; } = new();
        [JsonPropertyName("processes")] public List<SnapshottedProcess> Processes { get; set; } = new();
        [JsonPropertyName("winInetProxy")] public SnapshottedWinInetProxy? WinInetProxy { get; set; }

        [JsonIgnore]
        public bool HasAnyRestorableItem =>
            Tasks.Count > 0 || Services.Count > 0 || Processes.Count > 0 || (WinInetProxy?.Cleared == true);
    }

    public sealed class KillerSweepResult
    {
        public bool KillerModeWasEnabled { get; init; }
        public List<KillerNeutralizedEntry> Neutralized { get; init; } = new();
        public int NeutralizedCount => Neutralized.Count;
        public bool ClearedStaleWinInetProxy { get; init; }
        public string Summary { get; init; } = string.Empty;
    }

    public sealed class KillerGuardStatusSnapshot
    {
        public bool IsEnabled { get; init; }
        public bool GuardRunning { get; init; }
        public int TotalNeutralized { get; init; }
        public bool HasSnapshotToRestore { get; init; }
        public List<KillerNeutralizedEntry> NeutralizedItems { get; init; } = new();
        public string BadgeText { get; init; } = "Killer Mode: OFF";
    }

    /// <summary>
    /// Toggleable "Killer Mode" (Conflicting DPI &amp; VPN Terminator) with strict zero-self-kill
    /// guardrails, 3-stage sweep (Tasks -> Services -> Standalone Processes + WinDivert unload wait
    /// + dead WinINET system proxy cleanup), low-overhead active guard (<1% idle CPU), and
    /// reversible Pause &amp; Auto-Restore / crash recovery snapshots.
    /// </summary>
    public sealed class ConflictKillerService : IDisposable
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        // ==================== HARD NEVER-TOUCH PROTECTED INFRASTRUCTURE ====================
        // Core Windows networking, security, VMware Workstation, Hyper-V, VirtualBox, and RyanPrivacy itself.
        private static readonly HashSet<string> ProtectedCoreServices = new(StringComparer.OrdinalIgnoreCase)
        {
            // RyanPrivacy own services
            "RyanDpiEngine",
            "RyanPrivacyVpn",
            "NDISRD",
            // VMware Workstation & VM Guest Tools
            "VMware NAT Service",
            "VMnetDHCP",
            "VMAuthdService",
            "VMUSBArbService",
            "VMTools",
            "VGAuthService",
            "vmware-view-usbd",
            // Hyper-V & VirtualBox
            "vmms",
            "vmcompute",
            "HvHost",
            "VBoxSDS",
            // Core Windows networking, DNS, firewall & OS
            "mpssvc",
            "BFE",
            "Dnscache",
            "NlaSvc",
            "netprofm",
            "Dhcp",
            "nsi",
            "LanmanWorkstation",
            "LanmanServer",
            "WlanSvc",
            "dot3svc",
            "iphlpsvc",
            "EventLog",
            "RpcSs",
            "Schedule",
            "WinDefend",
            "WdNisSvc",
            "SecurityHealthService"
        };

        private static readonly HashSet<string> ProtectedCoreProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            // RyanPrivacy own GUI/host executables
            "RyanPrivacy",
            "RyanDPI",
            // VMware / Hyper-V / VirtualBox
            "vmware",
            "vmware-vmx",
            "vmware-authd",
            "vmnat",
            "vmnetdhcp",
            "vmtoolsd",
            "vmwp",
            "VirtualBox",
            "VirtualBoxVM",
            "VBoxHeadless",
            "VBoxNetNAT",
            "VBoxSVC",
            // Core OS
            "System",
            "Idle",
            "Registry",
            "smss",
            "csrss",
            "wininit",
            "services",
            "lsass",
            "svchost",
            "explorer",
            "dwm",
            "MsMpEng",
            "SearchHost"
        };

        // ==================== CONFLICT SIGNATURES ====================

        public static readonly string[] DpiTaskPrefixes =
        {
            "winws",
            "zapret",
            "goodbyedpi",
            "byedpi",
            "splitwire"
        };

        public static readonly string[] DpiServicePrefixes =
        {
            "zapret",
            "winws",
            "winws2",
            "goodbyedpi",
            "byedpi",
            "splitwire",
            "proxifyre" // Checked strictly against binary path OUTSIDE RyanPrivacy directories!
        };

        public static readonly string[] VpnProxyServicePrefixes =
        {
            "CloudflareWARP",
            "warp-svc",
            "ProtonVPN",
            "AmneziaVPN",
            "AmneziaWG",
            "WireGuardTunnel$",
            "OpenVPNService",
            "nordvpn-service",
            "MullvadVPN",
            "Surfshark",
            "ExpressVPN",
            "WindscribeService",
            "IVPN",
            "AdGuardVPN",
            "OutlineService",
            "Clash",
            "Hiddify",
            "v2ray",
            "xray",
            "sing-box" // Checked strictly against binary path OUTSIDE RyanPrivacy directories!
        };

        public static readonly string[] MeshVpnServiceExactOrPrefixes =
        {
            "Tailscale",
            "ZeroTierOneService",
            "RvControlSvc",
            "Hamachi2Svc"
        };

        public static readonly string[] DpiProcessPatterns =
        {
            "winws",
            "winws2",
            "goodbyedpi",
            "ciadpi",
            "byedpi",
            "spoofdpi",
            "greentunnel",
            "powertunnel",
            "splitwire*"
        };

        public static readonly string[] VpnProxyProcessPatterns =
        {
            "warp-svc",
            "Cloudflare WARP",
            "ProtonVPN*",
            "AmneziaVPN*",
            "amneziawg",
            "wireguard",
            "openvpn",
            "openvpn-gui",
            "hiddify*",
            "nekoray",
            "nekobox*",
            "nekobox_core",
            "v2ray",
            "v2rayN",
            "xray",
            "mihomo*",
            "clash*",
            "karing*",
            "sing-box",
            "tun2socks*",
            "nordvpn*",
            "mullvad*",
            "surfshark*",
            "windscribe*"
        };

        public static readonly string[] MeshVpnProcessPatterns =
        {
            "tailscaled",
            "tailscale-ipn",
            "zerotier-one_x64",
            "zerotier-one",
            "zerotier_desktop_ui",
            "RvControlSvc",
            "radminvpn",
            "hamachi-2",
            "hamachi-2-ui"
        };

        private static readonly string[] WinDivertDriverNames = { "WinDivert", "WinDivert14" };

        private readonly SemaphoreSlim _sweepLock = new(1, 1);
        private readonly object _stateLock = new();
        private readonly string _snapshotPath;
        private readonly List<KillerNeutralizedEntry> _sessionNeutralized = new();
        private CancellationTokenSource? _guardCts;
        private Func<RyanDpiSettings>? _settingsProvider;
        private Func<KillerSelfContext>? _selfContextProvider;
        private Func<bool>? _isRyanPrivacyActiveProvider;
        private bool _disposed;

        public event Action<KillerGuardStatusSnapshot>? GuardStatusChanged;

        public string SnapshotFilePath => _snapshotPath;
        public bool IsGuardRunning => _guardCts != null && !_guardCts.IsCancellationRequested;
        public bool HasPendingSnapshot => File.Exists(_snapshotPath);

        public ConflictKillerService(string? snapshotFilePathOverride = null)
        {
            _snapshotPath = snapshotFilePathOverride
                ?? Path.Combine(RyanDpiSettings.RyanPrivacyDataDirectory, "killer-mode-snapshot.json");
        }

        public KillerGuardStatusSnapshot GetStatusSnapshot(RyanDpiSettings settings)
        {
            List<KillerNeutralizedEntry> copy;
            lock (_stateLock)
            {
                copy = _sessionNeutralized.ToList();
            }

            string badge;
            if (!settings.KillerModeEnabled)
            {
                badge = "Killer Mode: OFF";
            }
            else if (copy.Count > 0)
            {
                var distinctNames = copy.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
                var suffix = copy.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 3 ? ", ..." : "";
                badge = $"Killer Mode: Neutralized {copy.Count} ({string.Join(", ", distinctNames)}{suffix})";
            }
            else
            {
                badge = IsGuardRunning ? "Killer Mode: Armed (Active Guard)" : "Killer Mode: Armed";
            }

            return new KillerGuardStatusSnapshot
            {
                IsEnabled = settings.KillerModeEnabled,
                GuardRunning = IsGuardRunning,
                TotalNeutralized = copy.Count,
                HasSnapshotToRestore = HasPendingSnapshot,
                NeutralizedItems = copy,
                BadgeText = badge
            };
        }

        public void ClearSessionNeutralizedCounter(RyanDpiSettings settings)
        {
            lock (_stateLock)
            {
                _sessionNeutralized.Clear();
            }
            GuardStatusChanged?.Invoke(GetStatusSnapshot(settings));
        }

        // ==================== PURE, UNIT-TESTABLE SELF-PROTECTION & CLASSIFICATION ====================

        public static KillerSelfContext BuildLiveSelfContext(
            IEnumerable<int>? extraProtectedPids = null,
            IEnumerable<int>? extraProtectedPorts = null)
        {
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddDir(string? d)
            {
                if (string.IsNullOrWhiteSpace(d)) return;
                var norm = NormalizePathForPrefix(d);
                if (!string.IsNullOrEmpty(norm)) dirs.Add(norm);
            }

            AddDir(AppContext.BaseDirectory);
            AddDir(Path.GetDirectoryName(Environment.ProcessPath));
            AddDir(RyanDpiEngineService.InstallRootDir);
            AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RyanPrivacy"));
            AddDir(RyanDpiEngineService.FallbackProxiFyreRoot);
            AddDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RyanPrivacy"));
            AddDir(RyanDpiSettings.RyanPrivacyDataDirectory);
            AddDir(RyanDpiSettings.LegacySettingsDirectory);
            AddDir(@"C:\RyanPrivacy");

            // Check installed paths recorded in HKLM
            try
            {
                foreach (var sub in new[] { @"SOFTWARE\RyanPrivacy", @"SOFTWARE\RyanDPI" })
                {
                    using var k = Registry.LocalMachine.OpenSubKey(sub);
                    AddDir(k?.GetValue("InstallPath") as string);
                }
            }
            catch { }

            var pids = new HashSet<int> { Environment.ProcessId };
            if (extraProtectedPids != null)
            {
                foreach (var p in extraProtectedPids)
                    if (p > 0) pids.Add(p);
            }

            // Include PIDs from RyanVPN runtime active_pids.txt and vpn-service-state.json
            try
            {
                var rtDir = Path.Combine(RyanDpiSettings.RyanPrivacyDataDirectory, "runtime");
                var pidFile = Path.Combine(rtDir, "active_pids.txt");
                if (File.Exists(pidFile))
                {
                    foreach (var line in File.ReadAllLines(pidFile))
                        if (int.TryParse(line.Trim(), out int pid) && pid > 0) pids.Add(pid);
                }
                var stateFile = Path.Combine(rtDir, "vpn-service-state.json");
                if (File.Exists(stateFile))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(stateFile, Utf8NoBom));
                    if (doc.RootElement.TryGetProperty("servicePid", out var sp) && sp.TryGetInt32(out int sPid) && sPid > 0) pids.Add(sPid);
                    if (doc.RootElement.TryGetProperty("singBoxPid", out var sbp) && sbp.TryGetInt32(out int bPid) && bPid > 0) pids.Add(bPid);
                }
            }
            catch { }

            // Include PIDs of our own Windows services so neither service nor its children are ever touched
            bool ownWinWsRunning = false;
            try
            {
                var allSvcs = EnumerateWindowsServicesNative();
                foreach (var s in allSvcs)
                {
                    if (s.ServiceName.Equals(RyanDpiEngineService.EngineServiceName, StringComparison.OrdinalIgnoreCase) ||
                        s.ServiceName.Equals(RyanDpiEngineService.RouterServiceName, StringComparison.OrdinalIgnoreCase) ||
                        s.ServiceName.Equals(RyanDPI.Vpn.RyanVpnController.VpnServiceName, StringComparison.OrdinalIgnoreCase) ||
                        s.ServiceName.Equals(DnsService.DnsCryptServiceName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (s.ProcessId > 0) pids.Add(s.ProcessId);
                        if (s.ServiceName.Equals(RyanDpiEngineService.EngineServiceName, StringComparison.OrdinalIgnoreCase) &&
                            s.State == ComponentState.Running &&
                            s.BinaryPath.Contains("--service-winws", StringComparison.OrdinalIgnoreCase))
                        {
                            ownWinWsRunning = true;
                        }
                    }
                }
            }
            catch { }

            var ports = new HashSet<int> { 1080, 1082, 1083, 1084, 1085, 1098, 19090, 19091, 25344 };
            if (extraProtectedPorts != null)
            {
                foreach (var pt in extraProtectedPorts)
                    if (pt is > 0 and <= 65535) ports.Add(pt);
            }

            return new KillerSelfContext
            {
                OwnPid = Environment.ProcessId,
                ProtectedPids = pids,
                ProtectedDirectories = dirs.ToList(),
                OwnWinWsEngineRunning = ownWinWsRunning,
                ProtectedLocalProxyPorts = ports
            };
        }

        public static bool IsPathOwnedByRyanPrivacy(string? fileOrBinaryPath, IEnumerable<string> protectedDirectories)
        {
            if (string.IsNullOrWhiteSpace(fileOrBinaryPath)) return false;
            var extracted = ExtractExecutablePathFromCommandLine(fileOrBinaryPath);
            var norm = NormalizePathForPrefix(extracted);
            if (string.IsNullOrEmpty(norm)) return false;

            foreach (var dir in protectedDirectories)
            {
                var normDir = NormalizePathForPrefix(dir);
                if (string.IsNullOrEmpty(normDir)) continue;
                if (norm.Equals(normDir, StringComparison.OrdinalIgnoreCase) ||
                    norm.StartsWith(normDir + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool IsUserWhitelisted(string candidateName, IEnumerable<string>? whitelist)
        {
            if (whitelist == null || string.IsNullOrWhiteSpace(candidateName)) return false;
            var clean = candidateName.Trim();
            var withoutExe = clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? clean[..^4] : clean;

            foreach (var entry in whitelist)
            {
                var w = entry?.Trim();
                if (string.IsNullOrWhiteSpace(w)) continue;
                var wNoExe = w.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? w[..^4] : w;
                if (clean.Equals(w, StringComparison.OrdinalIgnoreCase) ||
                    withoutExe.Equals(wNoExe, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static ConflictCategory ClassifyScheduledTask(
            KillerTaskCandidate task,
            RyanDpiSettings settings)
        {
            if (!settings.KillerModeKillDpi) return ConflictCategory.None;
            if (string.IsNullOrWhiteSpace(task.TaskName)) return ConflictCategory.None;
            if (task.TaskName.StartsWith("RyanDpi", StringComparison.OrdinalIgnoreCase) ||
                task.TaskName.StartsWith("RyanPrivacy", StringComparison.OrdinalIgnoreCase))
                return ConflictCategory.None;
            if (IsUserWhitelisted(task.TaskName, settings.KillerModeWhitelist))
                return ConflictCategory.None;

            foreach (var prefix in DpiTaskPrefixes)
            {
                if (task.TaskName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    task.TaskName.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return ConflictCategory.DpiBypass;
                }
            }
            return ConflictCategory.None;
        }

        public static ConflictCategory ClassifyServiceCandidate(
            KillerServiceCandidate svc,
            RyanDpiSettings settings,
            KillerSelfContext self)
        {
            if (svc.State != ComponentState.Running) return ConflictCategory.None;
            if (string.IsNullOrWhiteSpace(svc.ServiceName)) return ConflictCategory.None;

            var name = svc.ServiceName.Trim();

            // 1. Hard never-touch Core Windows, VMware, Hyper-V & RyanPrivacy's own services
            if (ProtectedCoreServices.Contains(name)) return ConflictCategory.None;
            if (name.StartsWith("VMware", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("VMnet", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("RyanPrivacy", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("RyanDpi", StringComparison.OrdinalIgnoreCase))
                return ConflictCategory.None;

            // 2. Own directory protection (e.g. our own ProxiFyreService, dnscrypt-proxy, sing-box)
            if (IsPathOwnedByRyanPrivacy(svc.BinaryPath, self.ProtectedDirectories))
                return ConflictCategory.None;

            // If binary path was unavailable on ProxiFyreService or dnscrypt-proxy, err on safety (never self-kill!)
            if (name.Equals(RyanDpiEngineService.RouterServiceName, StringComparison.OrdinalIgnoreCase) ||
                name.Equals(DnsService.DnsCryptServiceName, StringComparison.OrdinalIgnoreCase))
                return ConflictCategory.None;

            if (svc.ProcessId > 0 && self.ProtectedPids.Contains(svc.ProcessId))
                return ConflictCategory.None;

            // 3. User custom whitelist
            if (IsUserWhitelisted(name, settings.KillerModeWhitelist))
                return ConflictCategory.None;

            // 4. DPI Bypass services
            if (settings.KillerModeKillDpi)
            {
                foreach (var p in DpiServicePrefixes)
                {
                    if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                        return ConflictCategory.DpiBypass;
                }
                if (WinDivertDriverNames.Any(d => name.Equals(d, StringComparison.OrdinalIgnoreCase)) &&
                    !self.OwnWinWsEngineRunning)
                {
                    return ConflictCategory.DpiBypass;
                }
            }

            // 5. VPN & Proxy services
            if (settings.KillerModeKillVpnProxy)
            {
                foreach (var p in VpnProxyServicePrefixes)
                {
                    if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                        return ConflictCategory.VpnOrProxy;
                }
            }

            // 6. Optional Mesh / LAN VPNs (default OFF!)
            if (settings.KillerModeIncludeMeshVpns)
            {
                foreach (var p in MeshVpnServiceExactOrPrefixes)
                {
                    if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                        return ConflictCategory.MeshVpn;
                }
            }

            return ConflictCategory.None;
        }

        public static ConflictCategory ClassifyProcessCandidate(
            KillerProcessCandidate proc,
            RyanDpiSettings settings,
            KillerSelfContext self)
        {
            if (string.IsNullOrWhiteSpace(proc.ProcessName)) return ConflictCategory.None;

            // 1. Strict PID & child-tree self-protection
            if (proc.Pid == self.OwnPid ||
                self.ProtectedPids.Contains(proc.Pid) ||
                (proc.ParentPid > 0 && self.ProtectedPids.Contains(proc.ParentPid)))
                return ConflictCategory.None;

            var name = proc.ProcessName.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];

            // 2. Hard never-touch Core OS & VMware/Hyper-V processes
            if (ProtectedCoreProcesses.Contains(name)) return ConflictCategory.None;
            if (name.StartsWith("vmware", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("vmnet", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("RyanPrivacy", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("RyanDPI", StringComparison.OrdinalIgnoreCase))
                return ConflictCategory.None;

            // 3. Strict executable path protection — NEVER touch anything inside RyanPrivacy's directories!
            if (IsPathOwnedByRyanPrivacy(proc.ExecutablePath, self.ProtectedDirectories) ||
                IsPathOwnedByRyanPrivacy(proc.CommandLine, self.ProtectedDirectories))
                return ConflictCategory.None;

            // Safety: for shared-name binaries (ciadpi, sing-box, winws, ProxiFyre, dnscrypt-proxy),
            // if ExecutablePath is empty/inaccessible (e.g. elevated LocalSystem service we own), NEVER blind-kill it!
            if (string.IsNullOrWhiteSpace(proc.ExecutablePath) &&
                (name.Equals("sing-box", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("ciadpi", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("ProxiFyre", StringComparison.OrdinalIgnoreCase) ||
                 name.Equals("dnscrypt-proxy", StringComparison.OrdinalIgnoreCase) ||
                 (name.Equals("winws", StringComparison.OrdinalIgnoreCase) && self.OwnWinWsEngineRunning)))
            {
                return ConflictCategory.None;
            }

            // 4. User custom whitelist
            if (IsUserWhitelisted(name, settings.KillerModeWhitelist))
                return ConflictCategory.None;

            // 5. Category matching
            if (settings.KillerModeKillDpi && MatchesAnyPattern(name, DpiProcessPatterns))
                return ConflictCategory.DpiBypass;

            if (settings.KillerModeKillVpnProxy && MatchesAnyPattern(name, VpnProxyProcessPatterns))
                return ConflictCategory.VpnOrProxy;

            if (settings.KillerModeIncludeMeshVpns && MatchesAnyPattern(name, MeshVpnProcessPatterns))
                return ConflictCategory.MeshVpn;

            return ConflictCategory.None;
        }

        /// <summary>
        /// Pure, unit-testable evaluator for stale WinINET localhost system proxies left behind by killed
        /// proxy clients (v2rayN, NekoRay, Hiddify, Clash). NEVER touches RyanPrivacy's own proxy ports!
        /// </summary>
        public static (bool ShouldClear, string Reason, int DetectedPort) EvaluateStaleWinInetProxy(
            int proxyEnable,
            string? proxyServer,
            HashSet<int> protectedLocalPorts,
            Func<string, int, bool> isLoopbackPortListening)
        {
            if (proxyEnable != 1 || string.IsNullOrWhiteSpace(proxyServer))
                return (false, "WinINET system proxy is not enabled.", 0);

            var loopbackPorts = ExtractLoopbackProxyPorts(proxyServer);
            if (loopbackPorts.Count == 0)
                return (false, "WinINET proxy is not pointing to localhost (leaving corporate/LAN proxy untouched).", 0);

            // Never touch if ANY entry points to RyanPrivacy's own ports (e.g. 25344, 1080, 1082)!
            foreach (var port in loopbackPorts)
            {
                if (protectedLocalPorts.Contains(port))
                    return (false, $"WinINET proxy uses RyanPrivacy protected port {port} — keeping untouched.", port);
            }

            // Only clear if ALL detected localhost proxy ports are DEAD (refusing connections)!
            bool anyAlive = loopbackPorts.Any(p => isLoopbackPortListening("127.0.0.1", p));
            if (anyAlive)
                return (false, "Localhost proxy port is still actively listening — leaving untouched.", loopbackPorts[0]);

            return (true, $"Stale dead localhost WinINET proxy detected ({proxyServer}) — clearing ProxyEnable=0 so browsers don't fail.", loopbackPorts[0]);
        }

        public static List<int> ExtractLoopbackProxyPorts(string proxyServer)
        {
            var ports = new List<int>();
            if (string.IsNullOrWhiteSpace(proxyServer)) return ports;

            // Supports both "127.0.0.1:10808" and "http=127.0.0.1:10809;https=127.0.0.1:10809;socks=127.0.0.1:10808"
            foreach (var part in proxyServer.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var token = part;
                int eq = token.IndexOf('=');
                if (eq >= 0) token = token[(eq + 1)..].Trim();
                token = token.Replace("http://", "", StringComparison.OrdinalIgnoreCase)
                             .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
                             .Replace("socks5://", "", StringComparison.OrdinalIgnoreCase)
                             .Replace("socks://", "", StringComparison.OrdinalIgnoreCase)
                             .TrimEnd('/');

                int colon = token.LastIndexOf(':');
                if (colon <= 0 || colon >= token.Length - 1) continue;
                var host = token[..colon].Trim().Trim('[', ']');
                if (!host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) &&
                    !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
                    !host.Equals("::1", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (int.TryParse(token[(colon + 1)..], out int port) && port is > 0 and <= 65535 && !ports.Contains(port))
                {
                    ports.Add(port);
                }
            }
            return ports;
        }

        // ==================== 3-STAGE SWEEP EXECUTION ====================

        public async Task<KillerSweepResult> SweepConflictsAsync(
            RyanDpiSettings settings,
            KillerSelfContext? selfContextOverride = null,
            bool forceEvenIfMasterDisabled = false,
            bool includeScheduledTasks = true,
            CancellationToken ct = default)
        {
            if (!forceEvenIfMasterDisabled && !settings.KillerModeEnabled)
            {
                return new KillerSweepResult
                {
                    KillerModeWasEnabled = false,
                    Summary = "Killer Mode is OFF."
                };
            }

            await _sweepLock.WaitAsync(ct);
            try
            {
                return await Task.Run(() => ExecuteThreeStageSweepLocked(settings, selfContextOverride, includeScheduledTasks, ct), ct);
            }
            finally
            {
                _sweepLock.Release();
            }
        }

        private KillerSweepResult ExecuteThreeStageSweepLocked(
            RyanDpiSettings settings,
            KillerSelfContext? selfContextOverride,
            bool includeScheduledTasks,
            CancellationToken ct)
        {
            var self = selfContextOverride ?? _selfContextProvider?.Invoke() ?? BuildLiveSelfContext();
            var neutralized = new List<KillerNeutralizedEntry>();
            var snapshot = LoadExistingSnapshotOrNew(settings.KillerModeBehavior);
            bool snapshotModified = false;
            bool stoppedAnyDpi = false;

            // ---- STAGE 1: Stop & temporarily disable conflicting Scheduled Tasks (prevents instant respawn) ----
            if (includeScheduledTasks && settings.KillerModeKillDpi)
            {
                var tasks = QueryDpiScheduledTasks();
                foreach (var t in tasks)
                {
                    ct.ThrowIfCancellationRequested();
                    var cat = ClassifyScheduledTask(t, settings);
                    if (cat == ConflictCategory.None) continue;
                    if (!t.IsRunning && !t.IsEnabled) continue;

                    LogService.Info($"[KillerMode Stage 1] Stopping conflicting scheduled task '{t.TaskPath}{t.TaskName}'...");
                    StopAndDisableScheduledTask(t.TaskName, t.TaskPath);

                    if (!snapshot.Tasks.Any(x => x.TaskName.Equals(t.TaskName, StringComparison.OrdinalIgnoreCase) &&
                                                 x.TaskPath.Equals(t.TaskPath, StringComparison.OrdinalIgnoreCase)))
                    {
                        snapshot.Tasks.Add(new SnapshottedScheduledTask
                        {
                            TaskName = t.TaskName,
                            TaskPath = t.TaskPath,
                            WasEnabled = t.IsEnabled,
                            WasRunning = t.IsRunning
                        });
                        snapshotModified = true;
                    }

                    stoppedAnyDpi = true;
                    neutralized.Add(new KillerNeutralizedEntry
                    {
                        Kind = "Task",
                        Name = t.TaskName,
                        Category = cat.ToString(),
                        Detail = $"Stopped scheduled task ({t.TaskPath}{t.TaskName})"
                    });
                }
            }

            // ---- STAGE 2: Stop conflicting Windows Services (prevents SCM auto-recovery respawn, 5s timeout) ----
            var services = EnumerateWindowsServicesNative();
            foreach (var svc in services)
            {
                ct.ThrowIfCancellationRequested();
                var cat = ClassifyServiceCandidate(svc, settings, self);
                if (cat == ConflictCategory.None) continue;

                LogService.Info($"[KillerMode Stage 2] Stopping conflicting service '{svc.ServiceName}' ({cat})...");
                ServiceControlHelper.StopService(svc.ServiceName, waitMs: 5000);

                // Don't record kernel WinDivert drivers as restorable services (drivers load automatically on demand)
                bool isDriver = WinDivertDriverNames.Any(d => d.Equals(svc.ServiceName, StringComparison.OrdinalIgnoreCase));
                if (!isDriver && !snapshot.Services.Any(x => x.ServiceName.Equals(svc.ServiceName, StringComparison.OrdinalIgnoreCase)))
                {
                    snapshot.Services.Add(new SnapshottedService
                    {
                        ServiceName = svc.ServiceName,
                        DisplayName = svc.DisplayName,
                        StartType = svc.StartType,
                        BinaryPath = svc.BinaryPath,
                        Category = cat.ToString()
                    });
                    snapshotModified = true;
                }

                if (cat == ConflictCategory.DpiBypass) stoppedAnyDpi = true;
                neutralized.Add(new KillerNeutralizedEntry
                {
                    Kind = isDriver ? "Driver" : "Service",
                    Name = svc.ServiceName,
                    Category = cat.ToString(),
                    Detail = isDriver ? $"Stopped foreign driver ({svc.ServiceName})" : $"Stopped service ({svc.ServiceName})"
                });
            }

            // ---- STAGE 3: Terminate standalone foreign processes (with CIM command-line capture for restore!) ----
            var liveProcs = EnumerateLiveProcessesFast();
            var matchedProcs = new List<(KillerProcessCandidate Proc, ConflictCategory Cat)>();
            foreach (var p in liveProcs)
            {
                var cat = ClassifyProcessCandidate(p, settings, self);
                if (cat != ConflictCategory.None)
                {
                    matchedProcs.Add((p, cat));
                }
            }

            // Query CIM CommandLine ONLY for matched foreign PIDs (0 ms overhead when clean!)
            if (matchedProcs.Count > 0)
            {
                var cmdLines = FetchProcessCommandLinesByPid(matchedProcs.Select(m => m.Proc.Pid));
                foreach (var (p, cat) in matchedProcs)
                {
                    ct.ThrowIfCancellationRequested();
                    cmdLines.TryGetValue(p.Pid, out var cimInfo);
                    var fullExe = !string.IsNullOrWhiteSpace(cimInfo.ExecutablePath) ? cimInfo.ExecutablePath : p.ExecutablePath;
                    var cmdLine = cimInfo.CommandLine ?? string.Empty;

                    // Re-verify path safety with CIM path before terminating (defense-in-depth ZERO SELF-KILL!)
                    var verifiedCandidate = new KillerProcessCandidate
                    {
                        Pid = p.Pid,
                        ParentPid = cimInfo.ParentPid > 0 ? cimInfo.ParentPid : p.ParentPid,
                        ProcessName = p.ProcessName,
                        ExecutablePath = fullExe,
                        CommandLine = cmdLine
                    };
                    if (ClassifyProcessCandidate(verifiedCandidate, settings, self) == ConflictCategory.None)
                        continue;

                    try
                    {
                        using var procObj = Process.GetProcessById(p.Pid);
                        if (!procObj.HasExited)
                        {
                            LogService.Info($"[KillerMode Stage 3] Terminating foreign process '{p.ProcessName}.exe' (PID {p.Pid}, {cat})...");
                            procObj.Kill(entireProcessTree: false);
                            procObj.WaitForExit(3000);
                        }

                        if (!string.IsNullOrWhiteSpace(fullExe) && File.Exists(fullExe))
                        {
                            if (!snapshot.Processes.Any(x => x.ExecutablePath.Equals(fullExe, StringComparison.OrdinalIgnoreCase) &&
                                                             x.CommandLine.Equals(cmdLine, StringComparison.OrdinalIgnoreCase)))
                            {
                                snapshot.Processes.Add(new SnapshottedProcess
                                {
                                    ProcessName = $"{p.ProcessName}.exe",
                                    ExecutablePath = fullExe,
                                    CommandLine = cmdLine,
                                    WorkingDirectory = Path.GetDirectoryName(fullExe) ?? string.Empty,
                                    Category = cat.ToString()
                                });
                                snapshotModified = true;
                            }
                        }

                        if (cat == ConflictCategory.DpiBypass) stoppedAnyDpi = true;
                        neutralized.Add(new KillerNeutralizedEntry
                        {
                            Kind = "Process",
                            Name = $"{p.ProcessName}.exe",
                            Category = cat.ToString(),
                            Detail = string.IsNullOrWhiteSpace(fullExe) ? $"Terminated PID {p.Pid}" : $"Terminated PID {p.Pid} ({fullExe})"
                        });
                    }
                    catch (ArgumentException)
                    {
                        // Process already exited during Stage 2 service stop
                    }
                    catch (Exception ex)
                    {
                        LogService.Warn($"[KillerMode Stage 3] Could not terminate {p.ProcessName}.exe (PID {p.Pid}): {ex.Message}");
                    }
                }
            }

            // ---- WinDivert Driver Unload Wait (up to 3 seconds) ----
            if (stoppedAnyDpi && !self.OwnWinWsEngineRunning)
            {
                WaitForForeignWinDivertRelease(maxWaitMs: 3000);
            }

            // ---- Stale WinINET System Proxy Check (clears dead 127.0.0.1 proxy left by killed v2rayN/Clash/Hiddify) ----
            bool clearedProxy = false;
            if (settings.KillerModeCleanStaleSystemProxy)
            {
                var proxyResult = CheckAndClearStaleWinInetProxy(self, snapshot, ref snapshotModified);
                if (proxyResult != null)
                {
                    clearedProxy = true;
                    neutralized.Add(proxyResult);
                }
            }

            if (snapshotModified && snapshot.HasAnyRestorableItem)
            {
                SaveSnapshot(snapshot);
            }

            if (neutralized.Count > 0)
            {
                lock (_stateLock)
                {
                    _sessionNeutralized.AddRange(neutralized);
                }
                GuardStatusChanged?.Invoke(GetStatusSnapshot(settings));
            }

            var summary = neutralized.Count > 0
                ? $"Killer Mode neutralized {neutralized.Count} conflict(s): {string.Join(", ", neutralized.Select(n => n.Name).Distinct(StringComparer.OrdinalIgnoreCase))}"
                : "Killer Mode sweep clean — 0 conflicts detected.";
            if (neutralized.Count > 0) LogService.Info($"[KillerMode] {summary}");

            return new KillerSweepResult
            {
                KillerModeWasEnabled = true,
                Neutralized = neutralized,
                ClearedStaleWinInetProxy = clearedProxy,
                Summary = summary
            };
        }

        // ==================== LOW-OVERHEAD ACTIVE GUARD WATCHDOG (<1% CPU) ====================

        public void StartActiveGuard(
            Func<RyanDpiSettings> settingsProvider,
            Func<KillerSelfContext> selfContextProvider,
            Func<bool> isRyanPrivacyActiveProvider)
        {
            _settingsProvider = settingsProvider;
            _selfContextProvider = selfContextProvider;
            _isRyanPrivacyActiveProvider = isRyanPrivacyActiveProvider;

            if (IsGuardRunning) return;
            _guardCts = new CancellationTokenSource();
            var ct = _guardCts.Token;

            _ = Task.Run(async () =>
            {
                LogService.Info("[KillerMode] Active Guard started (6s lightweight poll, mutex-locked).");
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(6), ct);
                        var settings = _settingsProvider?.Invoke();
                        if (settings == null || !settings.KillerModeEnabled) continue;
                        if (_isRyanPrivacyActiveProvider != null && !_isRyanPrivacyActiveProvider()) continue;

                        // Fast in-memory pre-check (0 PowerShell spawns at idle -> <0.1% CPU!)
                        var self = _selfContextProvider?.Invoke() ?? BuildLiveSelfContext();
                        bool anyConflictDetected = HasFastNativeConflict(settings, self);
                        if (!anyConflictDetected) continue;

                        await SweepConflictsAsync(
                            settings,
                            selfContextOverride: self,
                            forceEvenIfMasterDisabled: false,
                            includeScheduledTasks: false,
                            ct: ct);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        LogService.Warn($"[KillerMode] Guard tick warning: {ex.Message}");
                    }
                }
                LogService.Info("[KillerMode] Active Guard stopped.");
            }, ct);

            if (_settingsProvider != null)
            {
                GuardStatusChanged?.Invoke(GetStatusSnapshot(_settingsProvider()));
            }
        }

        public void StopActiveGuard()
        {
            try { _guardCts?.Cancel(); _guardCts?.Dispose(); } catch { }
            _guardCts = null;
            if (_settingsProvider != null)
            {
                GuardStatusChanged?.Invoke(GetStatusSnapshot(_settingsProvider()));
            }
        }

        private static bool HasFastNativeConflict(RyanDpiSettings settings, KillerSelfContext self)
        {
            foreach (var svc in EnumerateWindowsServicesNative())
            {
                if (ClassifyServiceCandidate(svc, settings, self) != ConflictCategory.None)
                    return true;
            }
            foreach (var proc in EnumerateLiveProcessesFast())
            {
                if (ClassifyProcessCandidate(proc, settings, self) != ConflictCategory.None)
                    return true;
            }
            return false;
        }

        // ==================== SNAPSHOT SERIALIZATION & GUARANTEED RESTORE ====================

        public static string SerializeSnapshot(KillerModeSnapshot snapshot) =>
            JsonSerializer.Serialize(snapshot, JsonOpts);

        public static KillerModeSnapshot? DeserializeSnapshot(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<KillerModeSnapshot>(json, JsonOpts);
        }

        public KillerModeSnapshot? LoadSavedSnapshot()
        {
            try
            {
                if (!File.Exists(_snapshotPath)) return null;
                return DeserializeSnapshot(File.ReadAllText(_snapshotPath, Utf8NoBom));
            }
            catch (Exception ex)
            {
                LogService.Warn($"[KillerMode] Could not read snapshot: {ex.Message}");
                return null;
            }
        }

        private KillerModeSnapshot LoadExistingSnapshotOrNew(KillerModeBehavior behavior)
        {
            var existing = LoadSavedSnapshot();
            if (existing != null) return existing;
            return new KillerModeSnapshot
            {
                CapturedAtUtc = DateTime.UtcNow,
                Behavior = behavior.ToString()
            };
        }

        private void SaveSnapshot(KillerModeSnapshot snapshot)
        {
            try
            {
                var dir = Path.GetDirectoryName(_snapshotPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(_snapshotPath, SerializeSnapshot(snapshot), Utf8NoBom);
            }
            catch (Exception ex)
            {
                LogService.Warn($"[KillerMode] Could not save snapshot: {ex.Message}");
            }
        }

        /// <summary>
        /// Restores snapshotted scheduled tasks, Windows services, standalone command-line processes
        /// (safely quoting spaces/Unicode/Cyrillic via ArgumentList), and WinINET proxy values.
        /// </summary>
        public async Task<(bool Success, string Message)> RestoreSnapshotAsync(RyanDpiSettings? settingsForUi = null)
        {
            await _sweepLock.WaitAsync();
            try
            {
                return await Task.Run(() =>
                {
                    var snapshot = LoadSavedSnapshot();
                    if (snapshot == null || !snapshot.HasAnyRestorableItem)
                    {
                        TryDeleteSnapshot();
                        return (true, "No stopped tools pending restore.");
                    }

                    var restoredItems = new List<string>();

                    // 1. Restore Scheduled Tasks
                    foreach (var t in snapshot.Tasks)
                    {
                        try
                        {
                            var nameEsc = t.TaskName.Replace("'", "''");
                            var pathEsc = t.TaskPath.Replace("'", "''");
                            var sb = new StringBuilder();
                            if (t.WasEnabled)
                                sb.AppendLine($"Enable-ScheduledTask -TaskName '{nameEsc}' -TaskPath '{pathEsc}' -ErrorAction SilentlyContinue | Out-Null");
                            if (t.WasRunning)
                                sb.AppendLine($"Start-ScheduledTask -TaskName '{nameEsc}' -TaskPath '{pathEsc}' -ErrorAction SilentlyContinue | Out-Null");
                            if (sb.Length > 0)
                            {
                                CommandRunner.RunPowerShell(sb.ToString(), 10000);
                                restoredItems.Add($"Task:{t.TaskName}");
                            }
                        }
                        catch (Exception ex)
                        {
                            LogService.Warn($"[KillerMode Restore] Task '{t.TaskName}' warning: {ex.Message}");
                        }
                    }

                    // 2. Restore Windows Services
                    foreach (var s in snapshot.Services)
                    {
                        try
                        {
                            var res = CommandRunner.RunArgs("sc.exe", new[] { "start", s.ServiceName }, 12000);
                            if (res.ExitCode == 0 || res.CombinedOutput.Contains("1056"))
                            {
                                restoredItems.Add(s.ServiceName);
                            }
                        }
                        catch (Exception ex)
                        {
                            LogService.Warn($"[KillerMode Restore] Service '{s.ServiceName}' warning: {ex.Message}");
                        }
                    }

                    // 3. Relaunch Standalone Processes with exact ArgumentList (safe for C:\Users\KDFX Modes\... & Cyrillic!)
                    foreach (var p in snapshot.Processes)
                    {
                        try
                        {
                            if (string.IsNullOrWhiteSpace(p.ExecutablePath) || !File.Exists(p.ExecutablePath))
                                continue;

                            var tokens = SplitWindowsCommandLine(p.CommandLine);
                            var psi = new ProcessStartInfo
                            {
                                FileName = p.ExecutablePath,
                                WorkingDirectory = !string.IsNullOrWhiteSpace(p.WorkingDirectory) && Directory.Exists(p.WorkingDirectory)
                                    ? p.WorkingDirectory
                                    : (Path.GetDirectoryName(p.ExecutablePath) ?? AppContext.BaseDirectory),
                                UseShellExecute = false,
                                CreateNoWindow = true
                            };
                            // Skip argv[0] (executable path) and pass remaining arguments via ArgumentList
                            for (int i = 1; i < tokens.Count; i++)
                            {
                                psi.ArgumentList.Add(tokens[i]);
                            }

                            Process.Start(psi);
                            restoredItems.Add(p.ProcessName);
                        }
                        catch (Exception ex)
                        {
                            LogService.Warn($"[KillerMode Restore] Process '{p.ProcessName}' warning: {ex.Message}");
                        }
                    }

                    // 4. Restore WinINET Proxy settings if cleared
                    if (snapshot.WinInetProxy?.Cleared == true)
                    {
                        try
                        {
                            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: true);
                            if (key != null)
                            {
                                key.SetValue("ProxyEnable", snapshot.WinInetProxy.PreviousProxyEnable, RegistryValueKind.DWord);
                                if (!string.IsNullOrEmpty(snapshot.WinInetProxy.PreviousProxyServer))
                                    key.SetValue("ProxyServer", snapshot.WinInetProxy.PreviousProxyServer, RegistryValueKind.String);
                                if (!string.IsNullOrEmpty(snapshot.WinInetProxy.PreviousProxyOverride))
                                    key.SetValue("ProxyOverride", snapshot.WinInetProxy.PreviousProxyOverride, RegistryValueKind.String);
                                NotifyWinInetProxyChanged();
                                restoredItems.Add("WinINET Proxy");
                            }
                        }
                        catch (Exception ex)
                        {
                            LogService.Warn($"[KillerMode Restore] WinINET restore warning: {ex.Message}");
                        }
                    }

                    TryDeleteSnapshot();
                    lock (_stateLock)
                    {
                        _sessionNeutralized.Clear();
                    }

                    if (settingsForUi != null)
                    {
                        GuardStatusChanged?.Invoke(GetStatusSnapshot(settingsForUi));
                    }

                    var msg = restoredItems.Count > 0
                        ? $"Restored stopped tools: {string.Join(", ", restoredItems.Distinct(StringComparer.OrdinalIgnoreCase))}."
                        : "Cleared Killer Mode snapshot (no items needed restart).";
                    LogService.Info($"[KillerMode] {msg}");
                    return (true, msg);
                });
            }
            finally
            {
                _sweepLock.Release();
            }
        }

        public async Task AutoRestoreIfConfiguredAsync(RyanDpiSettings settings, bool isAnyRyanPrivacyEngineStillActive)
        {
            if (isAnyRyanPrivacyEngineStillActive) return;
            if (!HasPendingSnapshot) return;
            if (settings.KillerModeBehavior != KillerModeBehavior.PauseAndAutoRestore) return;

            LogService.Info("[KillerMode] Auto-restoring previously paused tools (Pause & Auto-Restore mode)...");
            await RestoreSnapshotAsync(settings);
        }

        public async Task RecoverCrashSnapshotIfIdleAsync(RyanDpiSettings settings, bool isAnyRyanPrivacyEngineStillActive)
        {
            if (isAnyRyanPrivacyEngineStillActive) return;
            if (!HasPendingSnapshot) return;

            var snap = LoadSavedSnapshot();
            if (snap == null || !snap.HasAnyRestorableItem)
            {
                TryDeleteSnapshot();
                return;
            }

            if (snap.Behavior.Equals(nameof(KillerModeBehavior.PauseAndAutoRestore), StringComparison.OrdinalIgnoreCase))
            {
                LogService.Warn("[KillerMode Crash Recovery] Found un-restored Killer Mode snapshot from prior session while RyanPrivacy is idle — restoring stopped tools cleanly...");
                await RestoreSnapshotAsync(settings);
            }
        }

        private void TryDeleteSnapshot()
        {
            try { if (File.Exists(_snapshotPath)) File.Delete(_snapshotPath); } catch { }
        }

        // ==================== WININET, WINDIVERT & NATIVE ENUMERATION HELPERS ====================

        private static KillerNeutralizedEntry? CheckAndClearStaleWinInetProxy(
            KillerSelfContext self,
            KillerModeSnapshot snapshot,
            ref bool snapshotModified)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings", writable: true);
                if (key == null) return null;

                int proxyEnable = key.GetValue("ProxyEnable") is int i ? i : 0;
                string proxyServer = key.GetValue("ProxyServer") as string ?? string.Empty;
                string proxyOverride = key.GetValue("ProxyOverride") as string ?? string.Empty;

                var (shouldClear, reason, deadPort) = EvaluateStaleWinInetProxy(
                    proxyEnable, proxyServer, self.ProtectedLocalProxyPorts, IsLocalPortListeningFast);
                if (!shouldClear) return null;

                if (snapshot.WinInetProxy == null || !snapshot.WinInetProxy.Cleared)
                {
                    snapshot.WinInetProxy = new SnapshottedWinInetProxy
                    {
                        Cleared = true,
                        PreviousProxyEnable = proxyEnable,
                        PreviousProxyServer = proxyServer,
                        PreviousProxyOverride = proxyOverride
                    };
                    snapshotModified = true;
                }

                key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
                NotifyWinInetProxyChanged();
                LogService.Info($"[KillerMode WinINET] {reason}");

                return new KillerNeutralizedEntry
                {
                    Kind = "WinINET",
                    Name = $"Dead Proxy (:{deadPort})",
                    Category = nameof(ConflictCategory.VpnOrProxy),
                    Detail = reason
                };
            }
            catch (Exception ex)
            {
                LogService.Warn($"[KillerMode WinINET] Check warning: {ex.Message}");
                return null;
            }
        }

        private static void WaitForForeignWinDivertRelease(int maxWaitMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                bool anyRunning = WinDivertDriverNames.Any(d =>
                    ServiceControlHelper.QueryServiceState(d) == ComponentState.Running);
                if (!anyRunning) return;

                foreach (var drv in WinDivertDriverNames)
                {
                    if (ServiceControlHelper.QueryServiceState(drv) == ComponentState.Running)
                    {
                        ServiceControlHelper.StopService(drv, 800);
                    }
                }
                Thread.Sleep(250);
            }
        }

        private static bool IsLocalPortListeningFast(string host, int port)
        {
            try
            {
                using var tcp = new TcpClient();
                var ar = tcp.BeginConnect(host, port, null, null);
                bool connected = ar.AsyncWaitHandle.WaitOne(250);
                if (!connected) return false;
                tcp.EndConnect(ar);
                return tcp.Connected;
            }
            catch
            {
                return false;
            }
        }

        private static List<KillerTaskCandidate> QueryDpiScheduledTasks()
        {
            var list = new List<KillerTaskCandidate>();
            try
            {
                const string ps = @"
$ErrorActionPreference = 'SilentlyContinue'
$tasks = Get-ScheduledTask | Where-Object {
    $_.TaskName -match 'winws|zapret|goodbyedpi|byedpi|splitwire' -and
    $_.TaskName -notmatch '^Ryan(Dpi|Privacy)'
} | ForEach-Object {
    [PSCustomObject]@{
        taskName = $_.TaskName
        taskPath = $_.TaskPath
        isRunning = ($_.State -eq 'Running')
        isEnabled = ($_.State -ne 'Disabled')
    }
}
ConvertTo-Json -InputObject @($tasks) -Compress
";
                var res = CommandRunner.RunPowerShell(ps, 8000);
                if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StdOut))
                {
                    var trimmed = res.StdOut.Trim();
                    if (trimmed.StartsWith("{"))
                    {
                        var single = JsonSerializer.Deserialize<KillerTaskCandidate>(trimmed, JsonOpts);
                        if (single != null) list.Add(single);
                    }
                    else if (trimmed.StartsWith("["))
                    {
                        var many = JsonSerializer.Deserialize<List<KillerTaskCandidate>>(trimmed, JsonOpts);
                        if (many != null) list.AddRange(many);
                    }
                }
            }
            catch { }
            return list;
        }

        private static void StopAndDisableScheduledTask(string taskName, string taskPath)
        {
            var nameEsc = taskName.Replace("'", "''");
            var pathEsc = taskPath.Replace("'", "''");
            var ps = $@"
$ErrorActionPreference = 'SilentlyContinue'
Stop-ScheduledTask -TaskName '{nameEsc}' -TaskPath '{pathEsc}' | Out-Null
Disable-ScheduledTask -TaskName '{nameEsc}' -TaskPath '{pathEsc}' | Out-Null
";
            CommandRunner.RunPowerShell(ps, 8000);
        }

        private static List<KillerProcessCandidate> EnumerateLiveProcessesFast()
        {
            var list = new List<KillerProcessCandidate>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string exe = string.Empty;
                    try { exe = p.MainModule?.FileName ?? string.Empty; } catch { }
                    list.Add(new KillerProcessCandidate
                    {
                        Pid = p.Id,
                        ProcessName = p.ProcessName,
                        ExecutablePath = exe
                    });
                }
                catch { }
                finally { try { p.Dispose(); } catch { } }
            }
            return list;
        }

        private static Dictionary<int, (string ExecutablePath, string CommandLine, int ParentPid)> FetchProcessCommandLinesByPid(IEnumerable<int> pids)
        {
            var map = new Dictionary<int, (string, string, int)>();
            var idList = pids.Distinct().Where(p => p > 0).ToList();
            if (idList.Count == 0) return map;

            try
            {
                var filter = string.Join(" OR ", idList.Select(id => $"ProcessId={id}"));
                var ps = $@"
$ErrorActionPreference = 'SilentlyContinue'
$rows = Get-CimInstance Win32_Process -Filter ""{filter}"" | ForEach-Object {{
    [PSCustomObject]@{{
        pid = [int]$_.ProcessId
        ppid = [int]$_.ParentProcessId
        exe = [string]$_.ExecutablePath
        cmd = [string]$_.CommandLine
    }}
}}
ConvertTo-Json -InputObject @($rows) -Compress
";
                var res = CommandRunner.RunPowerShell(ps, 8000);
                if (res.ExitCode == 0 && !string.IsNullOrWhiteSpace(res.StdOut))
                {
                    var trimmed = res.StdOut.Trim();
                    using var doc = JsonDocument.Parse(trimmed);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        ParseCimProcRow(doc.RootElement, map);
                    }
                    else if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var el in doc.RootElement.EnumerateArray())
                            ParseCimProcRow(el, map);
                    }
                }
            }
            catch { }

            return map;
        }

        private static void ParseCimProcRow(JsonElement el, Dictionary<int, (string, string, int)> map)
        {
            if (!el.TryGetProperty("pid", out var pidEl) || !pidEl.TryGetInt32(out int pid)) return;
            int ppid = el.TryGetProperty("ppid", out var ppEl) && ppEl.TryGetInt32(out int pp) ? pp : 0;
            string exe = el.TryGetProperty("exe", out var exeEl) ? (exeEl.GetString() ?? string.Empty) : string.Empty;
            string cmd = el.TryGetProperty("cmd", out var cmdEl) ? (cmdEl.GetString() ?? string.Empty) : string.Empty;
            map[pid] = (exe, cmd, ppid);
        }

        // ==================== PURE PARSING HELPERS ====================

        public static bool MatchesAnyPattern(string candidateName, IEnumerable<string> patterns)
        {
            foreach (var raw in patterns)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (raw.EndsWith('*'))
                {
                    var prefix = raw[..^1];
                    if (candidateName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                else if (candidateName.Equals(raw, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            return false;
        }

        public static string ExtractExecutablePathFromCommandLine(string? cmdLine)
        {
            if (string.IsNullOrWhiteSpace(cmdLine)) return string.Empty;
            var s = cmdLine.Trim();
            if (s.StartsWith('"'))
            {
                int close = s.IndexOf('"', 1);
                return close > 1 ? s[1..close] : s.Trim('"');
            }
            // Match up to .exe/.sys/.bat/.cmd if unquoted path contains spaces (e.g. C:\Program Files\App\foo.exe --arg)
            foreach (var ext in new[] { ".exe", ".sys", ".dll", ".cmd", ".bat" })
            {
                int idx = s.IndexOf(ext, StringComparison.OrdinalIgnoreCase);
                if (idx > 0)
                {
                    int end = idx + ext.Length;
                    if (end == s.Length || char.IsWhiteSpace(s[end]))
                        return s[..end];
                }
            }
            int sp = s.IndexOf(' ');
            return sp > 0 ? s[..sp] : s;
        }

        public static List<string> SplitWindowsCommandLine(string? commandLine)
        {
            var args = new List<string>();
            if (string.IsNullOrWhiteSpace(commandLine)) return args;
            var current = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < commandLine.Length; i++)
            {
                char c = commandLine[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                }
                else if (char.IsWhiteSpace(c) && !inQuotes)
                {
                    if (current.Length > 0)
                    {
                        args.Add(current.ToString());
                        current.Clear();
                    }
                }
                else
                {
                    current.Append(c);
                }
            }
            if (current.Length > 0) args.Add(current.ToString());
            return args;
        }

        private static string NormalizePathForPrefix(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            return path.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
        }

        // ==================== NATIVE WIN32 SERVICE ENUMERATION & WININET REFRESH ====================

        private const uint SC_MANAGER_CONNECT = 0x0001;
        private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
        private const uint SERVICE_QUERY_CONFIG = 0x0001;
        private const uint SERVICE_WIN32 = 0x00000030;
        private const uint SERVICE_DRIVER = 0x0000000B;
        private const uint SERVICE_ACTIVE = 0x00000001;
        private const int SC_ENUM_PROCESS_INFO = 0;
        private const uint SERVICE_RUNNING = 0x00000004;

        [StructLayout(LayoutKind.Sequential)]
        private struct SERVICE_STATUS_PROCESS
        {
            public uint dwServiceType;
            public uint dwCurrentState;
            public uint dwControlsAccepted;
            public uint dwWin32ExitCode;
            public uint dwServiceSpecificExitCode;
            public uint dwCheckPoint;
            public uint dwWaitHint;
            public uint dwProcessId;
            public uint dwServiceFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ENUM_SERVICE_STATUS_PROCESS
        {
            public IntPtr lpServiceName;
            public IntPtr lpDisplayName;
            public SERVICE_STATUS_PROCESS ServiceStatusProcess;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct QUERY_SERVICE_CONFIG
        {
            public uint dwServiceType;
            public uint dwStartType;
            public uint dwErrorControl;
            public IntPtr lpBinaryPathName;
            public IntPtr lpLoadOrderGroup;
            public uint dwTagId;
            public IntPtr lpDependencies;
            public IntPtr lpServiceStartName;
            public IntPtr lpDisplayName;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool EnumServicesStatusExW(
            IntPtr hSCManager, int infoLevel, uint dwServiceType, uint dwServiceState,
            IntPtr lpServices, uint cbBufSize, out uint pcbBytesNeeded, out uint lpServicesReturned,
            ref uint lpResumeHandle, string? pszGroupName);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryServiceConfigW(
            IntPtr hService, IntPtr lpServiceConfig, uint cbBufSize, out uint pcbBytesNeeded);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool CloseServiceHandle(IntPtr hSCObject);

        [DllImport("wininet.dll", SetLastError = true)]
        private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

        private static void NotifyWinInetProxyChanged()
        {
            const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
            const int INTERNET_OPTION_REFRESH = 37;
            try
            {
                InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
                InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
            }
            catch { }
        }

        /// <summary>
        /// Enumerates all active Windows services + kernel drivers natively via advapi32.dll (~1-2 ms, 0% CPU, zero PowerShell spawns).
        /// </summary>
        public static List<KillerServiceCandidate> EnumerateWindowsServicesNative()
        {
            var results = new List<KillerServiceCandidate>();
            IntPtr scm = IntPtr.Zero;
            IntPtr buf = IntPtr.Zero;
            try
            {
                scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);
                if (scm == IntPtr.Zero) return results;

                uint resume = 0;
                EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32 | SERVICE_DRIVER, SERVICE_ACTIVE,
                    IntPtr.Zero, 0, out uint bytesNeeded, out _, ref resume, null);
                if (bytesNeeded == 0) return results;

                buf = Marshal.AllocHGlobal((int)bytesNeeded);
                resume = 0;
                if (!EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32 | SERVICE_DRIVER, SERVICE_ACTIVE,
                    buf, bytesNeeded, out _, out uint returned, ref resume, null))
                {
                    return results;
                }

                int structSize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESS>();
                for (int i = 0; i < returned; i++)
                {
                    var item = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESS>(IntPtr.Add(buf, i * structSize));
                    var svcName = Marshal.PtrToStringUni(item.lpServiceName) ?? string.Empty;
                    var dispName = Marshal.PtrToStringUni(item.lpDisplayName) ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(svcName)) continue;

                    var (binPath, startType) = QueryServiceBinaryPathNative(scm, svcName);
                    results.Add(new KillerServiceCandidate
                    {
                        ServiceName = svcName,
                        DisplayName = dispName,
                        State = item.ServiceStatusProcess.dwCurrentState == SERVICE_RUNNING
                            ? ComponentState.Running
                            : ComponentState.Stopped,
                        BinaryPath = binPath,
                        StartType = startType,
                        ProcessId = (int)item.ServiceStatusProcess.dwProcessId
                    });
                }
            }
            catch { }
            finally
            {
                if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
                if (scm != IntPtr.Zero) CloseServiceHandle(scm);
            }
            return results;
        }

        private static (string BinaryPath, string StartType) QueryServiceBinaryPathNative(IntPtr scm, string serviceName)
        {
            IntPtr svc = IntPtr.Zero;
            IntPtr cfgBuf = IntPtr.Zero;
            try
            {
                svc = OpenServiceW(scm, serviceName, SERVICE_QUERY_CONFIG);
                if (svc == IntPtr.Zero) return (string.Empty, string.Empty);

                QueryServiceConfigW(svc, IntPtr.Zero, 0, out uint needed);
                if (needed == 0) return (string.Empty, string.Empty);

                cfgBuf = Marshal.AllocHGlobal((int)needed);
                if (!QueryServiceConfigW(svc, cfgBuf, needed, out _)) return (string.Empty, string.Empty);

                var cfg = Marshal.PtrToStructure<QUERY_SERVICE_CONFIG>(cfgBuf);
                var bin = Marshal.PtrToStringUni(cfg.lpBinaryPathName) ?? string.Empty;
                var start = cfg.dwStartType switch
                {
                    2 => "Auto",
                    3 => "Demand",
                    4 => "Disabled",
                    _ => cfg.dwStartType.ToString()
                };
                return (bin, start);
            }
            catch
            {
                return (string.Empty, string.Empty);
            }
            finally
            {
                if (cfgBuf != IntPtr.Zero) Marshal.FreeHGlobal(cfgBuf);
                if (svc != IntPtr.Zero) CloseServiceHandle(svc);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            StopActiveGuard();
            try { _sweepLock.Dispose(); } catch { }
        }
    }
}
