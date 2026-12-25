using System.Diagnostics;
using System.IO;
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

    public sealed class ExternalDpiConflictItem
    {
        public string Kind { get; init; } = string.Empty; // "Process", "Service", "Driver"
        public string Category { get; init; } = string.Empty; // "DPI", "VPN"
        public string Name { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
        public int? Pid { get; init; }
        public string ExecutablePath { get; init; } = string.Empty;
    }

    public sealed class ExternalDpiConflictReport
    {
        public bool HasConflicts => Items.Count > 0;
        public bool HasExternalDpiConflicts => Items.Any(i => i.Category == "DPI");
        public bool HasExternalVpnConflicts => Items.Any(i => i.Category == "VPN");
        public List<ExternalDpiConflictItem> Items { get; init; } = new();
        public string SummaryTools { get; init; } = string.Empty;
        public string BannerMessage { get; init; } = string.Empty;
    }

    /// <summary>
    /// Strictly READ-ONLY conflict inspector for RyanPrivacy.
    /// Inspects running process names and Windows service states via native APIs ONLY — NEVER
    /// terminates external processes, NEVER stops foreign services, NEVER touches scheduled tasks,
    /// and NEVER modifies another app's files or proxy settings.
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
            "AmneziaVPN",
            "amneziawg",
            "wireguard",
            "openvpn",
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

        /// <summary>
        /// Pure, unit-testable read-only classifier that distinguishes RyanPrivacy's own staged engine
        /// processes/WinDivert from external DPI bypass tools (zapret, winws, GoodbyeDPI, foreign ciadpi)
        /// and external VPN clients (WARP, Proton, Amnezia, WireGuard, OpenVPN, Clash, Hiddify, etc.).
        /// </summary>
        public static ExternalDpiConflictReport ClassifyConflicts(
            IEnumerable<RunningProcessSnapshot> runningProcesses,
            IEnumerable<ServiceSnapshot> services,
            string ownEngineRootDir,
            bool ownWinWsEngineRunning,
            int? ownWinWsPid = null)
        {
            var items = new List<ExternalDpiConflictItem>();
            var ownRootNorm = NormalizeDir(ownEngineRootDir);
            var appBaseNorm = NormalizeDir(AppDomain.CurrentDomain.BaseDirectory);
            var ownDataNorm = NormalizeDir(RyanDpiSettings.RyanPrivacyDataDirectory);

            bool IsOwnedByRyanPrivacy(string? exePath)
            {
                var norm = NormalizeDir(exePath);
                if (string.IsNullOrEmpty(norm)) return false;
                return (!string.IsNullOrEmpty(ownRootNorm) && norm.StartsWith(ownRootNorm, StringComparison.OrdinalIgnoreCase)) ||
                       (!string.IsNullOrEmpty(appBaseNorm) && norm.StartsWith(appBaseNorm, StringComparison.OrdinalIgnoreCase)) ||
                       (!string.IsNullOrEmpty(ownDataNorm) && norm.StartsWith(ownDataNorm, StringComparison.OrdinalIgnoreCase));
            }

            foreach (var p in runningProcesses)
            {
                if (string.IsNullOrWhiteSpace(p.ProcessName)) continue;
                var procTrim = p.ProcessName.Trim();

                bool isDpi = ExternalDpiProcessNames.Contains(procTrim, StringComparer.OrdinalIgnoreCase);
                bool isVpn = !isDpi && ExternalVpnProcessNames.Contains(procTrim, StringComparer.OrdinalIgnoreCase);
                if (!isDpi && !isVpn) continue;

                if (ownWinWsPid.HasValue && p.Pid == ownWinWsPid.Value) continue;
                if (IsOwnedByRyanPrivacy(p.ExecutablePath)) continue;

                items.Add(new ExternalDpiConflictItem
                {
                    Kind = "Process",
                    Category = isDpi ? "DPI" : "VPN",
                    Name = $"{procTrim}.exe",
                    Pid = p.Pid,
                    ExecutablePath = p.ExecutablePath,
                    Detail = string.IsNullOrWhiteSpace(p.ExecutablePath)
                        ? $"PID {p.Pid}"
                        : $"PID {p.Pid} ({p.ExecutablePath})"
                });
            }

            bool anyForeignWinWsProcess = items.Any(i =>
                i.Name.Equals("winws.exe", StringComparison.OrdinalIgnoreCase) ||
                i.Name.Equals("winws2.exe", StringComparison.OrdinalIgnoreCase) ||
                i.Name.Equals("goodbyedpi.exe", StringComparison.OrdinalIgnoreCase));

            foreach (var s in services)
            {
                if (s.State != ComponentState.Running) continue;
                if (string.IsNullOrWhiteSpace(s.ServiceName)) continue;
                if (s.ServiceName.Equals(RyanDpiEngineService.EngineServiceName, StringComparison.OrdinalIgnoreCase) ||
                    s.ServiceName.Equals(RyanDpiEngineService.RouterServiceName, StringComparison.OrdinalIgnoreCase) ||
                    s.ServiceName.Equals(Vpn.RyanVpnController.VpnServiceName, StringComparison.OrdinalIgnoreCase) ||
                    s.ServiceName.Equals(DnsService.DnsCryptServiceName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (IsOwnedByRyanPrivacy(s.BinaryPath)) continue;

                bool isDpiSvc = KnownExternalDpiServicePrefixes.Any(prefix =>
                    s.ServiceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (isDpiSvc)
                {
                    items.Add(new ExternalDpiConflictItem
                    {
                        Kind = "Service",
                        Category = "DPI",
                        Name = s.ServiceName,
                        ExecutablePath = s.BinaryPath,
                        Detail = $"Active Windows service ({s.ServiceName})"
                    });
                    continue;
                }

                bool isVpnSvc = KnownExternalVpnServicePrefixes.Any(prefix =>
                    s.ServiceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (isVpnSvc)
                {
                    items.Add(new ExternalDpiConflictItem
                    {
                        Kind = "Service",
                        Category = "VPN",
                        Name = s.ServiceName,
                        ExecutablePath = s.BinaryPath,
                        Detail = $"Active VPN service ({s.ServiceName})"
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
                        Name = s.ServiceName,
                        Detail = $"Active kernel WinDivert driver ({s.ServiceName})"
                    });
                }
            }

            var toolLabels = items
                .Select(i => i.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var summaryTools = string.Join(", ", toolLabels);
            var banner = items.Count > 0
                ? $"Another DPI/VPN tool is running ({summaryTools}). Close it manually for best ping and accurate diagnostics."
                : string.Empty;

            return new ExternalDpiConflictReport
            {
                Items = items,
                SummaryTools = summaryTools,
                BannerMessage = banner
            };
        }

        /// <summary>
        /// Strictly read-only live scan using native .NET Process APIs and native Win32 SCM enumeration.
        /// Never spawns powershell.exe, sc.exe, or taskkill.exe, and never modifies any external process/service.
        /// </summary>
        public static ExternalDpiConflictReport DetectConflicts(bool? ownWinWsRunningOverride = null)
        {
            bool ownWinWsRunning = ownWinWsRunningOverride ?? IsOwnWinWsServiceActive();
            var procs = SnapshotExternalProcesses();
            var svcs = SnapshotExternalServicesNative();
            return ClassifyConflicts(
                procs,
                svcs,
                RyanDpiEngineService.EngineRootDir,
                ownWinWsRunning,
                ownWinWsPid: null);
        }

        /// <summary>
        /// Checks read-only whether any foreign process (outside RyanPrivacy's directory) currently uses WinDivert
        /// (such as user-installed zapret/winws/GoodbyeDPI), so RyanPrivacy never interferes with their handle.
        /// </summary>
        public static bool HasForeignWinDivertOwner()
        {
            var ownRootNorm = NormalizeDir(RyanDpiEngineService.EngineRootDir);
            var appBaseNorm = NormalizeDir(AppDomain.CurrentDomain.BaseDirectory);

            foreach (var name in new[] { "winws", "winws2", "goodbyedpi" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try
                        {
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
