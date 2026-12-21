using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
        public string Name { get; init; } = string.Empty;
        public string Detail { get; init; } = string.Empty;
        public int? Pid { get; init; }
        public string ExecutablePath { get; init; } = string.Empty;
    }

    public sealed class ExternalDpiConflictReport
    {
        public bool HasConflicts => Items.Count > 0;
        public List<ExternalDpiConflictItem> Items { get; init; } = new();
        public bool HasPausedExternalState { get; init; }
        public string SummaryTools { get; init; } = string.Empty;
        public string BannerMessage { get; init; } = string.Empty;
    }

    public sealed class PausedExternalDpiState
    {
        [JsonPropertyName("pausedAtUtc")]
        public DateTime PausedAtUtc { get; set; } = DateTime.UtcNow;

        [JsonPropertyName("pausedServices")]
        public List<string> PausedServices { get; set; } = new();

        [JsonPropertyName("stoppedExecutables")]
        public List<PausedProcessRecord> StoppedExecutables { get; set; } = new();
    }

    public sealed class PausedProcessRecord
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("executablePath")]
        public string ExecutablePath { get; set; } = string.Empty;

        [JsonPropertyName("workingDirectory")]
        public string WorkingDirectory { get; set; } = string.Empty;
    }

    /// <summary>
    /// Detects conflicting external DPI bypass tools (zapret, winws, winws2, GoodbyeDPI, foreign ciadpi,
    /// foreign WinDivert/WinDivert14 drivers) WITHOUT silently deleting or corrupting user installations.
    /// Provides reversible temporary Pause / Resume and protects diagnostics from false positives.
    /// </summary>
    public static class ExternalDpiConflictService
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static readonly string[] ExternalDpiProcessNames =
        {
            "winws",
            "winws2",
            "goodbyedpi",
            "ciadpi",
            "byedpi",
            "spoofdpi"
        };

        public static readonly string[] KnownExternalServiceNames =
        {
            "zapret",
            "zapret1",
            "zapret2",
            "GoodbyeDPI",
            "winws1",
            "winws2",
            "ByeDPI"
        };

        public static readonly string[] WinDivertDriverNames =
        {
            "WinDivert",
            "WinDivert14"
        };

        public static string PausedStateFilePath =>
            Path.Combine(RyanDpiSettings.RyanPrivacyDataDirectory, "runtime", "paused-external-dpi.json");

        public static bool HasPausedExternalDpiState() => File.Exists(PausedStateFilePath);

        /// <summary>
        /// Pure, unit-testable classifier that distinguishes RyanPrivacy's own staged engine processes/WinDivert
        /// from foreign/external DPI tools like zapret, winws, winws2, GoodbyeDPI, and foreign ciadpi.
        /// </summary>
        public static ExternalDpiConflictReport ClassifyConflicts(
            IEnumerable<RunningProcessSnapshot> runningProcesses,
            IEnumerable<ServiceSnapshot> services,
            string ownEngineRootDir,
            bool ownWinWsEngineRunning,
            int? ownWinWsPid = null,
            bool hasPausedState = false)
        {
            var items = new List<ExternalDpiConflictItem>();
            var ownRootNorm = NormalizeDir(ownEngineRootDir);
            var appBaseNorm = NormalizeDir(AppDomain.CurrentDomain.BaseDirectory);

            foreach (var p in runningProcesses)
            {
                if (string.IsNullOrWhiteSpace(p.ProcessName)) continue;
                var procLower = p.ProcessName.Trim().ToLowerInvariant();
                if (!ExternalDpiProcessNames.Contains(procLower, StringComparer.OrdinalIgnoreCase))
                    continue;

                if (ownWinWsPid.HasValue && p.Pid == ownWinWsPid.Value)
                    continue;

                var exeNorm = NormalizeDir(p.ExecutablePath);
                bool ownedByRyanPrivacy =
                    (!string.IsNullOrEmpty(ownRootNorm) && exeNorm.StartsWith(ownRootNorm, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(appBaseNorm) && exeNorm.StartsWith(appBaseNorm, StringComparison.OrdinalIgnoreCase));

                if (ownedByRyanPrivacy)
                    continue;

                items.Add(new ExternalDpiConflictItem
                {
                    Kind = "Process",
                    Name = $"{p.ProcessName}.exe",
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
                    s.ServiceName.Equals(RyanDpiEngineService.RouterServiceName, StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isZapretFamily = s.ServiceName.StartsWith("zapret", StringComparison.OrdinalIgnoreCase);
                bool isKnownExternal = isZapretFamily ||
                    KnownExternalServiceNames.Any(k => k.Equals(s.ServiceName, StringComparison.OrdinalIgnoreCase));

                if (isKnownExternal)
                {
                    items.Add(new ExternalDpiConflictItem
                    {
                        Kind = "Service",
                        Name = s.ServiceName,
                        ExecutablePath = s.BinaryPath,
                        Detail = $"Active Windows service ({s.ServiceName})"
                    });
                    continue;
                }

                bool isWinDivertDriver = WinDivertDriverNames.Any(d => d.Equals(s.ServiceName, StringComparison.OrdinalIgnoreCase));
                if (isWinDivertDriver && (!ownWinWsEngineRunning || anyForeignWinWsProcess))
                {
                    items.Add(new ExternalDpiConflictItem
                    {
                        Kind = "Driver",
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
                ? $"External DPI detected ({summaryTools}) — running two DPI bypasses together causes high ping (400+ ms) and invalidates diagnostics."
                : string.Empty;

            return new ExternalDpiConflictReport
            {
                Items = items,
                HasPausedExternalState = hasPausedState,
                SummaryTools = summaryTools,
                BannerMessage = banner
            };
        }

        public static ExternalDpiConflictReport DetectConflicts(bool? ownWinWsRunningOverride = null)
        {
            bool ownWinWsRunning = ownWinWsRunningOverride ?? IsOwnWinWsServiceActive();
            var procs = SnapshotExternalProcesses();
            var svcs = SnapshotExternalServices();
            return ClassifyConflicts(
                procs,
                svcs,
                RyanDpiEngineService.EngineRootDir,
                ownWinWsRunning,
                ownWinWsPid: null,
                hasPausedState: HasPausedExternalDpiState());
        }

        /// <summary>
        /// Safely pauses active external DPI services/processes temporarily (NEVER deletes services or files!),
        /// saving their state so the user can resume them cleanly later.
        /// </summary>
        public static async Task<(bool Success, string Message)> PauseExternalDpiTemporarilyAsync()
        {
            return await Task.Run(() =>
            {
                try
                {
                    var report = DetectConflicts();
                    if (!report.HasConflicts)
                    {
                        return (true, "No active external DPI tools detected.");
                    }

                    var state = new PausedExternalDpiState { PausedAtUtc = DateTime.UtcNow };
                    var stoppedNames = new List<string>();

                    // 1. Stop external DPI services cleanly (NEVER delete them!)
                    foreach (var svc in report.Items.Where(i => i.Kind == "Service"))
                    {
                        LogService.Info($"[ExternalDPI] Temporarily stopping service '{svc.Name}' (preserving installation)...");
                        ServiceControlHelper.StopService(svc.Name, 8000);
                        state.PausedServices.Add(svc.Name);
                        stoppedNames.Add(svc.Name);
                    }

                    // 2. Terminate standalone external DPI processes (non-service zapret/winws/goodbyedpi scripts)
                    foreach (var procItem in report.Items.Where(i => i.Kind == "Process" && i.Pid.HasValue))
                    {
                        try
                        {
                            using var p = Process.GetProcessById(procItem.Pid!.Value);
                            if (!p.HasExited)
                            {
                                string exePath = procItem.ExecutablePath;
                                if (string.IsNullOrWhiteSpace(exePath))
                                {
                                    try { exePath = p.MainModule?.FileName ?? string.Empty; } catch { }
                                }

                                LogService.Info($"[ExternalDPI] Temporarily stopping external process {procItem.Name} (PID {procItem.Pid})...");
                                p.Kill(entireProcessTree: true);
                                p.WaitForExit(3000);

                                if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                                {
                                    state.StoppedExecutables.Add(new PausedProcessRecord
                                    {
                                        Name = procItem.Name,
                                        ExecutablePath = exePath,
                                        WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty
                                    });
                                }
                                stoppedNames.Add(procItem.Name);
                            }
                        }
                        catch (Exception ex)
                        {
                            LogService.Warn($"[ExternalDPI] Could not stop {procItem.Name}: {ex.Message}");
                        }
                    }

                    // 3. Stop orphaned foreign WinDivert drivers if our own WinWS isn't running
                    if (!IsOwnWinWsServiceActive())
                    {
                        foreach (var drv in report.Items.Where(i => i.Kind == "Driver"))
                        {
                            ServiceControlHelper.StopService(drv.Name, 5000);
                        }
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(PausedStateFilePath)!);
                    File.WriteAllText(
                        PausedStateFilePath,
                        JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }),
                        Utf8NoBom);

                    var msg = stoppedNames.Count > 0
                        ? $"Temporarily paused external DPI ({string.Join(", ", stoppedNames.Distinct(StringComparer.OrdinalIgnoreCase))}). Your installation was NOT deleted — click Resume External DPI anytime to restore it."
                        : "Cleared active external WinDivert handles cleanly.";
                    LogService.Info($"[ExternalDPI] {msg}");
                    return (true, msg);
                }
                catch (Exception ex)
                {
                    LogService.Warn($"[ExternalDPI] Pause error: {ex.Message}");
                    return (false, $"Could not pause external DPI: {ex.Message}");
                }
            });
        }

        public static async Task<(bool Success, string Message)> ResumePausedExternalDpiAsync()
        {
            return await Task.Run(() =>
            {
                try
                {
                    if (!File.Exists(PausedStateFilePath))
                    {
                        return (false, "No previously paused external DPI state found.");
                    }

                    var json = File.ReadAllText(PausedStateFilePath, Utf8NoBom);
                    var state = JsonSerializer.Deserialize<PausedExternalDpiState>(json);
                    var resumed = new List<string>();

                    if (state != null)
                    {
                        foreach (var svc in state.PausedServices.Distinct(StringComparer.OrdinalIgnoreCase))
                        {
                            var res = CommandRunner.RunArgs("sc.exe", new[] { "start", svc }, 12000);
                            if (res.ExitCode == 0 || res.CombinedOutput.Contains("1056"))
                            {
                                resumed.Add(svc);
                            }
                        }
                    }

                    try { File.Delete(PausedStateFilePath); } catch { }

                    var note = resumed.Count > 0
                        ? $"Resumed external DPI service(s): {string.Join(", ", resumed)}."
                        : "Cleared paused external DPI state. If you ran zapret via a .bat/.cmd script, you can launch that script again now.";
                    LogService.Info($"[ExternalDPI] {note}");
                    return (true, note);
                }
                catch (Exception ex)
                {
                    return (false, $"Could not resume external DPI: {ex.Message}");
                }
            });
        }

        private static bool IsOwnWinWsServiceActive()
        {
            try
            {
                if (ServiceControlHelper.QueryServiceState(RyanDpiEngineService.EngineServiceName) != ComponentState.Running)
                    return false;
                var qc = CommandRunner.RunArgs("sc.exe", new[] { "qc", RyanDpiEngineService.EngineServiceName }, 5000);
                return qc.StdOut.Contains("--service-winws", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static List<RunningProcessSnapshot> SnapshotExternalProcesses()
        {
            var list = new List<RunningProcessSnapshot>();
            foreach (var name in ExternalDpiProcessNames)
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

        private static List<ServiceSnapshot> SnapshotExternalServices()
        {
            var list = new List<ServiceSnapshot>();
            var checkedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var name in KnownExternalServiceNames.Concat(WinDivertDriverNames))
            {
                checkedNames.Add(name);
                var st = ServiceControlHelper.QueryServiceState(name);
                if (st != ComponentState.NotInstalled)
                {
                    list.Add(new ServiceSnapshot { ServiceName = name, State = st });
                }
            }

            // Also scan SCM dynamically for any custom zapret* service name (e.g. zapret-discord-youtube)
            try
            {
                var ps = CommandRunner.RunPowerShell(
                    "Get-Service -Name 'zapret*','*winws*','*goodbyedpi*' -ErrorAction SilentlyContinue | Where-Object { $_.Status -eq 'Running' } | ForEach-Object { $_.Name }",
                    6000);
                foreach (var line in ps.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var svcName = line.Trim();
                    if (!string.IsNullOrWhiteSpace(svcName) && checkedNames.Add(svcName))
                    {
                        list.Add(new ServiceSnapshot { ServiceName = svcName, State = ComponentState.Running });
                    }
                }
            }
            catch { }

            return list;
        }

        private static string NormalizeDir(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            return path.Trim().Replace('/', '\\');
        }
    }
}
