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
        public const string TspuWireGuardBlockedWarning =
            "ISP/TSPU is blocking standard WireGuard handshakes — switch to AmneziaWG or VLESS+Reality (or use RyanDPI RU mode).";
        private const int TunClashApiPort = 19090;
        private const int BridgeClashApiPort = 19091;
        private const string KillSwitchRulePrefix = "RyanPrivacy VPN KillSwitch";
        private const string LanShareRuleName = "RyanPrivacy VM LAN Proxy Share";
        private const string SingBoxAllowRuleName = "RyanPrivacy sing-box Engine";

        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public VpnProfileStore Store { get; }

        private readonly object _procLock = new();
        private readonly SemaphoreSlim _tunLifecycleGate = new(1, 1);
        private readonly FirewallRuleSyncState _firewallSync = new();
        private readonly RecoveryBackoffPolicy _tunBackoff = new();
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
        private ParsedAnyVpnProfile? _activeTunCurrentUnified;
        private VpnProfileRecord? _activeBridgePrimary;
        private VpnProfileRecord? _activeBridgeCurrentNode;
        private ParsedAnyVpnProfile? _activeBridgeCurrentUnified;

        private readonly List<AmneziaWgUdpObfuscatorProxy> _activeTunAwgProxies = new();
        private AmneziaWgUdpObfuscatorProxy? _activeBridgeAwgProxy;
        private string _lastDiagnosticWarning = string.Empty;

        private DateTime? _connectedSinceUtc;
        private DateTime? _lastSwitchAtUtc;
        private string _lastSwitchReason = string.Empty;
        private bool _lastVmProxyOnline;
        private long _prevRxBytes;
        private long _prevTxBytes;
        private DateTime _prevSampleUtc = DateTime.UtcNow;

        private volatile bool _isTunTransitioning;
        private volatile bool _isRecovering;
        private string _recoveryStatus = string.Empty;
        private long _ignoreNetEventsUntilTick;
        private long _lastDhcpRenewTick;
        private long _lastHealthySinceTick;
        private long _inProcNetDebounceTick;
        private bool _inProcPowerHooksRegistered;

        public volatile bool UiVisible = true;
        public bool IsLocalTunProcessAlive => IsProcessAlive(_tunProcess);
        public bool IsVpnServiceRunning => !_isServiceHost && ServiceControlHelper.QueryServiceState(VpnServiceName) == ComponentState.Running;
        public bool IsTunRunning => IsLocalTunProcessAlive || IsVpnServiceRunning;
        public bool IsSmartBridgeRunning => IsProcessAlive(_bridgeProcess) || _bridgeMonitorCts != null;
        public bool IsInTunTransitionOrGraceWindow =>
            _isTunTransitioning || Environment.TickCount64 < Interlocked.Read(ref _ignoreNetEventsUntilTick);
        public string ActiveLanBindIp => _activeLanBindIp;
        public bool IsRecovering => _isRecovering;

        public IEnumerable<int> GetTrackedChildPids()
        {
            var list = new List<int>();
            lock (_procLock)
            {
                try { if (_tunProcess != null && !_tunProcess.HasExited) list.Add(_tunProcess.Id); } catch { }
                try { if (_bridgeProcess != null && !_bridgeProcess.HasExited) list.Add(_bridgeProcess.Id); } catch { }
            }
            return list;
        }

        public IEnumerable<int> GetProtectedProxyPorts()
        {
            var ports = new List<int> { 25344 };
            if (Store.Settings.SmartBridgePort is > 0 and <= 65535) ports.Add(Store.Settings.SmartBridgePort);
            if (Store.Settings.LanProxyPort is > 0 and <= 65535) ports.Add(Store.Settings.LanProxyPort);
            return ports;
        }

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

        private string _activeLanBindIp = string.Empty;

        public static bool IsValidRfc1918Ipv4(IPAddress addr)
        {
            if (addr.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = addr.GetAddressBytes();
            if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) return false; // Reject loopback & APIPA
            if (b[0] == 172 && b[1] == 19 && b[2] == 0) return false;       // Reject our TUN 172.19.0.x
            return b[0] == 10 ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168);
        }

        public static bool TryDetectValidRfc1918LanIpv4(out string lanIp)
        {
            lanIp = string.Empty;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                    var desc = ni.Description ?? string.Empty;
                    var name = ni.Name ?? string.Empty;
                    if (desc.Contains("TAP", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("TUN", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
                        desc.Contains("RyanPrivacy", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("RyanPrivacy", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var props = ni.GetIPProperties();
                    bool hasValidV4Gw = props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !IPAddress.IsLoopback(g.Address) &&
                        !g.Address.Equals(IPAddress.Any));
                    if (!hasValidV4Gw) continue;

                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (IsValidRfc1918Ipv4(ua.Address))
                        {
                            lanIp = ua.Address.ToString();
                            return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        public static string DetectPrimaryLanIpv4()
        {
            return TryDetectValidRfc1918LanIpv4(out var ip) ? ip : "No LAN IP";
        }

        private async Task<string?> WaitForValidLanIpv4Async(int maxWaitMs = 15000, bool allowRenew = true)
        {
            if (TryDetectValidRfc1918LanIpv4(out var ip)) return ip;

            // Rate-limit ipconfig /renew to at most once every 60 seconds so we never spam DHCP / Netprofm!
            long now = Environment.TickCount64;
            long prevRenew = Interlocked.Read(ref _lastDhcpRenewTick);
            if (allowRenew && (prevRenew == 0 || now - prevRenew >= 60000))
            {
                Interlocked.Exchange(ref _lastDhcpRenewTick, now);
                LogService.Warn("[RyanVPN] No valid RFC1918 LAN IPv4/gateway detected (APIPA/waking) — running rate-limited ipconfig /renew...");
                await Task.Run(() => CommandRunner.Run("ipconfig.exe", "/renew", 10000));
            }

            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < maxWaitMs)
            {
                if (TryDetectValidRfc1918LanIpv4(out ip)) return ip;
                await Task.Delay(500);
            }
            return null;
        }

        private void ExtendNetEventGraceWindow(int graceMs = 12000)
        {
            long target = Environment.TickCount64 + graceMs;
            long cur = Interlocked.Read(ref _ignoreNetEventsUntilTick);
            if (target > cur)
            {
                Interlocked.Exchange(ref _ignoreNetEventsUntilTick, target);
            }
        }

        private void EnsureInProcessPowerNetworkHooks()
        {
            if (_isServiceHost || _inProcPowerHooksRegistered) return;
            _inProcPowerHooksRegistered = true;
            NetworkChange.NetworkAddressChanged += OnInProcessNetworkChanged;
            try { Microsoft.Win32.SystemEvents.PowerModeChanged += OnInProcessPowerModeChanged; } catch { }
        }

        private void RemoveInProcessPowerNetworkHooks()
        {
            if (!_inProcPowerHooksRegistered) return;
            _inProcPowerHooksRegistered = false;
            try { NetworkChange.NetworkAddressChanged -= OnInProcessNetworkChanged; } catch { }
            try { Microsoft.Win32.SystemEvents.PowerModeChanged -= OnInProcessPowerModeChanged; } catch { }
        }

        private void OnInProcessNetworkChanged(object? sender, EventArgs e)
        {
            if (!IsLocalTunProcessAlive || IsInTunTransitionOrGraceWindow) return;
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _inProcNetDebounceTick) < 6000) return;
            Interlocked.Exchange(ref _inProcNetDebounceTick, now);
            _ = Task.Run(async () =>
            {
                await Task.Delay(4000);
                if (!IsLocalTunProcessAlive || IsInTunTransitionOrGraceWindow) return;
                string curIp = string.Empty;
                bool lanChanged = Store.Settings.AllowLanClients &&
                                  TryDetectValidRfc1918LanIpv4(out curIp) &&
                                  !string.Equals(curIp, _activeLanBindIp, StringComparison.OrdinalIgnoreCase);
                if (lanChanged)
                {
                    await RestartActiveTunForRecoveryAsync($"VM LAN IP changed ({_activeLanBindIp} -> {curIp})");
                    return;
                }
                var probe = await ProbeActiveTunnelHealthAsync(TunClashApiPort, _tunApiSecret, checkAppTls: false, CancellationToken.None);
                if (!probe.ConnectivityOk)
                {
                    await RestartActiveTunForRecoveryAsync("Network interface change recovery");
                }
            });
        }

        private void OnInProcessPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode != Microsoft.Win32.PowerModes.Resume || !IsLocalTunProcessAlive) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000);
                if (!IsLocalTunProcessAlive) return;
                await RestartActiveTunForRecoveryAsync("System wake recovery");
            });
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
                return (false, "Select or import a VPN profile (.conf, vless://, hysteria2://, or JSON) first.");
            }

            if (!Store.TryLoadUnifiedProfile(primary, out var primaryUnified, out var parseErr) || primaryUnified == null)
            {
                return (false, $"Could not parse {primary.FileName}: {parseErr}");
            }

            if (stopHostRyanDpiIfActive != null)
            {
                await stopHostRyanDpiIfActive();
            }

            // Mode C Mutual Exclusion: if Inside VM Allow LAN Clients is ON, stop any Smart Firefox Bridge!
            if (Store.Settings.AllowLanClients)
            {
                var (disabledOther, notice) = ModeCMutualExclusion.Apply(Store.Settings, ModeCFeature.VmLanProxyShare);
                if (IsSmartBridgeRunning)
                {
                    await StopSmartFirefoxBridgeAsync();
                }
                if (disabledOther)
                {
                    LogService.Info($"[Mode C Guard] {notice}");
                    StatusChanged?.Invoke(notice);
                }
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
                    var binPath = CommandRunner.BuildScBinPath(hostExe, "--service-vpn", cleanDataDir);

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
                return (false, "Select or import a VPN profile (.conf, vless://, hysteria2://, or JSON) first.");
            }

            if (!Store.TryLoadUnifiedProfile(primary, out var primaryUnified, out var parseErr) || primaryUnified == null)
            {
                return (false, $"Could not parse {primary.FileName}: {parseErr}");
            }

            // Phase 3 Mutual Exclusion Guard: NEVER run TUN RyanVPN simultaneously with RyanDPI on the same OS!
            if (stopHostRyanDpiIfActive != null)
            {
                await stopHostRyanDpiIfActive();
            }

            // Mode C Mutual Exclusion: if Inside VM Allow LAN Clients is ON, stop any Smart Firefox Bridge!
            if (Store.Settings.AllowLanClients)
            {
                ModeCMutualExclusion.Apply(Store.Settings, ModeCFeature.VmLanProxyShare);
                if (IsSmartBridgeRunning)
                {
                    await StopSmartFirefoxBridgeAsync();
                }
            }

            await _tunLifecycleGate.WaitAsync();
            _isTunTransitioning = true;
            try
            {
                await StopLocalTunOnlyLockedAsync(preserveFirewallForRestart: false);

                Store.Settings.SelectedProfileId = primary.Id;
                Store.Save();

                _activeTunPrimary = primary;
                _activeTunCurrentNode = primary;
                _activeTunCurrentUnified = primaryUnified;
                _lastDiagnosticWarning = string.Empty;
                _tunBackoff.Reset();
                // Cold HTTPS URL-test probes over cross-continent WireGuard routinely take 200-450ms
                // (DNS + TCP + TLS + HTTP), so enforce a 1200ms floor to avoid false latency failovers!
                _tunFailover.LatencyThresholdMs = Math.Clamp(Math.Max(1200, primary.StandbyLatencyThresholdMs), 1200, 5000);
                _tunFailover.FailedProbesThreshold = Math.Clamp(primary.StandbyFailedProbesThreshold, 2, 10);
                _tunFailover.SlowProbesThreshold = 3;
                _tunFailover.FailbackCooldown = TimeSpan.FromMinutes(Math.Clamp(primary.FailbackCooldownMinutes, 1, 60));
                _tunFailover.FailbackHysteresisMs = Math.Clamp(primary.FailbackHysteresisMs, 10, 300);
                _tunFailover.ResetToPrimary("Connected to Primary");
                _lastSwitchReason = "Connected to Primary";
                _lastSwitchAtUtc = DateTime.UtcNow;

                var ok = await LaunchTunProcessLockedAsync(primary, primary, primaryUnified, dropKillSwitchFirst: true);
                if (!ok.Success)
                {
                    _activeTunPrimary = null;
                    _activeTunCurrentNode = null;
                    _activeTunCurrentUnified = null;
                    return ok;
                }

                _connectedSinceUtc = DateTime.UtcNow;
                _prevRxBytes = 0;
                _prevTxBytes = 0;
                _prevSampleUtc = DateTime.UtcNow;
                _lastHealthySinceTick = Environment.TickCount64;

                WriteServiceStateFile();
                StartTunStandbyMonitorLoop();
                EnsureInProcessPowerNetworkHooks();
                if (!_isServiceHost) EnsureTelemetryLoopRunning();

                var modeDesc = Store.Settings.Mode == VpnTunnelMode.SplitTunnel
                    ? $"Per-App Split Tunnel ({Store.Settings.SplitTunnelApps.Count} app rules)"
                    : "Full Tunnel";
                var lanInfo = Store.Settings.AllowLanClients
                    ? $" | LAN Proxy: {_activeLanBindIp}:{Store.Settings.LanProxyPort}"
                    : "";
                var msg = $"RyanVPN connected ({modeDesc}): {primary.FlagEmoji} {primary.DisplayName}{lanInfo}";
                LogService.Info(msg);
                StatusChanged?.Invoke(msg);
                PublishTelemetrySnapshot(0, 0, 0, 0, 0);
                return (true, msg);
            }
            finally
            {
                _isTunTransitioning = false;
                ExtendNetEventGraceWindow(12000);
                _tunLifecycleGate.Release();
            }
        }

        public async Task<bool> CheckActiveTunHealthAsync(CancellationToken ct)
        {
            if (!IsLocalTunProcessAlive) return false;
            var probe = await ProbeActiveTunnelHealthAsync(TunClashApiPort, _tunApiSecret, checkAppTls: false, ct);
            return probe.ConnectivityOk;
        }

        public async Task<bool> RestartActiveTunForRecoveryAsync(string reason)
        {
            if (!await _tunLifecycleGate.WaitAsync(0))
            {
                // Another TUN lifecycle transition/recovery is already in flight — never overlap!
                return false;
            }
            _isTunTransitioning = true;
            _isRecovering = true;
            _recoveryStatus = "Recovering network...";
            try
            {
                if (_activeTunPrimary == null || _activeTunCurrentNode == null || _activeTunCurrentUnified == null)
                {
                    StopProcessSafe(ref _tunProcess);
                    DisposeTunAwgProxies();
                    RemoveKillSwitchRules();
                    return false;
                }

                WriteServiceStateFile();
                StatusChanged?.Invoke("Recovering network...");
                PublishTelemetrySnapshot(0, 0, 0, 0, 0);

                // Stop stale sing-box first (Kill Switch ALREADY permits DHCP IN/OUT + RFC1918 LAN,
                // so we only lift Kill Switch if LAN IP is missing/APIPA and needs fallback recovery!)
                ExtendNetEventGraceWindow(15000);
                StopProcessSafe(ref _tunProcess);
                DisposeTunAwgProxies();

                _lastSwitchReason = reason;
                _lastSwitchAtUtc = DateTime.UtcNow;
                var res = await LaunchTunProcessLockedAsync(_activeTunPrimary, _activeTunCurrentNode, _activeTunCurrentUnified, dropKillSwitchFirst: false);
                if (res.Success)
                {
                    _isRecovering = false;
                    _recoveryStatus = string.Empty;
                    WriteServiceStateFile();

                    // Anti-zombie check: verify recovered tunnel passes traffic after WireGuard handshake settles
                    await Task.Delay(3000);
                    var probe = await ProbeActiveTunnelHealthAsync(TunClashApiPort, _tunApiSecret, checkAppTls: false, CancellationToken.None);
                    if (!probe.ConnectivityOk && _activeTunPrimary.BackupProfileIds.Count > 0)
                    {
                        var altNode = PickNonBlockedAlternateNode(_activeTunPrimary, DateTime.UtcNow);
                        if (altNode != null && Store.TryLoadUnifiedProfile(altNode, out var altUnified, out _) && altUnified != null)
                        {
                            LogService.Warn($"[RyanVPN-24x7] Tunnel still 0-RX after recovery -> failing over to {altNode.DisplayName}...");
                            _activeTunCurrentNode = altNode;
                            _activeTunCurrentUnified = altUnified;
                            _lastSwitchReason = $"{reason} -> Failover to {altNode.DisplayName}";
                            _lastSwitchAtUtc = DateTime.UtcNow;
                            if (altNode.Id == _activeTunPrimary.Id) _tunFailover.ResetToPrimary(_lastSwitchReason);
                            else
                            {
                                int bakIdx = _activeTunPrimary.BackupProfileIds.FindIndex(id => id.Equals(altNode.Id, StringComparison.OrdinalIgnoreCase));
                                _tunFailover.MarkManualBackupSwitch(Math.Max(0, bakIdx), DateTime.UtcNow, _lastSwitchReason);
                            }
                            await LaunchTunProcessLockedAsync(_activeTunPrimary, altNode, altUnified, dropKillSwitchFirst: false);
                            WriteServiceStateFile();
                        }
                    }

                    LogService.Info($"[RyanVPN-24x7] Recovery succeeded ({reason}).");
                    PublishTelemetrySnapshot(0, 0, 0, 0, 0);
                    return true;
                }
                else
                {
                    LogService.Warn($"[RyanVPN-24x7] Recovery attempt failed ({reason}): {res.Message}");
                    return false;
                }
            }
            finally
            {
                _isRecovering = false;
                _recoveryStatus = string.Empty;
                _isTunTransitioning = false;
                ExtendNetEventGraceWindow(12000);
                WriteServiceStateFile();
                _tunLifecycleGate.Release();
            }
        }

        private VpnProfileRecord? PickNonBlockedAlternateNode(VpnProfileRecord primary, DateTime nowUtc)
        {
            if (_tunFailover.IsOnBackup)
            {
                return primary;
            }
            foreach (var bakId in primary.BackupProfileIds)
            {
                if (!_tunFailover.IsNodeRobloxBlocked(bakId, nowUtc))
                {
                    var bak = Store.FindById(bakId);
                    if (bak != null) return bak;
                }
            }
            return primary.BackupProfileIds.Count > 0 ? Store.FindById(primary.BackupProfileIds[0]) : null;
        }

        private void DisposeTunAwgProxies()
        {
            foreach (var p in _activeTunAwgProxies)
            {
                try { p.Dispose(); } catch { }
            }
            _activeTunAwgProxies.Clear();
        }

        private void DisposeBridgeAwgProxy()
        {
            try { _activeBridgeAwgProxy?.Dispose(); } catch { }
            _activeBridgeAwgProxy = null;
        }

        private async Task<(bool Success, string Message)> LaunchTunProcessLockedAsync(
            VpnProfileRecord primary,
            VpnProfileRecord activeNode,
            ParsedAnyVpnProfile activeUnified,
            bool dropKillSwitchFirst)
        {
            var sbExe = ResolveSingBoxExePath();
            _tunApiSecret = GenerateRandomSecret();

            ExtendNetEventGraceWindow(15000);
            StopProcessSafe(ref _tunProcess);
            DisposeTunAwgProxies();

            if (dropKillSwitchFirst)
            {
                RemoveKillSwitchRules();
            }

            // Valid RFC1918 LAN IP Gate: wait for non-TUN adapter with valid IPv4 + gateway (rate-limited ipconfig /renew once if APIPA)
            var validLanIp = await WaitForValidLanIpv4Async(15000, allowRenew: true);
            if (string.IsNullOrWhiteSpace(validLanIp))
            {
                if (!dropKillSwitchFirst)
                {
                    RemoveKillSwitchRules();
                    validLanIp = await WaitForValidLanIpv4Async(10000, allowRenew: true);
                }
                if (string.IsNullOrWhiteSpace(validLanIp))
                {
                    _activeLanBindIp = string.Empty;
                    return (false, "No valid RFC1918 LAN IPv4/gateway available (refusing broken 127.0.0.1 / 169.254.x.x bind). Check VM network/DHCP.");
                }
            }
            _activeLanBindIp = validLanIp;

            string json;
            try
            {
                if (activeUnified.SingBoxOutbound != null &&
                    (activeUnified.Protocol == VpnProtocolType.VlessReality || activeUnified.Protocol == VpnProtocolType.Hysteria2))
                {
                    json = SingBoxConfigBuilder.BuildTunConfigForObfuscatedOutboundJson(
                        Store.Settings,
                        activeUnified.SingBoxOutbound,
                        activeUnified.EndpointHost,
                        TunClashApiPort,
                        _tunApiSecret,
                        lanBindIpv4: Store.Settings.AllowLanClients ? validLanIp : null);
                }
                else
                {
                    var activeCfg = activeUnified.WireGuard
                        ?? throw new InvalidOperationException("Missing WireGuard configuration payload.");

                    Dictionary<string, (string Host, int Port)>? epOverrides = null;
                    List<(string Tag, ParsedWireGuardConfig Config)>? urlNodes = null;
                    if (primary.FailoverStrategy == FailoverStrategy.SeamlessUrlTest && primary.BackupProfileIds.Count > 0)
                    {
                        urlNodes = new List<(string, ParsedWireGuardConfig)> { ("wg-primary", activeCfg) };
                        var awgP = AmneziaWgParams.FromWireGuardConfig(activeCfg);
                        if (awgP.IsEnabled)
                        {
                            var proxy = new AmneziaWgUdpObfuscatorProxy(activeCfg.EndpointHost, activeCfg.EndpointPort, awgP);
                            _activeTunAwgProxies.Add(proxy);
                            epOverrides ??= new();
                            epOverrides["wg-primary"] = ("127.0.0.1", proxy.LocalPort);
                        }

                        int idx = 1;
                        foreach (var bakId in primary.BackupProfileIds)
                        {
                            var bak = Store.FindById(bakId);
                            if (bak != null && Store.TryLoadParsedConfig(bak, out var bakCfg, out _) && bakCfg != null)
                            {
                                var tag = $"wg-backup-{idx++}";
                                urlNodes.Add((tag, bakCfg));
                                var bakAwg = AmneziaWgParams.FromWireGuardConfig(bakCfg);
                                if (bakAwg.IsEnabled)
                                {
                                    var proxy = new AmneziaWgUdpObfuscatorProxy(bakCfg.EndpointHost, bakCfg.EndpointPort, bakAwg);
                                    _activeTunAwgProxies.Add(proxy);
                                    epOverrides ??= new();
                                    epOverrides[tag] = ("127.0.0.1", proxy.LocalPort);
                                }
                            }
                        }
                    }
                    else
                    {
                        var awgP = AmneziaWgParams.FromWireGuardConfig(activeCfg);
                        if (awgP.IsEnabled)
                        {
                            var proxy = new AmneziaWgUdpObfuscatorProxy(activeCfg.EndpointHost, activeCfg.EndpointPort, awgP);
                            _activeTunAwgProxies.Add(proxy);
                            epOverrides = new Dictionary<string, (string Host, int Port)>
                            {
                                ["wg-active"] = ("127.0.0.1", proxy.LocalPort)
                            };
                        }
                    }

                    json = SingBoxConfigBuilder.BuildTunConfigJson(
                        Store.Settings,
                        primary,
                        activeCfg,
                        urlNodes,
                        TunClashApiPort,
                        _tunApiSecret,
                        lanBindIpv4: Store.Settings.AllowLanClients ? validLanIp : null,
                        wireguardEndpointOverrides: epOverrides);
                }
            }
            catch (Exception ex)
            {
                DisposeTunAwgProxies();
                return (false, ex.Message);
            }

            Directory.CreateDirectory(RuntimeDir);
            var cfgPath = Path.Combine(RuntimeDir, "singbox-tun.json");
            File.WriteAllText(cfgPath, json, Utf8NoBom);

            // Validate config via `sing-box check` using ArgumentList (100% safe for spaces/Cyrillic in paths like C:\Users\KDFX Modes\...)
            var check = CommandRunner.RunArgs(sbExe, new[] { "check", "-c", cfgPath }, 8000, RuntimeDir);
            if (check.ExitCode != 0)
            {
                DisposeTunAwgProxies();
                var err = string.IsNullOrWhiteSpace(check.CombinedOutput) ? $"exit {check.ExitCode}" : check.CombinedOutput.Trim();
                LogService.Error($"sing-box TUN config check failed: {err}");
                return (false, $"Invalid sing-box TUN configuration: {err}");
            }

            // Diff-based Windows Firewall synchronization: ZERO netsh calls if rules are already identical!
            SyncFirewallRulesForTunLocked(sbExe, primary, activeUnified, validLanIp);

            StopProcessSafe(ref _tunProcess);

            var proc = StartSingBoxProcess(sbExe, cfgPath, "RyanVPN-TUN");
            if (proc == null)
            {
                DisposeTunAwgProxies();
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
                DisposeTunAwgProxies();
                RemoveKillSwitchRules();
                return (false, "sing-box TUN engine exited during startup (ensure RyanPrivacy is running as Administrator for TUN mode).");
            }

            ExtendNetEventGraceWindow(12000);
            return (true, $"Connected to [{activeNode.ProtocolBadge}] {activeNode.DisplayName}");
        }

        private void SyncFirewallRulesForTunLocked(
            string sbExe,
            VpnProfileRecord primary,
            ParsedAnyVpnProfile activeUnified,
            string validLanIp)
        {
            if (!_bridgeOnlyNoFirewall && _firewallSync.NeedsSingBoxAllowUpdate(sbExe))
            {
                EnsureSingBoxFirewallAllowed(sbExe);
                _firewallSync.MarkSingBoxAllowApplied(sbExe);
            }

            // Diff LAN Proxy Share rule (auto-refreshes if VM NAT IP, port, or allowlist changes; skipped when identical!)
            bool allowLan = Store.Settings.AllowLanClients;
            int lanPort = Store.Settings.LanProxyPort is > 1024 and <= 65535 ? Store.Settings.LanProxyPort : 25344;
            string remoteScope = string.IsNullOrWhiteSpace(Store.Settings.LanAllowedClientIp)
                ? "10.0.0.0/8,172.16.0.0/12,192.168.0.0/16"
                : Store.Settings.LanAllowedClientIp.Trim();

            if (_firewallSync.NeedsLanShareUpdate(allowLan, lanPort, remoteScope, validLanIp))
            {
                RemoveLanShareFirewallRule();
                if (allowLan)
                {
                    ApplyLanShareFirewallRule(lanPort, remoteScope, validLanIp);
                }
                _firewallSync.MarkLanShareApplied(allowLan, lanPort, remoteScope, validLanIp);
            }

            // Diff Kill Switch rules (Full Tunnel only) — never churns WFP/Netprofm on identical reconnect!
            bool wantKs = Store.Settings.KillSwitchEnabled && Store.Settings.Mode == VpnTunnelMode.FullTunnel;
            var allowedEps = new List<(string Host, int Port)>();
            if (wantKs)
            {
                allowedEps.Add((activeUnified.EndpointHost, activeUnified.EndpointPort));
                foreach (var bakId in primary.BackupProfileIds)
                {
                    var bak = Store.FindById(bakId);
                    if (bak != null && Store.TryLoadUnifiedProfile(bak, out var bakUnified, out _) && bakUnified != null)
                        allowedEps.Add((bakUnified.EndpointHost, bakUnified.EndpointPort));
                }
            }

            if (_firewallSync.NeedsKillSwitchUpdate(wantKs, sbExe, allowedEps))
            {
                if (wantKs)
                {
                    DeleteKillSwitchAllowRulesOnly();
                    ApplyKillSwitchRules(sbExe, allowedEps);
                }
                else
                {
                    RemoveKillSwitchRules();
                }
                _firewallSync.MarkKillSwitchApplied(wantKs, sbExe, allowedEps);
            }
        }

        private async Task StopLocalTunOnlyLockedAsync(bool preserveFirewallForRestart)
        {
            await Task.Run(() =>
            {
                try { _tunMonitorCts?.Cancel(); _tunMonitorCts?.Dispose(); } catch { }
                _tunMonitorCts = null;

                ExtendNetEventGraceWindow(10000);
                StopProcessSafe(ref _tunProcess);
                DisposeTunAwgProxies();
                if (!preserveFirewallForRestart)
                {
                    RemoveKillSwitchRules();
                    RemoveLanShareFirewallRule();
                    _firewallSync.InvalidateAll();
                }
                TryDeleteServiceStateFile();

                _activeTunPrimary = null;
                _activeTunCurrentNode = null;
                _activeTunCurrentUnified = null;
                _lastDiagnosticWarning = string.Empty;
                _activeLanBindIp = string.Empty;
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

            await _tunLifecycleGate.WaitAsync();
            _isTunTransitioning = true;
            try
            {
                await Task.Run(() =>
                {
                    RemoveInProcessPowerNetworkHooks();
                    if (!_isServiceHost)
                    {
                        ServiceControlHelper.StopAndDeleteService(VpnServiceName, 8000);
                    }

                    try { _tunMonitorCts?.Cancel(); _tunMonitorCts?.Dispose(); } catch { }
                    _tunMonitorCts = null;

                    ExtendNetEventGraceWindow(10000);
                    StopProcessSafe(ref _tunProcess);
                    DisposeTunAwgProxies();
                    RemoveKillSwitchRules();
                    RemoveLanShareFirewallRule();
                    _firewallSync.InvalidateAll();
                    TryDeleteServiceStateFile();

                    _activeTunPrimary = null;
                    _activeTunCurrentNode = null;
                    _activeTunCurrentUnified = null;
                    _lastDiagnosticWarning = string.Empty;
                    _activeLanBindIp = string.Empty;
                    if (!IsSmartBridgeRunning) _connectedSinceUtc = null;
                });
            }
            finally
            {
                _isTunTransitioning = false;
                _tunLifecycleGate.Release();
            }

            StatusChanged?.Invoke("RyanVPN disconnected (24/7 service stopped).");
            PublishTelemetrySnapshot(0, 0, 0, 0, 0);
        }

        public async Task<(bool Success, string Message)> ManualForceSwitchNodeAsync(bool returnToPrimary)
        {
            if (!IsTunRunning || _activeTunPrimary == null)
                return (false, "RyanVPN TUN is not currently running.");

            await _tunLifecycleGate.WaitAsync();
            _isTunTransitioning = true;
            try
            {
                if (returnToPrimary)
                {
                    if (!Store.TryLoadUnifiedProfile(_activeTunPrimary, out var pUnified, out var err) || pUnified == null)
                        return (false, $"Cannot load primary config: {err}");

                    _activeTunCurrentNode = _activeTunPrimary;
                    _activeTunCurrentUnified = pUnified;
                    _lastDiagnosticWarning = string.Empty;
                    _tunFailover.ResetToPrimary("Manual return to Primary");
                    _lastSwitchReason = "Manual return to Primary";
                    _lastSwitchAtUtc = DateTime.UtcNow;

                    var res = await LaunchTunProcessLockedAsync(_activeTunPrimary, _activeTunPrimary, pUnified, dropKillSwitchFirst: false);
                    if (res.Success) LogService.Info($"RyanVPN manually returned to Primary ({_activeTunPrimary.DisplayName}).");
                    WriteServiceStateFile();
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
                if (!Store.TryLoadUnifiedProfile(bak, out var bUnified, out var bErr) || bUnified == null)
                    return (false, $"Cannot load Backup #{nextIdx + 1}: {bErr}");

                _activeTunCurrentNode = bak;
                _activeTunCurrentUnified = bUnified;
                _lastDiagnosticWarning = string.Empty;
                _tunFailover.MarkManualBackupSwitch(nextIdx, DateTime.UtcNow, $"Manual switch to Backup #{nextIdx + 1} ({bak.DisplayName})");
                _lastSwitchReason = _tunFailover.LastSwitchReason;
                _lastSwitchAtUtc = DateTime.UtcNow;

                var swRes = await LaunchTunProcessLockedAsync(_activeTunPrimary, bak, bUnified, dropKillSwitchFirst: false);
                if (swRes.Success) LogService.Info($"RyanVPN switched to Backup #{nextIdx + 1}: {bak.DisplayName}");
                WriteServiceStateFile();
                PublishTelemetrySnapshot(0, 0, 0, 0, 0);
                return swRes;
            }
            finally
            {
                _isTunTransitioning = false;
                ExtendNetEventGraceWindow(12000);
                _tunLifecycleGate.Release();
            }
        }

        private void StartTunStandbyMonitorLoop()
        {
            try { _tunMonitorCts?.Cancel(); _tunMonitorCts?.Dispose(); } catch { }
            _tunMonitorCts = new CancellationTokenSource();
            var ct = _tunMonitorCts.Token;

            _ = Task.Run(async () =>
            {
                int zombieStreak = 0;
                int probeTickCount = 0;
                while (!ct.IsCancellationRequested && _activeTunPrimary != null)
                {
                    try
                    {
                        // 20-second in-tunnel watchdog (with zero CPU busy-waiting)
                        await Task.Delay(TimeSpan.FromSeconds(20), ct);
                        if (ct.IsCancellationRequested || _activeTunPrimary == null) break;
                        if (IsInTunTransitionOrGraceWindow) continue;

                        // 1. Check if sing-box exited unexpectedly
                        if (!IsLocalTunProcessAlive)
                        {
                            var delay = _tunBackoff.NextDelay();
                            LogService.Warn($"[Watchdog] sing-box exited unexpectedly -> recovering after {delay.TotalSeconds:0}s backoff...");
                            await Task.Delay(delay, ct);
                            await RestartActiveTunForRecoveryAsync("Watchdog: sing-box exited");
                            continue;
                        }

                        // 2. Check if VM LAN IP changed while Allow LAN Clients is active -> auto-rebind & refresh firewall rule
                        if (Store.Settings.AllowLanClients &&
                            TryDetectValidRfc1918LanIpv4(out var currentLanIp) &&
                            !string.IsNullOrWhiteSpace(_activeLanBindIp) &&
                            !string.Equals(currentLanIp, _activeLanBindIp, StringComparison.OrdinalIgnoreCase))
                        {
                            LogService.Warn($"[Watchdog] VM LAN IP changed ({_activeLanBindIp} -> {currentLanIp}) -> rebinding LAN Share & firewall...");
                            await RestartActiveTunForRecoveryAsync($"VM LAN IP changed ({_activeLanBindIp} -> {currentLanIp})");
                            continue;
                        }

                        // 3. Probe active tunnel connectivity, live RX bytes, and (every 3rd tick = 60s or on 1st tick) Roblox/Discord TLS!
                        probeTickCount++;
                        bool runAppTlsProbe = Store.Settings.Mode == VpnTunnelMode.FullTunnel && (probeTickCount == 1 || probeTickCount % 3 == 0);
                        var probe = await ProbeActiveTunnelHealthAsync(TunClashApiPort, _tunApiSecret, checkAppTls: runAppTlsProbe, ct);

                        // 4. Anti-zombie + Russian TSPU WireGuard Handshake Block Detector:
                        // If ICMP ping to the server succeeds (e.g. 156 ms) while standard WireGuard has 0 B RX / fails handshake,
                        // surface an explicit TSPU diagnostic warning instead of leaving the user guessing!
                        if (!probe.ConnectivityOk)
                        {
                            zombieStreak++;
                            if (_activeTunCurrentNode?.Protocol == VpnProtocolType.WireGuard &&
                                _activeTunCurrentUnified != null &&
                                probe.TotalRxBytes == 0)
                            {
                                var (icmpOk, icmpMs) = await ProbeEndpointPingAsync(_activeTunCurrentUnified.EndpointHost, ct);
                                if (icmpOk)
                                {
                                    _lastDiagnosticWarning = $"ICMP ping reached {_activeTunCurrentUnified.EndpointHost} ({icmpMs} ms) but WireGuard handshake timed out (0 B RX). {TspuWireGuardBlockedWarning}";
                                    LogService.Warn($"[TSPU Detector] {_lastDiagnosticWarning}");
                                    WriteServiceStateFile();
                                    StatusChanged?.Invoke(_lastDiagnosticWarning);
                                    PublishTelemetrySnapshot(0, 0, 0, 0, 0);
                                }
                            }

                            if ((probe.TotalRxBytes == 0 && zombieStreak >= 1) || zombieStreak >= 2)
                            {
                                zombieStreak = 0;
                                var delay = _tunBackoff.NextDelay();
                                LogService.Warn($"[Anti-Zombie] Tunnel failed probe (RX={probe.TotalRxBytes} B) -> recovering after {delay.TotalSeconds:0}s backoff...");
                                await Task.Delay(delay, ct);
                                if (ct.IsCancellationRequested) break;
                                await RestartActiveTunForRecoveryAsync(probe.TotalRxBytes == 0 ? "Anti-zombie 0-RX recovery" : "Watchdog dead-tunnel recovery");
                                continue;
                            }
                        }
                        else
                        {
                            zombieStreak = 0;
                            if (!string.IsNullOrEmpty(_lastDiagnosticWarning))
                            {
                                _lastDiagnosticWarning = string.Empty;
                                WriteServiceStateFile();
                            }
                            if (Environment.TickCount64 - _lastHealthySinceTick >= 30000)
                            {
                                _tunBackoff.Reset();
                            }
                        }

                        // 5. Roblox HTTPS TLS probe failover guard (prevents silently landing on a Roblox-blocked NL exit IP!)
                        if (runAppTlsProbe && probe.ConnectivityOk && _activeTunCurrentNode != null && _activeTunPrimary.BackupProfileIds.Count > 0)
                        {
                            var rbxDecision = _tunFailover.EvaluateRobloxTlsProbe(
                                connectivityOk: probe.ConnectivityOk,
                                robloxTlsOk: probe.RobloxOk,
                                primaryId: _activeTunPrimary.Id,
                                activeNodeId: _activeTunCurrentNode.Id,
                                backupIds: _activeTunPrimary.BackupProfileIds,
                                nowUtc: DateTime.UtcNow);

                            if (rbxDecision.Action != FailoverAction.None)
                            {
                                await ApplyFailoverDecisionAsync(rbxDecision);
                                continue;
                            }
                            if (!probe.RobloxOk && !string.IsNullOrWhiteSpace(rbxDecision.Reason))
                            {
                                LogService.Warn($"[Roblox TLS Watchdog] {rbxDecision.Reason}");
                            }
                        }

                        if (_activeTunPrimary.FailoverStrategy != FailoverStrategy.SingleSessionStandby) continue;
                        if (_activeTunPrimary.BackupProfileIds.Count == 0) continue;

                        var decision = _tunFailover.EvaluateActiveProbe(
                            probe.ConnectivityOk, probe.LatencyMs, _activeTunPrimary.BackupProfileIds, DateTime.UtcNow);

                        if (decision.Action != FailoverAction.None)
                        {
                            await ApplyFailoverDecisionAsync(decision);
                            continue;
                        }

                        // Auto-failback check after cooldown (default 12 min so 10-min Proton WG session expires cleanly!)
                        if (_tunFailover.IsFailbackProbeDue(DateTime.UtcNow) &&
                            !_tunFailover.IsNodeRobloxBlocked(_activeTunPrimary.Id, DateTime.UtcNow) &&
                            Store.TryLoadUnifiedProfile(_activeTunPrimary, out var pUnified, out _) && pUnified != null)
                        {
                            var (pReachable, pPing) = await ProbeEndpointPingAsync(pUnified.EndpointHost, ct);
                            var fbDecision = _tunFailover.EvaluatePrimaryFailbackProbe(pReachable, pPing, probe.LatencyMs, DateTime.UtcNow);
                            if (fbDecision.Action == FailoverAction.FailbackToPrimary)
                            {
                                await ApplyFailoverDecisionAsync(fbDecision);
                            }
                        }
                    }
                    catch (OperationCanceledException) { break; }
                    catch (Exception ex)
                    {
                        LogService.Warn($"Watchdog monitor warning: {ex.Message}");
                    }
                }
            }, ct);
        }

        private async Task ApplyFailoverDecisionAsync(FailoverDecision decision)
        {
            if (_activeTunPrimary == null) return;
            await _tunLifecycleGate.WaitAsync();
            _isTunTransitioning = true;
            try
            {
                if (decision.Action == FailoverAction.FailbackToPrimary)
                {
                    if (Store.TryLoadUnifiedProfile(_activeTunPrimary, out var pUnified, out _) && pUnified != null)
                    {
                        LogService.Info($"[Failover] {decision.Reason}");
                        _activeTunCurrentNode = _activeTunPrimary;
                        _activeTunCurrentUnified = pUnified;
                        _lastSwitchReason = decision.Reason;
                        _lastSwitchAtUtc = DateTime.UtcNow;
                        await LaunchTunProcessLockedAsync(_activeTunPrimary, _activeTunPrimary, pUnified, dropKillSwitchFirst: false);
                        WriteServiceStateFile();
                        StatusChanged?.Invoke($"Returned to Primary: {_activeTunPrimary.DisplayName}");
                        PublishTelemetrySnapshot(0, 0, 0, 0, 0);
                    }
                }
                else if (decision.Action == FailoverAction.SwitchToBackup &&
                         decision.TargetBackupIndex >= 0 &&
                         decision.TargetBackupIndex < _activeTunPrimary.BackupProfileIds.Count)
                {
                    var bak = Store.FindById(_activeTunPrimary.BackupProfileIds[decision.TargetBackupIndex]);
                    if (bak != null && Store.TryLoadUnifiedProfile(bak, out var bUnified, out _) && bUnified != null)
                    {
                        LogService.Warn($"[Failover] {decision.Reason} -> Switching cleanly to Backup #{decision.TargetBackupIndex + 1} ({bak.DisplayName})...");
                        _activeTunCurrentNode = bak;
                        _activeTunCurrentUnified = bUnified;
                        _lastSwitchReason = decision.Reason;
                        _lastSwitchAtUtc = DateTime.UtcNow;
                        await LaunchTunProcessLockedAsync(_activeTunPrimary, bak, bUnified, dropKillSwitchFirst: false);
                        WriteServiceStateFile();
                        StatusChanged?.Invoke($"Switched to Backup #{decision.TargetBackupIndex + 1}: {bak.DisplayName}");
                        PublishTelemetrySnapshot(0, 0, 0, 0, 0);
                    }
                }
            }
            finally
            {
                _isTunTransitioning = false;
                ExtendNetEventGraceWindow(12000);
                _tunLifecycleGate.Release();
            }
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

            // Mode C Mutual Exclusion: Smart Firefox Bridge (Host PC) automatically disables Inside VM Allow LAN Clients!
            var (disabledOther, exclusionNotice) = ModeCMutualExclusion.Apply(Store.Settings, ModeCFeature.HostSmartFirefoxBridge);
            if (disabledOther)
            {
                LogService.Info($"[Mode C Guard] {exclusionNotice}");
                if (!_bridgeOnlyNoFirewall)
                {
                    RemoveLanShareFirewallRule();
                    _firewallSync.MarkLanShareApplied(false, 0, "", "");
                }
            }

            await StopSmartFirefoxBridgeAsync();

            Store.Settings.SmartBridgeEnabled = true;
            Store.Settings.AllowLanClients = false;
            Store.Save();

            _bridgeState.Reset();
            _bridgeMonitorCts = new CancellationTokenSource();
            var ct = _bridgeMonitorCts.Token;

            if (!_bridgeOnlyNoFirewall && _firewallSync.NeedsSingBoxAllowUpdate(sbExe))
            {
                EnsureSingBoxFirewallAllowed(sbExe);
                _firewallSync.MarkSingBoxAllowApplied(sbExe);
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

            // Resolve local fallback profile (WireGuard, AmneziaWG, VLESS+Reality, or Hysteria2)
            var fallbackPrimary = Store.FindById(Store.Settings.SmartBridgeFallbackProfileId)
                                  ?? Store.FindById(Store.Settings.SelectedProfileId);
            ParsedAnyVpnProfile? fallbackUnified = null;
            VpnProfileRecord? fallbackActiveNode = fallbackPrimary;
            bool fallbackReady = false;
            if (fallbackPrimary != null && Store.TryLoadUnifiedProfile(fallbackPrimary, out var parsedPrimary, out _) && parsedPrimary != null)
            {
                fallbackUnified = parsedPrimary;
                fallbackReady = true;
                if (_bridgeFailover.IsOnBackup &&
                    _bridgeFailover.ActiveBackupIndex >= 0 &&
                    _bridgeFailover.ActiveBackupIndex < fallbackPrimary.BackupProfileIds.Count)
                {
                    var bak = Store.FindById(fallbackPrimary.BackupProfileIds[_bridgeFailover.ActiveBackupIndex]);
                    if (bak != null && Store.TryLoadUnifiedProfile(bak, out var bakUnified, out _) && bakUnified != null)
                    {
                        fallbackActiveNode = bak;
                        fallbackUnified = bakUnified;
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
            DisposeBridgeAwgProxy();

            switch (nextRoute)
            {
                case SmartBridgeRouteState.VmProxy:
                    _activeBridgePrimary = null;
                    _activeBridgeCurrentNode = null;
                    _activeBridgeCurrentUnified = null;
                    configJson = SingBoxConfigBuilder.BuildSmartBridgeVmProxyJson(
                        localPort, vmHost, vmPort, BridgeClashApiPort, _bridgeApiSecret);
                    _lastSwitchReason = prevRoute == SmartBridgeRouteState.LocalWireGuard
                        ? $"VM Proxy {vmHost}:{vmPort} came back online (local WG stopped cleanly)"
                        : $"Forwarding 127.0.0.1:{localPort} -> VM Proxy {vmHost}:{vmPort} (local WG idle)";
                    break;

                case SmartBridgeRouteState.LocalWireGuard when fallbackUnified != null:
                    _activeBridgePrimary = fallbackPrimary;
                    _activeBridgeCurrentNode = fallbackActiveNode;
                    _activeBridgeCurrentUnified = fallbackUnified;
                    if (fallbackUnified.SingBoxOutbound != null &&
                        (fallbackUnified.Protocol == VpnProtocolType.VlessReality || fallbackUnified.Protocol == VpnProtocolType.Hysteria2))
                    {
                        configJson = SingBoxConfigBuilder.BuildSmartBridgeObfuscatedJson(
                            localPort, fallbackUnified.SingBoxOutbound, BridgeClashApiPort, _bridgeApiSecret);
                    }
                    else
                    {
                        var wgCfg = fallbackUnified.WireGuard!;
                        (string Host, int Port)? epOverride = null;
                        var awgP = AmneziaWgParams.FromWireGuardConfig(wgCfg);
                        if (awgP.IsEnabled)
                        {
                            _activeBridgeAwgProxy = new AmneziaWgUdpObfuscatorProxy(wgCfg.EndpointHost, wgCfg.EndpointPort, awgP);
                            epOverride = ("127.0.0.1", _activeBridgeAwgProxy.LocalPort);
                        }
                        configJson = SingBoxConfigBuilder.BuildSmartBridgeLocalWgJson(
                            localPort, wgCfg, Store.Settings.Mtu, BridgeClashApiPort, _bridgeApiSecret, epOverride);
                    }
                    _lastSwitchReason = vmConfigured
                        ? $"VM Proxy offline -> Local Userspace [{fallbackActiveNode?.ProtocolBadge}] ({fallbackActiveNode?.DisplayName})"
                        : $"Local Userspace [{fallbackActiveNode?.ProtocolBadge}] ({fallbackActiveNode?.DisplayName})";
                    break;

                default:
                    _activeBridgePrimary = null;
                    _activeBridgeCurrentNode = null;
                    _activeBridgeCurrentUnified = null;
                    configJson = SingBoxConfigBuilder.BuildSmartBridgeFailClosedJson(
                        localPort, BridgeClashApiPort, _bridgeApiSecret);
                    _lastSwitchReason = "FAIL-CLOSED: VM Proxy & Local fallback unavailable — blocking Firefox to prevent ISP IP leak!";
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
                DisposeBridgeAwgProxy();
                _bridgeState.Reset();
                _activeBridgePrimary = null;
                _activeBridgeCurrentNode = null;
                _activeBridgeCurrentUnified = null;
                if (!IsTunRunning) _connectedSinceUtc = null;
            });

            Store.Settings.SmartBridgeEnabled = false;
            Store.Save();
            StatusChanged?.Invoke("Smart Firefox Bridge stopped.");
            PublishTelemetrySnapshot(0, 0, 0, 0, 0);
        }

        public void EmergencyStopAllSync()
        {
            RemoveInProcessPowerNetworkHooks();
            try { _telemetryCts?.Cancel(); } catch { }
            try { _tunMonitorCts?.Cancel(); } catch { }
            try { _bridgeMonitorCts?.Cancel(); } catch { }

            // If RyanVPN is running as the 24/7 Windows Service, closing the GUI MUST leave it running untouched!
            bool keep24x7ServiceAlive = !_isServiceHost && IsVpnServiceRunning;

            if (!keep24x7ServiceAlive)
            {
                StopProcessSafe(ref _tunProcess);
                DisposeTunAwgProxies();
            }
            StopProcessSafe(ref _bridgeProcess);
            DisposeBridgeAwgProxy();

            if (!_bridgeOnlyNoFirewall && !keep24x7ServiceAlive)
            {
                RemoveKillSwitchRules();
                RemoveLanShareFirewallRule();
                _firewallSync.InvalidateAll();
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
                var role = _isRecovering
                    ? "Recovering"
                    : (_tunFailover.IsOnBackup
                        ? $"24/7 Backup #{_tunFailover.ActiveBackupIndex + 1}"
                        : (_activeTunPrimary?.FailoverStrategy == FailoverStrategy.SeamlessUrlTest ? "24/7 Auto" : "24/7 Always-On"));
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
                    ActiveEndpoint = _activeTunCurrentUnified?.EndpointDisplay ?? string.Empty,
                    LanShareAddress = Store.Settings.AllowLanClients && !string.IsNullOrWhiteSpace(_activeLanBindIp)
                        ? $"{_activeLanBindIp}:{Store.Settings.LanProxyPort}"
                        : (Store.Settings.AllowLanClients && TryDetectValidRfc1918LanIpv4(out var lanIp)
                            ? $"{lanIp}:{Store.Settings.LanProxyPort}"
                            : string.Empty),
                    Mode = Store.Settings.Mode,
                    ConnectedSinceUtc = _connectedSinceUtc,
                    LastSwitchReason = _isRecovering ? _recoveryStatus : _lastSwitchReason,
                    LastSwitchAtUtc = _lastSwitchAtUtc,
                    Recovering = _isRecovering,
                    RecoveryStatus = _recoveryStatus,
                    DiagnosticWarning = _lastDiagnosticWarning,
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

            bool isRecovering = _isRecovering;
            string recoveryStatus = _recoveryStatus;
            string diagWarning = _lastDiagnosticWarning;

            if (IsLocalTunProcessAlive && _activeTunCurrentNode != null)
            {
                activeRole = _isRecovering
                    ? "Recovering"
                    : (_tunFailover.IsOnBackup
                        ? $"Backup #{_tunFailover.ActiveBackupIndex + 1}"
                        : (_activeTunPrimary?.FailoverStrategy == FailoverStrategy.SeamlessUrlTest ? "Auto (urltest)" : "Primary"));
                activeName = $"{_activeTunCurrentNode.FlagEmoji} [{_activeTunCurrentNode.ProtocolBadge}] {_activeTunCurrentNode.DisplayName}";
                activeEndpoint = _activeTunCurrentUnified?.EndpointDisplay ?? "";
                lanShareAddr = Store.Settings.AllowLanClients
                    ? (!string.IsNullOrWhiteSpace(_activeLanBindIp)
                        ? $"{_activeLanBindIp}:{Store.Settings.LanProxyPort}"
                        : (TryDetectValidRfc1918LanIpv4(out var liveLan) ? $"{liveLan}:{Store.Settings.LanProxyPort}" : string.Empty))
                    : string.Empty;
            }
            else if (IsVpnServiceRunning)
            {
                var svcState = ReadServiceStateFile();
                isRecovering = svcState?.Recovering ?? false;
                recoveryStatus = svcState?.RecoveryStatus ?? string.Empty;
                diagWarning = svcState?.DiagnosticWarning ?? _lastDiagnosticWarning;
                activeRole = isRecovering ? "Recovering" : (svcState?.ActiveNodeRole ?? "24/7 Always-On");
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
                        ? $"{_activeBridgeCurrentNode.FlagEmoji} [{_activeBridgeCurrentNode.ProtocolBadge}] {_activeBridgeCurrentNode.DisplayName}"
                        : "Local Fallback",
                    SmartBridgeRouteState.FailClosedReject => "FAIL-CLOSED (Blocked)",
                    _ => "Starting..."
                };
                activeEndpoint = _bridgeState.CurrentRoute == SmartBridgeRouteState.VmProxy
                    ? Store.Settings.SmartBridgeVmProxyEndpoint
                    : (_activeBridgeCurrentUnified?.EndpointDisplay ?? "");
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
                LanShareAddress = lanShareAddr,
                IsRecovering = isRecovering,
                RecoveryStatus = recoveryStatus,
                DiagnosticWarning = diagWarning
            });
        }

        // ==================== SERVER HEALTH PROBER & LIVE LEAK CHECKER ====================

        public async Task<List<ServerHealthResult>> TestAllProfilesHealthAsync(CancellationToken ct = default)
        {
            var tasks = Store.Settings.Profiles.Select(async prof =>
            {
                if (!Store.TryLoadUnifiedProfile(prof, out var unified, out _) || unified == null)
                {
                    return new ServerHealthResult
                    {
                        ProfileId = prof.Id,
                        Reachable = false,
                        Grade = ServerLoadGrade.HighLoadOrOffline,
                        Summary = "Invalid config file"
                    };
                }

                // For VLESS+Reality (TCP), run real TCP handshake timing to EndpointHost:EndpointPort!
                // For WireGuard / AmneziaWG / Hysteria2 (UDP), measure ICMP ping AND report honestly that
                // ICMP ping does NOT prove UDP WireGuard handshake passes ISP/TSPU DPI!
                var samples = new List<int>();
                int attempts = 3;
                bool testedTcpPort = unified.Protocol == VpnProtocolType.VlessReality;

                for (int i = 0; i < attempts; i++)
                {
                    if (testedTcpPort)
                    {
                        var swTcp = Stopwatch.StartNew();
                        bool okTcp = await ProbeTcpConnectAsync(unified.EndpointHost, unified.EndpointPort, 2200, ct);
                        swTcp.Stop();
                        if (okTcp) samples.Add(Math.Max(1, (int)swTcp.ElapsedMilliseconds));
                    }
                    else
                    {
                        var (ok, ms) = await ProbeEndpointPingAsync(unified.EndpointHost, ct);
                        if (ok) samples.Add(ms);
                    }
                    if (i < attempts - 1) await Task.Delay(80, ct);
                }

                if (samples.Count == 0)
                {
                    return new ServerHealthResult
                    {
                        ProfileId = prof.Id,
                        Endpoint = unified.EndpointDisplay,
                        Reachable = false,
                        PacketLossPct = 100,
                        Grade = ServerLoadGrade.HighLoadOrOffline,
                        Summary = testedTcpPort
                            ? $"TCP {unified.EndpointPort} unreachable"
                            : "Unreachable / ICMP blocked"
                    };
                }

                int avgMs = (int)Math.Round(samples.Average());
                int jitter = samples.Count > 1 ? (samples.Max() - samples.Min()) : 0;
                int loss = (int)Math.Round((attempts - samples.Count) * 100.0 / attempts);

                // Check if this exact profile is currently active in-tunnel so we can report real handshake verification!
                bool isCurrentlyActive = IsTunRunning && _activeTunCurrentNode != null &&
                    _activeTunCurrentNode.Id.Equals(prof.Id, StringComparison.OrdinalIgnoreCase);
                bool activeHandshakeVerified = false;
                bool suspectedTspuWgBlock = false;
                if (isCurrentlyActive && IsLocalTunProcessAlive)
                {
                    var liveProbe = await ProbeActiveTunnelHealthAsync(TunClashApiPort, _tunApiSecret, checkAppTls: false, ct);
                    activeHandshakeVerified = liveProbe.ConnectivityOk;
                    if (!liveProbe.ConnectivityOk && unified.Protocol == VpnProtocolType.WireGuard)
                    {
                        suspectedTspuWgBlock = true;
                    }
                }

                if (suspectedTspuWgBlock)
                {
                    return new ServerHealthResult
                    {
                        ProfileId = prof.Id,
                        Endpoint = unified.EndpointDisplay,
                        Reachable = false,
                        PingMs = avgMs,
                        JitterMs = jitter,
                        PacketLossPct = loss,
                        HandshakeTested = true,
                        HandshakeSucceeded = false,
                        SuspectedTspuWireGuardBlock = true,
                        DiagnosticWarning = TspuWireGuardBlockedWarning,
                        Grade = ServerLoadGrade.HighLoadOrOffline,
                        Summary = $"ICMP {avgMs} ms OK, but WireGuard handshake BLOCKED — {TspuWireGuardBlockedWarning}"
                    };
                }

                if (unified.Protocol == VpnProtocolType.WireGuard && !activeHandshakeVerified)
                {
                    // HONEST TESTER (Phase 2): NEVER claim standard WireGuard is "Fast / Low Load" from ICMP ping alone!
                    var honestGrade = (loss > 0 || avgMs > 220 || jitter > 60)
                        ? ServerLoadGrade.HighLoadOrOffline
                        : ServerLoadGrade.ModerateLoad;
                    return new ServerHealthResult
                    {
                        ProfileId = prof.Id,
                        Endpoint = unified.EndpointDisplay,
                        Reachable = true,
                        PingMs = avgMs,
                        JitterMs = jitter,
                        PacketLossPct = loss,
                        HandshakeTested = false,
                        HandshakeSucceeded = false,
                        Grade = honestGrade,
                        Summary = $"ICMP Ping: {avgMs} ms (jitter {jitter} ms) • WG handshake untested (RU/TSPU may drop UDP WG)"
                    };
                }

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

                string protoTag = unified.Protocol switch
                {
                    VpnProtocolType.VlessReality => $"TCP {unified.EndpointPort} OK • VLESS+Reality",
                    VpnProtocolType.Hysteria2 => $"Ping OK • Hysteria2",
                    VpnProtocolType.AmneziaWG => $"Ping OK • AmneziaWG (TSPU safe)",
                    _ => "WG Handshake Verified"
                };

                return new ServerHealthResult
                {
                    ProfileId = prof.Id,
                    Endpoint = unified.EndpointDisplay,
                    Reachable = true,
                    PingMs = avgMs,
                    JitterMs = jitter,
                    PacketLossPct = loss,
                    HandshakeTested = testedTcpPort || activeHandshakeVerified,
                    HandshakeSucceeded = testedTcpPort || activeHandshakeVerified,
                    Grade = grade,
                    Summary = $"{avgMs} ms (jitter {jitter} ms) • {protoTag} • {loadText}"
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

        private readonly record struct TunnelHealthProbe(
            bool ConnectivityOk,
            int LatencyMs,
            long TotalRxBytes,
            bool DiscordOk,
            bool RobloxOk);

        private static async Task<TunnelHealthProbe> ProbeActiveTunnelHealthAsync(
            int clashPort, string secret, bool checkAppTls, CancellationToken ct)
        {
            long rxTotal = 0;
            bool reachable = false;
            int latencyMs = 0;

            using var apiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };

            // 1. Read real downloadTotal from Clash API (works even in headless 24/7 Service mode!)
            try
            {
                using var cReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{clashPort}/connections");
                if (!string.IsNullOrEmpty(secret))
                    cReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {secret}");
                using var cResp = await apiHttp.SendAsync(cReq, ct);
                if (cResp.IsSuccessStatusCode)
                {
                    var body = await cResp.Content.ReadAsStringAsync(ct);
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("downloadTotal", out var dlEl))
                        rxTotal = dlEl.GetInt64();
                }
            }
            catch { }

            // 2. General connectivity & latency via Clash API delay test (supports wg-active and proxy-active!)
            var sw = Stopwatch.StartNew();
            foreach (var proxyTag in new[] { "wg-active", "proxy-active", "proxy-auto" })
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get,
                        $"http://127.0.0.1:{clashPort}/proxies/{proxyTag}/delay?url=https%3A%2F%2Fwww.gstatic.com%2Fgenerate_204&timeout=3500");
                    if (!string.IsNullOrEmpty(secret))
                        req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {secret}");
                    using var resp = await apiHttp.SendAsync(req, ct);
                    sw.Stop();
                    if (resp.IsSuccessStatusCode)
                    {
                        var body = await resp.Content.ReadAsStringAsync(ct);
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("delay", out var dEl) && dEl.GetInt32() > 0)
                        {
                            reachable = true;
                            latencyMs = dEl.GetInt32();
                            break;
                        }
                    }
                }
                catch { }
            }

            // Fallback lightweight HTTPS 204 probe
            if (!reachable)
            {
                try
                {
                    sw.Restart();
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
                    using var resp = await http.GetAsync("https://www.gstatic.com/generate_204", ct);
                    sw.Stop();
                    reachable = (int)resp.StatusCode is >= 200 and < 400;
                    latencyMs = (int)sw.ElapsedMilliseconds;
                }
                catch { }
            }

            // 3. Optional lightweight HTTPS TLS probes to Roblox & Discord (detects Roblox edge TLS reset / curl 35!)
            bool discordOk = reachable;
            bool robloxOk = reachable;
            if (reachable && checkAppTls)
            {
                var rbxTask = ProbeHttpsTlsHandshakeAsync("https://www.roblox.com/", ct);
                var dscTask = ProbeHttpsTlsHandshakeAsync("https://discord.com/", ct);
                await Task.WhenAll(rbxTask, dscTask);
                robloxOk = rbxTask.Result;
                discordOk = dscTask.Result;
            }

            return new TunnelHealthProbe(reachable, latencyMs, rxTotal, discordOk, robloxOk);
        }

        private static async Task<bool> ProbeHttpsTlsHandshakeAsync(string url, CancellationToken ct)
        {
            try
            {
                using var handler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    ConnectTimeout = TimeSpan.FromSeconds(4),
                    PooledConnectionLifetime = TimeSpan.Zero
                };
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
                using var req = new HttpRequestMessage(HttpMethod.Head, url);
                req.Headers.TryAddWithoutValidation("User-Agent", "RyanPrivacy-HealthProbe/4.1");
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                // Any HTTP status code proves TLS handshake completed cleanly (unlike curl 35 / SSL reset)
                return (int)resp.StatusCode is >= 100 and < 600;
            }
            catch
            {
                return false;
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
                // ArgumentList safely preserves spaces, Unicode & Cyrillic characters (e.g. C:\Users\KDFX Modes\...)
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Path.GetDirectoryName(configPath) ?? AppDomain.CurrentDomain.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("run");
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(configPath);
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

        private static void ApplyLanShareFirewallRule(int port, string remoteScope, string? localBindIp = null)
        {
            var localArg = !string.IsNullOrWhiteSpace(localBindIp) && SingBoxConfigBuilder.IsValidRfc1918LanBindIp(localBindIp)
                ? $" localip={localBindIp.Trim()}"
                : string.Empty;
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{LanShareRuleName}\" dir=in action=allow protocol=TCP localport={port}{localArg} remoteip={remoteScope} profile=any enable=yes",
                8000);
        }

        private static void RemoveLanShareFirewallRule()
        {
            CommandRunner.Run("netsh.exe", $"advfirewall firewall delete rule name=\"{LanShareRuleName}\"", 6000);
        }

        private string KillSwitchFlagPath => Path.Combine(RuntimeDir, "killswitch_active.flag");

        private static void DeleteKillSwitchAllowRulesOnly()
        {
            foreach (var suffix in new[] { "Allow SingBox", "Allow LAN", "Allow LAN In", "Allow TUN", "Allow DHCP", "Allow DHCP In", "Allow WG" })
            {
                CommandRunner.Run("netsh.exe", $"advfirewall firewall delete rule name=\"{KillSwitchRulePrefix} {suffix}\"", 6000);
            }
        }

        private void ApplyKillSwitchRules(string sbExe, List<(string Host, int Port)> allowedEndpoints)
        {
            // Real Windows Firewall Kill Switch (used strictly in Full Tunnel / VM mode):
            // Allows sing-box.exe, RFC1918/loopback LAN (both OUT + IN so Host<->VM LAN proxy & VMware NAT work!),
            // TUN interface subnets, DHCP OUT (68->67 + broadcast) + DHCP IN (67->68), and WireGuard endpoints,
            // while setting Default Outbound = Block so zero non-VPN internet traffic leaks!
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow SingBox\" dir=out action=allow program=\"{sbExe}\" profile=any enable=yes", 8000);
            var selfExe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(selfExe) && File.Exists(selfExe) && _activeTunAwgProxies.Count > 0)
            {
                // Allow our in-process AmneziaWG local UDP obfuscator relay to reach the remote server
                CommandRunner.Run("netsh.exe",
                    $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow SingBox\" dir=out action=allow program=\"{selfExe}\" profile=any enable=yes", 8000);
            }
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow LAN\" dir=out action=allow remoteip=127.0.0.0/8,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,255.255.255.255 profile=any enable=yes", 8000);
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow LAN In\" dir=in action=allow remoteip=127.0.0.0/8,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16 profile=any enable=yes", 8000);
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow TUN\" dir=out action=allow localip=172.19.0.0/30,fdfe:dcba:9876::/126 profile=any enable=yes", 8000);
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow DHCP\" dir=out action=allow protocol=UDP localport=68 remoteport=67 profile=any enable=yes", 8000);
            CommandRunner.Run("netsh.exe",
                $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow DHCP In\" dir=in action=allow protocol=UDP localport=68 remoteport=67 profile=any enable=yes", 8000);
            foreach (var (host, port) in allowedEndpoints.Distinct())
            {
                if (IPAddress.TryParse(host, out _))
                {
                    CommandRunner.Run("netsh.exe",
                        $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow WG\" dir=out action=allow protocol=UDP remoteip={host} remoteport={port} profile=any enable=yes", 8000);
                    CommandRunner.Run("netsh.exe",
                        $"advfirewall firewall add rule name=\"{KillSwitchRulePrefix} Allow WG\" dir=out action=allow protocol=TCP remoteip={host} remoteport={port} profile=any enable=yes", 8000);
                }
            }
            Directory.CreateDirectory(RuntimeDir);
            File.WriteAllText(KillSwitchFlagPath, DateTime.UtcNow.ToString("O"));
            CommandRunner.Run("netsh.exe", "advfirewall set allprofiles firewallpolicy blockinbound,blockoutbound", 8000);
            LogService.Info("RyanVPN Kill Switch activated (LAN + DHCP IN/OUT + TUN + WireGuard allowed; non-VPN outbound blocked).");
        }

        private void RemoveKillSwitchRules()
        {
            // Always restore allowoutbound if flag exists, any Kill Switch rule exists, OR policy is stuck in BlockOutbound!
            bool needsPolicyReset = File.Exists(KillSwitchFlagPath);
            if (!needsPolicyReset)
            {
                var q = CommandRunner.Run("netsh.exe", $"advfirewall firewall show rule name=\"{KillSwitchRulePrefix} Allow SingBox\"", 4000);
                needsPolicyReset = q.ExitCode == 0;
            }
            if (!needsPolicyReset)
            {
                var pol = CommandRunner.Run("netsh.exe", "advfirewall show allprofiles firewallpolicy", 4000);
                needsPolicyReset = pol.CombinedOutput.Contains("BlockOutbound", StringComparison.OrdinalIgnoreCase);
            }
            if (needsPolicyReset)
            {
                CommandRunner.Run("netsh.exe", "advfirewall set allprofiles firewallpolicy blockinbound,allowoutbound", 8000);
                try { if (File.Exists(KillSwitchFlagPath)) File.Delete(KillSwitchFlagPath); } catch { }
            }
            DeleteKillSwitchAllowRulesOnly();
            // Clean up any stale orphan TUN default routes
            CommandRunner.Run("route.exe", "delete 0.0.0.0 mask 0.0.0.0 172.19.0.1", 4000);
            CommandRunner.Run("route.exe", "delete 0.0.0.0 mask 0.0.0.0 172.19.0.2", 4000);
            _firewallSync.MarkKillSwitchApplied(false, string.Empty, Array.Empty<(string, int)>());
        }

        public void Dispose()
        {
            EmergencyStopAllSync();
        }
    }
}
