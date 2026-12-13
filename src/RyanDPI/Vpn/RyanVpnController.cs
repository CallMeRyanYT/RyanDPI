using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RyanDPI.Models;
using RyanDPI.Services;

namespace RyanDPI.Vpn
{
    /// <summary>
    /// Orchestrates RyanVPN on Windows using sing-box:
    /// - Mode A (Full Tunnel + Kill Switch + IPv6 Leak Protection + optional VM LAN Proxy Share)
    /// - Mode B (Per-App Split Tunnel via process_name/process_path + Discord/Phoenix preset)
    /// - Mode C (Userspace Smart Firefox Bridge on 127.0.0.1:25344 — VM Proxy <-> Local WG <-> Fail-Closed)
    /// - Single-Session Standby Failover & Auto-Failback + Seamless urltest
    /// - Live Clash API telemetry (paused when window minimized) + Server Health + Live Leak Checker
    /// </summary>
    public sealed class RyanVpnController : IDisposable
    {
        public const string VpnServiceName = "RyanPrivacyVpn";
        private const int TunClashApiPort = 19090;
        private const int BridgeClashApiPort = 19091;
        private const string KillSwitchRulePrefix = "RyanPrivacy VPN KillSwitch";
        private const string LanShareRuleName = "RyanPrivacy VM LAN Proxy Share";
        private const string SingBoxAllowRuleName = "RyanPrivacy sing-box Engine";

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public VpnProfileStore Store { get; }

        private readonly object _procLock = new();
        private Process? _tunProcess;
        private Process? _bridgeProcess;
        private string _tunApiSecret = string.Empty;
        private string _bridgeApiSecret = string.Empty;

        private CancellationTokenSource? _tunMonitorCts;
        private CancellationTokenSource? _bridgeMonitorCts;
        private CancellationTokenSource? _telemetryCts;

        private readonly StandbyFailoverStateMachine _tunFailover = new();
        private readonly StandbyFailoverStateMachine _bridgeFailover = new();
        private readonly SmartBridgeStateMachine _bridgeState = new();

        private VpnProfileRecord? _activeTunPrimary;
        private VpnProfileRecord? _activeTunCurrentNode;
        private ParsedWireGuardConfig? _activeTunCurrentCfg;
        private VpnProfileRecord? _activeBridgePrimary;
        private VpnProfileRecord? _activeBridgeCurrentNode;
        private ParsedWireGuardConfig? _activeBridgeCurrentCfg;

        private DateTime? _connectedSinceUtc;
        private DateTime? _lastSwitchAtUtc;
        private string _lastSwitchReason = string.Empty;
        private bool _lastVmProxyOnline;
        private long _prevRxBytes;
        private long _prevTxBytes;
        private DateTime _prevSampleUtc = DateTime.UtcNow;

        public volatile bool UiVisible = true;
        public bool IsLocalTunProcessAlive => IsProcessAlive(_tunProcess);
        public bool IsVpnServiceRunning => !_isServiceHost && ServiceControlHelper.QueryServiceState(VpnServiceName) == ComponentState.Running;
        public bool IsTunRunning => IsLocalTunProcessAlive || IsVpnServiceRunning;
        public bool IsSmartBridgeRunning => IsProcessAlive(_bridgeProcess) || _bridgeMonitorCts != null;

        public event Action<VpnTelemetrySnapshot>? TelemetryUpdated;
        public event Action<string>? StatusChanged;

        public string RuntimeDir => Path.Combine(Store.DataDirectory, "runtime");
        public string ServiceStatePath => Path.Combine(RuntimeDir, "vpn-service-state.json");

        private readonly bool _bridgeOnlyNoFirewall;
        private readonly bool _isServiceHost;

        public RyanVpnController(VpnProfileStore? store = null, bool bridgeOnlyNoFirewall = false, bool isServiceHost = false)
        {
            Store = store ?? new VpnProfileStore();
            _bridgeOnlyNoFirewall = bridgeOnlyNoFirewall;
            _isServiceHost = isServiceHost;
            Directory.CreateDirectory(RuntimeDir);
            if (!_bridgeOnlyNoFirewall && (_isServiceHost || !IsVpnServiceRunning))
            {
                RecoverFromPriorCrash();
            }
            if (!_isServiceHost && IsVpnServiceRunning)
            {
                EnsureTelemetryLoopRunning();
            }
        }

        public static string ResolveSingBoxExePath()
        {
            var bundled = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "res", "singbox", "sing-box.exe");
            if (File.Exists(bundled)) return bundled;
            var installed = Path.Combine(RyanDpiEngineService.InstallRootDir, "res", "singbox", "sing-box.exe");
            if (File.Exists(installed)) return installed;
            return bundled;
        }

        public static string DetectPrimaryLanIpv4()
        {
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                    var desc = ni.Description ?? string.Empty;
                    if (desc.Contains("TAP", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("TUN", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("RyanPrivacy", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var props = ni.GetIPProperties();
                    if (props.GatewayAddresses.Count == 0) continue;
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(ua.Address) &&
                            !ua.Address.ToString().StartsWith("169.254."))
                        {
                            return ua.Address.ToString();
                        }
                    }
                }
            }
            catch { }
            return "127.0.0.1";
        }

        /// <summary>
        /// Cleans up any leftover kill-switch firewall rules or orphaned RyanPrivacy sing-box processes from an abrupt crash.
        /// </summary>
        public void RecoverFromPriorCrash()
        {
            RemoveKillSwitchRules();
            RemoveLanShareFirewallRule();
            try
            {
                var pidFile = Path.Combine(RuntimeDir, "active_pids.txt");
                if (File.Exists(pidFile))
                {
                    foreach (var line in File.ReadAllLines(pidFile))
                    {
                        if (int.TryParse(line.Trim(), out int pid))
                        {
                            try
                            {
                                using var p = Process.GetProcessById(pid);
                                if (p.ProcessName.Equals("sing-box", StringComparison.OrdinalIgnoreCase))
                                {
                                    p.Kill(entireProcessTree: true);
                                    p.WaitForExit(1500);
                                }
                            }
                            catch { }
                        }
                    }
                    try { File.Delete(pidFile); } catch { }
                }
            }
            catch { }
        }

        // ==================== MODE A & B: FULL TUNNEL / SPLIT TUNNEL (TUN) ====================

        public async Task<(bool Success, string Message)> StartTunAsync(
            string profileId,
            Func<Task>? stopHostRyanDpiIfActive = null)
        {
            var sbExe = ResolveSingBoxExePath();
            if (!File.Exists(sbExe))
            {
                return (false, "sing-box.exe not found in res\\singbox\\. Run setup_deps.ps1 to download the verified official release.");
            }

            var primary = Store.FindById(profileId);
            if (primary == null)
            {
                return (false, "Select or import a WireGuard .conf profile first.");
            }

            if (!Store.TryLoadParsedConfig(primary, out var primaryCfg, out var parseErr) || primaryCfg == null)
            {
                return (false, $"Could not parse {primary.FileName}: {parseErr}");
            }

            if (stopHostRyanDpiIfActive != null)
            {
                await stopHostRyanDpiIfActive();
            }

            Store.Settings.SelectedProfileId = primary.Id;
            Store.Settings.VpnEnabled = true;
            Store.Save();

            // 24/7 Always-On Windows Service mode (survives GUI close, VM lock, sleep/wake & reboot!)
            if (!_isServiceHost && Store.Settings.AlwaysOn24x7)
            {
                var svcRes = await InstallAndStartVpnServiceAsync(primary);
                if (svcRes.Success)
                {
                    EnsureTelemetryLoopRunning();
                    StatusChanged?.Invoke(svcRes.Message);
                    PublishTelemetrySnapshot(0, 0, 0, 0, 0);
                    return svcRes;
                }
                LogService.Warn($"24/7 Windows Service launch fallback ({svcRes.Message}) — falling back to in-process TUN...");
            }

            return await StartTunInProcessAsync(profileId, stopHostRyanDpiIfActive: null);
        }

        private async Task<(bool Success, string Message)> InstallAndStartVpnServiceAsync(VpnProfileRecord primary)
        {
            return await Task.Run(async () =>
            {
                try
                {
                    // Stop any local in-process TUN first so TUN interface & port 19090 are free
                    StopProcessSafe(ref _tunProcess);

                    var hostExe = Environment.ProcessPath;
                    if (string.IsNullOrWhiteSpace(hostExe) || !File.Exists(hostExe))
                    {
                        hostExe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RyanPrivacy.exe");
                    }
                    if (!File.Exists(hostExe))
                    {
                        return (false, "RyanPrivacy.exe path not found for 24/7 service.");
                    }

                    // Stop existing service cleanly if running so fresh settings/profile apply immediately
                    ServiceControlHelper.StopService(VpnServiceName, 8000);
                    TryDeleteServiceStateFile();

                    var cleanDataDir = Store.DataDirectory.TrimEnd('\\');
                    var binPath = $"\\\"{hostExe}\\\" --service-vpn \\\"{cleanDataDir}\\\"";

                    var state = ServiceControlHelper.QueryServiceState(VpnServiceName);
                    if (state == ComponentState.NotInstalled)
                    {
                        var create = CommandRunner.Run("sc.exe",
                            $"create {VpnServiceName} binPath= \"{binPath}\" start= auto DisplayName= \"RyanPrivacy 24/7 VPN Service\"",
                            12000);
                        if (create.ExitCode != 0)
                        {
                            return (false, $"sc create failed ({create.ExitCode}): {create.CombinedOutput.Trim()}");
                        }
                    }
                    else
                    {
                        CommandRunner.Run("sc.exe", $"config {VpnServiceName} binPath= \"{binPath}\" start= auto", 10000);
                    }

                    CommandRunner.Run("sc.exe",
                        $"failure {VpnServiceName} reset= 86400 actions= restart/3000/restart/5000/restart/10000", 10000);
                    CommandRunner.Run("sc.exe",
                        $"description {VpnServiceName} \"Keeps RyanVPN connected 24/7 with automatic crash recovery, sleep/wake rebind, and failover.\"",
                        10000);

                    var startRes = CommandRunner.Run("sc.exe", $"start {VpnServiceName}", 15000);
                    if (startRes.ExitCode != 0 && !startRes.CombinedOutput.Contains("1056"))
                    {
                        return (false, $"sc start failed ({startRes.ExitCode}): {startRes.CombinedOutput.Trim()}");
                    }

                    // Wait up to 12s for the 24/7 service to bring up sing-box & Clash API
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 12000)
                    {
                        if (await ProbeTcpConnectAsync("127.0.0.1", TunClashApiPort, 300, CancellationToken.None))
                        {
                            var modeDesc = Store.Settings.Mode == VpnTunnelMode.SplitTunnel
                                ? $"Split Tunnel ({Store.Settings.SplitTunnelApps.Count} apps)"
                                : "Full Tunnel";
                            var lanInfo = Store.Settings.AllowLanClients
                                ? $" | LAN Proxy: {DetectPrimaryLanIpv4()}:{Store.Settings.LanProxyPort}"
                                : "";
                            var msg = $"RyanVPN 24/7 Active ({modeDesc}): {primary.FlagEmoji} {primary.DisplayName}{lanInfo}";
                            LogService.Info(msg);
                            return (true, msg);
                        }
                        await Task.Delay(300);
                    }

                    return (false, "RyanPrivacyVpn service started but TUN engine did not become ready within 12s.");
                }
                catch (Exception ex)
                {
                    return (false, ex.Message);
                }
            });
        }

        public async Task<(bool Success, string Message)> StartTunInProcessAsync(
            string profileId,
            Func<Task>? stopHostRyanDpiIfActive = null)
        {
            var sbExe = ResolveSingBoxExePath();
            if (!File.Exists(sbExe))
            {
                return (false, "sing-box.exe not found in res\\singbox\\. Run setup_deps.ps1 to download the verified official release.");
            }

            var primary = Store.FindById(profileId);
            if (primary == null)
            {
                return (false, "Select or import a WireGuard .conf profile first.");
            }

            if (!Store.TryLoadParsedConfig(primary, out var primaryCfg, out var parseErr) || primaryCfg == null)
            {
                return (false, $"Could not parse {primary.FileName}: {parseErr}");
            }

            // Phase 3 Mutual Exclusion Guard: NEVER run TUN RyanVPN simultaneously with RyanDPI on the same OS!
            if (stopHostRyanDpiIfActive != null)
            {
                await stopHostRyanDpiIfActive();
            }

            await StopLocalTunOnlyAsync();

            Store.Settings.SelectedProfileId = primary.Id;
            Store.Save();

            _activeTunPrimary = primary;
            _activeTunCurrentNode = primary;
            _activeTunCurrentCfg = primaryCfg;
            _tunFailover.LatencyThresholdMs = Math.Clamp(primary.StandbyLatencyThresholdMs, 80, 2000);
            _tunFailover.FailedProbesThreshold = Math.Clamp(primary.StandbyFailedProbesThreshold, 1, 10);
            _tunFailover.FailbackCooldown = TimeSpan.FromMinutes(Math.Clamp(primary.FailbackCooldownMinutes, 1, 60));
            _tunFailover.FailbackHysteresisMs = Math.Clamp(primary.FailbackHysteresisMs, 10, 300);
            _tunFailover.ResetToPrimary("Connected to Primary");
            _lastSwitchReason = "Connected to Primary";
            _lastSwitchAtUtc = DateTime.UtcNow;

            var ok = await LaunchTunProcessAsync(primary, primary, primaryCfg);
            if (!ok.Success)
            {
                _activeTunPrimary = null;
                _activeTunCurrentNode = null;
                _activeTunCurrentCfg = null;
                return ok;
            }

            _connectedSinceUtc = DateTime.UtcNow;
            _prevRxBytes = 0;
            _prevTxBytes = 0;
            _prevSampleUtc = DateTime.UtcNow;

            WriteServiceStateFile();
            StartTunStandbyMonitorLoop();
            if (!_isServiceHost) EnsureTelemetryLoopRunning();

            var modeDesc = Store.Settings.Mode == VpnTunnelMode.SplitTunnel
                ? $"Per-App Split Tunnel ({Store.Settings.SplitTunnelApps.Count} app rules)"
                : "Full Tunnel";
            var lanInfo = Store.Settings.AllowLanClients
                ? $" | LAN Proxy: {DetectPrimaryLanIpv4()}:{Store.Settings.LanProxyPort}"
                : "";
            var msg = $"RyanVPN connected ({modeDesc}): {primary.FlagEmoji} {primary.DisplayName}{lanInfo}";
            LogService.Info(msg);
            StatusChanged?.Invoke(msg);
            PublishTelemetrySnapshot(0, 0, 0, 0, 0);
            return (true, msg);
        }

        public async Task<bool> CheckActiveTunHealthAsync(CancellationToken ct)
        {
            if (!IsLocalTunProcessAlive) return false;
            var (reachable, _) = await ProbeActiveTunnelViaClashOrHttpAsync(TunClashApiPort, _tunApiSecret, ct);
            return reachable;
        }

        public async Task RestartActiveTunForRecoveryAsync(string reason)
        {
            if (_activeTunPrimary == null || _activeTunCurrentNode == null || _activeTunCurrentCfg == null)
            {
                StopProcessSafe(ref _tunProcess);
                return;
            }
            _lastSwitchReason = reason;
            _lastSwitchAtUtc = DateTime.UtcNow;
            var res = await LaunchTunProcessAsync(_activeTunPrimary, _activeTunCurrentNode, _activeTunCurrentCfg);
            if (res.Success)
            {
                WriteServiceStateFile();
                LogService.Info($"[RyanVPN-24x7] Recovery succeeded ({reason}).");
            }
            else
            {
                LogService.Warn($"[RyanVPN-24x7] Recovery attempt failed ({reason}): {res.Message}");
            }
        }

        private async Task<(bool Success, string Message)> LaunchTunProcessAsync(
            VpnProfileRecord primary,
            VpnProfileRecord activeNode,
            ParsedWireGuardConfig activeCfg)
        {
            var sbExe = ResolveSingBoxExePath();
            _tunApiSecret = GenerateRandomSecret();

            // Build urltest group ONLY if SeamlessUrlTest is enabled and backups exist
            List<(string Tag, ParsedWireGuardConfig Config)>? urlNodes = null;
            if (primary.FailoverStrategy == FailoverStrategy.SeamlessUrlTest && primary.BackupProfileIds.Count > 0)
            {
                urlNodes = new List<(string, ParsedWireGuardConfig)> { ("wg-primary", activeCfg) };
                int idx = 1;
                foreach (var bakId in primary.BackupProfileIds)
                {
                    var bak = Store.FindById(bakId);
                    if (bak != null && Store.TryLoadParsedConfig(bak, out var bakCfg, out _) && bakCfg != null)
                    {
                        urlNodes.Add(($"wg-backup-{idx++}", bakCfg));
                    }
                }
            }

            var json = SingBoxConfigBuilder.BuildTunConfigJson(
                Store.Settings,
                primary,
                activeCfg,
                urlNodes,
                TunClashApiPort,
                _tunApiSecret);

            Directory.CreateDirectory(RuntimeDir);
            var cfgPath = Path.Combine(RuntimeDir, "singbox-tun.json");
            File.WriteAllText(cfgPath, json, Utf8NoBom);

            // Validate config via `sing-box check` before starting
            var check = CommandRunner.Run(sbExe, $"check -c \"{cfgPath}\"", 8000, RuntimeDir);
            if (check.ExitCode != 0)
            {
                var err = string.IsNullOrWhiteSpace(check.CombinedOutput) ? $"exit {check.ExitCode}" : check.CombinedOutput.Trim();
                LogService.Error($"sing-box TUN config check failed: {err}");
                return (false, $"Invalid sing-box TUN configuration: {err}");
            }

            if (!_bridgeOnlyNoFirewall)
            {
                EnsureSingBoxFirewallAllowed(sbExe);
            }

            // Configure LAN Proxy Share firewall rule (strictly RFC1918 or explicit host LAN IP)
            RemoveLanShareFirewallRule();
            if (Store.Settings.AllowLanClients)
            {
                ApplyLanShareFirewallRule(Store.Settings.LanProxyPort, Store.Settings.LanAllowedClientIp);
            }

            // Configure optional Kill Switch (Full Tunnel only)
            RemoveKillSwitchRules();
            if (Store.Settings.KillSwitchEnabled && Store.Settings.Mode == VpnTunnelMode.FullTunnel)
            {
                var allowedEps = new List<(string Host, int Port)> { (activeCfg.EndpointHost, activeCfg.EndpointPort) };
                foreach (var bakId in primary.BackupProfileIds)
                {
                    var bak = Store.FindById(bakId);
                    if (bak != null && Store.TryLoadParsedConfig(bak, out var bakCfg, out _) && bakCfg != null)
                        allowedEps.Add((bakCfg.EndpointHost, bakCfg.EndpointPort));
                }
                ApplyKillSwitchRules(sbExe, allowedEps);
            }

            StopProcessSafe(ref _tunProcess);

            var proc = StartSingBoxProcess(sbExe, cfgPath, "RyanVPN-TUN");
            if (proc == null)
            {
                RemoveKillSwitchRules();
                return (false, "Failed to launch sing-box.exe process.");
            }

            lock (_procLock)
            {
                _tunProcess = proc;
                RecordActivePidsLocked();
            }

            // Wait up to 6s for Clash API controller to become responsive
            var apiUp = await WaitForTcpPortAsync("127.0.0.1", TunClashApiPort, 6000);
            if (!apiUp || !IsProcessAlive(proc))
            {
                StopProcessSafe(ref _tunProcess);
                RemoveKillSwitchRules();
                return (false, "sing-box TUN engine exited during startup (ensure RyanPrivacy is running as Administrator for TUN mode).");
            }

            return (true, $"Connected to {activeNode.DisplayName}");
        }

        private async Task StopLocalTunOnlyAsync()
        {
            await Task.Run(() =>
            {
                try { _tunMonitorCts?.Cancel(); _tunMonitorCts?.Dispose(); } catch { }
                _tunMonitorCts = null;

                StopProcessSafe(ref _tunProcess);
                RemoveKillSwitchRules();
                RemoveLanShareFirewallRule();
                TryDeleteServiceStateFile();

                _activeTunPrimary = null;
                _activeTunCurrentNode = null;
                _activeTunCurrentCfg = null;
                if (!IsSmartBridgeRunning) _connectedSinceUtc = null;
            });
        }

        public async Task StopTunAsync()
        {
            if (!_isServiceHost)
            {
                Store.Settings.VpnEnabled = false;
                Store.Save();
            }

            await Task.Run(() =>
            {
                if (!_isServiceHost)
                {
                    ServiceControlHelper.StopAndDeleteService(VpnServiceName, 8000);
                }

                try { _tunMonitorCts?.Cancel(); _tunMonitorCts?.Dispose(); } catch { }
                _tunMonitorCts = null;

                StopProcessSafe(ref _tunProcess);
                RemoveKillSwitchRules();
                RemoveLanShareFirewallRule();
                TryDeleteServiceStateFile();

                _activeTunPrimary = null;
                _activeTunCurrentNode = null;
                _activeTunCurrentCfg = null;
                if (!IsSmartBridgeRunning) _connectedSinceUtc = null;
            });

            StatusChanged?.Invoke("RyanVPN disconnected (24/7 service stopped).");
            PublishTelemetrySnapshot(0, 0, 0, 0, 0);
        }

        public async Task<(bool Success, string Message)> ManualForceSwitchNodeAsync(bool returnToPrimary)
        {
            if (!IsTunRunning || _activeTunPrimary == null)
                return (false, "RyanVPN TUN is not currently running.");

            if (returnToPrimary)
            {
                if (!Store.TryLoadParsedConfig(_activeTunPrimary, out var pCfg, out var err) || pCfg == null)
                    return (false, $"Cannot load primary config: {err}");

                _activeTunCurrentNode = _activeTunPrimary;
                _activeTunCurrentCfg = pCfg;
                _tunFailover.ResetToPrimary("Manual return to Primary");
                _lastSwitchReason = "Manual return to Primary";
                _lastSwitchAtUtc = DateTime.UtcNow;

                var res = await LaunchTunProcessAsync(_activeTunPrimary, _activeTunPrimary, pCfg);
                if (res.Success) LogService.Info($"RyanVPN manually returned to Primary ({_activeTunPrimary.DisplayName}).");
                PublishTelemetrySnapshot(0, 0, 0, 0, 0);
                return res;
            }

            if (_activeTunPrimary.BackupProfileIds.Count == 0)
                return (false, "No backup sub-config attached to this profile.");

            int nextIdx = _tunFailover.IsOnBackup
                ? (_tunFailover.ActiveBackupIndex + 1) % _activeTunPrimary.BackupProfileIds.Count
                : 0;

            var bak = Store.FindById(_activeTunPrimary.BackupProfileIds[nextIdx]);
            if (bak == null)
                return (false, $"Backup #{nextIdx + 1} profile was not found.");
            if (!Store.TryLoadParsedConfig(bak, out var bCfg, out var bErr) || bCfg == null)
                return (false, $"Cannot load Backup #{nextIdx + 1}: {bErr}");

            _activeTunCurrentNode = bak;
            _activeTunCurrentCfg = bCfg;
            _tunFailover.MarkManualBackupSwitch(nextIdx, DateTime.UtcNow, $"Manual switch to Backup #{nextIdx + 1} ({bak.DisplayName})");
            _lastSwitchReason = _tunFailover.LastSwitchReason;
            _lastSwitchAtUtc = DateTime.UtcNow;

            var swRes = await LaunchTunProcessAsync(_activeTunPrimary, bak, bCfg);
            if (swRes.Success) LogService.Info($"RyanVPN switched to Backup #{nextIdx + 1}: {bak.DisplayName}");
            PublishTelemetrySnapshot(0, 0, 0, 0, 0);
            return swRes;
        }

        private void StartTunStandbyMonitorLoop()
        {
            try { _tunMonitorCts?.Cancel(); _tunMonitorCts?.Dispose(); } catch { }
            _tunMonitorCts = new CancellationTokenSource();
            var ct = _tunMonitorCts.Token;

            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested && IsTunRunning)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(15), ct);
                        if (!IsTunRunning || _activeTunPrimary == null) break;
                        if (_activeTunPrimary.FailoverStrategy != FailoverStrategy.SingleSessionStandby) continue;
                        if (_activeTunPrimary.BackupProfileIds.Count == 0) continue;

                        // Probe active tunnel reachability & latency via Clash API delay test (or HTTPS 204)
                        var (reachable, latencyMs) = await ProbeActiveTunnelViaClashOrHttpAsync(TunClashApiPort, _tunApiSecret, ct);

                        var decision = _tunFailover.EvaluateActiveProbe(
                            reachable, latencyMs, _activeTunPrimary.BackupProfileIds.Count, DateTime.UtcNow);

                        if (decision.Action == FailoverAction.SwitchToBackup &&
                            decision.TargetBackupIndex >= 0 &&
                            decision.TargetBackupIndex < _activeTunPrimary.BackupProfileIds.Count)
                        {
                            var bak = Store.FindById(_activeTunPrimary.BackupProfileIds[decision.TargetBackupIndex]);
                            if (bak != null && Store.TryLoadParsedConfig(bak, out var bCfg, out _) && bCfg != null)
                            {
                                LogService.Warn($"[Failover] {decision.Reason} -> Switching cleanly to Backup #{decision.TargetBackupIndex + 1} ({bak.DisplayName})...");
                                _activeTunCurrentNode = bak;
                                _activeTunCurrentCfg = bCfg;
                                _lastSwitchReason = decision.Reason;
                                _lastSwitchAtUtc = DateTime.UtcNow;
                                await LaunchTunProcessAsync(_activeTunPrimary, bak, bCfg);
                                WriteServiceStateFile();
                                StatusChanged?.Invoke($"Switched to Backup #{decision.TargetBackupIndex + 1}: {bak.DisplayName}");
                            }
                            continue;
                        }

                        // Auto-failback check after cooldown (default 12 min so 10-min Proton WG session expires cleanly!)
                        if (_tunFailover.IsFailbackProbeDue(DateTime.UtcNow) &&
                            Store.TryLoadParsedConfig(_activeTunPrimary, out var pCfg, out _) && pCfg != null)
                        {
                            var (pReachable, pPing) = await ProbeEndpointPingAsync(pCfg.EndpointHost, ct);
                            var fbDecision = _tunFailover.EvaluatePrimaryFailbackProbe(pReachable, pPing, latencyMs, DateTime.UtcNow);
                            if (fbDecision.Action == FailoverAction.FailbackToPrimary)
                            {
                                LogService.Info($"[Auto-Failback] {fbDecision.Reason}");
                                _activeTunCurrentNode = _activeTunPrimary;
                                _activeTunCurrentCfg = pCfg;
                                _lastSwitchReason = fbDecision.Reason;
                                _lastSwitchAtUtc = DateTime.UtcNow;
                                await LaunchTunProcessAsync(_activeTunPrimary, _activeTunPrimary, pCfg);
                                WriteServiceStateFile();
                                StatusChanged?.Invoke($"Auto-failed back to Primary: {_activeTunPrimary.DisplayName}");
                            }
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        LogService.Warn($"Standby failover monitor warning: {ex.Message}");
                    }
                }
            }, ct);
        }

        // ==================== MODE C: SMART FIREFOX BRIDGE (127.0.0.1:25344, NO TUN) ====================

        public async Task<(bool Success, string Message)> StartSmartFirefoxBridgeAsync(RyanDpiSettings dpiSettings)
        {
            var sbExe = ResolveSingBoxExePath();
            if (!File.Exists(sbExe))
            {
                return (false, "sing-box.exe not found in res\\singbox\\. Run setup_deps.ps1 first.");
            }

            // Phase 3 Harmony Safety Guard: Smart Firefox Bridge coexists with Host RyanDPI when Harmony Mode is ON
            if (!dpiSettings.VmVpnHarmonyMode)
            {
                LogService.Info("Auto-enabling VM / VPN Harmony Mode so Smart Firefox Bridge coexists cleanly with Host RyanDPI.");
                dpiSettings.VmVpnHarmonyMode = true;
                dpiSettings.Save();
            }

            await StopSmartFirefoxBridgeAsync();

            Store.Settings.SmartBridgeEnabled = true;
            Store.Save();

            _bridgeState.Reset();
            _bridgeMonitorCts = new CancellationTokenSource();
            var ct = _bridgeMonitorCts.Token;

            if (!_bridgeOnlyNoFirewall)
            {
                EnsureSingBoxFirewallAllowed(sbExe);
            }

            // Immediate initial route selection
            await EvaluateAndApplySmartBridgeRouteAsync(ct);

            if (_connectedSinceUtc == null) _connectedSinceUtc = DateTime.UtcNow;

            // Continuous lightweight 4-second VM proxy health monitor
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(4), ct);
                        await EvaluateAndApplySmartBridgeRouteAsync(ct);
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        LogService.Warn($"Smart Firefox Bridge health check error: {ex.Message}");
                    }
                }
            }, ct);

            EnsureTelemetryLoopRunning();
            int port = Store.Settings.SmartBridgePort is > 1024 and <= 65535 ? Store.Settings.SmartBridgePort : 25344;
            var msg = $"Smart Firefox Bridge active on 127.0.0.1:{port} ({DescribeBridgeRoute(_bridgeState.CurrentRoute)}).";
            LogService.Info(msg);
            StatusChanged?.Invoke(msg);
            PublishTelemetrySnapshot(0, 0, 0, 0, 0);
            return (true, msg);
        }

        private async Task EvaluateAndApplySmartBridgeRouteAsync(CancellationToken ct)
        {
            int localPort = Store.Settings.SmartBridgePort is > 1024 and <= 65535 ? Store.Settings.SmartBridgePort : 25344;
            bool vmConfigured = WireGuardConfigParser.TryParseEndpointHostPort(
                Store.Settings.SmartBridgeVmProxyEndpoint, out var vmHost, out var vmPort);

            bool vmOnline = false;
            if (vmConfigured)
            {
                vmOnline = await ProbeTcpConnectAsync(vmHost, vmPort, 1200, ct);
            }
            _lastVmProxyOnline = vmOnline;

            // Resolve local fallback profile (with backup failover support)
            var fallbackPrimary = Store.FindById(Store.Settings.SmartBridgeFallbackProfileId)
                                  ?? Store.FindById(Store.Settings.SelectedProfileId);
            ParsedWireGuardConfig? fallbackCfg = null;
            VpnProfileRecord? fallbackActiveNode = fallbackPrimary;
            bool fallbackReady = false;
            if (fallbackPrimary != null && Store.TryLoadParsedConfig(fallbackPrimary, out var parsedPrimary, out _) && parsedPrimary != null)
            {
                fallbackCfg = parsedPrimary;
                fallbackReady = true;
                if (_bridgeFailover.IsOnBackup &&
                    _bridgeFailover.ActiveBackupIndex >= 0 &&
                    _bridgeFailover.ActiveBackupIndex < fallbackPrimary.BackupProfileIds.Count)
                {
                    var bak = Store.FindById(fallbackPrimary.BackupProfileIds[_bridgeFailover.ActiveBackupIndex]);
                    if (bak != null && Store.TryLoadParsedConfig(bak, out var bakCfg, out _) && bakCfg != null)
                    {
                        fallbackActiveNode = bak;
                        fallbackCfg = bakCfg;
                    }
                }
            }

            var prevRoute = _bridgeState.CurrentRoute;
            var nextRoute = _bridgeState.Evaluate(
                vmProxyConfigured: vmConfigured,
                vmProxyReachable: vmOnline,
                localFallbackConfigured: fallbackReady,
                localFallbackHealthy: fallbackReady,
                nowUtc: DateTime.UtcNow);

            if (nextRoute == prevRoute && IsProcessAlive(_bridgeProcess))
            {
                return;
            }

            var sbExe = ResolveSingBoxExePath();
            _bridgeApiSecret = GenerateRandomSecret();
            string configJson;

            switch (nextRoute)
            {
                case SmartBridgeRouteState.VmProxy:
                    _activeBridgePrimary = null;
                    _activeBridgeCurrentNode = null;
                    _activeBridgeCurrentCfg = null;
                    configJson = SingBoxConfigBuilder.BuildSmartBridgeVmProxyJson(
                        localPort, vmHost, vmPort, BridgeClashApiPort, _bridgeApiSecret);
                    _lastSwitchReason = prevRoute == SmartBridgeRouteState.LocalWireGuard
                        ? $"VM Proxy {vmHost}:{vmPort} came back online (local WG stopped cleanly)"
                        : $"Forwarding 127.0.0.1:{localPort} -> VM Proxy {vmHost}:{vmPort} (local WG idle)";
                    break;

                case SmartBridgeRouteState.LocalWireGuard when fallbackCfg != null:
                    _activeBridgePrimary = fallbackPrimary;
                    _activeBridgeCurrentNode = fallbackActiveNode;
                    _activeBridgeCurrentCfg = fallbackCfg;
                    configJson = SingBoxConfigBuilder.BuildSmartBridgeLocalWgJson(
                        localPort, fallbackCfg, Store.Settings.Mtu, BridgeClashApiPort, _bridgeApiSecret);
                    _lastSwitchReason = vmConfigured
                        ? $"VM Proxy offline -> Local Userspace WG ({fallbackActiveNode?.DisplayName})"
                        : $"Local Userspace WG ({fallbackActiveNode?.DisplayName})";
                    break;

                default:
                    _activeBridgePrimary = null;
                    _activeBridgeCurrentNode = null;
                    _activeBridgeCurrentCfg = null;
                    configJson = SingBoxConfigBuilder.BuildSmartBridgeFailClosedJson(
                        localPort, BridgeClashApiPort, _bridgeApiSecret);
                    _lastSwitchReason = "FAIL-CLOSED: VM Proxy & Local WG unavailable — blocking Firefox to prevent ISP IP leak!";
                    break;
            }

            _lastSwitchAtUtc = DateTime.UtcNow;
            var cfgPath = Path.Combine(RuntimeDir, "singbox-bridge.json");
            File.WriteAllText(cfgPath, configJson, Utf8NoBom);

            StopProcessSafe(ref _bridgeProcess);
            var proc = StartSingBoxProcess(sbExe, cfgPath, "RyanVPN-Bridge");
            lock (_procLock)
            {
                _bridgeProcess = proc;
                RecordActivePidsLocked();
            }

            LogService.Info($"[Smart Firefox Bridge] {_lastSwitchReason}");
            StatusChanged?.Invoke(_lastSwitchReason);
            PublishTelemetrySnapshot(0, 0, 0, 0, 0);
        }

        public async Task StopSmartFirefoxBridgeAsync()
        {
            await Task.Run(() =>
            {
                try { _bridgeMonitorCts?.Cancel(); _bridgeMonitorCts?.Dispose(); } catch { }
                _bridgeMonitorCts = null;

                StopProcessSafe(ref _bridgeProcess);
                _bridgeState.Reset();
                _activeBridgePrimary = null;
                _activeBridgeCurrentNode = null;
                _activeBridgeCurrentCfg = null;
                if (!IsTunRunning) _connectedSinceUtc = null;
            });

            Store.Settings.SmartBridgeEnabled = false;
            Store.Save();
            StatusChanged?.Invoke("Smart Firefox Bridge stopped.");
            PublishTelemetrySnapshot(0, 0, 0, 0, 0);
        }

        public void EmergencyStopAllSync()
        {
            try { _telemetryCts?.Cancel(); } catch { }
            try { _tunMonitorCts?.Cancel(); } catch { }
            try { _bridgeMonitorCts?.Cancel(); } catch { }

            // If RyanVPN is running as the 24/7 Windows Service, closing the GUI MUST leave it running untouched!
            bool keep24x7ServiceAlive = !_isServiceHost && IsVpnServiceRunning;

            if (!keep24x7ServiceAlive)
            {
                StopProcessSafe(ref _tunProcess);
            }
            StopProcessSafe(ref _bridgeProcess);

            if (!_bridgeOnlyNoFirewall && !keep24x7ServiceAlive)
            {
                RemoveKillSwitchRules();
                RemoveLanShareFirewallRule();
                TryDeleteServiceStateFile();
            }

            if (!keep24x7ServiceAlive)
            {
                try
                {
                    var pidFile = Path.Combine(RuntimeDir, "active_pids.txt");
                    if (File.Exists(pidFile)) File.Delete(pidFile);
                }
                catch { }
            }
        }

        private void WriteServiceStateFile()
        {
            if (!_isServiceHost) return;
            try
            {
                Directory.CreateDirectory(RuntimeDir);
                var role = _tunFailover.IsOnBackup
                    ? $"24/7 Backup #{_tunFailover.ActiveBackupIndex + 1}"
                    : (_activeTunPrimary?.FailoverStrategy == FailoverStrategy.SeamlessUrlTest ? "24/7 Auto" : "24/7 Always-On");
                var dto = new VpnServiceStateDto
                {
                    Running = IsLocalTunProcessAlive,
                    ServicePid = Environment.ProcessId,
                    SingBoxPid = _tunProcess != null && !_tunProcess.HasExited ? _tunProcess.Id : 0,
                    ApiPort = TunClashApiPort,
                    ApiSecret = _tunApiSecret,
                    ProfileId = _activeTunPrimary?.Id ?? Store.Settings.SelectedProfileId,
                    ActiveNodeRole = role,
                    ActiveNodeName = _activeTunCurrentNode != null
                        ? $"{_activeTunCurrentNode.FlagEmoji} {_activeTunCurrentNode.DisplayName}"
                        : "RyanVPN",
                    ActiveEndpoint = _activeTunCurrentCfg?.EndpointDisplay ?? string.Empty,
                    LanShareAddress = Store.Settings.AllowLanClients
                        ? $"{DetectPrimaryLanIpv4()}:{Store.Settings.LanProxyPort}"
                        : string.Empty,
                    Mode = Store.Settings.Mode,
                    ConnectedSinceUtc = _connectedSinceUtc,
                    LastSwitchReason = _lastSwitchReason,
                    LastSwitchAtUtc = _lastSwitchAtUtc,
                    UpdatedAtUtc = DateTime.UtcNow
                };
                File.WriteAllText(ServiceStatePath, JsonSerializer.Serialize(dto), Utf8NoBom);
            }
            catch { }
        }

        private VpnServiceStateDto? ReadServiceStateFile()
        {
            try
            {
                if (!File.Exists(ServiceStatePath)) return null;
                return JsonSerializer.Deserialize<VpnServiceStateDto>(File.ReadAllText(ServiceStatePath, Utf8NoBom));
            }
            catch
            {
                return null;
            }
        }

        private void TryDeleteServiceStateFile()
        {
            try { if (File.Exists(ServiceStatePath)) File.Delete(ServiceStatePath); } catch { }
        }

        // ==================== LIVE TELEMETRY (CLASH API, PAUSED WHEN MINIMIZED) ====================

        private void EnsureTelemetryLoopRunning()
        {
            if (_telemetryCts != null && !_telemetryCts.IsCancellationRequested) return;
            _telemetryCts = new CancellationTokenSource();
            var ct = _telemetryCts.Token;

            _ = Task.Run(async () =>
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        if (!IsTunRunning && !IsSmartBridgeRunning)
                        {
                            await Task.Delay(1000, ct);
                            continue;
                        }

                        // Pause UI telemetry polling when minimized/backgrounded to save CPU/battery!
                        if (!UiVisible)
                        {
                            await Task.Delay(1500, ct);
                            continue;
                        }

                        int apiPort = IsTunRunning ? TunClashApiPort : BridgeClashApiPort;
                        string secret = IsLocalTunProcessAlive
                            ? _tunApiSecret
                            : (IsVpnServiceRunning ? (ReadServiceStateFile()?.ApiSecret ?? _tunApiSecret) : _bridgeApiSecret);

                        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{apiPort}/connections");
                        if (!string.IsNullOrEmpty(secret))
                        {
                            req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {secret}");
                        }

                        using var resp = await http.SendAsync(req, ct);
                        if (resp.IsSuccessStatusCode)
                        {
                            var body = await resp.Content.ReadAsStringAsync(ct);
                            using var doc = JsonDocument.Parse(body);
                            var root = doc.RootElement;

                            long rxTotal = root.TryGetProperty("downloadTotal", out var dlEl) ? dlEl.GetInt64() : 0;
                            long txTotal = root.TryGetProperty("uploadTotal", out var ulEl) ? ulEl.GetInt64() : 0;
                            int activeConns = root.TryGetProperty("connections", out var cEl) && cEl.ValueKind == JsonValueKind.Array
                                ? cEl.GetArrayLength()
                                : 0;

                            var now = DateTime.UtcNow;
                            double sec = Math.Max(0.25, (now - _prevSampleUtc).TotalSeconds);
                            long rxRate = (long)Math.Max(0, (rxTotal - _prevRxBytes) / sec);
                            long txRate = (long)Math.Max(0, (txTotal - _prevTxBytes) / sec);
                            _prevRxBytes = rxTotal;
                            _prevTxBytes = txTotal;
                            _prevSampleUtc = now;

                            PublishTelemetrySnapshot(rxRate, txRate, rxTotal, txTotal, activeConns);
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch
                    {
                        // Ignore transient Clash API poll error
                    }

                    try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
                }
            }, ct);
        }

        private void PublishTelemetrySnapshot(long rxRate, long txRate, long totalRx, long totalTx, int activeConns)
        {
            string activeRole = "Disconnected";
            string activeName = "Not connected";
            string activeEndpoint = "";

            string lanShareAddr = string.Empty;
            DateTime? sinceUtc = _connectedSinceUtc;
            string switchReason = _lastSwitchReason;
            DateTime? switchAt = _lastSwitchAtUtc;
            VpnTunnelMode tunMode = Store.Settings.Mode;

            if (IsLocalTunProcessAlive && _activeTunCurrentNode != null)
            {
                activeRole = _tunFailover.IsOnBackup
                    ? $"Backup #{_tunFailover.ActiveBackupIndex + 1}"
                    : (_activeTunPrimary?.FailoverStrategy == FailoverStrategy.SeamlessUrlTest ? "Auto (urltest)" : "Primary");
                activeName = $"{_activeTunCurrentNode.FlagEmoji} {_activeTunCurrentNode.DisplayName}";
                activeEndpoint = _activeTunCurrentCfg?.EndpointDisplay ?? "";
                lanShareAddr = Store.Settings.AllowLanClients ? $"{DetectPrimaryLanIpv4()}:{Store.Settings.LanProxyPort}" : string.Empty;
            }
            else if (IsVpnServiceRunning)
            {
                var svcState = ReadServiceStateFile();
                activeRole = svcState?.ActiveNodeRole ?? "24/7 Always-On";
                activeName = !string.IsNullOrWhiteSpace(svcState?.ActiveNodeName)
                    ? svcState!.ActiveNodeName
                    : (Store.FindById(Store.Settings.SelectedProfileId)?.DisplayName ?? "RyanVPN 24/7");
                activeEndpoint = svcState?.ActiveEndpoint ?? "";
                lanShareAddr = svcState?.LanShareAddress ?? "";
                sinceUtc = svcState?.ConnectedSinceUtc ?? _connectedSinceUtc;
                switchReason = !string.IsNullOrWhiteSpace(svcState?.LastSwitchReason) ? svcState!.LastSwitchReason : "24/7 Windows Service Active";
                switchAt = svcState?.LastSwitchAtUtc ?? _lastSwitchAtUtc;
                if (svcState != null) tunMode = svcState.Mode;
            }
            else if (IsSmartBridgeRunning)
            {
                activeRole = DescribeBridgeRoute(_bridgeState.CurrentRoute);
                activeName = _bridgeState.CurrentRoute switch
                {
                    SmartBridgeRouteState.VmProxy => $"VM LAN Proxy ({Store.Settings.SmartBridgeVmProxyEndpoint})",
                    SmartBridgeRouteState.LocalWireGuard => _activeBridgeCurrentNode != null
                        ? $"{_activeBridgeCurrentNode.FlagEmoji} {_activeBridgeCurrentNode.DisplayName}"
                        : "Local WireGuard",
                    SmartBridgeRouteState.FailClosedReject => "FAIL-CLOSED (Blocked)",
                    _ => "Starting..."
                };
                activeEndpoint = _bridgeState.CurrentRoute == SmartBridgeRouteState.VmProxy
                    ? Store.Settings.SmartBridgeVmProxyEndpoint
                    : (_activeBridgeCurrentCfg?.EndpointDisplay ?? "");
            }

            TelemetryUpdated?.Invoke(new VpnTelemetrySnapshot
            {
                TunRunning = IsTunRunning,
                SmartBridgeRunning = IsSmartBridgeRunning,
                TunMode = tunMode,
                ActiveNodeRole = activeRole,
                ActiveNodeName = activeName,
                ActiveEndpoint = activeEndpoint,
                BridgeRouteLabel = DescribeBridgeRoute(_bridgeState.CurrentRoute),
                VmProxyOnline = _lastVmProxyOnline,
                DownloadBytesPerSec = rxRate,
                UploadBytesPerSec = txRate,
                TotalRxBytes = totalRx,
                TotalTxBytes = totalTx,
                ActiveConnections = activeConns,
                ConnectedSinceUtc = sinceUtc,
                LastSwitchReason = switchReason,
                LastSwitchAtUtc = switchAt,
                LanShareAddress = lanShareAddr
            });
        }

        // ==================== SERVER HEALTH PROBER & LIVE LEAK CHECKER ====================

        public async Task<List<ServerHealthResult>> TestAllProfilesHealthAsync(CancellationToken ct = default)
        {
            var tasks = Store.Settings.Profiles.Select(async prof =>
            {
                if (!Store.TryLoadParsedConfig(prof, out var cfg, out _) || cfg == null)
                {
                    return new ServerHealthResult
                    {
                        ProfileId = prof.Id,
                        Reachable = false,
                        Grade = ServerLoadGrade.HighLoadOrOffline,
                        Summary = "Invalid .conf"
                    };
                }

                var samples = new List<int>();
                int attempts = 3;
                for (int i = 0; i < attempts; i++)
                {
                    var (ok, ms) = await ProbeEndpointPingAsync(cfg.EndpointHost, ct);
                    if (ok) samples.Add(ms);
                    if (i < attempts - 1) await Task.Delay(80, ct);
                }

                if (samples.Count == 0)
                {
                    return new ServerHealthResult
                    {
                        ProfileId = prof.Id,
                        Endpoint = cfg.EndpointDisplay,
                        Reachable = false,
                        PacketLossPct = 100,
                        Grade = ServerLoadGrade.HighLoadOrOffline,
                        Summary = "Unreachable / ICMP blocked"
                    };
                }

                int avgMs = (int)Math.Round(samples.Average());
                int jitter = samples.Count > 1 ? (samples.Max() - samples.Min()) : 0;
                int loss = (int)Math.Round((attempts - samples.Count) * 100.0 / attempts);

                var grade = (loss > 0 || avgMs > 200 || jitter > 60)
                    ? ServerLoadGrade.HighLoadOrOffline
                    : (avgMs > 90 || jitter > 25)
                        ? ServerLoadGrade.ModerateLoad
                        : ServerLoadGrade.LowLoadFast;

                string loadText = grade switch
                {
                    ServerLoadGrade.LowLoadFast => "Fast / Low Load",
                    ServerLoadGrade.ModerateLoad => "Moderate Load",
                    _ => "High Latency / Degraded"
                };

                return new ServerHealthResult
                {
                    ProfileId = prof.Id,
                    Endpoint = cfg.EndpointDisplay,
                    Reachable = true,
                    PingMs = avgMs,
                    JitterMs = jitter,
                    PacketLossPct = loss,
                    Grade = grade,
                    Summary = $"{avgMs} ms (jitter {jitter} ms) • {loadText}"
                };
            });

            return (await Task.WhenAll(tasks)).ToList();
        }

        public async Task<LeakCheckReport> RunLeakCheckAsync(CancellationToken ct = default)
        {
            var directInfo = await GeoIpCountryDetector.FetchPublicGeoIpAsync(targetIp: null, proxyEndpoint: null, ct: ct);

            GeoIpInfo? tunnelInfo = null;
            if (IsSmartBridgeRunning)
            {
                int port = Store.Settings.SmartBridgePort is > 1024 and <= 65535 ? Store.Settings.SmartBridgePort : 25344;
                tunnelInfo = await GeoIpCountryDetector.FetchPublicGeoIpAsync(
                    targetIp: null, proxyEndpoint: $"127.0.0.1:{port}", ct: ct);
            }
            else if (IsTunRunning)
            {
                // When TUN Full Tunnel is active, system default route IS the tunnel
                tunnelInfo = directInfo;
            }

            // Check if IPv6 is exposed directly
            bool ipv6Direct = false;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                var v6Resp = await http.GetStringAsync("https://api6.ipify.org", ct);
                ipv6Direct = IPAddress.TryParse(v6Resp.Trim(), out var v6Ip) && v6Ip.AddressFamily == AddressFamily.InterNetworkV6;
            }
            catch { }

            bool leak = false;
            string warning = string.Empty;

            if (IsSmartBridgeRunning && directInfo != null && tunnelInfo != null &&
                string.Equals(directInfo.Ip, tunnelInfo.Ip, StringComparison.OrdinalIgnoreCase))
            {
                leak = true;
                warning = $"LEAK DETECTED! Smart Firefox Bridge resolved to your real ISP IP ({directInfo.Ip} / {directInfo.CountryName})!";
            }
            else if (IsSmartBridgeRunning && _bridgeState.CurrentRoute == SmartBridgeRouteState.FailClosedReject)
            {
                leak = false;
                warning = "Fail-Closed active: Firefox traffic is safely blocked (zero ISP IP leak).";
            }
            else if (IsTunRunning && _activeTunCurrentNode != null && tunnelInfo != null &&
                     _activeTunCurrentNode.CountryCode != "XX" &&
                     !string.Equals(tunnelInfo.CountryCode, _activeTunCurrentNode.CountryCode, StringComparison.OrdinalIgnoreCase) &&
                     Store.Settings.Mode == VpnTunnelMode.FullTunnel)
            {
                leak = true;
                warning = $"WARNING: Expected {_activeTunCurrentNode.CountryName} ({_activeTunCurrentNode.CountryCode}) but public IP resolved to {tunnelInfo.CountryName} ({tunnelInfo.Ip})!";
            }

            return new LeakCheckReport
            {
                DirectInfo = directInfo,
                TunnelInfo = tunnelInfo,
                Ipv6ExposedDirect = ipv6Direct,
                LeakDetected = leak,
                WarningMessage = warning
            };
        }

        // ==================== HELPERS ====================

        private static async Task<(bool Reachable, int LatencyMs)> ProbeActiveTunnelViaClashOrHttpAsync(
            int clashPort, string secret, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
                using var req = new HttpRequestMessage(HttpMethod.Get,
                    $"http://127.0.0.1:{clashPort}/proxies/wg-active/delay?url=https%3A%2F%2Fwww.gstatic.com%2Fgenerate_204&timeout=3500");
                if (!string.IsNullOrEmpty(secret))
                    req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {secret}");
                using var resp = await http.SendAsync(req, ct);
                sw.Stop();
                if (resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("delay", out var dEl) && dEl.GetInt32() > 0)
                    {
                        return (true, dEl.GetInt32());
                    }
                }
            }
            catch { }

            // Fallback lightweight HTTPS 204 probe
            try
            {
                sw.Restart();
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
                using var resp = await http.GetAsync("https://www.gstatic.com/generate_204", ct);
                sw.Stop();
                return ((int)resp.StatusCode is >= 200 and < 400, (int)sw.ElapsedMilliseconds);
            }
            catch
            {
                return (false, 0);
            }
        }

        private static async Task<(bool Reachable, int LatencyMs)> ProbeEndpointPingAsync(string host, CancellationToken ct)
        {
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(host, 1800);
                if (reply.Status == IPStatus.Success)
                {
                    return (true, Math.Max(1, (int)reply.RoundtripTime));
                }
            }
            catch { }

            // Fallback TCP/443 timing if ICMP is blocked
            var sw = Stopwatch.StartNew();
            if (await ProbeTcpConnectAsync(host, 443, 1800, ct))
            {
                sw.Stop();
                return (true, Math.Max(1, (int)sw.ElapsedMilliseconds));
            }
            return (false, 0);
        }

        private static async Task<bool> ProbeTcpConnectAsync(string host, int port, int timeoutMs, CancellationToken ct)
        {
            try
            {
                using var tcp = new TcpClient();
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

        private static async Task<bool> WaitForTcpPortAsync(string host, int port, int maxWaitMs)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                if (await ProbeTcpConnectAsync(host, port, 300, CancellationToken.None))
                    return true;
                await Task.Delay(200);
            }
            return false;
        }

        private static Process? StartSingBoxProcess(string exePath, string configPath, string logTag)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"run -c \"{configPath}\"",
                    WorkingDirectory = Path.GetDirectoryName(configPath) ?? AppDomain.CurrentDomain.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                var proc = Process.Start(psi);
                if (proc == null) return null;

                void ForwardLine(string? line)
                {
                    if (string.IsNullOrWhiteSpace(line)) return;
                    if (line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) ||
                        line.Contains("FATAL", StringComparison.OrdinalIgnoreCase))
                    {
                        LogService.Warn($"[{logTag}] {line.Trim()}");
                    }
                }

                proc.OutputDataReceived += (_, e) => ForwardLine(e.Data);
                proc.ErrorDataReceived += (_, e) => ForwardLine(e.Data);
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                return proc;
            }
            catch (Exception ex)
            {
                LogService.Error($"Failed to launch {logTag}: {ex.Message}");
                return null;
            }
        }

        private void StopProcessSafe(ref Process? proc)
        {
            Process? target;
            lock (_procLock)
            {
                target = proc;
                proc = null;
                RecordActivePidsLocked();
            }

            if (target == null) return;
            try
            {
                if (!target.HasExited)
                {
                    target.Kill(entireProcessTree: true);
                    target.WaitForExit(2500);
                }
            }
            catch { }
            finally
            {
                try { target.Dispose(); } catch { }
            }
        }

        private void RecordActivePidsLocked()
        {
            try
            {
                var pids = new List<string>();
                if (_tunProcess != null && !_tunProcess.HasExited) pids.Add(_tunProcess.Id.ToString());
                if (_bridgeProcess != null && !_bridgeProcess.HasExited) pids.Add(_bridgeProcess.Id.ToString());
                var pidFile = Path.Combine(RuntimeDir, "active_pids.txt");
                if (pids.Count > 0) File.WriteAllLines(pidFile, pids);
                else if (File.Exists(pidFile)) File.Delete(pidFile);
            }
            catch { }
        }

        private static bool IsProcessAlive(Process? p)
        {
            if (p == null) return false;
            try { return !p.HasExited; } catch { return false; }
        }

        private static string GenerateRandomSecret()
        {
            var bytes = new byte[18];
            RandomNumberGenerator.Fill(bytes);
            return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }

        private static string DescribeBridgeRoute(SmartBridgeRouteState state) => state switch
        {
            SmartBridgeRouteState.VmProxy => "VM Proxy (Local WG Idle)",
            SmartBridgeRouteState.LocalWireGuard => "Local WireGuard Fallback",
            SmartBridgeRouteState.FailClosedReject => "Fail-Closed (Blocked)",
            _ => "Stopped"
        };

        private static void EnsureSingBoxFirewallAllowed(string sbExe)
        {
            CommandRunner.Run("netsh.exe", $"advfirewall firewall delete rule name=\"{SingBoxAllowRuleName}\"", 6000);
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{SingBoxAllowRuleName}\" dir=out action=allow program=\"{sbExe}\" profile=any enable=yes", 8000);
        }

        private static void ApplyLanShareFirewallRule(int port, string? explicitHostIp)
        {
            var remoteScope = string.IsNullOrWhiteSpace(explicitHostIp)
                ? "10.0.0.0/8,172.16.0.0/12,192.168.0.0/16"
                : explicitHostIp.Trim();
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{LanShareRuleName}\" dir=in action=allow protocol=TCP localport={port} remoteip={remoteScope} profile=any enable=yes",
                8000);
        }

        private static void RemoveLanShareFirewallRule()
        {
            CommandRunner.Run("netsh.exe", $"advfirewall firewall delete rule name=\"{LanShareRuleName}\"", 6000);
        }

        private string KillSwitchFlagPath => Path.Combine(RuntimeDir, "killswitch_active.flag");

        private void ApplyKillSwitchRules(string sbExe, List<(string Host, int Port)> allowedEndpoints)
        {
            // Real Windows Firewall Kill Switch (used strictly in Full Tunnel / VM mode):
            // Allows sing-box.exe, RFC1918/loopback LAN (keeps Host<->VM LAN proxy reachable!),
            // TUN interface subnets (172.19.0.0/30, fdfe:dcba:9876::/126), and WireGuard endpoints,
            // while setting Default Outbound = Block so if TUN ever drops, zero internet traffic leaks!
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow SingBox\" dir=out action=allow program=\"{sbExe}\" profile=any enable=yes", 8000);
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow LAN\" dir=out action=allow remoteip=127.0.0.0/8,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16 profile=any enable=yes", 8000);
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow TUN\" dir=out action=allow localip=172.19.0.0/30,fdfe:dcba:9876::/126 profile=any enable=yes", 8000);
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow DHCP\" dir=out action=allow protocol=UDP localport=68 remoteport=67 profile=any enable=yes", 8000);
            foreach (var (host, port) in allowedEndpoints.Distinct())
            {
                if (IPAddress.TryParse(host, out _))
                {
                    CommandRunner.Run("netsh.exe",
                        $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow WG\" dir=out action=allow protocol=UDP remoteip={host} remoteport={port} profile=any enable=yes", 8000);
                }
            }
            Directory.CreateDirectory(RuntimeDir);
            File.WriteAllText(KillSwitchFlagPath, DateTime.UtcNow.ToString("O"));
            CommandRunner.Run("netsh.exe", "advfirewall set allprofiles firewallpolicy blockinbound,blockoutbound", 8000);
            LogService.Info("RyanVPN Kill Switch activated (LAN + TUN + WireGuard allowed; non-VPN outbound blocked).");
        }

        private void RemoveKillSwitchRules()
        {
            if (File.Exists(KillSwitchFlagPath))
            {
                CommandRunner.Run("netsh.exe", "advfirewall set allprofiles firewallpolicy blockinbound,allowoutbound", 8000);
                try { File.Delete(KillSwitchFlagPath); } catch { }
            }
            foreach (var suffix in new[] { "Allow SingBox", "Allow LAN", "Allow TUN", "Allow DHCP", "Allow WG" })
            {
                CommandRunner.Run("netsh.exe", $"advfirewall firewall delete rule name=\"{KillSwitchRulePrefix} {suffix}\"", 6000);
            }
        }

        public void Dispose()
        {
            EmergencyStopAllSync();
        }
    }
}
