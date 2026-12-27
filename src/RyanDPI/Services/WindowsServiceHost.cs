using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RyanDPI.Services
{
    /// <summary>
    /// Lightweight Win32 Service Control Manager (SCM) host allowing RyanDPI.exe --service-usque
    /// to run usque.exe (Cloudflare WARP MASQUE SOCKS5 TCP+UDP tunnel) cleanly as the RyanDpiEngine
    /// Windows service with:
    ///   1. An RFC-1928 compliant local SOCKS5 UDP-Fix Bridge on 127.0.0.1:1082 -> usque on 127.0.0.1:1083.
    ///      ProxiFyre sends UDP ASSOCIATE with 0.0.0.0:0 (RFC 1928 wildcard), which usque v4.2.1's
    ///      strict associated-UDP check drops ("udp address ... is not associated with tcp"), breaking
    ///      Discord's DNS/QUIC/Voice/Go Live! The bridge binds a real ephemeral UDP port per association
    ///      and registers that exact 127.0.0.1:port with usque so 100% of ProxiFyre TCP & UDP works.
    ///   2. Live MASQUE connection health monitoring with automatic HTTP/3 (UDP/443) -> HTTP/2 (TCP/443)
    ///      fallback when an ISP drops QUIC UDP/443.
    ///   3. Rotating usque.log diagnostics next to usque.exe.
    /// </summary>
    public static class WindowsServiceHost
    {
        private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
        private const uint SERVICE_START_PENDING = 0x00000002;
        private const uint SERVICE_STOP_PENDING = 0x00000003;
        private const uint SERVICE_RUNNING = 0x00000004;
        private const uint SERVICE_STOPPED = 0x00000001;
        private const uint SERVICE_ACCEPT_STOP = 0x00000001;
        private const uint SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
        private const uint SERVICE_CONTROL_STOP = 0x00000001;
        private const uint SERVICE_CONTROL_INTERROGATE = 0x00000004;
        private const uint SERVICE_CONTROL_SHUTDOWN = 0x00000005;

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

        private delegate void ServiceMainDelegate(int argc, IntPtr argv);
        private delegate uint ServiceCtrlHandlerExDelegate(uint dwControl, uint dwEventType, IntPtr lpEventData, IntPtr lpContext);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct SERVICE_TABLE_ENTRY
        {
            public string? lpServiceName;
            public ServiceMainDelegate? lpServiceProc;
        }

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool StartServiceCtrlDispatcher([In] SERVICE_TABLE_ENTRY[] lpServiceTable);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr RegisterServiceCtrlHandlerEx(
            string lpServiceName, ServiceCtrlHandlerExDelegate lpHandlerProc, IntPtr lpContext);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetServiceStatus(IntPtr hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

        private static readonly ManualResetEventSlim StopEvent = new(false);
        private static IntPtr _statusHandle = IntPtr.Zero;
        private static SERVICE_STATUS _status;
        private static ServiceCtrlHandlerExDelegate? _ctrlHandlerRef;
        private static ServiceMainDelegate? _serviceMainRef;
        private static string _usqueExePath = string.Empty;
        private static string _usqueConfigPath = string.Empty;
        private static int _usquePort = 1082;
        private static int _internalUsquePort = 1083;
        private static int _psiphonSocksPort = 1084;
        private static int _psiphonH2ForwardPort = 1085;
        private static bool _runAsPsiphonMode = false;
        private static string _psiphonExePath = string.Empty;
        private static string _psiphonUsqueExePath = string.Empty;
        private static string _psiphonDataDir = string.Empty;
        private static Process? _childProcess;
        private static Process? _usqueChainProcess;
        private static readonly object ChildLock = new();
        private static readonly object UsqueChainLock = new();
        private static readonly object LogLock = new();
        private static string _usqueLogPath = string.Empty;
        private static UsqueSocks5Bridge? _bridge;
        private static PsiphonTcpForwarder? _h2Forwarder;
        private static readonly ManualResetEventSlim PsiphonConnectedEvent = new(false);
        private static volatile bool _psiphonRotateRequested = false;
        private static volatile bool _usqueMasqueConnected = false;
        private static long _lastNetChangeTick = 0;
        private static volatile bool _networkRebindRequested = false;
        private static string _vpnServiceDataDir = string.Empty;
        private static string _winwsExePath = string.Empty;
        private static string _winwsArgsFilePath = string.Empty;
        private static RyanDPI.Vpn.RyanVpnController? _vpnServiceController;
        private static volatile bool _vpnRebindRequested = false;
        private static volatile bool _vpnPowerResumeRequested = false;
        private static long _lastVpnNetChangeTick = 0;

        /// <summary>
        /// Pure, unit-testable orphaned-service guard: if the main RyanPrivacy.exe binary (or staged engine
        /// executable) has been deleted/quarantined from disk, the background service MUST exit cleanly
        /// instead of looping forever or keeping WinDivert handles locked.
        /// </summary>
        public static bool ShouldExitBecauseHostBinaryMissing(string? hostExePath, string? workerExePath = null)
        {
            if (string.IsNullOrWhiteSpace(hostExePath) || !File.Exists(hostExePath))
                return true;
            if (!string.IsNullOrWhiteSpace(workerExePath) && !File.Exists(workerExePath))
                return true;
            return false;
        }

        private static bool IsOwnHostBinaryMissing(string? workerExePath = null) =>
            ShouldExitBecauseHostBinaryMissing(Environment.ProcessPath, workerExePath);

        private const string CloudflareMasqueH2Ipv4 = "162.159.198.2";
        private const int CloudflareMasqueH2Port = 443;

        private static readonly string[] PsiphonNonBrRegions = { "US", "CA", "GB", "NL", "DE" };

        private const string PsiphonRemoteServerListPublicKey =
            "MIICIDANBgkqhkiG9w0BAQEFAAOCAg0AMIICCAKCAgEAt7Ls+/39r+T6zNW7GiVpJfzq/xvL9SBH5rIFnk0RXYEYavax3WS6HOD35eTAqn8AniOwiH+DOkvgSKF2caqk/y1dfq47Pdymtwzp9ikpB1C5OfAysXzBiwVJlCdajBKvBZDerV1cMvRzCKvKwRmvDmHgphQQ7WfXIGbRbmmk6opMBh3roE42KcotLFtqp0RRwLtcBRNtCdsrVsjiI1Lqz/lH+T61sGjSjQ3CHMuZYSQJZo/KrvzgQXpkaCTdbObxHqb6/+i1qaVOfEsvjoiyzTxJADvSytVtcTjijhPEV6XskJVHE1Zgl+7rATr/pDQkw6DPCNBS1+Y6fy7GstZALQXwEDN/qhQI9kWkHijT8ns+i1vGg00Mk/6J75arLhqcodWsdeG/M/moWgqQAnlZAGVtJI1OgeF5fsPpXu4kctOfuZlGjVZXQNW34aOzm8r8S0eVZitPlbhcPiR4gT/aSMz/wd8lZlzZYsje/Jr8u/YtlwjjreZrGRmG8KMOzukV3lLmMppXFMvl4bxv6YFEmIuTsOhbLTwFgh7KYNjodLj/LsqRVfwz31PgWQFTEPICV7GCvgVlPRxnofqKSjgTWI4mxDhBpVcATvaoBl1L/6WLbFvBsoAUBItWwctO2xalKxF5szhGm8lccoc5MZr8kfE0uxMgsxz4er68iCID+rsCAQM=";

        public static string BuildPsiphonConfigJson(string dataDir, int port, string egressRegion = "US")
        {
            var cfg = new Dictionary<string, object>
            {
                ["PropagationChannelId"] = "FFFFFFFFFFFFFFFF",
                ["SponsorId"] = "FFFFFFFFFFFFFFFF",
                ["ClientPlatform"] = "Windows",
                ["ClientVersion"] = "1",
                ["EgressRegion"] = string.IsNullOrWhiteSpace(egressRegion) ? "US" : egressRegion.Trim().ToUpperInvariant(),
                ["LocalSocksProxyPort"] = port > 0 ? port : 1082,
                ["DisableLocalHTTPProxy"] = true,
                ["EmitDiagnosticNotices"] = false,
                ["DataRootDirectory"] = dataDir,
                ["RemoteServerListUrl"] = "https://s3.amazonaws.com//psiphon/web/mjr4-p23r-puwl/server_list_compressed",
                ["RemoteServerListDownloadFilename"] = Path.Combine(dataDir, "server_list_compressed"),
                ["RemoteServerListSignaturePublicKey"] = PsiphonRemoteServerListPublicKey,
                ["EstablishTunnelTimeoutSeconds"] = 35
            };
            return JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
        }

        public static bool PatchUsqueConfigForLocalH2(string configPath)
        {
            try
            {
                if (!File.Exists(configPath)) return false;
                var node = JsonNode.Parse(File.ReadAllText(configPath));
                if (node is not JsonObject obj) return false;
                obj["endpoint_h2_v4"] = "127.0.0.1";
                var json = obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(configPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static int RunPsiphonService(string psiphonExePath, string usqueExePath, string dataDir, int port)
        {
            _runAsPsiphonMode = true;
            _psiphonExePath = psiphonExePath;
            _psiphonUsqueExePath = usqueExePath;
            _psiphonDataDir = string.IsNullOrWhiteSpace(dataDir)
                ? (Path.GetDirectoryName(psiphonExePath) ?? AppDomain.CurrentDomain.BaseDirectory)
                : dataDir;
            _usquePort = port > 0 ? port : 1082;
            _internalUsquePort = _usquePort + 1;
            _psiphonSocksPort = _usquePort + 2;
            _psiphonH2ForwardPort = _usquePort + 3;
            _usqueLogPath = Path.Combine(_psiphonDataDir, "psiphon.log");

            _serviceMainRef = ServiceMain;
            var table = new[]
            {
                new SERVICE_TABLE_ENTRY
                {
                    lpServiceName = RyanDpiEngineService.EngineServiceName,
                    lpServiceProc = _serviceMainRef
                },
                new SERVICE_TABLE_ENTRY
                {
                    lpServiceName = null,
                    lpServiceProc = null
                }
            };

            return StartServiceCtrlDispatcher(table) ? 0 : Marshal.GetLastWin32Error();
        }

        public static int RunUsqueService(string usqueExePath, string configPath, int port)
        {
            _runAsPsiphonMode = false;
            _usqueExePath = usqueExePath;
            _usqueConfigPath = configPath;
            _usquePort = port > 0 ? port : 1082;
            _internalUsquePort = _usquePort + 1;
            var workDir = Path.GetDirectoryName(_usqueConfigPath) ?? Path.GetDirectoryName(_usqueExePath) ?? AppDomain.CurrentDomain.BaseDirectory;
            _usqueLogPath = Path.Combine(workDir, "usque.log");

            _serviceMainRef = ServiceMain;
            var table = new[]
            {
                new SERVICE_TABLE_ENTRY
                {
                    lpServiceName = RyanDpiEngineService.EngineServiceName,
                    lpServiceProc = _serviceMainRef
                },
                new SERVICE_TABLE_ENTRY
                {
                    lpServiceName = null,
                    lpServiceProc = null
                }
            };

            return StartServiceCtrlDispatcher(table) ? 0 : Marshal.GetLastWin32Error();
        }

        public static int RunWinWsService(string winwsExePath, string argsFilePath)
        {
            _winwsExePath = winwsExePath;
            _winwsArgsFilePath = argsFilePath;
            var logDir = Path.GetDirectoryName(argsFilePath);
            if (string.IsNullOrWhiteSpace(logDir))
                logDir = RyanDpiEngineService.RuntimeDataDir;
            _usqueLogPath = Path.Combine(logDir, "winws.log");

            _serviceMainRef = WinWsServiceMain;
            var table = new[]
            {
                new SERVICE_TABLE_ENTRY
                {
                    lpServiceName = RyanDpiEngineService.EngineServiceName,
                    lpServiceProc = _serviceMainRef
                },
                new SERVICE_TABLE_ENTRY
                {
                    lpServiceName = null,
                    lpServiceProc = null
                }
            };

            return StartServiceCtrlDispatcher(table) ? 0 : Marshal.GetLastWin32Error();
        }

        private static void WinWsServiceMain(int argc, IntPtr argv)
        {
            _ctrlHandlerRef = ServiceCtrlHandler;
            _statusHandle = RegisterServiceCtrlHandlerEx(
                RyanDpiEngineService.EngineServiceName, _ctrlHandlerRef, IntPtr.Zero);
            if (_statusHandle == IntPtr.Zero) return;

            _status = new SERVICE_STATUS
            {
                dwServiceType = SERVICE_WIN32_OWN_PROCESS,
                dwCurrentState = SERVICE_START_PENDING,
                dwControlsAccepted = 0,
                dwWaitHint = 6000
            };
            SetServiceStatus(_statusHandle, ref _status);

            // Orphaned-service guard: refuse to start or hold WinDivert if RyanPrivacy.exe or winws.exe is missing
            if (IsOwnHostBinaryMissing(_winwsExePath))
            {
                WriteUsqueLog("Host binary or winws.exe missing on startup — exiting cleanly without loading WinDivert.");
                _status.dwCurrentState = SERVICE_STOPPED;
                _status.dwWaitHint = 0;
                SetServiceStatus(_statusHandle, ref _status);
                return;
            }

            var worker = new Thread(SuperviseWinWsLoop) { IsBackground = true };
            worker.Start();

            _status.dwCurrentState = SERVICE_RUNNING;
            _status.dwControlsAccepted = SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN;
            _status.dwWaitHint = 0;
            SetServiceStatus(_statusHandle, ref _status);

            StopEvent.Wait();

            _status.dwCurrentState = SERVICE_STOP_PENDING;
            _status.dwControlsAccepted = 0;
            _status.dwWaitHint = 4000;
            SetServiceStatus(_statusHandle, ref _status);

            // Always close winws.exe FIRST so every WinDivert kernel handle is released BEFORE stopping WinDivert!
            KillChildProcess();
            worker.Join(3000);
            Thread.Sleep(250);
            ServiceControlHelper.ReleaseWinDivertDriverIfUnused(ownWinWsStopped: true);

            _status.dwCurrentState = SERVICE_STOPPED;
            _status.dwWaitHint = 0;
            SetServiceStatus(_statusHandle, ref _status);
        }

        private static void SuperviseWinWsLoop()
        {
            var workDir = Path.GetDirectoryName(_winwsExePath) ?? AppDomain.CurrentDomain.BaseDirectory;
            Directory.CreateDirectory(workDir);
            WriteUsqueLog($"=== RyanDpiEngine Russia TSPU Kernel WinWS started ({_winwsExePath}) ===");

            while (!StopEvent.IsSet)
            {
                try
                {
                    if (IsOwnHostBinaryMissing(_winwsExePath))
                    {
                        WriteUsqueLog("Host RyanPrivacy.exe or winws.exe no longer exists on disk — stopping service cleanly and releasing WinDivert.");
                        StopEvent.Set();
                        break;
                    }

                    var argLines = File.Exists(_winwsArgsFilePath)
                        ? File.ReadAllLines(_winwsArgsFilePath, new UTF8Encoding(false))
                            .Select(l => l.Trim())
                            .Where(l => !string.IsNullOrWhiteSpace(l))
                            .ToList()
                        : new List<string>();

                    var psi = new ProcessStartInfo
                    {
                        FileName = _winwsExePath,
                        WorkingDirectory = workDir,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    foreach (var tok in argLines) psi.ArgumentList.Add(tok);

                    Process? proc;
                    lock (ChildLock)
                    {
                        if (StopEvent.IsSet) break;
                        proc = new Process { StartInfo = psi };
                        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) WriteUsqueLog($"[winws] {e.Data}"); };
                        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) WriteUsqueLog($"[winws] {e.Data}"); };
                        proc.Start();
                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();
                        _childProcess = proc;
                    }

                    while (!StopEvent.IsSet && proc != null && !proc.HasExited)
                    {
                        StopEvent.Wait(500);
                        if (!StopEvent.IsSet && IsOwnHostBinaryMissing(_winwsExePath))
                        {
                            WriteUsqueLog("Host binary disappeared while winws.exe was active — terminating winws.exe cleanly to release WinDivert handle.");
                            StopEvent.Set();
                            break;
                        }
                    }
                    if (!StopEvent.IsSet && proc != null)
                    {
                        WriteUsqueLog($"[winws] exited with code {proc.ExitCode}; checking host binary before retry...");
                    }
                }
                catch (Exception ex)
                {
                    WriteUsqueLog($"[winws] supervisor error: {ex.Message}");
                }
                finally
                {
                    KillChildProcess();
                }

                if (!StopEvent.IsSet) StopEvent.Wait(2000);
            }
        }

        public static int RunVpnService(string dataDir)
        {
            _vpnServiceDataDir = string.IsNullOrWhiteSpace(dataDir)
                ? Models.RyanDpiSettings.RyanPrivacyDataDirectory
                : dataDir;
            try { Directory.CreateDirectory(_vpnServiceDataDir); } catch { }
            _usqueLogPath = Path.Combine(_vpnServiceDataDir, "runtime", "ryanvpn-service.log");

            _serviceMainRef = VpnServiceMain;
            var table = new[]
            {
                new SERVICE_TABLE_ENTRY
                {
                    lpServiceName = RyanDPI.Vpn.RyanVpnController.VpnServiceName,
                    lpServiceProc = _serviceMainRef
                },
                new SERVICE_TABLE_ENTRY
                {
                    lpServiceName = null,
                    lpServiceProc = null
                }
            };

            return StartServiceCtrlDispatcher(table) ? 0 : Marshal.GetLastWin32Error();
        }

        private static void VpnServiceMain(int argc, IntPtr argv)
        {
            _ctrlHandlerRef = VpnServiceCtrlHandler;
            _statusHandle = RegisterServiceCtrlHandlerEx(
                RyanDPI.Vpn.RyanVpnController.VpnServiceName, _ctrlHandlerRef, IntPtr.Zero);
            if (_statusHandle == IntPtr.Zero) return;

            _status = new SERVICE_STATUS
            {
                dwServiceType = SERVICE_WIN32_OWN_PROCESS,
                dwCurrentState = SERVICE_START_PENDING,
                dwControlsAccepted = 0,
                dwWaitHint = 8000
            };
            SetServiceStatus(_statusHandle, ref _status);

            try { LogService.Initialize(); } catch { }
            WriteUsqueLog($"[RyanVPN-24x7] Service starting (dataDir={_vpnServiceDataDir})...");

            var store = new RyanDPI.Vpn.VpnProfileStore(_vpnServiceDataDir);
            _vpnServiceController = new RyanDPI.Vpn.RyanVpnController(store, bridgeOnlyNoFirewall: false, isServiceHost: true);
            _vpnServiceController.UiVisible = false;

            NetworkChange.NetworkAddressChanged += OnVpnNetworkAddressChanged;
            try { Microsoft.Win32.SystemEvents.PowerModeChanged += OnVpnPowerModeChanged; } catch { }

            var worker = new Thread(SuperviseRyanVpnLoop) { IsBackground = true };
            worker.Start();

            _status.dwCurrentState = SERVICE_RUNNING;
            _status.dwControlsAccepted = SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN;
            _status.dwWaitHint = 0;
            SetServiceStatus(_statusHandle, ref _status);

            StopEvent.Wait();

            NetworkChange.NetworkAddressChanged -= OnVpnNetworkAddressChanged;
            try { Microsoft.Win32.SystemEvents.PowerModeChanged -= OnVpnPowerModeChanged; } catch { }

            _status.dwCurrentState = SERVICE_STOP_PENDING;
            _status.dwControlsAccepted = 0;
            _status.dwWaitHint = 5000;
            SetServiceStatus(_statusHandle, ref _status);

            try { _vpnServiceController?.EmergencyStopAllSync(); } catch { }
            try { _vpnServiceController?.Dispose(); } catch { }
            _vpnServiceController = null;
            worker.Join(3500);

            WriteUsqueLog("[RyanVPN-24x7] Service stopped cleanly.");
            _status.dwCurrentState = SERVICE_STOPPED;
            _status.dwWaitHint = 0;
            SetServiceStatus(_statusHandle, ref _status);
        }

        private static uint VpnServiceCtrlHandler(uint dwControl, uint dwEventType, IntPtr lpEventData, IntPtr lpContext)
        {
            switch (dwControl)
            {
                case SERVICE_CONTROL_STOP:
                case SERVICE_CONTROL_SHUTDOWN:
                    StopEvent.Set();
                    try { _vpnServiceController?.EmergencyStopAllSync(); } catch { }
                    return 0;
                case SERVICE_CONTROL_INTERROGATE:
                    if (_statusHandle != IntPtr.Zero) SetServiceStatus(_statusHandle, ref _status);
                    return 0;
                default:
                    return 0;
            }
        }

        private static void OnVpnNetworkAddressChanged(object? sender, EventArgs e)
        {
            if (StopEvent.IsSet) return;
            // Ignore self-induced NetworkAddressChanged bursts fired when sing-box creates/destroys RyanPrivacyTUN!
            var ctrl = _vpnServiceController;
            if (ctrl != null && ctrl.IsInTunTransitionOrGraceWindow) return;

            Interlocked.Exchange(ref _lastVpnNetChangeTick, Environment.TickCount64);
            _vpnRebindRequested = true;
        }

        private static void OnVpnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (StopEvent.IsSet) return;
            if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            {
                WriteUsqueLog("[RyanVPN-24x7] System resumed from sleep -> scheduling debounced wake recovery.");
                Interlocked.Exchange(ref _lastVpnNetChangeTick, Environment.TickCount64);
                _vpnPowerResumeRequested = true;
                _vpnRebindRequested = true;
            }
        }

        private static void SuperviseRyanVpnLoop()
        {
            var backoff = new RyanDPI.Vpn.RecoveryBackoffPolicy();
            long healthySinceTick = 0;

            while (!StopEvent.IsSet)
            {
                if (IsOwnHostBinaryMissing())
                {
                    WriteUsqueLog("[RyanVPN-24x7] Host binary missing on disk — stopping RyanVPN service cleanly.");
                    StopEvent.Set();
                    break;
                }
                var ctrl = _vpnServiceController;
                if (ctrl == null) break;

                try
                {
                    // 1. Ensure sing-box TUN engine stays alive 24/7 (never race with an in-flight recovery!)
                    if (!ctrl.IsLocalTunProcessAlive && !ctrl.IsInTunTransitionOrGraceWindow)
                    {
                        ctrl.Store.LoadAndDiscover();
                        var profileId = ctrl.Store.Settings.SelectedProfileId;
                        if (string.IsNullOrWhiteSpace(profileId) && ctrl.Store.Settings.Profiles.Count > 0)
                        {
                            profileId = ctrl.Store.Settings.Profiles[0].Id;
                        }

                        if (!string.IsNullOrWhiteSpace(profileId))
                        {
                            WriteUsqueLog($"[RyanVPN-24x7] Launching/recovering TUN for profile '{profileId}'...");
                            var (ok, msg) = ctrl.StartTunInProcessAsync(profileId, stopHostRyanDpiIfActive: null).GetAwaiter().GetResult();
                            WriteUsqueLog($"[RyanVPN-24x7] StartTunInProcessAsync ok={ok}: {msg}");
                            if (ok)
                            {
                                healthySinceTick = Environment.TickCount64;
                                _vpnRebindRequested = false;
                                _vpnPowerResumeRequested = false;
                            }
                            else
                            {
                                var delay = backoff.NextDelay();
                                WriteUsqueLog($"[RyanVPN-24x7] Retry backoff: waiting {delay.TotalSeconds:0}s...");
                                StopEvent.Wait(delay);
                                continue;
                            }
                        }
                        else
                        {
                            StopEvent.Wait(5000);
                            continue;
                        }
                    }

                    // Reset exponential backoff once tunnel has remained continuously alive for >= 30s
                    if (ctrl.IsLocalTunProcessAlive && healthySinceTick > 0 && Environment.TickCount64 - healthySinceTick >= 30000)
                    {
                        backoff.Reset();
                    }

                    // 2. Debounced wake / real physical network-change recovery (5s trailing debounce + self-event suppression)
                    if (_vpnRebindRequested)
                    {
                        long elapsedSinceEvent = Environment.TickCount64 - Interlocked.Read(ref _lastVpnNetChangeTick);
                        if (elapsedSinceEvent < 5000)
                        {
                            StopEvent.Wait((int)Math.Clamp(5000 - elapsedSinceEvent, 500, 5000));
                            continue;
                        }

                        bool wasResume = _vpnPowerResumeRequested;
                        _vpnRebindRequested = false;
                        _vpnPowerResumeRequested = false;

                        if (StopEvent.IsSet) break;
                        if (!wasResume && ctrl.IsInTunTransitionOrGraceWindow) continue;

                        bool lanChanged = ctrl.Store.Settings.AllowLanClients &&
                                          RyanDPI.Vpn.RyanVpnController.TryDetectValidRfc1918LanIpv4(out var liveLanIp) &&
                                          !string.IsNullOrWhiteSpace(ctrl.ActiveLanBindIp) &&
                                          !string.Equals(liveLanIp, ctrl.ActiveLanBindIp, StringComparison.OrdinalIgnoreCase);

                        bool needsRecovery = wasResume || lanChanged;
                        if (!needsRecovery)
                        {
                            bool okNow = ctrl.CheckActiveTunHealthAsync(CancellationToken.None).GetAwaiter().GetResult();
                            needsRecovery = !okNow;
                        }

                        if (needsRecovery)
                        {
                            string reason = wasResume
                                ? "Power resume wake recovery"
                                : (lanChanged ? "VM LAN IP change recovery" : "Network interface change recovery");
                            WriteUsqueLog($"[RyanVPN-24x7] Triggering {reason}...");
                            bool recovered = ctrl.RestartActiveTunForRecoveryAsync(reason).GetAwaiter().GetResult();
                            if (recovered)
                            {
                                healthySinceTick = Environment.TickCount64;
                            }
                            else
                            {
                                var delay = backoff.NextDelay();
                                WriteUsqueLog($"[RyanVPN-24x7] Recovery did not succeed; backing off {delay.TotalSeconds:0}s...");
                                StopEvent.Wait(delay);
                            }
                        }
                    }

                    // Idle wait: in-tunnel liveness, Roblox TLS, anti-zombie, and failover run in RyanVpnController's single 20s watchdog.
                    StopEvent.Wait(3000);
                }
                catch (Exception ex)
                {
                    WriteUsqueLog($"[RyanVPN-24x7] Supervisor exception: {ex.Message}");
                    var delay = backoff.NextDelay();
                    StopEvent.Wait(delay);
                }
            }
        }

        private static void ServiceMain(int argc, IntPtr argv)
        {
            _ctrlHandlerRef = ServiceCtrlHandler;
            _statusHandle = RegisterServiceCtrlHandlerEx(RyanDpiEngineService.EngineServiceName, _ctrlHandlerRef, IntPtr.Zero);
            if (_statusHandle == IntPtr.Zero) return;

            _status = new SERVICE_STATUS
            {
                dwServiceType = SERVICE_WIN32_OWN_PROCESS,
                dwCurrentState = SERVICE_START_PENDING,
                dwControlsAccepted = 0,
                dwWaitHint = 5000
            };
            SetServiceStatus(_statusHandle, ref _status);

            bool useUsMasqueChain = _runAsPsiphonMode && !string.IsNullOrWhiteSpace(_psiphonUsqueExePath) && File.Exists(_psiphonUsqueExePath);

            if (!_runAsPsiphonMode || useUsMasqueChain)
            {
                try
                {
                    // In Brazil US MASQUE chain mode, pass Psiphon SOCKS5 (_psiphonSocksPort) as instant TCP fallback
                    // while usque finishes its HTTP/2 MASQUE handshake so Discord never sees Connection Refused!
                    _bridge = new UsqueSocks5Bridge(
                        _usquePort,
                        _internalUsquePort,
                        WriteUsqueLog,
                        fallbackTcpPort: useUsMasqueChain ? _psiphonSocksPort : 0,
                        isPrimaryHealthy: useUsMasqueChain ? () => _usqueMasqueConnected : null,
                        isFallbackReady: useUsMasqueChain ? () => PsiphonConnectedEvent.IsSet : null);
                    _bridge.Start();
                }
                catch (Exception ex)
                {
                    WriteUsqueLog($"[bridge] Failed to start local SOCKS5 UDP-fix bridge on 127.0.0.1:{_usquePort}: {ex.Message}");
                }
            }

            if (useUsMasqueChain)
            {
                try
                {
                    _h2Forwarder = new PsiphonTcpForwarder(_psiphonH2ForwardPort, _psiphonSocksPort, CloudflareMasqueH2Ipv4, CloudflareMasqueH2Port);
                    _h2Forwarder.Start();
                }
                catch (Exception ex)
                {
                    WriteUsqueLog($"[h2-fwd] Failed to start Psiphon->Cloudflare MASQUE forwarder on 127.0.0.1:{_psiphonH2ForwardPort}: {ex.Message}");
                }
            }

            var workerThread = _runAsPsiphonMode
                ? new Thread(() => SupervisePsiphonLoop(useUsMasqueChain)) { IsBackground = true }
                : new Thread(SuperviseUsqueLoop) { IsBackground = true };
            workerThread.Start();

            Thread? usqueChainThread = null;
            if (useUsMasqueChain)
            {
                usqueChainThread = new Thread(SuperviseUsqueOverPsiphonLoop) { IsBackground = true };
                usqueChainThread.Start();
            }

            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

            _status.dwCurrentState = SERVICE_RUNNING;
            _status.dwControlsAccepted = SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN;
            _status.dwWaitHint = 0;
            SetServiceStatus(_statusHandle, ref _status);

            StopEvent.Wait();

            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;

            _status.dwCurrentState = SERVICE_STOP_PENDING;
            _status.dwControlsAccepted = 0;
            _status.dwWaitHint = 4000;
            SetServiceStatus(_statusHandle, ref _status);

            try { _bridge?.Stop(); } catch { }
            try { _h2Forwarder?.Stop(); } catch { }
            KillUsqueChainProcess();
            KillChildProcess();
            workerThread.Join(3000);
            usqueChainThread?.Join(2000);

            _status.dwCurrentState = SERVICE_STOPPED;
            _status.dwWaitHint = 0;
            SetServiceStatus(_statusHandle, ref _status);
        }

        private static uint ServiceCtrlHandler(uint dwControl, uint dwEventType, IntPtr lpEventData, IntPtr lpContext)
        {
            switch (dwControl)
            {
                case SERVICE_CONTROL_STOP:
                case SERVICE_CONTROL_SHUTDOWN:
                    StopEvent.Set();
                    try { _bridge?.Stop(); } catch { }
                    try { _h2Forwarder?.Stop(); } catch { }
                    KillUsqueChainProcess();
                    KillChildProcess();
                    return 0;
                case SERVICE_CONTROL_INTERROGATE:
                    SetServiceStatus(_statusHandle, ref _status);
                    return 0;
                default:
                    return 0;
            }
        }

        public static bool IsValidUsqueConfig(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                var info = new FileInfo(path);
                if (info.Length < 50) return false;
                var txt = File.ReadAllText(path);
                return txt.Contains("\"private_key\"", StringComparison.OrdinalIgnoreCase) ||
                       txt.Contains("\"endpoint", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void WriteUsqueLog(string line)
        {
            if (string.IsNullOrWhiteSpace(_usqueLogPath) || string.IsNullOrWhiteSpace(line)) return;
            try
            {
                lock (LogLock)
                {
                    var dir = Path.GetDirectoryName(_usqueLogPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    // Cap log size at ~128 KB so disk usage stays negligible
                    if (File.Exists(_usqueLogPath) && new FileInfo(_usqueLogPath).Length > 131072)
                    {
                        var lines = File.ReadAllLines(_usqueLogPath).TakeLast(120);
                        File.WriteAllLines(_usqueLogPath, lines);
                    }
                    File.AppendAllText(_usqueLogPath, $"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
                }
            }
            catch
            {
                // Non-fatal
            }
        }

        private static void OnNetworkAddressChanged(object? sender, EventArgs e)
        {
            if (StopEvent.IsSet) return;
            var now = Environment.TickCount64;
            var prev = Interlocked.Exchange(ref _lastNetChangeTick, now);
            if (now - prev >= 2500)
            {
                _networkRebindRequested = true;
            }
        }

        private static void SupervisePsiphonLoop(bool useUsMasqueChain)
        {
            var workDir = _psiphonDataDir;
            Directory.CreateDirectory(workDir);
            _usqueLogPath = Path.Combine(workDir, "psiphon.log");

            try
            {
                if (File.Exists(_usqueLogPath) && new FileInfo(_usqueLogPath).Length > 65536)
                {
                    File.Delete(_usqueLogPath);
                }
            }
            catch { }

            int activePsiphonPort = useUsMasqueChain ? _psiphonSocksPort : _usquePort;
            WriteUsqueLog(useUsMasqueChain
                ? $"=== RyanDpiEngine Brazil Guaranteed US Full TCP+UDP+IPv6 (Psiphon US :{activePsiphonPort} -> H2Fwd :{_psiphonH2ForwardPort} -> WARP MASQUE :{_internalUsquePort} -> Bridge :{_usquePort}) started ==="
                : $"=== RyanDpiEngine Brazil US Geo-Unblock (Psiphon) started on 127.0.0.1:{activePsiphonPort} ===");

            int regionIndex = 0;
            int consecutiveFailures = 0;

            while (!StopEvent.IsSet)
            {
                PsiphonConnectedEvent.Reset();
                try
                {
                    if (IsOwnHostBinaryMissing(_psiphonExePath))
                    {
                        WriteUsqueLog("Host binary or Psiphon executable missing — stopping service cleanly.");
                        StopEvent.Set();
                        break;
                    }

                    var region = PsiphonNonBrRegions[regionIndex % PsiphonNonBrRegions.Length];
                    var cfgPath = Path.Combine(workDir, "psiphon.config");
                    var cfgJson = BuildPsiphonConfigJson(workDir, activePsiphonPort, region);
                    // CRITICAL: UTF-8 WITHOUT BOM — Go's json.Unmarshal rejects UTF-8 BOM!
                    File.WriteAllText(cfgPath, cfgJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                    WriteUsqueLog($"Launching Psiphon non-BR tunnel (EgressRegion={region}, SOCKS5=127.0.0.1:{activePsiphonPort})...");

                    var psi = new ProcessStartInfo
                    {
                        FileName = _psiphonExePath,
                        WorkingDirectory = workDir,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    psi.ArgumentList.Add("-config");
                    psi.ArgumentList.Add(cfgPath);
                    psi.ArgumentList.Add("-dataRootDirectory");
                    psi.ArgumentList.Add(workDir);
                    psi.ArgumentList.Add("-formatNotices");

                    int connectedFlag = 0;
                    Process? proc;
                    lock (ChildLock)
                    {
                        if (StopEvent.IsSet) break;
                        proc = new Process { StartInfo = psi };
                        void HandleNotice(string? line)
                        {
                            if (string.IsNullOrWhiteSpace(line)) return;
                            if (line.Contains("Tunnels {\"count\":1}", StringComparison.OrdinalIgnoreCase) ||
                                line.Contains("ConnectedServerRegion", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Exchange(ref connectedFlag, 1);
                                PsiphonConnectedEvent.Set();
                                WriteUsqueLog($"[psiphon] {line}");
                            }
                            else if (line.Contains("Error", StringComparison.OrdinalIgnoreCase) ||
                                     line.Contains("ActiveTunnel", StringComparison.OrdinalIgnoreCase) ||
                                     line.Contains("ListeningSocksProxyPort", StringComparison.OrdinalIgnoreCase) ||
                                     line.Contains("EstablishTunnelTimeout", StringComparison.OrdinalIgnoreCase))
                            {
                                WriteUsqueLog($"[psiphon] {line}");
                            }
                        }
                        proc.OutputDataReceived += (_, e) => HandleNotice(e.Data);
                        proc.ErrorDataReceived += (_, e) => HandleNotice(e.Data);
                        proc.Start();
                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();
                        _childProcess = proc;
                    }

                    if (proc != null)
                    {
                        var startTick = Environment.TickCount64;
                        bool timedOut = false;
                        bool rotatedForMasque = false;
                        bool restartedForNet = false;
                        _networkRebindRequested = false;
                        _psiphonRotateRequested = false;

                        while (!StopEvent.IsSet && !proc.HasExited)
                        {
                            StopEvent.Wait(500);

                            if (_psiphonRotateRequested)
                            {
                                _psiphonRotateRequested = false;
                                rotatedForMasque = true;
                                WriteUsqueLog($"WARP MASQUE could not connect via Psiphon {region} node — rotating to next non-Brazil region...");
                                KillUsqueChainProcess();
                                KillChildProcess();
                                break;
                            }

                            if (_networkRebindRequested &&
                                Environment.TickCount64 - Volatile.Read(ref _lastNetChangeTick) >= 2000 &&
                                Environment.TickCount64 - startTick >= 4000)
                            {
                                _networkRebindRequested = false;
                                restartedForNet = true;
                                WriteUsqueLog("Network / VPN route change detected — rebinding Psiphon US + WARP MASQUE chain cleanly...");
                                KillUsqueChainProcess();
                                KillChildProcess();
                                break;
                            }

                            if (Volatile.Read(ref connectedFlag) == 0 &&
                                Environment.TickCount64 - startTick >= 28000)
                            {
                                timedOut = true;
                                WriteUsqueLog($"Psiphon did not establish {region} tunnel within 28s — rotating to next non-Brazil region...");
                                KillChildProcess();
                                break;
                            }
                        }

                        if (!StopEvent.IsSet)
                        {
                            var ranMs = Environment.TickCount64 - startTick;
                            if (restartedForNet)
                            {
                                consecutiveFailures = 0;
                            }
                            else if (rotatedForMasque || timedOut || Volatile.Read(ref connectedFlag) == 0)
                            {
                                consecutiveFailures++;
                                regionIndex++;
                            }
                            else
                            {
                                consecutiveFailures = ranMs > 20000 ? 0 : consecutiveFailures + 1;
                                if (consecutiveFailures >= 2) regionIndex++;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    WriteUsqueLog($"Psiphon supervisor error: {ex.Message}");
                    consecutiveFailures++;
                    regionIndex++;
                }
                finally
                {
                    PsiphonConnectedEvent.Reset();
                    KillUsqueChainProcess();
                    KillChildProcess();
                }

                if (!StopEvent.IsSet)
                {
                    StopEvent.Wait(Math.Min(8000, 1000 + consecutiveFailures * 1000));
                }
            }
        }

        private static void SuperviseUsqueOverPsiphonLoop()
        {
            var workDir = _psiphonDataDir;
            var usqueCfgPath = Path.Combine(workDir, "usque-us.json");
            int consecutiveMasqueFailures = 0;

            while (!StopEvent.IsSet)
            {
                _usqueMasqueConnected = false;
                try
                {
                    // Wait until Psiphon establishes its non-Brazil tunnel before launching usque --http2
                    while (!StopEvent.IsSet && !PsiphonConnectedEvent.IsSet)
                    {
                        StopEvent.Wait(300);
                    }
                    if (StopEvent.IsSet) break;

                    if (!IsValidUsqueConfig(usqueCfgPath))
                    {
                        WriteUsqueLog("[usque-us] Registering zero-login Cloudflare WARP key for US MASQUE chain...");
                        RunUsqueRegistrationCustom(_psiphonUsqueExePath, usqueCfgPath, workDir);
                    }

                    if (!IsValidUsqueConfig(usqueCfgPath))
                    {
                        WriteUsqueLog("[usque-us] Registration failed; retrying in 3s...");
                        StopEvent.Wait(3000);
                        continue;
                    }

                    PatchUsqueConfigForLocalH2(usqueCfgPath);

                    WriteUsqueLog($"[usque-us] Launching WARP MASQUE HTTP/2 through Psiphon (127.0.0.1:{_psiphonH2ForwardPort} -> Cloudflare US, SOCKS5=127.0.0.1:{_internalUsquePort})...");
                    var psi = new ProcessStartInfo
                    {
                        FileName = _psiphonUsqueExePath,
                        WorkingDirectory = workDir,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    foreach (var a in new[] { "socks", "-c", usqueCfgPath, "-b", "127.0.0.1", "-p", _internalUsquePort.ToString(), "-P", _psiphonH2ForwardPort.ToString(), "-d", "1.1.1.1", "-d", "8.8.8.8", "--http2", "--insecure", "--always-reconnect", "-k", "10s", "--udp-timeout", "180s" })
                        psi.ArgumentList.Add(a);

                    int masqueConnectedFlag = 0;
                    int connectErrorBurst = 0;
                    Process? proc;
                    lock (UsqueChainLock)
                    {
                        if (StopEvent.IsSet) break;
                        proc = new Process { StartInfo = psi };
                        void HandleUsqueLine(string? line)
                        {
                            if (string.IsNullOrWhiteSpace(line)) return;
                            WriteUsqueLog($"[usque-us] {line}");
                            if (line.Contains("Connected to MASQUE", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Exchange(ref masqueConnectedFlag, 1);
                                Interlocked.Exchange(ref connectErrorBurst, 0);
                                _usqueMasqueConnected = true;
                            }
                            else if (line.Contains("Failed to connect tunnel", StringComparison.OrdinalIgnoreCase) ||
                                     line.Contains("connection closed", StringComparison.OrdinalIgnoreCase))
                            {
                                int burst = Interlocked.Increment(ref connectErrorBurst);
                                if (burst >= 3) _usqueMasqueConnected = false;
                            }
                        }
                        proc.OutputDataReceived += (_, e) => HandleUsqueLine(e.Data);
                        proc.ErrorDataReceived += (_, e) => HandleUsqueLine(e.Data);
                        proc.Start();
                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();
                        _usqueChainProcess = proc;
                    }

                    var startTick = Environment.TickCount64;
                    bool timedOutOrStuck = false;
                    while (!StopEvent.IsSet && proc != null && !proc.HasExited)
                    {
                        StopEvent.Wait(500);
                        if (!PsiphonConnectedEvent.IsSet)
                        {
                            // Psiphon restarted/rotated — stop usque so we wait cleanly for the new tunnel
                            break;
                        }

                        // If Cloudflare MASQUE doesn't connect over this Psiphon exit within 14s (or hits 6+ consecutive
                        // reconnect errors after an earlier connect), rotate Psiphon to a healthier non-Brazil node!
                        bool initialTimeout = Volatile.Read(ref masqueConnectedFlag) == 0 &&
                                              (Environment.TickCount64 - startTick) >= 14000;
                        bool sustainedLoss = Volatile.Read(ref connectErrorBurst) >= 6;
                        if (initialTimeout || sustainedLoss)
                        {
                            timedOutOrStuck = true;
                            WriteUsqueLog("[usque-us] MASQUE tunnel did not connect via current Psiphon node — triggering non-Brazil region rotation...");
                            _psiphonRotateRequested = true;
                            KillUsqueChainProcess();
                            break;
                        }
                    }

                    if (!StopEvent.IsSet)
                    {
                        if (Volatile.Read(ref masqueConnectedFlag) == 1 && !timedOutOrStuck)
                        {
                            consecutiveMasqueFailures = 0;
                        }
                        else if (timedOutOrStuck)
                        {
                            consecutiveMasqueFailures++;
                            if (consecutiveMasqueFailures >= 3 && consecutiveMasqueFailures % 3 == 0)
                            {
                                WriteUsqueLog("[usque-us] Refreshing Cloudflare WARP MASQUE device registration after 3 failed chains...");
                                RunUsqueRegistrationCustom(_psiphonUsqueExePath, usqueCfgPath, workDir);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    WriteUsqueLog($"[usque-us] supervisor error: {ex.Message}");
                }
                finally
                {
                    _usqueMasqueConnected = false;
                    KillUsqueChainProcess();
                }

                if (!StopEvent.IsSet)
                {
                    StopEvent.Wait(1500);
                }
            }
        }

        private static void RunUsqueRegistrationCustom(string exePath, string cfgPath, string workDir)
        {
            try { if (File.Exists(cfgPath)) File.Delete(cfgPath); } catch { }
            try
            {
                var regPsi = new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = workDir,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                regPsi.ArgumentList.Add("register");
                regPsi.ArgumentList.Add("-a");
                regPsi.ArgumentList.Add("-c");
                regPsi.ArgumentList.Add(cfgPath);
                using var regProc = new Process { StartInfo = regPsi };
                regProc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) WriteUsqueLog($"[usque-reg] {e.Data}"); };
                regProc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) WriteUsqueLog($"[usque-reg] {e.Data}"); };
                regProc.Start();
                regProc.BeginOutputReadLine();
                regProc.BeginErrorReadLine();
                if (!regProc.WaitForExit(20000))
                {
                    try { regProc.Kill(entireProcessTree: true); } catch { }
                }
            }
            catch (Exception ex)
            {
                WriteUsqueLog($"[usque-reg] exception: {ex.Message}");
            }
        }

        private static void KillUsqueChainProcess()
        {
            lock (UsqueChainLock)
            {
                if (_usqueChainProcess != null)
                {
                    try
                    {
                        if (!_usqueChainProcess.HasExited)
                        {
                            _usqueChainProcess.Kill(entireProcessTree: true);
                            _usqueChainProcess.WaitForExit(2500);
                        }
                    }
                    catch { }
                    finally
                    {
                        try { _usqueChainProcess.Dispose(); } catch { }
                        _usqueChainProcess = null;
                    }
                }
            }
        }

        private static void SuperviseUsqueLoop()
        {
            var workDir = Path.GetDirectoryName(_usqueConfigPath) ?? Path.GetDirectoryName(_usqueExePath) ?? AppDomain.CurrentDomain.BaseDirectory;
            Directory.CreateDirectory(workDir);
            _usqueLogPath = Path.Combine(workDir, "usque.log");

            try
            {
                if (File.Exists(_usqueLogPath) && new FileInfo(_usqueLogPath).Length > 65536)
                {
                    File.Delete(_usqueLogPath);
                }
            }
            catch { }

            WriteUsqueLog($"=== RyanDpiEngine WARP MASQUE host started (bridge=127.0.0.1:{_usquePort} -> usque=127.0.0.1:{_internalUsquePort}) ===");

            // Auto-register free Cloudflare WARP MASQUE identity if config.json is missing or corrupted
            if (!IsValidUsqueConfig(_usqueConfigPath) && File.Exists(_usqueExePath))
            {
                RunUsqueRegistration(workDir);
            }

            int consecutiveFailures = 0;
            bool preferHttp2 = false;

            while (!StopEvent.IsSet)
            {
                try
                {
                    if (IsOwnHostBinaryMissing(_usqueExePath))
                    {
                        WriteUsqueLog("Host binary or usque executable missing — stopping service cleanly.");
                        StopEvent.Set();
                        break;
                    }

                    if (!IsValidUsqueConfig(_usqueConfigPath))
                    {
                        RunUsqueRegistration(workDir);
                    }

                    // Alternate HTTP/3 MASQUE (fast UDP/443) and HTTP/2 TCP/443 fallback if QUIC is blocked
                    string extraFlags = preferHttp2 ? " --http2" : "";
                    WriteUsqueLog($"Launching usque socks (mode={(preferHttp2 ? "HTTP/2 TCP-443" : "HTTP/3 QUIC-443")}, port=127.0.0.1:{_internalUsquePort})...");

                    var psi = new ProcessStartInfo
                    {
                        FileName = _usqueExePath,
                        WorkingDirectory = workDir,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };
                    foreach (var a in new[] { "socks", "-c", _usqueConfigPath, "-b", "127.0.0.1", "-p", _internalUsquePort.ToString(), "--always-reconnect", "-k", "10s", "--udp-timeout", "180s" })
                        psi.ArgumentList.Add(a);
                    if (preferHttp2) psi.ArgumentList.Add("--http2");

                    int connectedFlag = 0;
                    Process? proc;
                    lock (ChildLock)
                    {
                        if (StopEvent.IsSet) break;
                        proc = new Process { StartInfo = psi };
                        proc.OutputDataReceived += (_, e) =>
                        {
                            if (e.Data == null) return;
                            WriteUsqueLog($"[usque] {e.Data}");
                            if (e.Data.Contains("Connected to MASQUE", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Exchange(ref connectedFlag, 1);
                            }
                        };
                        proc.ErrorDataReceived += (_, e) =>
                        {
                            if (e.Data == null) return;
                            WriteUsqueLog($"[usque] {e.Data}");
                            if (e.Data.Contains("Connected to MASQUE", StringComparison.OrdinalIgnoreCase))
                            {
                                Interlocked.Exchange(ref connectedFlag, 1);
                            }
                        };
                        proc.Start();
                        proc.BeginOutputReadLine();
                        proc.BeginErrorReadLine();
                        _childProcess = proc;
                    }

                    if (proc != null)
                    {
                        var startTick = Environment.TickCount64;
                        bool timedOutWaitingForMasque = false;
                        bool restartedForNetworkChange = false;
                        _networkRebindRequested = false;

                        while (!StopEvent.IsSet && !proc.HasExited)
                        {
                            StopEvent.Wait(500);

                            // If VPN (e.g. Proton VPN) or Wi-Fi/Ethernet toggled, rebind usque cleanly onto the new default route!
                            if (_networkRebindRequested &&
                                Environment.TickCount64 - Volatile.Read(ref _lastNetChangeTick) >= 2000 &&
                                Environment.TickCount64 - startTick >= 4000)
                            {
                                _networkRebindRequested = false;
                                restartedForNetworkChange = true;
                                WriteUsqueLog("Network / VPN route change detected — rebinding usque WARP MASQUE cleanly...");
                                KillChildProcess();
                                break;
                            }

                            // If ISP or VPN blocks QUIC UDP/443, usque with --always-reconnect stays alive forever without connecting.
                            // Detect 12s without "Connected to MASQUE" and immediately flip to HTTP/2 TCP/443!
                            if (Volatile.Read(ref connectedFlag) == 0 &&
                                Environment.TickCount64 - startTick >= 12000)
                            {
                                timedOutWaitingForMasque = true;
                                WriteUsqueLog($"usque did not establish MASQUE tunnel within 12s in {(preferHttp2 ? "HTTP/2" : "HTTP/3")} mode — switching transport and restarting...");
                                KillChildProcess();
                                break;
                            }
                        }

                        if (!StopEvent.IsSet)
                        {
                            var ranMs = Environment.TickCount64 - startTick;
                            if (restartedForNetworkChange)
                            {
                                consecutiveFailures = 0;
                            }
                            else if (timedOutWaitingForMasque || Volatile.Read(ref connectedFlag) == 0)
                            {
                                consecutiveFailures++;
                                preferHttp2 = !preferHttp2;
                                // If both HTTP/3 and HTTP/2 failed back-to-back, refresh device key in case config.json went stale
                                if (consecutiveFailures >= 2 && consecutiveFailures % 2 == 0)
                                {
                                    WriteUsqueLog("Both HTTP/3 and HTTP/2 failed to connect — refreshing WARP MASQUE device registration...");
                                    RunUsqueRegistration(workDir);
                                }
                            }
                            else
                            {
                                consecutiveFailures = ranMs > 15000 ? 0 : consecutiveFailures + 1;
                                if (consecutiveFailures >= 2) preferHttp2 = !preferHttp2;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    WriteUsqueLog($"Supervisor error: {ex.Message}");
                    consecutiveFailures++;
                    preferHttp2 = !preferHttp2;
                }
                finally
                {
                    KillChildProcess();
                }

                if (!StopEvent.IsSet)
                {
                    StopEvent.Wait(Math.Min(10000, 1200 + consecutiveFailures * 1000));
                }
            }
        }

        private static void RunUsqueRegistration(string workDir)
        {
            try { if (File.Exists(_usqueConfigPath)) File.Delete(_usqueConfigPath); } catch { }
            try
            {
                var regPsi = new ProcessStartInfo
                {
                    FileName = _usqueExePath,
                    WorkingDirectory = workDir,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                regPsi.ArgumentList.Add("register");
                regPsi.ArgumentList.Add("-a");
                regPsi.ArgumentList.Add("-c");
                regPsi.ArgumentList.Add(_usqueConfigPath);
                using var regProc = new Process { StartInfo = regPsi };
                regProc.OutputDataReceived += (_, e) => { if (e.Data != null) WriteUsqueLog($"[register] {e.Data}"); };
                regProc.ErrorDataReceived += (_, e) => { if (e.Data != null) WriteUsqueLog($"[register] {e.Data}"); };
                regProc.Start();
                regProc.BeginOutputReadLine();
                regProc.BeginErrorReadLine();
                if (!regProc.WaitForExit(20000))
                {
                    try { regProc.Kill(entireProcessTree: true); } catch { }
                }
            }
            catch (Exception ex)
            {
                WriteUsqueLog($"[register] exception: {ex.Message}");
            }
        }

        private static void KillChildProcess()
        {
            lock (ChildLock)
            {
                if (_childProcess != null)
                {
                    try
                    {
                        if (!_childProcess.HasExited)
                        {
                            _childProcess.Kill(entireProcessTree: true);
                            _childProcess.WaitForExit(2500);
                        }
                    }
                    catch
                    {
                        // Ignore exit race
                    }
                    finally
                    {
                        try { _childProcess.Dispose(); } catch { }
                        _childProcess = null;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Lightweight local TCP-to-SOCKS5 forwarder that tunnels usque's HTTP/2 MASQUE TLS connection
    /// through Psiphon US (127.0.0.1:1084 -> 162.159.198.2:443) so Cloudflare WARP enters at a US edge
    /// (loc=US, warp=on) and exposes a guaranteed US full TCP + UDP + IPv4 + IPv6 SOCKS5 proxy.
    /// </summary>
    public sealed class PsiphonTcpForwarder : IDisposable
    {
        private readonly int _listenPort;
        private readonly int _socksPort;
        private readonly string _targetIpv4;
        private readonly int _targetPort;
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;

        public PsiphonTcpForwarder(int listenPort, int socksPort, string targetIpv4, int targetPort)
        {
            _listenPort = listenPort;
            _socksPort = socksPort;
            _targetIpv4 = targetIpv4;
            _targetPort = targetPort;
        }

        public void Start()
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, _listenPort);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start(64);
            _ = AcceptLoopAsync(_cts.Token);
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
        }

        public void Dispose()
        {
            Stop();
            try { _cts?.Dispose(); } catch { }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener != null)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    client.NoDelay = true;
                    _ = Task.Run(() => ForwardClientAsync(client, ct), ct);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch { if (!ct.IsCancellationRequested) await Task.Delay(50, ct).ConfigureAwait(false); }
            }
        }

        private async Task ForwardClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            using (var upstream = new TcpClient())
            {
                try
                {
                    upstream.NoDelay = true;
                    using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connCts.CancelAfter(10000);
                    await upstream.ConnectAsync(IPAddress.Loopback, _socksPort, connCts.Token);
                    var us = upstream.GetStream();

                    // SOCKS5 No-Auth greeting
                    await us.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, connCts.Token);
                    var greet = new byte[2];
                    int gn = await us.ReadAsync(greet, connCts.Token);
                    if (gn < 2 || greet[0] != 0x05 || greet[1] != 0x00) return;

                    // SOCKS5 CONNECT targetIpv4:targetPort
                    var ipBytes = IPAddress.Parse(_targetIpv4).GetAddressBytes();
                    var req = new byte[10];
                    req[0] = 0x05; req[1] = 0x01; req[2] = 0x00; req[3] = 0x01;
                    Buffer.BlockCopy(ipBytes, 0, req, 4, 4);
                    req[8] = (byte)(_targetPort >> 8);
                    req[9] = (byte)(_targetPort & 0xFF);
                    await us.WriteAsync(req, connCts.Token);

                    var rep = new byte[10];
                    int rn = await us.ReadAsync(rep, connCts.Token);
                    if (rn < 2 || rep[0] != 0x05 || rep[1] != 0x00) return;

                    var cs = client.GetStream();
                    var c2u = Task.Run(async () =>
                    {
                        try { await cs.CopyToAsync(us, 32768, ct); } catch { }
                        try { upstream.Client.Shutdown(SocketShutdown.Send); } catch { }
                    }, ct);
                    var u2c = Task.Run(async () =>
                    {
                        try { await us.CopyToAsync(cs, 32768, ct); } catch { }
                        try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                    }, ct);
                    await Task.WhenAll(c2u, u2c);
                }
                catch { }
            }
        }
    }

    /// <summary>
    /// High-performance local SOCKS5 bridge (127.0.0.1:listenPort -> 127.0.0.1:upstreamPort) that
    /// fixes RFC-1928 wildcard UDP ASSOCIATE (0.0.0.0:0) sent by ProxiFyre so usque v4.2.1 accepts
    /// and relays 100% of UDP datagrams (DNS, QUIC/HTTP3, Discord Voice & Go Live Screen Share).
    /// </summary>
    public sealed class UsqueSocks5Bridge : IDisposable
    {
        private const int SIO_UDP_CONNRESET = -1744830452; // IOC_IN | IOC_VENDOR | 12
        private readonly int _listenPort;
        private readonly int _upstreamPort;
        private readonly Action<string>? _log;
        private readonly int _fallbackTcpPort;
        private readonly Func<bool>? _isPrimaryHealthy;
        private readonly Func<bool>? _isFallbackReady;
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;

        public UsqueSocks5Bridge(
            int listenPort,
            int upstreamPort,
            Action<string>? log = null,
            int fallbackTcpPort = 0,
            Func<bool>? isPrimaryHealthy = null,
            Func<bool>? isFallbackReady = null)
        {
            _listenPort = listenPort;
            _upstreamPort = upstreamPort;
            _log = log;
            _fallbackTcpPort = fallbackTcpPort;
            _isPrimaryHealthy = isPrimaryHealthy;
            _isFallbackReady = isFallbackReady;
        }

        public void Start()
        {
            _cts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, _listenPort);
            _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _listener.Start(256);
            _ = AcceptLoopAsync(_cts.Token);
        }

        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
        }

        public void Dispose()
        {
            Stop();
            try { _cts?.Dispose(); } catch { }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener != null)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    client.NoDelay = true;
                    _ = Task.Run(() => HandleClientAsync(client, ct), ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch
                {
                    if (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                try
                {
                    var clientStream = client.GetStream();

                    // 1. SOCKS5 client greeting: VER, NMETHODS, METHODS[NMETHODS]
                    var hdr = new byte[2];
                    if (!await ReadExactAsync(clientStream, hdr, 0, 2, ct)) return;
                    if (hdr[0] != 0x05) return;

                    int nMethods = hdr[1];
                    if (nMethods > 0)
                    {
                        var methods = new byte[nMethods];
                        if (!await ReadExactAsync(clientStream, methods, 0, nMethods, ct)) return;
                    }

                    // Select NO AUTHENTICATION REQUIRED (0x00)
                    await clientStream.WriteAsync(new byte[] { 0x05, 0x00 }, ct);

                    // 2. SOCKS5 request: VER, CMD, RSV, ATYP, DST.ADDR, DST.PORT
                    var reqHead = new byte[4];
                    if (!await ReadExactAsync(clientStream, reqHead, 0, 4, ct)) return;
                    if (reqHead[0] != 0x05) return;

                    byte cmd = reqHead[1];
                    byte atyp = reqHead[3];

                    byte[] addrPart;
                    if (atyp == 0x01) // IPv4
                    {
                        addrPart = new byte[4];
                        if (!await ReadExactAsync(clientStream, addrPart, 0, 4, ct)) return;
                    }
                    else if (atyp == 0x04) // IPv6
                    {
                        addrPart = new byte[16];
                        if (!await ReadExactAsync(clientStream, addrPart, 0, 16, ct)) return;
                    }
                    else if (atyp == 0x03) // Domain
                    {
                        var lenBuf = new byte[1];
                        if (!await ReadExactAsync(clientStream, lenBuf, 0, 1, ct)) return;
                        int dlen = lenBuf[0];
                        addrPart = new byte[1 + dlen];
                        addrPart[0] = lenBuf[0];
                        if (dlen > 0 && !await ReadExactAsync(clientStream, addrPart, 1, dlen, ct)) return;
                    }
                    else
                    {
                        await SendErrorReplyAsync(clientStream, 0x08, ct); // Address type not supported
                        return;
                    }

                    var portPart = new byte[2];
                    if (!await ReadExactAsync(clientStream, portPart, 0, 2, ct)) return;

                    if (cmd == 0x01) // TCP CONNECT
                    {
                        await HandleTcpConnectAsync(clientStream, reqHead, addrPart, portPart, ct);
                    }
                    else if (cmd == 0x03) // UDP ASSOCIATE (rewrite 0.0.0.0:0 -> exact bound 127.0.0.1:<port> for usque!)
                    {
                        await HandleUdpAssociateAsync(clientStream, ct);
                    }
                    else
                    {
                        await SendErrorReplyAsync(clientStream, 0x07, ct); // Command not supported
                    }
                }
                catch
                {
                    // Connection closed or reset
                }
            }
        }

        private async Task HandleTcpConnectAsync(
            NetworkStream clientStream, byte[] reqHead, byte[] addrPart, byte[] portPart, CancellationToken ct)
        {
            bool preferFallbackFirst = _fallbackTcpPort > 0 &&
                                       _isPrimaryHealthy != null && !_isPrimaryHealthy() &&
                                       (_isFallbackReady == null || _isFallbackReady());
            int firstPort = preferFallbackFirst ? _fallbackTcpPort : _upstreamPort;
            int secondPort = preferFallbackFirst
                ? _upstreamPort
                : (_fallbackTcpPort > 0 && (_isFallbackReady == null || _isFallbackReady()) ? _fallbackTcpPort : 0);

            TcpClient? upstream = null;
            foreach (var candidatePort in secondPort > 0 ? new[] { firstPort, secondPort } : new[] { firstPort })
            {
                var attempt = new TcpClient { NoDelay = true };
                try
                {
                    using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    connectCts.CancelAfter(5000);
                    await attempt.ConnectAsync(IPAddress.Loopback, candidatePort, connectCts.Token);
                    upstream = attempt;
                    break;
                }
                catch
                {
                    try { attempt.Dispose(); } catch { }
                }
            }
            if (upstream == null)
            {
                await SendErrorReplyAsync(clientStream, 0x05, ct); // Connection refused
                return;
            }
            using var connectedUpstream = upstream;
            var upstreamStream = connectedUpstream.GetStream();

            // Authenticate with internal usque (NO AUTH)
            await upstreamStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
            var upGreet = new byte[2];
            if (!await ReadExactAsync(upstreamStream, upGreet, 0, 2, ct) || upGreet[0] != 0x05 || upGreet[1] != 0x00)
            {
                await SendErrorReplyAsync(clientStream, 0x01, ct);
                return;
            }

            // Forward exact original CONNECT request bytes to usque
            var rawReq = new byte[4 + addrPart.Length + 2];
            Buffer.BlockCopy(reqHead, 0, rawReq, 0, 4);
            Buffer.BlockCopy(addrPart, 0, rawReq, 4, addrPart.Length);
            Buffer.BlockCopy(portPart, 0, rawReq, 4 + addrPart.Length, 2);
            await upstreamStream.WriteAsync(rawReq, ct);

            // Pump upstream reply + full-duplex TCP stream transparently
            using var relayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var t1 = PumpTcpAsync(clientStream, upstreamStream, relayCts.Token);
            var t2 = PumpTcpAsync(upstreamStream, clientStream, relayCts.Token);
            await Task.WhenAny(t1, t2);
            relayCts.Cancel();
            try { await Task.WhenAll(t1, t2); } catch { }
        }

        private async Task HandleUdpAssociateAsync(NetworkStream clientStream, CancellationToken ct)
        {
            using var clientSideUdp = CreateTunedLoopbackUdp();
            using var usqueSideUdp = CreateTunedLoopbackUdp();

            var clientRelayPort = ((IPEndPoint)clientSideUdp.Client.LocalEndPoint!).Port;
            var usqueBoundPort = ((IPEndPoint)usqueSideUdp.Client.LocalEndPoint!).Port;

            using var upstream = new TcpClient { NoDelay = true };
            try
            {
                using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connectCts.CancelAfter(6000);
                await upstream.ConnectAsync(IPAddress.Loopback, _upstreamPort, connectCts.Token);
            }
            catch
            {
                await SendErrorReplyAsync(clientStream, 0x05, ct);
                return;
            }

            var upstreamStream = upstream.GetStream();

            // 1. Greet internal usque
            await upstreamStream.WriteAsync(new byte[] { 0x05, 0x01, 0x00 }, ct);
            var upGreet = new byte[2];
            if (!await ReadExactAsync(upstreamStream, upGreet, 0, 2, ct) || upGreet[0] != 0x05 || upGreet[1] != 0x00)
            {
                await SendErrorReplyAsync(clientStream, 0x01, ct);
                return;
            }

            // 2. Send UDP ASSOCIATE to usque with our EXACT bound 127.0.0.1:usqueBoundPort!
            //    This satisfies usque v4.2.1's strict srv.AssociatedUDP check cleanly.
            var assocReq = new byte[10];
            assocReq[0] = 0x05;
            assocReq[1] = 0x03; // UDP ASSOCIATE
            assocReq[2] = 0x00;
            assocReq[3] = 0x01; // IPv4
            assocReq[4] = 127;
            assocReq[5] = 0;
            assocReq[6] = 0;
            assocReq[7] = 1;
            assocReq[8] = (byte)(usqueBoundPort >> 8);
            assocReq[9] = (byte)(usqueBoundPort & 0xFF);
            await upstreamStream.WriteAsync(assocReq, ct);

            // 3. Parse usque's UDP ASSOCIATE reply
            var repHead = new byte[4];
            if (!await ReadExactAsync(upstreamStream, repHead, 0, 4, ct) || repHead[0] != 0x05 || repHead[1] != 0x00)
            {
                await SendErrorReplyAsync(clientStream, repHead[1] != 0 ? repHead[1] : (byte)0x01, ct);
                return;
            }

            IPAddress usqueRelayIp;
            if (repHead[3] == 0x01)
            {
                var ipBytes = new byte[4];
                if (!await ReadExactAsync(upstreamStream, ipBytes, 0, 4, ct)) return;
                usqueRelayIp = new IPAddress(ipBytes);
                if (usqueRelayIp.Equals(IPAddress.Any)) usqueRelayIp = IPAddress.Loopback;
            }
            else if (repHead[3] == 0x04)
            {
                var ipBytes = new byte[16];
                if (!await ReadExactAsync(upstreamStream, ipBytes, 0, 16, ct)) return;
                usqueRelayIp = new IPAddress(ipBytes);
                if (usqueRelayIp.Equals(IPAddress.IPv6Any)) usqueRelayIp = IPAddress.IPv6Loopback;
            }
            else if (repHead[3] == 0x03)
            {
                var dLen = new byte[1];
                if (!await ReadExactAsync(upstreamStream, dLen, 0, 1, ct)) return;
                var dBytes = new byte[dLen[0]];
                if (dLen[0] > 0 && !await ReadExactAsync(upstreamStream, dBytes, 0, dLen[0], ct)) return;
                usqueRelayIp = IPAddress.Loopback;
            }
            else
            {
                await SendErrorReplyAsync(clientStream, 0x08, ct);
                return;
            }

            var upPortBytes = new byte[2];
            if (!await ReadExactAsync(upstreamStream, upPortBytes, 0, 2, ct)) return;
            int usqueRelayPort = (upPortBytes[0] << 8) | upPortBytes[1];
            var usqueRelayEp = new IPEndPoint(usqueRelayIp, usqueRelayPort);

            // 4. Reply to ProxiFyre with our bridge's client-facing UDP relay port (127.0.0.1:clientRelayPort)
            var clientRep = new byte[10];
            clientRep[0] = 0x05;
            clientRep[1] = 0x00;
            clientRep[2] = 0x00;
            clientRep[3] = 0x01;
            clientRep[4] = 127;
            clientRep[5] = 0;
            clientRep[6] = 0;
            clientRep[7] = 1;
            clientRep[8] = (byte)(clientRelayPort >> 8);
            clientRep[9] = (byte)(clientRelayPort & 0xFF);
            await clientStream.WriteAsync(clientRep, ct);

            // 5. Relay UDP datagrams in both directions until either TCP control socket closes
            using var assocCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            IPEndPoint? lastClientUdpEp = null;

            var c2u = Task.Run(async () =>
            {
                try
                {
                    while (!assocCts.IsCancellationRequested)
                    {
                        var pkt = await clientSideUdp.ReceiveAsync(assocCts.Token);
                        Volatile.Write(ref lastClientUdpEp, pkt.RemoteEndPoint);
                        await usqueSideUdp.SendAsync(pkt.Buffer, pkt.Buffer.Length, usqueRelayEp);
                    }
                }
                catch { }
            }, assocCts.Token);

            var u2c = Task.Run(async () =>
            {
                try
                {
                    while (!assocCts.IsCancellationRequested)
                    {
                        var pkt = await usqueSideUdp.ReceiveAsync(assocCts.Token);
                        var target = Volatile.Read(ref lastClientUdpEp);
                        if (target != null)
                        {
                            await clientSideUdp.SendAsync(pkt.Buffer, pkt.Buffer.Length, target);
                        }
                    }
                }
                catch { }
            }, assocCts.Token);

            var watchClientTcp = WaitForTcpCloseAsync(clientStream, assocCts.Token);
            var watchUpstreamTcp = WaitForTcpCloseAsync(upstreamStream, assocCts.Token);

            await Task.WhenAny(watchClientTcp, watchUpstreamTcp);
            assocCts.Cancel();
            try { await Task.WhenAll(c2u, u2c); } catch { }
        }

        private static UdpClient CreateTunedLoopbackUdp()
        {
            var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            try
            {
                udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0 }, null);
            }
            catch { }
            try
            {
                udp.Client.ReceiveBufferSize = 2 * 1024 * 1024;
                udp.Client.SendBufferSize = 2 * 1024 * 1024;
            }
            catch { }
            return udp;
        }

        private static async Task WaitForTcpCloseAsync(NetworkStream stream, CancellationToken ct)
        {
            var buf = new byte[64];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int n = await stream.ReadAsync(buf, ct);
                    if (n <= 0) break;
                }
            }
            catch { }
        }

        private static async Task PumpTcpAsync(NetworkStream src, NetworkStream dst, CancellationToken ct)
        {
            var buf = new byte[32768];
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int n = await src.ReadAsync(buf, ct);
                    if (n <= 0) break;
                    await dst.WriteAsync(buf.AsMemory(0, n), ct);
                }
            }
            catch { }
        }

        private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int offset, int count, CancellationToken ct)
        {
            int read = 0;
            while (read < count)
            {
                int n = await stream.ReadAsync(buffer.AsMemory(offset + read, count - read), ct);
                if (n <= 0) return false;
                read += n;
            }
            return true;
        }

        private static async Task SendErrorReplyAsync(NetworkStream stream, byte rep, CancellationToken ct)
        {
            try
            {
                await stream.WriteAsync(new byte[] { 0x05, rep, 0x00, 0x01, 0, 0, 0, 0, 0, 0 }, ct);
            }
            catch { }
        }
    }
}
