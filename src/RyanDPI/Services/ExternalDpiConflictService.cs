using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using RyanDPI.Models;

namespace RyanDPI.Services
{
    public sealed class RunningProcessSnapshot
    {
        public int Pid { get; init; }
        public string ProcessName { get; init; } = string.Empty;
        public string ExecutablePath { get; init; } = string.Empty;
    }

    public sealed class ServiceSnapshot
    {
        public string ServiceName { get; init; } = string.Empty;
        public ComponentState State { get; init; }
        public string BinaryPath { get; init; } = string.Empty;
    }

    public sealed class NetworkAdapterSnapshot
    {
        public string Name { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public bool IsUp { get; init; }
    }

    public sealed class ExternalDpiConflictItem
    {
        public string Kind { get; init; } = string.Empty; // "Process", "Service", "Driver"
        public string Category { get; init; } = string.Empty; // "DPI", "VPN"
        public string ToolGroup { get; init; } = string.Empty; // e.g., "Proton VPN", "zapret / winws"
        public string Name { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
        public int? Pid { get; init; }
        public string ExecutablePath { get; init; } = string.Empty;
        public bool IsActivelyIntercepting { get; init; }
    }

    public sealed class DetectedExternalTool
    {
        public string ToolName { get; init; } = string.Empty;
        public string Category { get; init; } = string.Empty; // "DPI" or "VPN"
        public bool IsActive { get; init; } // True = actively tunneling/intercepting; False = Present (Idle/Standby)
        public string StatusBadge => IsActive ? "ACTIVE" : "PRESENT (IDLE)";
        public string Detail { get; init; } = string.Empty;
        public List<string> Components { get; init; } = new();
    }

    public sealed class ExternalDpiConflictReport
    {
        /// <summary>True ONLY when a third-party DPI/VPN tool is genuinely ACTIVE (tunneling or intercepting packets).</summary>
        public bool HasConflicts => ActiveTools.Count > 0;
        public bool HasExternalDpiConflicts => ActiveTools.Any(t => t.Category == "DPI");
        public bool HasExternalVpnConflicts => ActiveTools.Any(t => t.Category == "VPN");
        public bool HasAnyPresentTools => DetectedTools.Count > 0;

        public List<ExternalDpiConflictItem> Items { get; init; } = new();
        public List<DetectedExternalTool> DetectedTools { get; init; } = new();
        public List<DetectedExternalTool> ActiveTools => DetectedTools.Where(t => t.IsActive).ToList();
        public List<DetectedExternalTool> IdleTools => DetectedTools.Where(t => !t.IsActive).ToList();

        public string SummaryTools { get; init; } = string.Empty;
        public string BannerMessage { get; init; } = string.Empty;
    }

    /// <summary>
    /// Strictly READ-ONLY conflict & presence inspector for RyanPrivacy.
    ///   - NEVER terminates external processes, stops foreign services, or modifies any other app.
    ///   - NEVER flags RyanPrivacy's own services, processes, TUN adapter, or Proton WireGuard profiles run via RyanVPN.
    ///   - Accurately distinguishes genuinely ACTIVE tunnels/DPI hooks from PRESENT (IDLE) background daemons
    ///     (e.g., ProtonVPN Service sitting disconnected in standby) by inspecting live network adapters.
    /// </summary>
    public static class ExternalDpiConflictService
    {
        public static readonly string[] ExternalDpiProcessNames =
        {
            "winws",
            "winws2",
            "goodbyedpi",
            "ciadpi",
            "byedpi",
            "spoofdpi"
        };

        public static readonly string[] ExternalVpnProcessNames =
        {
            "warp-svc",
            "Cloudflare WARP",
            "ProtonVPN",
            "ProtonVPNService",
            "ProtonVPN.Client",
            "ProtonVPN.WireGuardService",
            "AmneziaVPN",
            "amneziawg",
            "wireguard",
            "openvpn",
            "nordvpn-service",
            "mullvad-daemon",
            "Surfshark",
            "hiddify",
            "HiddifyCli",
            "nekoray",
            "nekobox",
            "nekobox_core",
            "v2rayN",
            "xray",
            "mihomo",
            "clash",
            "sing-box"
        };

        public static readonly string[] KnownExternalDpiServicePrefixes =
        {
            "zapret",
            "winws",
            "goodbyedpi",
            "byedpi"
        };

        public static readonly string[] KnownExternalVpnServicePrefixes =
        {
            "CloudflareWARP",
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
            "AdGuardVPN",
            "OutlineService"
        };

        public static readonly string[] WinDivertDriverNames =
        {
            "WinDivert",
            "WinDivert14"
        };

        private static readonly string[] OwnServiceNames =
        {
            RyanDpiEngineService.EngineServiceName,
            RyanDpiEngineService.RouterServiceName,
            Vpn.RyanVpnController.VpnServiceName,
            DnsService.DnsCryptServiceName,
            "RyanDPI"
        };

        /// <summary>
        /// Pure, unit-testable read-only classifier that:
        ///   1. Strictly ignores ALL RyanPrivacy-owned processes, services, directories, and TUN adapters.
        ///   2. Groups raw processes/services cleanly by product (e.g., ProtonVPNService.exe + ProtonVPN Service -> "Proton VPN").
        ///   3. Marks background-only VPN daemons as PRESENT (IDLE) unless a matching non-RyanPrivacy tunnel adapter is actually UP.
        ///   4. Raises HasConflicts / BannerMessage ONLY for genuinely ACTIVE external DPI/VPN tools.
        /// </summary>
        public static ExternalDpiConflictReport ClassifyConflicts(
            IEnumerable<RunningProcessSnapshot> runningProcesses,
            IEnumerable<ServiceSnapshot> services,
            string ownEngineRootDir,
            bool ownWinWsEngineRunning,
            int? ownWinWsPid = null,
            IEnumerable<NetworkAdapterSnapshot>? activeAdapters = null,
            bool ownRyanDpiEngineRunning = false,
            bool ownRyanVpnRunning = false,
            IEnumerable<int>? ownPids = null)
        {
            var items = new List<ExternalDpiConflictItem>();
            var ownPidSet = new HashSet<int>();
            if (ownWinWsPid.HasValue) ownPidSet.Add(ownWinWsPid.Value);
            if (ownPids != null)
            {
                foreach (var id in ownPids) ownPidSet.Add(id);
            }

            var ownRoots = new[]
            {
                NormalizeDir(ownEngineRootDir),
                NormalizeDir(AppDomain.CurrentDomain.BaseDirectory),
                NormalizeDir(RyanDpiEngineService.InstallRootDir),
                NormalizeDir(RyanDpiEngineService.LegacyInstallRootDir),
                NormalizeDir(RyanDpiEngineService.RuntimeDataDir),
                NormalizeDir(RyanDpiEngineService.LegacyFallbackProxiFyreRoot),
                NormalizeDir(RyanDpiSettings.RyanPrivacyDataDirectory)
            }.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            bool IsOwnedByRyanPrivacy(string? exePath)
            {
                var norm = NormalizeDir(exePath);
                if (string.IsNullOrEmpty(norm)) return false;
                foreach (var root in ownRoots)
                {
                    if (norm.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }

            // Active non-RyanPrivacy network adapters (used to distinguish ACTIVE VPN tunnels from IDLE background services!)
            var upForeignAdapters = (activeAdapters ?? Array.Empty<NetworkAdapterSnapshot>())
                .Where(a => a.IsUp &&
                            !a.Name.Contains("RyanPrivacy", StringComparison.OrdinalIgnoreCase) &&
                            !a.Description.Contains("RyanPrivacy", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var serviceList = services.ToList();
            bool ownDpiServiceRunning = ownRyanDpiEngineRunning || serviceList.Any(s =>
                s.State == ComponentState.Running &&
                s.ServiceName.Equals(RyanDpiEngineService.EngineServiceName, StringComparison.OrdinalIgnoreCase));
            bool ownVpnServiceRunning = ownRyanVpnRunning || serviceList.Any(s =>
                s.State == ComponentState.Running &&
                s.ServiceName.Equals(Vpn.RyanVpnController.VpnServiceName, StringComparison.OrdinalIgnoreCase));

            foreach (var p in runningProcesses)
            {
                if (string.IsNullOrWhiteSpace(p.ProcessName)) continue;
                if (ownPidSet.Contains(p.Pid)) continue;

                var procTrim = p.ProcessName.Trim();
                if (procTrim.Equals("RyanPrivacy", StringComparison.OrdinalIgnoreCase) ||
                    procTrim.Equals("RyanDPI", StringComparison.OrdinalIgnoreCase) ||
                    procTrim.Equals("ProxiFyre", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isDpi = ExternalDpiProcessNames.Contains(procTrim, StringComparer.OrdinalIgnoreCase);
                bool isVpn = !isDpi && ExternalVpnProcessNames.Contains(procTrim, StringComparer.OrdinalIgnoreCase);
                if (!isDpi && !isVpn) continue;

                if (IsOwnedByRyanPrivacy(p.ExecutablePath)) continue;

                // Protect RyanPrivacy's own LocalSystem service children when MainModule path is unreadable without SeDebugPrivilege
                if (string.IsNullOrWhiteSpace(p.ExecutablePath))
                {
                    if (procTrim.Equals("sing-box", StringComparison.OrdinalIgnoreCase) && ownVpnServiceRunning) continue;
                    if (procTrim.Equals("ciadpi", StringComparison.OrdinalIgnoreCase) && ownDpiServiceRunning) continue;
                    if (procTrim.Equals("winws", StringComparison.OrdinalIgnoreCase) && ownWinWsEngineRunning) continue;
                }

                var (groupName, isActive, activeNote) = ResolveToolGroupAndActivity(
                    procTrim, isService: false, isDpi ? "DPI" : "VPN", upForeignAdapters, serviceList);

                items.Add(new ExternalDpiConflictItem
                {
                    Kind = "Process",
                    Category = isDpi ? "DPI" : "VPN",
                    ToolGroup = groupName,
                    Name = $"{procTrim}.exe",
                    Pid = p.Pid,
                    ExecutablePath = p.ExecutablePath,
                    IsActivelyIntercepting = isActive,
                    Detail = string.IsNullOrWhiteSpace(activeNote)
                        ? (string.IsNullOrWhiteSpace(p.ExecutablePath) ? $"PID {p.Pid}" : $"PID {p.Pid} ({p.ExecutablePath})")
                        : activeNote
                });
            }

            bool anyForeignWinWsProcess = items.Any(i =>
                i.Name.Equals("winws.exe", StringComparison.OrdinalIgnoreCase) ||
                i.Name.Equals("winws2.exe", StringComparison.OrdinalIgnoreCase) ||
                i.Name.Equals("goodbyedpi.exe", StringComparison.OrdinalIgnoreCase));

            foreach (var s in serviceList)
            {
                if (s.State != ComponentState.Running) continue;
                if (string.IsNullOrWhiteSpace(s.ServiceName)) continue;
                if (OwnServiceNames.Contains(s.ServiceName, StringComparer.OrdinalIgnoreCase)) continue;
                if (IsOwnedByRyanPrivacy(s.BinaryPath)) continue;

                bool isDpiSvc = KnownExternalDpiServicePrefixes.Any(prefix =>
                    s.ServiceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (isDpiSvc)
                {
                    var (groupName, _, _) = ResolveToolGroupAndActivity(s.ServiceName, isService: true, "DPI", upForeignAdapters, serviceList);
                    items.Add(new ExternalDpiConflictItem
                    {
                        Kind = "Service",
                        Category = "DPI",
                        ToolGroup = groupName,
                        Name = s.ServiceName,
                        ExecutablePath = s.BinaryPath,
                        IsActivelyIntercepting = true,
                        Detail = $"Active Windows service ({s.ServiceName})"
                    });
                    continue;
                }

                bool isVpnSvc = KnownExternalVpnServicePrefixes.Any(prefix =>
                    s.ServiceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (isVpnSvc)
                {
                    var (groupName, isActive, activeNote) = ResolveToolGroupAndActivity(s.ServiceName, isService: true, "VPN", upForeignAdapters, serviceList);
                    items.Add(new ExternalDpiConflictItem
                    {
                        Kind = "Service",
                        Category = "VPN",
                        ToolGroup = groupName,
                        Name = s.ServiceName,
                        ExecutablePath = s.BinaryPath,
                        IsActivelyIntercepting = isActive,
                        Detail = string.IsNullOrWhiteSpace(activeNote) ? $"Service: {s.ServiceName}" : activeNote
                    });
                    continue;
                }

                bool isWinDivertDriver = WinDivertDriverNames.Any(d => d.Equals(s.ServiceName, StringComparison.OrdinalIgnoreCase));
                if (isWinDivertDriver && (!ownWinWsEngineRunning || anyForeignWinWsProcess))
                {
                    items.Add(new ExternalDpiConflictItem
                    {
                        Kind = "Driver",
                        Category = "DPI",
                        ToolGroup = "WinDivert Kernel Driver (External)",
                        Name = s.ServiceName,
                        IsActivelyIntercepting = true,
                        Detail = $"Active kernel WinDivert driver ({s.ServiceName})"
                    });
                }
            }

            // Deduplicate and group into clean per-product DetectedExternalTool cards
            var grouped = items
                .GroupBy(i => (i.ToolGroup, i.Category), new ToolGroupKeyComparer())
                .Select(g =>
                {
                    var comps = g.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    bool isActive = g.Any(x => x.IsActivelyIntercepting);
                    var activeAdapterNote = g.Select(x => x.Detail)
                        .FirstOrDefault(d => d.StartsWith("Tunnel UP:", StringComparison.OrdinalIgnoreCase));

                    string detail;
                    if (g.Key.Category == "DPI")
                    {
                        detail = $"Intercepting packets ({string.Join(", ", comps)})";
                    }
                    else if (isActive)
                    {
                        detail = !string.IsNullOrWhiteSpace(activeAdapterNote)
                            ? $"{activeAdapterNote} • Detected: {string.Join(", ", comps)}"
                            : $"Active tunnel/proxy ({string.Join(", ", comps)})";
                    }
                    else
                    {
                        var extraHint = g.Key.ToolGroup.Contains("Proton", StringComparison.OrdinalIgnoreCase)
                            ? " — standby only (Proton .conf tunnels in RyanVPN are managed separately by RyanPrivacy)"
                            : " — background service in standby, no active VPN tunnel";
                        detail = $"Detected: {string.Join(", ", comps)}{extraHint}";
                    }

                    return new DetectedExternalTool
                    {
                        ToolName = g.Key.ToolGroup,
                        Category = g.Key.Category,
                        IsActive = isActive,
                        Components = comps,
                        Detail = detail
                    };
                })
                .OrderByDescending(t => t.IsActive)
                .ThenBy(t => t.Category == "DPI" ? 0 : 1)
                .ThenBy(t => t.ToolName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var activeTools = grouped.Where(t => t.IsActive).ToList();
            var activeNames = activeTools.Select(t => t.ToolName).ToList();
            var summaryTools = string.Join(", ", activeNames);
            var banner = activeTools.Count > 0
                ? $"Active third-party DPI/VPN detected ({summaryTools}). Close it manually for best ping and accurate diagnostics (see Monitor tab for full list)."
                : string.Empty;

            return new ExternalDpiConflictReport
            {
                Items = items,
                DetectedTools = grouped,
                SummaryTools = summaryTools,
                BannerMessage = banner
            };
        }

        private static (string GroupName, bool IsActive, string Note) ResolveToolGroupAndActivity(
            string rawName,
            bool isService,
            string category,
            List<NetworkAdapterSnapshot> upAdapters,
            List<ServiceSnapshot> allServices)
        {
            if (category == "DPI")
            {
                if (rawName.StartsWith("zapret", StringComparison.OrdinalIgnoreCase) ||
                    rawName.StartsWith("winws", StringComparison.OrdinalIgnoreCase))
                    return ("zapret / winws", true, string.Empty);
                if (rawName.StartsWith("goodbyedpi", StringComparison.OrdinalIgnoreCase))
                    return ("GoodbyeDPI", true, string.Empty);
                if (rawName.StartsWith("ciadpi", StringComparison.OrdinalIgnoreCase) ||
                    rawName.StartsWith("byedpi", StringComparison.OrdinalIgnoreCase))
                    return ("ByeDPI (External)", true, string.Empty);
                if (rawName.StartsWith("spoofdpi", StringComparison.OrdinalIgnoreCase))
                    return ("SpoofDPI", true, string.Empty);
                return (rawName, true, string.Empty);
            }

            // VPN clients: check whether an actual UP tunnel network adapter belongs to this VPN!
            // If only the background daemon/service is running with NO active tunnel adapter -> Present (Idle), NOT Active!
            string? FindUpAdapter(params string[] keywords)
            {
                foreach (var a in upAdapters)
                {
                    foreach (var kw in keywords)
                    {
                        if (a.Name.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                            a.Description.Contains(kw, StringComparison.OrdinalIgnoreCase))
                            return a.Name;
                    }
                }
                return null;
            }

            if (rawName.StartsWith("ProtonVPN", StringComparison.OrdinalIgnoreCase))
            {
                // Note: ProtonVPN.WireGuardService only runs when a Proton WireGuard tunnel is actively connected;
                // ProtonVPN Service / ProtonVPNService.exe runs 24/7 even when Proton VPN is completely disconnected!
                var adapter = FindUpAdapter("ProtonVPN", "Proton");
                bool wgSvcUp = allServices.Any(s =>
                    s.State == ComponentState.Running &&
                    s.ServiceName.Contains("ProtonVPN", StringComparison.OrdinalIgnoreCase) &&
                    s.ServiceName.Contains("WireGuard", StringComparison.OrdinalIgnoreCase));
                bool active = adapter != null || wgSvcUp;
                return ("Proton VPN (External App)", active, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            if (rawName.Contains("warp", StringComparison.OrdinalIgnoreCase))
            {
                var adapter = FindUpAdapter("CloudflareWARP", "Cloudflare");
                return ("Cloudflare WARP", adapter != null, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            if (rawName.StartsWith("Amnezia", StringComparison.OrdinalIgnoreCase))
            {
                var adapter = FindUpAdapter("Amnezia");
                return ("AmneziaVPN / AmneziaWG", adapter != null, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            if (rawName.StartsWith("nordvpn", StringComparison.OrdinalIgnoreCase))
            {
                var adapter = FindUpAdapter("NordLynx", "NordVPN");
                return ("NordVPN", adapter != null, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            if (rawName.StartsWith("mullvad", StringComparison.OrdinalIgnoreCase))
            {
                var adapter = FindUpAdapter("Mullvad");
                return ("Mullvad VPN", adapter != null, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            if (rawName.StartsWith("Surfshark", StringComparison.OrdinalIgnoreCase))
            {
                var adapter = FindUpAdapter("Surfshark");
                return ("Surfshark", adapter != null, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            if (rawName.StartsWith("ExpressVPN", StringComparison.OrdinalIgnoreCase))
            {
                var adapter = FindUpAdapter("ExpressVPN");
                return ("ExpressVPN", adapter != null, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            if (rawName.StartsWith("Windscribe", StringComparison.OrdinalIgnoreCase))
            {
                var adapter = FindUpAdapter("Windscribe");
                return ("Windscribe", adapter != null, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            if (rawName.StartsWith("AdGuardVPN", StringComparison.OrdinalIgnoreCase))
            {
                var adapter = FindUpAdapter("AdGuard");
                return ("AdGuard VPN", adapter != null, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            if (rawName.StartsWith("Outline", StringComparison.OrdinalIgnoreCase))
            {
                var adapter = FindUpAdapter("outline-tap", "Outline");
                return ("Outline VPN", adapter != null, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            if (rawName.StartsWith("WireGuardTunnel$", StringComparison.OrdinalIgnoreCase) ||
                rawName.Equals("wireguard", StringComparison.OrdinalIgnoreCase))
            {
                bool tunnelSvc = isService && rawName.StartsWith("WireGuardTunnel$", StringComparison.OrdinalIgnoreCase);
                var adapter = FindUpAdapter("WireGuard");
                bool active = tunnelSvc || adapter != null;
                return ("WireGuard (External)", active, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            if (rawName.StartsWith("OpenVPN", StringComparison.OrdinalIgnoreCase) ||
                rawName.Equals("openvpn", StringComparison.OrdinalIgnoreCase))
            {
                var adapter = FindUpAdapter("OpenVPN", "TAP-Windows");
                return ("OpenVPN", adapter != null, adapter != null ? $"Tunnel UP: {adapter}" : string.Empty);
            }

            // Local proxy/TUN cores (Hiddify, NekoBox, Clash, v2rayN, xray, foreign sing-box)
            if (rawName.Contains("hiddify", StringComparison.OrdinalIgnoreCase)) return ("Hiddify", true, string.Empty);
            if (rawName.Contains("neko", StringComparison.OrdinalIgnoreCase)) return ("NekoRay / NekoBox", true, string.Empty);
            if (rawName.Contains("clash", StringComparison.OrdinalIgnoreCase) || rawName.Contains("mihomo", StringComparison.OrdinalIgnoreCase))
                return ("Clash / Mihomo", true, string.Empty);
            if (rawName.Contains("v2ray", StringComparison.OrdinalIgnoreCase) || rawName.Equals("xray", StringComparison.OrdinalIgnoreCase))
                return ("v2ray / Xray", true, string.Empty);
            if (rawName.Equals("sing-box", StringComparison.OrdinalIgnoreCase))
                return ("sing-box (External)", true, string.Empty);

            return (rawName, true, string.Empty);
        }

        private sealed class ToolGroupKeyComparer : IEqualityComparer<(string ToolGroup, string Category)>
        {
            public bool Equals((string ToolGroup, string Category) x, (string ToolGroup, string Category) y) =>
                string.Equals(x.ToolGroup, y.ToolGroup, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.Category, y.Category, StringComparison.OrdinalIgnoreCase);

            public int GetHashCode((string ToolGroup, string Category) obj) =>
                HashCode.Combine(
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.ToolGroup),
                    StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Category));
        }

        /// <summary>
        /// Strictly read-only live scan using native .NET Process/NetworkInterface APIs and native Win32 SCM enumeration.
        /// Never spawns powershell.exe, sc.exe, or taskkill.exe, and never modifies any external process/service.
        /// </summary>
        public static ExternalDpiConflictReport DetectConflicts(
            bool? ownWinWsRunningOverride = null,
            bool? ownRyanVpnRunningOverride = null,
            IEnumerable<int>? ownExtraPids = null)
        {
            bool ownWinWsRunning = ownWinWsRunningOverride ?? IsOwnWinWsServiceActive();
            bool ownDpiRunning = ownWinWsRunning ||
                ServiceControlHelper.QueryServiceState(RyanDpiEngineService.EngineServiceName) == ComponentState.Running;
            bool ownVpnRunning = ownRyanVpnRunningOverride ??
                (ServiceControlHelper.QueryServiceState(Vpn.RyanVpnController.VpnServiceName) == ComponentState.Running);

            var ownPids = new List<int> { Environment.ProcessId };
            if (RyanDpiEngineService.ActiveInSessionWinWsPid is int wsPid) ownPids.Add(wsPid);
            if (ownExtraPids != null) ownPids.AddRange(ownExtraPids);

            var procs = SnapshotExternalProcesses();
            var svcs = SnapshotExternalServicesNative();
            var adapters = SnapshotActiveNetworkAdaptersNative();

            return ClassifyConflicts(
                procs,
                svcs,
                RyanDpiEngineService.LegacyEngineRootDir,
                ownWinWsRunning,
                ownWinWsPid: RyanDpiEngineService.ActiveInSessionWinWsPid,
                activeAdapters: adapters,
                ownRyanDpiEngineRunning: ownDpiRunning,
                ownRyanVpnRunning: ownVpnRunning,
                ownPids: ownPids);
        }

        /// <summary>
        /// Checks read-only whether any foreign process (outside RyanPrivacy's directory) currently uses WinDivert
        /// (such as user-installed zapret/winws/GoodbyeDPI), so RyanPrivacy never interferes with their handle.
        /// </summary>
        public static bool HasForeignWinDivertOwner()
        {
            var ownRootNorm = NormalizeDir(RyanDpiEngineService.LegacyEngineRootDir);
            var appBaseNorm = NormalizeDir(AppDomain.CurrentDomain.BaseDirectory);
            var ownWinWsPid = RyanDpiEngineService.ActiveInSessionWinWsPid;

            foreach (var name in new[] { "winws", "winws2", "goodbyedpi" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            if (ownWinWsPid.HasValue && p.Id == ownWinWsPid.Value) continue;
                            string path = string.Empty;
                            try { path = p.MainModule?.FileName ?? string.Empty; } catch { }
                            var norm = NormalizeDir(path);
                            bool isOwn =
                                (!string.IsNullOrEmpty(ownRootNorm) && norm.StartsWith(ownRootNorm, StringComparison.OrdinalIgnoreCase)) ||
                                (!string.IsNullOrEmpty(appBaseNorm) && norm.StartsWith(appBaseNorm, StringComparison.OrdinalIgnoreCase));
                            if (!isOwn) return true;
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }
                catch { }
            }
            return false;
        }

        private static bool IsOwnWinWsServiceActive()
        {
            if (RyanDpiEngineService.IsInSessionWinWsRunning) return true;
            try
            {
                if (ServiceControlHelper.QueryServiceState(RyanDpiEngineService.EngineServiceName) != ComponentState.Running)
                    return false;
                var binPath = ServiceControlHelper.QueryServiceBinaryPath(RyanDpiEngineService.EngineServiceName);
                return binPath.Contains("--service-winws", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static List<NetworkAdapterSnapshot> SnapshotActiveNetworkAdaptersNative()
        {
            var list = new List<NetworkAdapterSnapshot>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    list.Add(new NetworkAdapterSnapshot
                    {
                        Name = ni.Name ?? string.Empty,
                        Description = ni.Description ?? string.Empty,
                        IsUp = true
                    });
                }
            }
            catch { }
            return list;
        }

        private static List<RunningProcessSnapshot> SnapshotExternalProcesses()
        {
            var list = new List<RunningProcessSnapshot>();
            var namesToCheck = ExternalDpiProcessNames.Concat(ExternalVpnProcessNames)
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var name in namesToCheck)
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            string path = string.Empty;
                            try { path = p.MainModule?.FileName ?? string.Empty; } catch { }
                            list.Add(new RunningProcessSnapshot
                            {
                                Pid = p.Id,
                                ProcessName = p.ProcessName,
                                ExecutablePath = path
                            });
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }
                catch { }
            }
            return list;
        }

        private static List<ServiceSnapshot> SnapshotExternalServicesNative()
        {
            var list = new List<ServiceSnapshot>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Native Win32 SCM enumeration (zero PowerShell / sc.exe spawns!)
            foreach (var (svcName, state) in ServiceControlHelper.EnumerateRunningServicesAndDriversNative())
            {
                if (!seen.Add(svcName)) continue;
                bool relevant =
                    OwnServiceNames.Contains(svcName, StringComparer.OrdinalIgnoreCase) ||
                    KnownExternalDpiServicePrefixes.Any(p => svcName.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ||
                    KnownExternalVpnServicePrefixes.Any(p => svcName.StartsWith(p, StringComparison.OrdinalIgnoreCase)) ||
                    WinDivertDriverNames.Any(d => svcName.Equals(d, StringComparison.OrdinalIgnoreCase));
                if (!relevant) continue;

                var binPath = ServiceControlHelper.QueryServiceBinaryPath(svcName);
                list.Add(new ServiceSnapshot
                {
                    ServiceName = svcName,
                    State = state,
                    BinaryPath = binPath
                });
            }

            return list;
        }

        private static string NormalizeDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            return path.Trim().Replace('/', '\\');
        }
    }
}
